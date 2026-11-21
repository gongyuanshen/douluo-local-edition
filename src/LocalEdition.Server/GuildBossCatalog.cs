using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed record GuildBossRule(uint Id,string Name,uint FormationId,uint DisplayId,uint Color,uint ModelId,ulong MaximumHp);
public sealed record GuildBossRankRewardRule(uint MinimumRank,uint MaximumRank,IReadOnlyList<ResourceRewardSummary> Rewards);

public sealed class GuildBossCatalog
{
    public const string Version="local-guild-boss-v1";
    public const string SourceSha256="FF6B362141FDA8739319689C3A063585F0755B54C15C147844ACCA9024A2450D";
    public const string PolicySha256="7A7F58F3DA419007FD44C3CA9B47DE37F443258B4899B366F229E0BC8316B58B";
    private readonly Dictionary<uint,BattleCombatant[]> enemies=[];
    public IReadOnlyDictionary<uint,GuildBossRule> Bosses {get;}
    public IReadOnlyList<BattleSkillDefinition> Definitions {get;}
    private readonly GuildBossRankRewardRule[] rankRewards;
    public IReadOnlyList<GuildBossRankRewardRule> RankRewards=>Array.AsReadOnly(rankRewards.Select(row=>row with { Rewards=Array.AsReadOnly(row.Rewards.Select(reward=>reward.Clone()).ToArray()) }).ToArray());

    public GuildBossCatalog(string catalogRoot)
    {
        using var source=Read("Guild.boss.source.json",SourceSha256);
        using var policy=Read("Guild.boss.policy.json",PolicySha256);
        var root=source.RootElement;var execution=policy.RootElement;
        if(U(root,"schemaVersion")!=1 || root.GetProperty("version").GetString()!="guild-boss-source-v1" ||
            execution.GetProperty("version").GetString()!=Version || execution.GetProperty("sourceCatalogSha256").GetString()!=SourceSha256.ToLowerInvariant() ||
            U(execution,"battleType")!=24 || U(execution,"maximumRounds")!=5)
            throw new InvalidDataException("Guild Boss source or explicit execution policy differs.");
        var definitions=new DungeonEnemyCatalog(catalogRoot).Definitions.Where(row=>new uint[]{1050,2039,2042,6010,6123}.Contains(row.Id))
            .ToDictionary(row=>row.Id,row=>row with { RuleVersion=Version });
        var skills=root.GetProperty("skills").EnumerateArray().ToDictionary(row=>U(row,"skillId"));
        var effects=root.GetProperty("skillResults").EnumerateArray().ToDictionary(row=>U(row,"effectId"),row=>row.GetProperty("rawFields"));
        foreach(var row in execution.GetProperty("fixedLevelOneSkills").EnumerateArray())
        {
            var id=U(row,"skillId");var effectId=U(row,"effectId");var raw=skills[id].GetProperty("rawFields");
            if((id,effectId,U(row,"damagePercent")) is not ((41051,1071,115) or (42040,2050,115) or (42043,2057,165)) ||
                U(raw,"grow")!=1 || U(row,"effectiveLevel")!=1 || effects[effectId].GetProperty("param2").GetString()!=row.GetProperty("rawDamageCoefficient").GetString())
                throw new InvalidDataException("Guild Boss fixed Lv1 policy does not match its three named source effects.");
            var extra=id switch {41051=>21001u,42040=>21002u,42043=>21003u,_=>throw new InvalidDataException("Unknown Boss Lv1 skill.")};
            if(raw.GetProperty("SkillEffect").GetString()!=$"101;{effectId}-{extra}" || U(raw,"SkillType")!=2 || U(raw,"Anger")!=4)
                throw new InvalidDataException("Guild Boss ultimate source effect order differs.");
            var list=new List<BattleSkillEffect>{new(BattleSkillEffectKind.Damage,new(BattleTargetKind.MainTargets,0),0,
                checked((int)U(row,"damagePercent")),0,100,0,BattleDurationSource.None,BattleSkillAttribute.None,0,0,0,BattleEffectBasis.SourceAttack,true,false,$"skillresult:{effectId}; GB-attack-v1-fixed-skill-level1")};
            list.Add(extra switch
            {
                21001=>new(BattleSkillEffectKind.Property,new(BattleTargetKind.Self,1),1,0,0,100,3,BattleDurationSource.SourceExplicit,
                    BattleSkillAttribute.Dodge,95,0,0,BattleEffectBasis.None,false,false,"skillresult:21001; source self dodge95% for3 opportunities"),
                21002=>new(BattleSkillEffectKind.Anger,new(BattleTargetKind.MainTargets,0),0,0,0,100,0,BattleDurationSource.None,
                    BattleSkillAttribute.None,0,-2,0,BattleEffectBasis.None,true,false,"skillresult:21002; source hit targets lose2 anger"),
                21003=>new(BattleSkillEffectKind.Stun,new(BattleTargetKind.MainTargets,0),0,0,0,75,1,BattleDurationSource.SourceExplicit,
                    BattleSkillAttribute.None,0,0,0,BattleEffectBasis.None,true,false,"skillresult:21003; source75% stun for1 opportunity"),
                _=>throw new InvalidDataException("Unknown Boss attached effect.")
            });
            definitions.Add(id,new(id,2,raw.GetProperty("skillname").GetString()!,raw.GetProperty("skilldesc").GetString()!,Version,
                "GB-attack-v1-fixed-skill-level1",new(id==42043?BattleTargetKind.EnemiesFront:BattleTargetKind.EnemiesAll,id==42043?3:6),
                list.AsReadOnly(),0,0,false,false,0,["Only this named Boss skill has a fixed local effective Lv1; raw grow1 and a|b remain in the source catalog."]));
        }
        Definitions=Array.AsReadOnly(definitions.Values.OrderBy(row=>row.Id).ToArray());
        var monsters=root.GetProperty("monsters").EnumerateArray().ToDictionary(row=>U(row,"monsterId"),row=>row.GetProperty("rawFields"));
        var forms=root.GetProperty("formations").EnumerateArray().ToDictionary(row=>U(row,"formationId"),row=>row.GetProperty("rawFields"));
        var bosses=new Dictionary<uint,GuildBossRule>();
        foreach(var row in root.GetProperty("bosses").EnumerateArray())
        {
            var id=U(row,"bossId");var raw=row.GetProperty("rawFields");var fid=U(raw,"MonsterFormation");var form=forms[fid];
            var actors=new List<BattleCombatant>();
            for(var index=0;index<6;index++)
            {
                var mid=U(form,"pos"+index);var monster=monsters[mid];
                var ids=monster.GetProperty("skilllist").EnumerateObject().Select(value=>value.Value.GetUInt32()).ToArray();
                if(ids.Length!=3 || ids[2]!=9306 || U(monster,"anger")!=2 || U(monster,"maxanger")!=1000 ||
                    Number(monster,"hurtadd")!=0 || Number(monster,"damsub")!=0)
                    throw new InvalidDataException("Guild Boss monster source skills, rage or unsupported attributes differ.");
                var physical=U(monster,"occupation") switch {1 or 3=>true,2 or 4=>false,_=>throw new InvalidDataException("Unknown Boss occupation.")};
                var hero=new HeroSummary { HeroInstanceId=checked((ulong)index+7),HeroDefinitionId=mid,Level=1,DestinyLevel=1,
                    Health=Whole(monster,"maxhp"),Attack=Whole(monster,"atk"),PhysicalDefense=Whole(monster,"def"),MagicDefense=Whole(monster,"mdef"),
                    DodgePartsPerMillion=Ppm(monster,"dodge"),CriticalChancePartsPerMillion=Ppm(monster,"crichance"),
                    AntiCriticalChancePartsPerMillion=Ppm(monster,"anticrichance"),DamageAddPartsPerMillion=Ppm(monster,"damadd"),
                    DamageReducePartsPerMillion=Ppm(monster,"hurtsub"),AdvancedAttributesConfirmed=true };
                var set=new BattlePartnerSkillSet(mid,U(monster,"faction"),physical,[],definitions[ids[0]],definitions[ids[1]],null);
                actors.Add(new(hero,checked((uint)index+7),U(monster,"faction"),U(monster,"modelID"),U(monster,"color"),physical,set,2,0,
                    new(1000,4,2),checked((long)((Number(monster,"hit")-1)*1_000_000m)),U(monster,"bothmark"),U(monster,"isboss")==1)
                    { EffectImmunities=[BattleEffectType.Lethal],SuperCombinedActivation=BattleSuperCombinedActivation.NotApplicable });
            }
            enemies.Add(id,actors.ToArray());
            bosses.Add(id,new(id,raw.GetProperty("name").GetString()!,fid,U(raw,"show"),U(raw,"color"),actors[4].ModelId,
                actors.Aggregate(0UL,(sum,actor)=>checked(sum+actor.Hero.Health))));
        }
        rankRewards=root.GetProperty("rankRewards").EnumerateArray().Select(row=>row.GetProperty("rawFields")).Select(row=>new GuildBossRankRewardRule(
            U(row,"min"),U(row,"max"),Array.AsReadOnly(row.GetProperty("bossreward").EnumerateObject().Select(value=>value.Value).Select(value=>new ResourceRewardSummary
                { RewardType=U(value,"enctype"),DefinitionId=U(value,"id"),Quantity=Whole(value,"num") }).ToArray()))).ToArray();
        if(!bosses.Keys.Order().SequenceEqual([1u,2u,3u]) || enemies.Values.Any(rows=>rows.Length!=6) || Definitions.Count!=8 || skills.Count!=9 || effects.Count!=17 || rankRewards.Length!=8)
            throw new InvalidDataException("Guild Boss source closure is incomplete.");
        Bosses=new ReadOnlyDictionary<uint,GuildBossRule>(bosses);
    }

    public GuildBossRule Boss(uint id)=>Bosses[id];
    public IReadOnlyList<BattleCombatant> CreateEnemies(uint id)=>enemies[id].Select(row=>row with { Hero=row.Hero.Clone(),InitialCurrentHp=row.Hero.Health }).ToArray();
    public ulong[] MaximumHp(uint id)=>enemies[id].Select(row=>row.Hero.Health).ToArray();
    public static uint DamageMultiplierNumerator(DateTimeOffset now)
    {
        var time=now.ToOffset(TimeSpan.FromHours(8)).TimeOfDay;
        return time>=new TimeSpan(11,30,0)&&time<new TimeSpan(13,0,0) || time>=new TimeSpan(17,30,0)&&time<new TimeSpan(19,0,0)?6u:5u;
    }
    public static uint SelectBoss(string businessDay,byte[] seed)
    {
        if(seed.Length!=32 || !DateOnly.TryParseExact(businessDay,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out _))
            throw new InvalidDataException("Boss selection requires an exact business day and signed32-byte seed.");
        var cutoff=(1UL<<32)/3*3;uint attempt=0;
        while(true)
        {
            var input=string.Join("|",Version,SourceSha256,businessDay,attempt.ToString(CultureInfo.InvariantCulture));
            var sample=BinaryPrimitives.ReadUInt32BigEndian(HMACSHA256.HashData(seed,Encoding.UTF8.GetBytes(input)));
            if(sample<cutoff)return sample%3+1;
            attempt=checked(attempt+1);
        }
    }
    private static JsonDocument Read(string resource,string sha)
    {
        using var stream=typeof(GuildBossCatalog).Assembly.GetManifestResourceStream(resource)??throw new InvalidDataException("Embedded Boss source missing: "+resource);
        using var buffer=new MemoryStream();stream.CopyTo(buffer);var bytes=buffer.ToArray();
        if(Convert.ToHexString(SHA256.HashData(bytes))!=sha)throw new InvalidDataException("Embedded Boss source SHA differs: "+resource);
        return JsonDocument.Parse(bytes);
    }
    private static uint U(JsonElement row,string key)=>row.GetProperty(key).GetUInt32();
    private static ulong Whole(JsonElement row,string key)=>row.GetProperty(key).GetUInt64();
    private static decimal Number(JsonElement row,string key)=>row.GetProperty(key).ValueKind==JsonValueKind.String
        ?decimal.Parse(row.GetProperty(key).GetString()!,CultureInfo.InvariantCulture):row.GetProperty(key).GetDecimal();
    private static uint Ppm(JsonElement row,string key)
    {
        var value=Number(row,key)*1_000_000m;
        if(value!=decimal.Truncate(value))throw new InvalidDataException("Boss source attribute is not exact millionths: "+key);
        return checked((uint)value);
    }
}
