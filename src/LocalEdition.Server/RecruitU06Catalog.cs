using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Shop.V1;

namespace LocalEdition.Server;

public sealed record RecruitU06Candidate(uint DefinitionId,uint FragmentId,uint Quality,uint Faction,int Weight,int Index);
public sealed class RecruitU06Catalog
{
    public const string Version="personal-recruit-u06-v1";
    public const string SourceSha256="149FF73CFC154587EC676826A60FCA6E6AABAFC3F1FD99C71CADD46F6C0CB27E";
    public const long AnchorMs=1786032000000;
    public const long PeriodMs=86400000;
    public static readonly uint[] Factions=[1,4,2,3];
    public IReadOnlyDictionary<uint,RecruitU06Candidate[]> Pools {get;}
    public IReadOnlyDictionary<uint,uint[]> Reds {get;}
    public RecruitU06Catalog(string catalogRoot)
    {
        var bytes=File.ReadAllBytes(Path.Combine(catalogRoot,"recruit-u06-v1/Rules.json"));
        if(Convert.ToHexString(SHA256.HashData(bytes))!=SourceSha256)throw new InvalidDataException("U06 rules differ from the complete approved source and local contract.");
        using var document=JsonDocument.Parse(bytes);var source=document.RootElement;
        var mapped=source.GetProperty("fragments").EnumerateArray().ToDictionary(x=>x.GetProperty("heroDefinitionId").GetUInt32());
        Pools=source.GetProperty("pools").EnumerateArray().ToDictionary(x=>x.GetProperty("key").GetUInt32(),x=>x.GetProperty("rows").EnumerateArray().Select(row=>
        {
            var id=row.GetProperty("defineid").GetUInt32();var m=mapped[id];
            return new RecruitU06Candidate(id,m.GetProperty("fragmentDefinitionId").GetUInt32(),m.GetProperty("quality").GetUInt32(),m.GetProperty("faction").GetUInt32(),row.GetProperty("weight").GetInt32(),row.GetProperty("index").GetInt32());
        }).ToArray());
        Reds=source.GetProperty("redCandidates").EnumerateArray().GroupBy(x=>x.GetProperty("faction").GetUInt32()).ToDictionary(g=>g.Key,g=>g.Select(x=>x.GetProperty("heroDefinitionId").GetUInt32()).Order().ToArray());
        if(mapped.Count!=139||Pools[10].Length!=139||Pools[10].Sum(x=>x.Weight)!=13700||Reds.Count!=4||Reds.Any(x=>x.Value.Length!=2))throw new InvalidDataException("Complete U06 source identities or weights are missing.");
    }
    public static (uint Faction,ulong EndsAtMs) Period(DateTimeOffset now)
    {
        var ms=now.ToUnixTimeMilliseconds();if(ms<AnchorMs)throw new InvalidDataException("U06 time predates its explicit source anchor.");
        var index=(ms-AnchorMs)/PeriodMs;return(Factions[index%4],checked((ulong)(AnchorMs+(index+1)*PeriodMs)));
    }
    public RecruitU06Candidate[] FactionPool(uint faction)=>Pools[checked((uint)Array.IndexOf(Factions,faction)+3)];
    public static RecruitU06Candidate Select(RecruitU06Candidate[] candidates,int value)
    {
        var total=candidates.Sum(x=>x.Weight);if(value<0||value>=total)throw new InvalidDataException("U06 random result is outside its original complete integer weight range.");
        foreach(var row in candidates){if(value<row.Weight)return row;value-=row.Weight;}throw new InvalidDataException("U06 source weights did not resolve one identity.");
    }
    public IEnumerable<ShopRuntimeRecruitPool> Runtime()
    {
        yield return new(){PoolId=3,DiamondCost=488,FreeDailyLimit=1,FreeCooldownSeconds=86400,Candidates={Pools.Where(x=>x.Key!=10).SelectMany(x=>x.Value).Select(x=>new ShopRuntimeCandidate{HeroDefinitionId=x.DefinitionId,Weight=(uint)x.Weight})}};
        yield return new(){PoolId=10,DiamondCost=500,Candidates={Pools[10].Select(x=>new ShopRuntimeCandidate{HeroDefinitionId=x.DefinitionId,Weight=(uint)x.Weight})}};
    }
}
