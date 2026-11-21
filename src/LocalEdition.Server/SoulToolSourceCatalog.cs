using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.SoulTool.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed record SoulToolSourceDefinition(uint Id,uint Quality,uint Position,uint SetUnit,
    IReadOnlyDictionary<string,decimal> Base,IReadOnlyDictionary<string,decimal> Growth);

public sealed class SoulToolSourceCatalog
{
    public const string SourceSha256="F0234EBF98BFC535CA86FE5E2E6976A7BB157AE974A05220158A86F11154AF58";
    public const string NativeSha256="777983C7C66BBC77B1841FA41B1DEA8C69DAAA322C1AE670C42393D7EB0CC80E";
    public const string PolicySha256="DB9BFE2CCD6B42F5AAD21C2DB3D3F917F10C548729C7B241249407AFD442785E";
    public int DefinitionCount=>_definitions.Count;
    public const uint MaxLevel=15;
    private readonly Dictionary<uint,SoulToolSourceDefinition> _definitions=[];
    private readonly Dictionary<(uint Quality,uint Level),ulong> _experience=[];
    private readonly Dictionary<(uint Quality,uint Level),ulong> _totalExperience=[];
    private readonly Dictionary<uint,IReadOnlyDictionary<string,decimal>> _sets=[];
    private readonly Dictionary<uint,IReadOnlyList<IReadOnlyDictionary<string,decimal>>> _pools=[];
    private static readonly HashSet<string> Keys=["atk","maxhp","def","mdef","atkpercent","maxhppercent",
        "defpercent","mdefpercent","hit","dodge","crichance","anticrichance","hurtsub"];
    public static SoulToolSourceCatalog Shared { get; }=new();

    private SoulToolSourceCatalog()
    {
        var source=Read("SoulTool.original.json",SourceSha256);
        _=Read("SoulTool.policy.json",PolicySha256);
        var native=SoulToolClientCatalog.Parser.ParseFrom(Read("SoulTool.original.bytes",NativeSha256));
        using var document=JsonDocument.Parse(source);var root=document.RootElement;
        if(native.SchemaVersion!=1 || native.Definitions.Count!=75 || native.LevelRules.Count!=16 ||
            root.GetProperty("definitions").GetArrayLength()!=75 || root.GetProperty("level_rules").GetArrayLength()!=16 ||
            root.GetProperty("set_bonuses").GetArrayLength()!=15 || root.GetProperty("extra_attribute_pools").GetArrayLength()!=5)
            throw new InvalidDataException("Soul tool source/native complete table coverage differs.");
        foreach(var row in root.GetProperty("definitions").EnumerateArray())
        {
            var id=row.GetProperty("defineid").GetUInt32();var quality=row.GetProperty("quality_color").GetUInt32();
            var position=row.GetProperty("pos").GetString() switch {"hqz"=>1u,"hqy"=>2u,"hql"=>3u,_=>throw new InvalidDataException("Unknown soul tool slot type.")};
            var nativeRow=native.Definitions.Single(n=>n.DefinitionId==id);
            var unit=row.GetProperty("unit").GetUInt32();
            if(nativeRow.Quality!=quality || (uint)nativeRow.Position!=position || nativeRow.SetUnit!=unit || quality is <4 or >8)
                throw new InvalidDataException($"Soul tool source/native identity differs: {id}.");
            _definitions.Add(id,new(id,quality,position,unit,Attributes(row.GetProperty("basevalue")),Attributes(row.GetProperty("levelup"))));
        }
        foreach(var row in root.GetProperty("level_rules").EnumerateArray())
        {
            var level=row.GetProperty("level").GetUInt32();
            foreach(var value in row.GetProperty("exp_values").EnumerateArray())_experience.Add((value.GetProperty("quality").GetUInt32(),level),value.GetProperty("value").GetUInt64());
            foreach(var value in row.GetProperty("expsum_values").EnumerateArray())_totalExperience.Add((value.GetProperty("quality").GetUInt32(),level),value.GetProperty("value").GetUInt64());
        }
        foreach(var quality in Enumerable.Range(4,5).Select(q=>(uint)q))
        {
            ulong total=0;
            for(uint level=0;level<=MaxLevel;level++)
            {
                var exp=_experience[(quality,level)];if(level!=0)total=checked(total+exp);
                if(exp==0 || _totalExperience[(quality,level)]!=total)throw new InvalidDataException("Soul tool source experience is not its exact cumulative curve.");
            }
        }
        foreach(var row in root.GetProperty("set_bonuses").EnumerateArray())_sets.Add(row.GetProperty("quality").GetUInt32(),Attributes(row.GetProperty("property")));
        foreach(var row in root.GetProperty("extra_attribute_pools").EnumerateArray())
        {
            var groups=row.GetProperty("property").EnumerateArray().Select(group=>(IReadOnlyDictionary<string,decimal>)group.EnumerateArray().ToDictionary(pair=>pair[0].GetString()!,pair=>pair[1].GetDecimal())).ToArray();
            if(groups.Length!=11 || groups.Any(group=>group.Any(p=>!Keys.Contains(p.Key) || p.Value<=0)))throw new InvalidDataException("Soul tool source extra-attribute pool differs.");
            _pools.Add(row.GetProperty("quality").GetUInt32(),groups);
        }
        var policy=root.GetProperty("execution_policy");
        if(policy.GetProperty("strengthen_mode").GetString()!="configured_deterministic_v1" ||
            policy.GetProperty("experience_retention_numerator").GetInt32()!=8 || policy.GetProperty("experience_retention_denominator").GetInt32()!=10 ||
            policy.GetProperty("soul_coin_per_experience").GetInt32()!=1000 || policy.GetProperty("extra_attribute_random_mode").GetString()!="server_csprng_configured_pool_v1" ||
            policy.GetProperty("decompose_mode").GetString()!="ledger_refund_v1")throw new InvalidDataException("Published soul tool policy changed.");
    }
    public SoulToolSourceDefinition Definition(uint id)=>_definitions.TryGetValue(id,out var row)?row:throw new InvalidDataException($"Unknown soul tool definition {id}.");
    public ulong RequiredExperience(uint quality,uint level)=>_experience[(quality,level)];
    public ulong CumulativeExperience(uint quality,uint level)=>_totalExperience[(quality,level)];
    public ulong MaterialExperience(SoulToolInstance item)
    {
        var quality=Definition(item.SoulToolDefinitionId).Quality;
        return checked((CumulativeExperience(quality,item.StrengthenLevel)+item.StrengthenExperience)*8/10+RequiredExperience(quality,0));
    }
    public IReadOnlyList<IReadOnlyDictionary<string,decimal>> ExtraPool(uint quality)=>_pools[quality];
    public IReadOnlyDictionary<string,decimal> HeroAttributes(EnterWorldResponse world,ulong heroId)
    {
        var items=world.SoulTools.SelectMany(b=>b.BaselineChunk.SoulTools).ToDictionary(i=>i.SoulToolInstanceId);
        var placements=world.SoulTools.SelectMany(b=>b.Placements).Where(p=>p.HeroInstanceId==heroId).ToDictionary(p=>p.Position);
        var result=new Dictionary<string,decimal>();
        foreach(var placement in placements.Values)
        {
            var item=items[placement.SoulToolInstanceId];var definition=Definition(item.SoulToolDefinitionId);
            Add(result,definition.Base);Add(result,definition.Growth,item.StrengthenLevel);Add(result,ExtraAttributes(item.ExtraAttributes));
        }
        for(uint first=1;first<=7;first+=3)
            if(placements.TryGetValue(first,out var a) && placements.TryGetValue(first+1,out var b) && placements.TryGetValue(first+2,out var c))
            {
                var unit=Definition(items[a.SoulToolInstanceId].SoulToolDefinitionId).SetUnit;
                if(Definition(items[b.SoulToolInstanceId].SoulToolDefinitionId).SetUnit==unit && Definition(items[c.SoulToolInstanceId].SoulToolDefinitionId).SetUnit==unit)Add(result,_sets[unit]);
            }
        return result;
    }
    public void ValidateWorld(EnterWorldResponse world)
    {
        var items=world.SoulTools.SelectMany(b=>b.BaselineChunk.SoulTools).ToArray();
        var ids=items.Select(i=>i.SoulToolInstanceId).ToHashSet();
        if(ids.Count!=items.Length || ids.Contains(0))throw new InvalidDataException("Soul tool owned instance identities are invalid.");
        foreach(var item in items)
        {
            var quality=Definition(item.SoulToolDefinitionId).Quality;
            if(item.StrengthenLevel>MaxLevel || item.StrengthenLevel<MaxLevel && item.StrengthenExperience>=RequiredExperience(quality,item.StrengthenLevel+1))
                throw new InvalidDataException("Soul tool saved level/experience cursor is invalid.");
        }
        var heroes=world.Heroes.SelectMany(b=>b.BaselineChunk.Heroes).Where(h=>!PartnerCatalog.IsMaterialDefinition(h.HeroDefinitionId) && !PartnerCatalog.IsWhiteMaterialDefinition(h.HeroDefinitionId)).Select(h=>h.HeroInstanceId).ToHashSet();
        var placements=world.SoulTools.SelectMany(b=>b.Placements).ToArray();
        if(placements.Select(p=>p.SoulToolInstanceId).Distinct().Count()!=placements.Length || placements.Select(p=>(p.HeroInstanceId,p.Position)).Distinct().Count()!=placements.Length ||
            placements.Any(p=>!heroes.Contains(p.HeroInstanceId) || p.Position is <1 or >9 || !ids.Contains(p.SoulToolInstanceId) ||
                Definition(items.Single(i=>i.SoulToolInstanceId==p.SoulToolInstanceId).SoulToolDefinitionId).Position!=(p.Position-1)/3+1))
            throw new InvalidDataException("Soul tool saved owner/slot/type placement is invalid.");
    }
    public static IReadOnlyDictionary<string,decimal> ExtraAttributes(SoulToolAttributes? attributes)
    {
        if(attributes is null)return new Dictionary<string,decimal>();
        return new Dictionary<string,decimal>{{"atk",attributes.Attack},{"maxhp",attributes.Health},{"def",attributes.PhysicalDefense},{"mdef",attributes.MagicDefense},
            {"atkpercent",attributes.AttackBasisPoints/10000m},{"maxhppercent",attributes.HealthBasisPoints/10000m},{"defpercent",attributes.PhysicalDefenseBasisPoints/10000m},
            {"mdefpercent",attributes.MagicDefenseBasisPoints/10000m},{"hit",attributes.HitBasisPoints/10000m},{"dodge",attributes.DodgeBasisPoints/10000m},
            {"crichance",attributes.CriticalBasisPoints/10000m},{"anticrichance",attributes.AntiCriticalBasisPoints/10000m},{"hurtsub",attributes.DamageReduceBasisPoints/10000m}};
    }
    private static Dictionary<string,decimal> Attributes(JsonElement value)
    {
        var result=value.EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.GetDecimal());
        if(result.Any(p=>!Keys.Contains(p.Key) || p.Value<=0))throw new InvalidDataException("Unsupported soul tool source attribute.");
        return result;
    }
    private static void Add(Dictionary<string,decimal> target,IReadOnlyDictionary<string,decimal> values,decimal factor=1)
    {
        foreach(var (key,value) in values)target[key]=target.GetValueOrDefault(key)+value*factor;
    }
    private static byte[] Read(string name,string expected)
    {
        using var stream=typeof(SoulToolSourceCatalog).Assembly.GetManifestResourceStream(name)??throw new InvalidDataException($"Missing embedded soul tool source {name}.");
        using var buffer=new MemoryStream();stream.CopyTo(buffer);var bytes=buffer.ToArray();
        if(Convert.ToHexString(SHA256.HashData(bytes))!=expected)throw new InvalidDataException($"Soul tool source hash differs: {name}.");
        return bytes;
    }
}
