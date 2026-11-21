using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed partial class WonderlandCheckpointCatalog
{
    public const string Version="WCP-local-v1";
    public const string SourceSha256="6981D05E7C3875BAAAE2466912009AFEB109DF9263D11FA5009785A653EDE3E5";
    private readonly Dictionary<uint,BattleCombatant[]> enemies=[];
    private readonly Dictionary<uint,uint> formations=[];
    public IReadOnlyList<BattleSkillDefinition> Definitions {get;}
    public IReadOnlyList<ResourceRewardSummary> BoxRewards {get;}

    public WonderlandCheckpointCatalog(string catalogRoot):this(ReadSource(),new DungeonEnemyCatalog(catalogRoot)){}

    internal WonderlandCheckpointCatalog(byte[] bytes,DungeonEnemyCatalog normal)
    {
        if(Convert.ToHexString(SHA256.HashData(bytes))!=SourceSha256)throw new InvalidDataException("Wonderland checkpoint embedded source SHA256 differs.");
        using var document=JsonDocument.Parse(bytes);var root=document.RootElement;ValidateStructure(root,normal);
        var source=root.GetProperty("SourceFacts");var defs=normal.Definitions.ToDictionary(row=>row.Id);
        Definitions=Array.AsReadOnly(source.GetProperty("skills").EnumerateArray().Select(row=>defs[U(row,"skillId")]).ToArray());
        var monsters=source.GetProperty("monsters").EnumerateArray().ToDictionary(row=>U(row,"monsterId"));
        foreach(var stage in source.GetProperty("checkpoints").EnumerateArray())
        {
            var id=U(stage,"checkpointId");formations.Add(id,U(stage,"formationId"));
            enemies.Add(id,stage.GetProperty("slots").EnumerateArray().Select(slot=>Enemy(monsters[U(slot,"monsterId")],U(slot,"enginePosition"),defs)).ToArray());
        }
        BoxRewards=Array.AsReadOnly(source.GetProperty("box2").GetProperty("rawFields").GetProperty("Reward").EnumerateObject().Select(row=>new ResourceRewardSummary{RewardType=U(row.Value,"enctype"),DefinitionId=U(row.Value,"id"),Quantity=U(row.Value,"num")}).ToArray());
        var expansion=LoadExpansion(normal);
        Definitions=Array.AsReadOnly(Definitions.Concat(expansion.Definitions).GroupBy(row=>row.Id).Select(group=>group.First()).ToArray());
        Box4Rewards=Array.AsReadOnly(expansion.Rewards);
        Definitions=Array.AsReadOnly(Definitions.Concat(LoadContinuation(normal)).GroupBy(row=>row.Id).Select(group=>group.First()).ToArray());
        var completion=LoadRegionCompletion(normal);
        Definitions=Array.AsReadOnly(Definitions.Concat(completion.Definitions).GroupBy(row=>row.Id).Select(group=>group.First()).ToArray());
        Box8Rewards=Array.AsReadOnly(completion.Box8);Box10Rewards=Array.AsReadOnly(completion.Box10);
        Definitions=Array.AsReadOnly(Definitions.Concat(LoadRegions(normal)).GroupBy(row=>row.Id).Select(group=>group.First()).ToArray());
    }

    public uint Formation(uint checkpointId)=>formations[checkpointId];
    public IReadOnlyList<BattleCombatant> CreateEnemies(uint checkpointId)=>enemies[checkpointId].Select(row=>row with{Hero=row.Hero.Clone()}).ToArray();

    private static byte[] ReadSource()
    {
        using var stream=typeof(WonderlandCheckpointCatalog).Assembly.GetManifestResourceStream("Wonderland.checkpoints.json")??throw new InvalidDataException("Embedded Wonderland checkpoint source is missing.");
        using var buffer=new MemoryStream();stream.CopyTo(buffer);return buffer.ToArray();
    }

    internal static void ValidateStructure(JsonElement root,DungeonEnemyCatalog normal)
    {
        Keys(root,"schema","Version","SourceFacts","LocalPolicy");Need(S(root,"schema")=="wcp-source-v1"&&S(root,"Version")==Version,"Unsupported Wonderland checkpoint source schema/version.");
        var source=root.GetProperty("SourceFacts");Keys(source,"sourceBattleType","regionId","sourceRegionCheckpointCount","sourceBoxThresholds","unlock","wire","provenance","checkpoints","monsters","skills","box2");
        Need(U(source,"sourceBattleType")==28&&U(source,"regionId")==1&&U(source,"sourceRegionCheckpointCount")==10&&source.GetProperty("sourceBoxThresholds").EnumerateArray().Select(row=>row.GetUInt32()).SequenceEqual(new uint[]{2,4,8,10}),"Source complete-region identity changed.");
        var unlock=source.GetProperty("unlock");Need(U(unlock,"defineid")==114&&U(unlock,"OpenLevel")==60&&U(unlock,"VipLevel")==0,"Source60/VIP0 unlock changed.");
        var policy=root.GetProperty("LocalPolicy");Keys(policy,"Version","regionId","checkpoints","boxId","unlockLevel","vipBypass","diamondCost","staminaCost","energyCost","itemCost","unlimitedFailedNextCheckpointRetries","persistBattleHp","battleRewards","box2PermanentOnce","wholeRegionCompleted","explorationEnabled");
        Need(S(policy,"Version")==Version&&U(policy,"regionId")==1&&U(policy,"boxId")==2&&U(policy,"unlockLevel")==60&&policy.GetProperty("checkpoints").EnumerateArray().Select(row=>row.GetUInt32()).SequenceEqual(new uint[]{1,2})&&
            !B(policy,"vipBypass")&&U(policy,"diamondCost")==0&&U(policy,"staminaCost")==0&&U(policy,"energyCost")==0&&U(policy,"itemCost")==0&&B(policy,"unlimitedFailedNextCheckpointRetries")&&!B(policy,"persistBattleHp")&&policy.GetProperty("battleRewards").GetArrayLength()==0&&B(policy,"box2PermanentOnce")&&!B(policy,"wholeRegionCompleted")&&!B(policy,"explorationEnabled"),"Approved finite WCP-local-v1 policy differs.");
        var monsters=source.GetProperty("monsters").EnumerateArray().ToArray();var expectedMonsters=new uint[]{501027,501028,501029,501036,501037,501038};
        Need(monsters.Select(row=>U(row,"monsterId")).SequenceEqual(expectedMonsters),"Exact six source Monster rows missing, duplicated or reordered.");
        var skills=source.GetProperty("skills").EnumerateArray().ToArray();var ids=new uint[]{1032,1033,1034,4036,4037,5001,5036,6002,6004,6131,6151,6171};
        Need(skills.Select(row=>U(row,"skillId")).SequenceEqual(ids)&&ids.All(id=>normal.Definitions.Any(row=>row.Id==id)),"Exact twelve existing compiled skills missing or changed.");
        var skillMap=skills.ToDictionary(row=>U(row,"skillId"));
        var rawKeys=new[]{"isboss","scale","faction","skillsound","occupation","modelID","hurtadd","voiceid","dodge","color","skilllist","damsub","mdef","anger","iconid","atk","def","effect","maxhp","bothmark","defineid","skills","hurtsub","name","hit","anticrichance","crichance","maxanger","damadd"};
        foreach(var monster in monsters)
        {
            Keys(monster,"monsterId","sourceLine","rawFields","rawLiterals","skillIds","stats","fusionBinding","superCombinedActivation");var mid=U(monster,"monsterId");var raw=monster.GetProperty("rawFields");Keys(raw,rawKeys);Keys(monster.GetProperty("rawLiterals"),rawKeys);
            Need(U(raw,"defineid")==mid&&U(raw,"anger")==4&&U(raw,"maxanger")==1000&&U(raw,"bothmark")==0&&U(raw,"hurtadd")==0&&U(raw,"damsub")==0&&U(raw,"faction")==0&&U(raw,"occupation")is 2 or 3&&U(raw,"isboss")==0,"Original Monster source identity/anger/category changed.");
            var stats=monster.GetProperty("stats");Keys(stats,"maxhp","atk","def","mdef");foreach(var name in new[]{"maxhp","atk","def","mdef"})Need(stats.GetProperty(name).GetUInt64()==raw.GetProperty(name).GetUInt64()&&stats.GetProperty(name).GetUInt64()>0,"Source Monster stat/literal projection differs: "+name);
            var active=monster.GetProperty("skillIds").EnumerateArray().Select(row=>row.GetUInt32()).ToArray();var rawSkills=raw.GetProperty("skilllist").EnumerateObject().OrderBy(row=>int.Parse(row.Name,CultureInfo.InvariantCulture)).Select(row=>row.Value.GetUInt32()).ToArray();
            Need(active.SequenceEqual(rawSkills)&&active.Length==(mid==501029?3:2)&&active.Select(id=>U(skillMap[id].GetProperty("rawFields"),"SkillType")).SequenceEqual(Enumerable.Range(1,active.Length).Select(n=>(uint)n)),"Complete ordered source skill list changed.");
            var binding=monster.GetProperty("fusionBinding");Keys(binding,"fusionIdentityId","fusionPartnerIds","policy","witnessMonsterIds");var partners=binding.GetProperty("fusionPartnerIds").EnumerateArray().Select(row=>row.GetUInt32()).ToArray();
            if(active.Length==2)Need(U(binding,"fusionIdentityId")==U(raw,"bothmark")&&partners.Length==0&&S(binding,"policy")=="existing-ordinary-direct-source-bothmark","Source two-skill identity differs.");
            else
            {
                var compose=skillMap[active[2]].GetProperty("rawFields").GetProperty("composeid").EnumerateObject().Select(row=>row.Value.GetUInt32()).ToArray();var identity=U(binding,"fusionIdentityId");
                Need(compose.Count(id=>id==identity)==1&&compose.Where(id=>id!=identity).SequenceEqual(partners)&&identity==23161&&partners.SequenceEqual(new uint[]{23151})&&binding.GetProperty("witnessMonsterIds").GetArrayLength()>0&&S(binding,"policy")=="existing-ordinary-whole-skill-sequence-owner-binding","Existing full-sequence source compose binding differs.");
            }
            Need(S(monster,"superCombinedActivation")=="NotApplicable","Finite source has no fourth-tier actor.");
        }
        var stages=source.GetProperty("checkpoints").EnumerateArray().ToArray();Need(stages.Select(row=>U(row,"checkpointId")).SequenceEqual(new uint[]{1,2}),"Only two source checkpoints are supported.");
        foreach(var stage in stages)
        {
            Keys(stage,"checkpointId","sourceLine","rawFields","rawLiterals","formationId","formationSourceLine","formationFields","formationLiterals","slots");var id=U(stage,"checkpointId");var raw=stage.GetProperty("rawFields");var form=stage.GetProperty("formationFields");var formation=id==1?600343u:600346u;
            Need(U(stage,"formationId")==formation&&U(raw,"formationid")==formation&&U(raw,"areaid")==1&&U(raw,"level")==id&&U(form,"defineid")==formation&&U(form,"choosetype")==0,"Actual source formation/checkpoint binding changed.");
            var slots=stage.GetProperty("slots").EnumerateArray().ToArray();Need(slots.Length==6,"Each source formation requires exactly six slots.");
            for(var i=0;i<6;i++){Keys(slots[i],"sourcePosition","enginePosition","monsterId");Need(U(slots[i],"sourcePosition")==i&&U(slots[i],"enginePosition")==i+7&&U(slots[i],"monsterId")==U(form,"pos"+i)&&expectedMonsters.Contains(U(slots[i],"monsterId")),"Duplicate/out-of-order source slot or substituted Monster.");}
        }
        var box=source.GetProperty("box2");Keys(box,"sourceLine","rawFields","rawLiterals");var boxRaw=box.GetProperty("rawFields");Keys(boxRaw,"defineid","Reward");var rewards=boxRaw.GetProperty("Reward");Keys(rewards,"1","2");
        Need(U(boxRaw,"defineid")==2&&U(rewards.GetProperty("1"),"enctype")==4&&U(rewards.GetProperty("1"),"id")==42269&&U(rewards.GetProperty("1"),"num")==1&&U(rewards.GetProperty("2"),"enctype")==4&&U(rewards.GetProperty("2"),"id")==40002&&U(rewards.GetProperty("2"),"num")==5,"Original checkpoint box2 reward changed.");
    }

    private static BattleCombatant Enemy(JsonElement monster,uint position,IReadOnlyDictionary<uint,BattleSkillDefinition> definitions)
    {
        var id=U(monster,"monsterId");var raw=monster.GetProperty("rawFields");var stats=monster.GetProperty("stats");var active=monster.GetProperty("skillIds").EnumerateArray().Select(row=>definitions[row.GetUInt32()]).ToArray();var binding=monster.GetProperty("fusionBinding");var physical=U(raw,"occupation") switch
        {
            1 or 3 => true,
            2 or 4 => false,
            _ => throw new InvalidDataException($"Wonderland monster{id} has an unknown occupation.")
        };
        var hero=new HeroSummary{HeroInstanceId=position,HeroDefinitionId=id,Level=1,DestinyLevel=1,Health=stats.GetProperty("maxhp").GetUInt64(),Attack=stats.GetProperty("atk").GetUInt64(),PhysicalDefense=stats.GetProperty("def").GetUInt64(),MagicDefense=stats.GetProperty("mdef").GetUInt64(),DodgePartsPerMillion=Ppm(raw,"dodge"),CriticalChancePartsPerMillion=Ppm(raw,"crichance"),AntiCriticalChancePartsPerMillion=Ppm(raw,"anticrichance"),DamageAddPartsPerMillion=Ppm(raw,"damadd"),DamageReducePartsPerMillion=Ppm(raw,"hurtsub"),AdvancedAttributesConfirmed=true};
        var set=new BattlePartnerSkillSet(id,U(raw,"faction"),physical,binding.GetProperty("fusionPartnerIds").EnumerateArray().Select(row=>row.GetUInt32()).ToArray(),active[0],active[1],active.Length==3?active[2]:null);
        return new(hero,position,U(raw,"faction"),U(raw,"modelID"),U(raw,"color"),physical,set,checked((int)U(raw,"anger")),0,new(1000,4,2),Scaled(N(raw,"hit")-1m),U(binding,"fusionIdentityId"),false){SuperCombinedActivation=BattleSuperCombinedActivation.NotApplicable};
    }
    private static uint U(JsonElement row,string field)=>row.GetProperty(field).GetUInt32();
    private static string S(JsonElement row,string field)=>row.GetProperty(field).GetString()??throw new InvalidDataException("Null source text: "+field);
    private static bool B(JsonElement row,string field)=>row.GetProperty(field).GetBoolean();
    private static decimal N(JsonElement row,string field)=>row.GetProperty(field).ValueKind==JsonValueKind.String?decimal.Parse(S(row,field),CultureInfo.InvariantCulture):row.GetProperty(field).GetDecimal();
    private static long Scaled(decimal n){var x=n*1000000m;Need(x==decimal.Truncate(x),"Source numeric literal cannot be represented exactly in millionths.");return checked((long)x);}
    private static uint Ppm(JsonElement row,string field)=>checked((uint)Scaled(N(row,field)));
    private static void Keys(JsonElement row,params string[] fields)=>Need(row.ValueKind==JsonValueKind.Object&&row.EnumerateObject().Select(p=>p.Name).Order(StringComparer.Ordinal).SequenceEqual(fields.Order(StringComparer.Ordinal)),"Unknown/missing source columns.");
    private static void Need(bool yes,string message){if(!yes)throw new InvalidDataException(message);}
}
