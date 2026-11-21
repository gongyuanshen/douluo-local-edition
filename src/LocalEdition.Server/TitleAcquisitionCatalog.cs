using System.Reflection;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed record TitleAcquisitionRoute(uint TitleId,uint TokenId,string Name,uint LifetimeDays,string Route);
public sealed class TitleAcquisitionCatalog
{
    public const string Version="title-acquisition-v1";
    public const string SourceSha256="E677A90F17EA26856B08CBF9FC53091894FE4BD6B721593B4CA1FCA931F4FCB9";
    public const string PolicySha256="86C9FA40A21EB361A7AC72A2C49FFFB353C566171B1D86109E4C963D16DA9971";
    private static readonly Lazy<IReadOnlyList<TitleAcquisitionRoute>> Source=new(Load);
    public IReadOnlyList<TitleAcquisitionRoute> Routes=>Source.Value;
    public static readonly IReadOnlyDictionary<uint,ulong> Gifts=new Dictionary<uint,ulong>{{950101,100},{950102,200},{950103,500},{950104,750},{950105,1000}};
    private static IReadOnlyList<TitleAcquisitionRoute> Load()
    {
        using var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("TitleRules.acquisition-sources-approved.json")??throw new InvalidDataException("Approved86 acquisition mapping is absent.");
        using var bytes=new MemoryStream();stream.CopyTo(bytes);var input=bytes.ToArray();
        if(FormationReceiptPolicy.Hash(input)!=SourceSha256)throw new InvalidDataException("Approved86 acquisition source SHA256 differs.");
        using var json=JsonDocument.Parse(input);var result=json.RootElement.EnumerateArray().Select(x=>new TitleAcquisitionRoute(
            x.GetProperty("titleID").GetUInt32(),x.GetProperty("tokenID").GetUInt32(),x.GetProperty("selectedName").GetString()!,
            x.GetProperty("selectedLifetimeDays").GetUInt32(),x.GetProperty("normalLocalRoute").GetProperty("type").GetString()!)).ToArray();
        var rules=new TitleRulesCatalog();
        if(result.Length!=86||result.Select(x=>x.TitleId).Distinct().Count()!=86||result.Select(x=>x.TokenId).Distinct().Count()!=86||
            result.Any(x=>rules.Get(x.TitleId).CommodityId!=x.TokenId||rules.Get(x.TitleId).EffectiveDays!=x.LifetimeDays)||
            result.Count(x=>x.Route=="local-weekly-finite-selection")!=42||result.Count(x=>x.Route=="local-permanent-collection")!=30||
            result.Count(x=>x.Route=="local-trial-score-store")!=2||result.Count(x=>x.Route=="mine-normal-store")!=12)
            throw new InvalidDataException("Approved acquisition mapping differs from the86 real title definitions.");
        return result;
    }
}
