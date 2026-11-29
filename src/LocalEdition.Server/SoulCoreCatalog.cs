using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed record SoulCoreDefinition(uint Id,string Name,uint Quality,ulong Decompose);
public sealed record SoulCoreChartDefinition(uint Id,uint Chapter,IReadOnlyDictionary<uint,uint> Materials,IReadOnlyDictionary<uint,IReadOnlyDictionary<string,decimal>> Properties);
public sealed record SoulCoreChapterDefinition(uint Id,uint MinimumLevel,uint PreviousActive,uint[] Charts);
public sealed record SoulCoreAchievementDefinition(uint Id,uint Required,IReadOnlyDictionary<string,decimal> Properties);
public sealed record SoulCoreAltarEntry(uint Pool,uint SourceIndex,uint DefinitionId,ulong Quantity,int Weight);
public sealed record SoulCoreShopDefinition(uint SourceId,uint CurrencyId,ulong Price,uint DefinitionId,ulong Quantity,int Weight,uint SortWeight);
public sealed record SoulCoreScoreDefinition(uint SourceId,uint OfferId,uint DefinitionId,uint DailyLimit,ulong Price,uint SortWeight);
public sealed record SoulCoreChallengeDefinition(uint SourceId,uint Prefix,ResourceRewardSummary[] Rewards);
public sealed record SoulCoreBaseDefinition(uint Id,uint Resource,uint Chapter,uint Required);
public sealed record SoulCoreFormationDefinition(uint Id,uint SourceId,uint Band,uint[] Slots);

public sealed class SoulCoreCatalog
{
    public const string Version="banxia-soul-core-a2-v1";
    public const string SourceSha256="9CDC094438E64A3B84FBCD1D0D2219EA2830B3050FC68B5E1F894F431385C67C";
    private const string CatalogSha256="7BAB0B5431C3A03067192A662CA7B565BB9FD62AF99B977B53C88FB78F1CB07D";
    public IReadOnlyDictionary<uint,SoulCoreDefinition> Definitions {get;}
    public IReadOnlyDictionary<uint,SoulCoreChartDefinition> Charts {get;}
    public IReadOnlyDictionary<uint,SoulCoreChapterDefinition> Chapters {get;}
    public IReadOnlyDictionary<uint,SoulCoreAchievementDefinition> Achievements {get;}
    public IReadOnlyList<SoulCoreAltarEntry> AltarEntries {get;}
    public IReadOnlyDictionary<uint,SoulCoreShopDefinition> ShopOffers {get;}
    public IReadOnlyDictionary<uint,SoulCoreScoreDefinition> ScoreOffers {get;}
    public IReadOnlyDictionary<uint,SoulCoreChallengeDefinition> Challenges {get;}
    public IReadOnlyDictionary<uint,SoulCoreBaseDefinition> Bases {get;}
    public IReadOnlyDictionary<uint,SoulCoreFormationDefinition> ChallengeFormations {get;}
    public IReadOnlyDictionary<uint,JsonElement> MonsterDefinitions {get;}
    public IReadOnlyDictionary<uint,BattleSkillDefinition> SkillDefinitions {get;}
    private readonly IReadOnlyDictionary<uint,(uint Refresh,uint Challenge)> _vip;
    public SoulCoreCatalog(string root)
    {
        var folder=Path.Combine(root,"soul-core-a2-v1");
        var manifest=File.ReadAllBytes(Path.Combine(folder,"manifest.json"));
        if(Hash(manifest)!=SourceSha256)throw new InvalidDataException("SoulCore exact source manifest differs.");
        using(var pins=JsonDocument.Parse(manifest))foreach(var item in pins.RootElement.EnumerateObject())
            if(Hash(File.ReadAllBytes(Path.Combine(folder,item.Name)))!=item.Value.GetString())throw new InvalidDataException("SoulCore exact source input differs: "+item.Name);
        var raw=File.ReadAllBytes(Path.Combine(folder,"catalog.json"));if(Hash(raw)!=CatalogSha256)throw new InvalidDataException("SoulCore full catalog differs.");
        using var document=JsonDocument.Parse(raw);var data=document.RootElement;
        if(data.GetProperty("version").GetString()!=Version||data.GetProperty("approvedContractSha256").GetString()!="344DAC035D2BA8BE4AB486EF066323A2D6672A6A0E84410BD47D0FEAAEECE8A4")throw new InvalidDataException("SoulCore source contract differs.");
        if(data.GetProperty("rageEffects").GetProperty("100").GetProperty("param1").GetString()!="2"||data.GetProperty("rageEffects").GetProperty("100").GetProperty("effectype").GetUInt32()!=4||data.GetProperty("rageEffects").GetProperty("101").GetProperty("param1").GetString()!="4"||data.GetProperty("rageEffects").GetProperty("101").GetProperty("effectype").GetUInt32()!=3)throw new InvalidDataException("SoulCore source normal/ultimate rage100/101 changed.");
        Definitions=data.GetProperty("definitions").EnumerateArray().Select(row=>new SoulCoreDefinition(U(row,"id"),row.GetProperty("C2name").GetString()!,U(row,"color"),UL(row,"money"))).ToDictionary(x=>x.Id);
        Charts=Rows(data,"charts").Select(row=>new SoulCoreChartDefinition(U(row,"defineid"),U(row,"chapter"),row.GetProperty("shenhe").EnumerateObject().Select(x=>x.Value.GetUInt32()).GroupBy(x=>x).ToDictionary(x=>x.Key,x=>checked((uint)x.Count())),row.GetProperty("property").EnumerateObject().ToDictionary(x=>uint.Parse(x.Name,CultureInfo.InvariantCulture),x=>Attributes(x.Value)))).ToDictionary(x=>x.Id);
        Chapters=Rows(data,"chapters").Select(row=>new SoulCoreChapterDefinition(U(row,"defineid"),U(row,"locklv"),U(row,"locknum"),row.GetProperty("zhentu").EnumerateObject().OrderBy(x=>uint.Parse(x.Name,CultureInfo.InvariantCulture)).Select(x=>x.Value.GetUInt32()).ToArray())).ToDictionary(x=>x.Id);
        Achievements=Rows(data,"achievements").Select(row=>new SoulCoreAchievementDefinition(U(row,"defineid"),U(row,"zhentunum"),Attributes(row.GetProperty("property")))).ToDictionary(x=>x.Id);
        AltarEntries=Rows(data,"altar").OrderBy(x=>U(x,"defineid")).SelectMany(pool=>pool.GetProperty("Item").EnumerateObject().OrderBy(x=>uint.Parse(x.Name,CultureInfo.InvariantCulture)).Select(entry=>{var item=entry.Value;if(U(item,"RewardType")!=4)throw new InvalidDataException("SoulCore altar has another source reward type.");return new SoulCoreAltarEntry(U(pool,"defineid"),uint.Parse(entry.Name,CultureInfo.InvariantCulture),U(item,"DefineID"),UL(item,"Count"),checked((int)U(item,"Weight")));})).ToArray();
        ShopOffers=Rows(data,"shop").Select(row=>{var entry=row.GetProperty("Item").EnumerateObject().Single().Value;var currency=U(row,"moneytype")switch{51 or 95=>3u,87=>87u,_=>throw new InvalidDataException("SoulCore shop has an unknown source currency.")};if(U(entry,"RewardType")!=4)throw new InvalidDataException("SoulCore shop has another reward type.");return new SoulCoreShopDefinition(U(row,"defineid"),currency,UL(row,"moneynumber"),U(entry,"DefineID"),UL(entry,"Count"),checked((int)U(entry,"Weight")),U(row,"sortweight"));}).ToDictionary(x=>x.SourceId);
        ScoreOffers=Rows(data,"scoreShop").Select(row=>{if(U(row,"mtype1")!=89||UL(row,"mnum2")!=0||UL(row,"mnum3")!=0||U(row,"itemtype")!=4||U(row,"num")!=1||U(row,"needlevel")!=0||U(row,"cond")!=0||U(row,"totalmaxbuy")!=0)throw new InvalidDataException("SoulCore original52 score-shop contract differs.");return new SoulCoreScoreDefinition(U(row,"defineid"),1019000+U(row,"defineid"),U(row,"itemid"),U(row,"maxbuy"),UL(row,"mnum1"),U(row,"sortweight"));}).ToDictionary(x=>x.OfferId);
        Challenges=Rows(data,"challengeDefinitions").Select(row=>new SoulCoreChallengeDefinition(U(row,"defineid"),U(row,"MonsterFormation"),row.GetProperty("Item").EnumerateObject().OrderBy(x=>uint.Parse(x.Name,CultureInfo.InvariantCulture)).Select(x=>new ResourceRewardSummary{RewardType=U(x.Value,"RewardType"),DefinitionId=U(x.Value,"DefineID"),Quantity=UL(x.Value,"Count")}).ToArray())).ToDictionary(x=>x.SourceId);
        Bases=Rows(data,"bases").Select(row=>new SoulCoreBaseDefinition(U(row,"defineid"),U(row,"resource"),U(row,"lockchapter"),U(row,"@lock"))).ToDictionary(x=>x.Id);
        ChallengeFormations=data.GetProperty("formations").EnumerateArray().Select(row=>new SoulCoreFormationDefinition(U(row,"formationId"),U(row,"challengeId"),U(row,"band"),row.GetProperty("slots").EnumerateArray().Select(x=>x.GetUInt32()).ToArray())).ToDictionary(x=>x.Id);
        MonsterDefinitions=data.GetProperty("monsters").EnumerateObject().ToDictionary(x=>uint.Parse(x.Name,CultureInfo.InvariantCulture),x=>x.Value.Clone());
        var normal=new DungeonEnemyCatalog(root).Definitions.ToDictionary(x=>x.Id);var definitions=new Dictionary<uint,BattleSkillDefinition>();
        foreach(var source in data.GetProperty("skills").EnumerateObject())
        {
            var id=uint.Parse(source.Name,CultureInfo.InvariantCulture);var tier=U(source.Value,"SkillType");
            if(source.Value.GetProperty("SkillEffect").GetString()!.Split(';')[0]!=(tier==1?"100":"101")||U(source.Value,"Anger")!=(tier==1?0u:4u))throw new InvalidDataException("SoulCore every-skill actual rage effect chain differs.");
            BattleSkillDefinition skill;
            if(id is 2019 or 4009){var binding=data.GetProperty("additionalSkillBindings").GetProperty(source.Name);if(U(binding,"skillID")!=id||U(binding,"skillLevel")!=1||U(source.Value,"grow")!=1)throw new InvalidDataException("SoulCore additional source skill-level binding changed.");skill=PartnerBattleCatalog.CompileSource(id,tier,binding.GetProperty("skillDesc").GetString()!,"banxia-soul-core-source-growth1");}
            else skill=normal[id];
            if(skill.Tier!=tier)throw new InvalidDataException("SoulCore skill tier differs from exact source.");definitions.Add(id,skill);
        }
        SkillDefinitions=definitions;
        _vip=Rows(data,"vip").ToDictionary(row=>U(row,"viplvl"),row=>(U(row,"shenheshop"),U(row,"shenhechallenge")));
        ValidateComplete();
    }
    public uint RefreshLimit(uint vip)=>_vip[Math.Min(vip,20)].Refresh;
    public uint ChallengeLimit(uint vip)=>_vip[Math.Min(vip,20)].Challenge;
    public IReadOnlyDictionary<string,decimal> CombatAttributes(SoulCoreCombatContext context)
    {
        if(context.Version!=Version||context.SourceSha256!=SourceSha256||context.Charts.Any(x=>!Charts.ContainsKey(x.Key)||x.Value>5)||context.Achievements.Length>42||!context.Achievements.SequenceEqual(Enumerable.Range(1,context.Achievements.Length).Select(x=>(uint)x))||context.Achievements.Any(x=>Achievements[x].Required>context.Charts.Sum(c=>Charts[c.Key].Materials.Values.Sum(v=>(long)v)))||!Bases.TryGetValue(context.BattleBaseId,out var basis)||basis.Chapter!=0&&context.Charts.Keys.Count(id=>Charts[id].Chapter==basis.Chapter)<basis.Required)throw new InvalidDataException("SoulCore frozen combat context has an invalid exact source, chart, achievement or base.");
        return context.Charts.SelectMany(x=>Charts[x.Key].Properties[x.Value]).Concat(context.Achievements.SelectMany(x=>Achievements[x].Properties)).GroupBy(x=>x.Key).ToDictionary(x=>x.Key,x=>x.Sum(v=>v.Value));
    }
    // Frozen receipt validation also runs without a live catalog.
    internal static uint? FrozenBattleBaseResource(uint id) => id switch {1001=>0u,1002=>70002u,1003=>70003u,1004=>70004u,_=>null};
    public static bool IsScoreOffer(uint id)=>id is>=1019001 and<=1019052;
    public static uint Band(uint level)=>Math.Min(20,Math.Max(8,level/10));
    private void ValidateComplete()
    {
        if(Definitions.Count!=76||Charts.Count!=446||Chapters.Count!=5||Achievements.Count!=42||AltarEntries.Count!=102||ShopOffers.Count!=124||ScoreOffers.Count!=52||Challenges.Count!=76||Bases.Count!=4||ChallengeFormations.Count!=988||MonsterDefinitions.Count!=1012||SkillDefinitions.Count!=156||_vip.Count!=21)throw new InvalidDataException("SoulCore complete source denominator differs.");
        if(Bases.Values.Any(row=>FrozenBattleBaseResource(row.Id)!=row.Resource))throw new InvalidDataException("SoulCore frozen battle base ID/resource mapping differs.");
        if(Charts.Values.Sum(x=>x.Materials.Values.Sum(v=>(long)v))!=1171||Charts.Values.Any(x=>!x.Properties.Keys.Order().SequenceEqual(new uint[]{0,1,2,3,4,5})||x.Materials.Any(m=>!Definitions.ContainsKey(m.Key)))||Achievements.Values.Any(x=>x.Required!=25*x.Id)||AltarEntries.Where(x=>x.Pool<=3).Sum(x=>x.Weight)!=10032||AltarEntries.Where(x=>x.Pool>=4).Sum(x=>x.Weight)!=5500||ShopOffers.Values.Sum(x=>x.Weight)!=20008||ShopOffers.Values.Any(x=>x.Weight<=0))throw new InvalidDataException("SoulCore source stars/material multiplicity/figure/achievements/pool weights differ.");
        foreach(var row in ChallengeFormations.Values)if(row.Slots.Length!=6||row.Id!=Challenges[row.SourceId].Prefix*100+row.Band||row.Band is<8 or>20||row.Slots.Any(x=>!MonsterDefinitions.ContainsKey(x)))throw new InvalidDataException("SoulCore original six-actor formation mapping differs.");
        foreach(var row in MonsterDefinitions.Values)if(row.GetProperty("skilllist").EnumerateObject().Count()!=2||row.GetProperty("skilllist").EnumerateObject().OrderBy(x=>uint.Parse(x.Name,CultureInfo.InvariantCulture)).Select(x=>SkillDefinitions[x.Value.GetUInt32()].Tier).SequenceEqual(new uint[]{1,2})==false||U(row,"maxanger")!=1000||U(row,"anger")!=2||row.GetProperty("hurtadd").GetDecimal()!=0||row.GetProperty("damsub").GetDecimal()!=0||U(row,"occupation")is<1 or>4)throw new InvalidDataException("SoulCore monster full source skills/rage/occupation differs.");
    }
    private static IEnumerable<JsonElement> Rows(JsonElement data,string key)=>data.GetProperty(key).EnumerateObject().Select(x=>x.Value);
    private static IReadOnlyDictionary<string,decimal> Attributes(JsonElement value)
    {
        var allowed=new HashSet<string>{"atk","atkpercent","maxhp","maxhppercent","def","defpercent","mdef","mdefpercent","damadde","damaddshan","damaddshou","damaddzhongli","hurtsube","hurtsubshan","hurtsubshou","hurtsubzhongli","damadd","hurtsub"};
        return value.EnumerateObject().ToDictionary(x=>allowed.Contains(x.Name)?x.Name:throw new InvalidDataException("Unknown SoulCore attribute "+x.Name),x=>x.Value.GetDecimal());
    }
    private static uint U(JsonElement row,string key)=>row.GetProperty(key=="@lock"?"lock":key).GetUInt32();
    private static ulong UL(JsonElement row,string key)=>row.GetProperty(key).GetUInt64();
    private static string Hash(byte[] value)=>Convert.ToHexString(SHA256.HashData(value));
}
