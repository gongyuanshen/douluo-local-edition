using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
namespace LocalEdition.Server;

public sealed record SoulSpiritLevel(uint Position,uint Level,uint Required,uint FragmentCost,uint ItemId,ulong ItemCost,ulong Coins,
    IReadOnlyDictionary<string,decimal> PerExperience,IReadOnlyDictionary<string,decimal> Maximum);
public sealed record SoulSpiritPartner(uint Definition,uint Color,uint AttributeType,uint Fragment,uint Model,uint Face,uint[] Skills,uint[] Talents);
public sealed class SoulSpiritCatalog
{
    public const string Version="banxia-soul-spirit-gold-v1";
    public const string SourceSha256="47515A49796685F98E4EB131CB49B6FAB7D3283C37D7DE29F4796C2FC71B2F77";
    private const string GoldGrowthSha256="D84D324BD8F9BD2F79E1D0EAB5BEB72277335F19F0BD7C244A1E68562B96AE99";
    private static readonly IReadOnlyDictionary<string,string> Pins=new Dictionary<string,string>{
        ["soul-levels-36.json"]="5B3BBB2D8F0389EC4FF12244B7206F52335A94AD2C3451C781BC9D69DD472C36",
        ["eligible-partners-44.json"]="F257FFD6876C5884115EBF2274E82CAD2771953587E48C6AE3781A8E2B3D4092",
        ["banxia-jinjiangchengzhang.lua.json"]=GoldGrowthSha256,
        ["gold-talents-233-source.json"]="55F638F6D93B1B48C051B7EAB5AF31D6EA4E1BEB1BFAF6EA9BE37A1EEE25429A"};
    public static SoulSpiritCatalog Shared {get;}=new(null);
    public IReadOnlyDictionary<uint,SoulSpiritPartner> Partners {get;}
    public IReadOnlyDictionary<(uint Position,uint Level),SoulSpiritLevel> Levels {get;}
    private readonly Dictionary<uint,JsonElement> _growth;
    public IReadOnlyList<JsonElement> TalentRows {get;}
    public SoulSpiritCatalog(string? root)
    {
        JsonElement Read(string name){
            byte[] bytes;
            if(root is not null)bytes=File.ReadAllBytes(Path.Combine(root,"soul-spirit-gold-v1",name));
            else {using var input=typeof(SoulSpiritCatalog).Assembly.GetManifestResourceStream("SoulSpirit."+name)??throw new InvalidDataException("Missing pinned soul-spirit resource "+name);using var output=new MemoryStream();input.CopyTo(output);bytes=output.ToArray();}
            if(Convert.ToHexString(SHA256.HashData(bytes))!=(name=="manifest.json"?SourceSha256:Pins[name]))throw new InvalidDataException("Soul-spirit source differs from pinned hash: "+name);
            using var document=JsonDocument.Parse(bytes);return document.RootElement.Clone();
        }
        var manifest=Read("manifest.json");
        if(manifest.EnumerateObject().Count()!=Pins.Count||Pins.Any(pin=>manifest.GetProperty(pin.Key).GetString()!=pin.Value))throw new InvalidDataException("Soul-spirit manifest differs from complete source pins.");
        var levels=Read("soul-levels-36.json");
        Levels=levels.EnumerateArray().Select(row=>{
            var position=row.GetProperty("position").GetUInt32();var level=row.GetProperty("level").GetUInt32();
            var probabilities=row.GetProperty("criticalMultipliers").EnumerateArray().ToArray();
            if(!probabilities.Select(x=>x.GetProperty("multiplier").GetUInt32()).SequenceEqual(new uint[]{1,2,3}) || !probabilities.Select(x=>x.GetProperty("weight").GetUInt32()).SequenceEqual(new uint[]{80,15,5}))throw new InvalidDataException("Soul-spirit source probability differs.");
            var costs=row.GetProperty("costs").EnumerateArray().ToArray();var item=costs.Single(x=>x.GetProperty("rewardType").GetUInt32()==4);var coin=costs.Single(x=>x.GetProperty("rewardType").GetUInt32()==52);
            return new SoulSpiritLevel(position,level,row.GetProperty("experienceRequired").GetUInt32(),row.GetProperty("partnerFragmentCost").GetUInt32(),item.GetProperty("definitionId").GetUInt32(),item.GetProperty("quantity").GetUInt64(),coin.GetProperty("quantity").GetUInt64(),Attributes(row.GetProperty("attributesPerExperience")),Attributes(row.GetProperty("maximumAttributes")));
        }).ToDictionary(x=>(x.Position,x.Level));
        if(Levels.Count!=36 || Enumerable.Range(1,6).Any(p=>Enumerable.Range(1,6).Any(l=>!Levels.ContainsKey(((uint)p,(uint)l)))))throw new InvalidDataException("Soul-spirit source must contain six positions and six levels.");
        Partners=Read("eligible-partners-44.json").EnumerateArray().Select(x=>new SoulSpiritPartner(U(x,"definitionId"),U(x,"color"),U(x,"attributeType"),U(x,"fragmentDefinitionId"),U(x,"goldModelId"),U(x,"goldFaceId"),Ids(x,"goldSkillIds"),Ids(x,"goldTalentIds"))).ToDictionary(x=>x.Definition);
        _growth=Read("banxia-jinjiangchengzhang.lua.json").EnumerateObject().ToDictionary(x=>uint.Parse(x.Name,System.Globalization.CultureInfo.InvariantCulture),x=>x.Value.Clone());
        TalentRows=Read("gold-talents-233-source.json").EnumerateArray().Select(x=>x.GetProperty("originalCatalog").Clone()).ToArray();
        if(Partners.Count!=44 || Partners.Values.Count(x=>x.Color==5)!=36 || _growth.Count!=114 || TalentRows.Count!=233 || Partners.Values.SelectMany(x=>x.Skills).Distinct().Count()!=128)throw new InvalidDataException("Soul-spirit complete44/114/233/128 source coverage changed.");
        foreach(var partner in Partners.Values)for(uint level=0;level<=18;level++)_=_growth[partner.AttributeType*10+level+1];
    }
    public SoulSpiritPartner Eligible(HeroSummary hero,uint accountLevel){
        if(hero.HeroInstanceId==1 || accountLevel<45 || hero.Level<100 || !Partners.TryGetValue(hero.HeroDefinitionId,out var row) || row.Color==5&&(hero.BreakthroughLevel<12||hero.AscensionLevel<12))throw new CommandRejectedException(ResultCode.UnsupportedCommand,"魂灵需要账号45级、伙伴100级、有源金模型，橙伙伴突破及封神均12；主角与经验材料不可培养。");return row;
    }
    public static void RequireUnlocked(HeroSummary hero,uint position){if(position>1&&(hero.SoulSpirits.SingleOrDefault(x=>x.Position==position-1)?.Level??0)<3)throw new CommandRejectedException(ResultCode.UnsupportedCommand,"上一魂灵位置达到源等级3后才解锁该位置。");}
    public void Validate(HeroSummary hero){
        if(hero.SoulSpirits.Count==0&&!hero.GoldAdvanced)return;
        if(!Partners.ContainsKey(hero.HeroDefinitionId)||hero.HeroInstanceId==1||hero.SoulSpirits.Any(x=>x.Position is <1 or >6||x.Level>6||x.Level==0&&x.Experience==0)||hero.SoulSpirits.Select(x=>x.Position).Distinct().Count()!=hero.SoulSpirits.Count)throw new InvalidDataException("Soul-spirit saved target or cursor is invalid.");
        foreach(var state in hero.SoulSpirits)if(state.Level<6&&state.Experience>=Levels[(state.Position,state.Level+1)].Required||state.Level==6&&state.Experience>2)throw new InvalidDataException("Soul-spirit experience exceeds paid source progression or final overflow2.");
        if(hero.GoldAdvanced!=(hero.SoulSpirits.Count==6&&hero.SoulSpirits.All(x=>x.Level==6)))throw new InvalidDataException("Gold transition must exactly match six complete soul-spirit positions.");
    }
    public IReadOnlyDictionary<string,decimal> Attributes(HeroSummary hero,uint? breakthrough=null){
        Validate(hero);var result=new Dictionary<string,decimal>();void Add(string key,decimal value)=>result[key]=result.GetValueOrDefault(key)+value;
        if(hero.GoldAdvanced){var row=_growth[Partners[hero.HeroDefinitionId].AttributeType*10+(breakthrough??hero.BreakthroughLevel)+1];foreach(var x in row.EnumerateObject())if(x.Name is not("per" or "defineid" or "anger"))Add(x.Name=="damsub"?"hurtsub":x.Name,x.Value.GetDecimal());foreach(var x in row.GetProperty("per").EnumerateObject())Add(x.Name,x.Value.GetDecimal()*hero.Level);}
        else foreach(var state in hero.SoulSpirits){if(state.Level>0)foreach(var x in Levels[(state.Position,state.Level)].Maximum)Add(x.Key,x.Value);if(state.Level<6)foreach(var x in Levels[(state.Position,state.Level+1)].PerExperience)Add(x.Key,x.Value*state.Experience);}
        return result;
    }
    public decimal InitialRage(HeroSummary hero)=>hero.GoldAdvanced?_growth[Partners[hero.HeroDefinitionId].AttributeType*10+hero.BreakthroughLevel+1].GetProperty("anger").GetDecimal():0m;
    private static Dictionary<string,decimal> Attributes(JsonElement row)=>row.EnumerateObject().ToDictionary(x=>x.Name,x=>x.Value.GetDecimal());
    private static uint U(JsonElement row,string key)=>row.GetProperty(key).GetUInt32();
    private static uint[] Ids(JsonElement row,string key)=>row.GetProperty(key).EnumerateArray().Select(x=>x.GetUInt32()).ToArray();
}