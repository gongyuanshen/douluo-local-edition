using System.Reflection;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;
using Google.Protobuf;
namespace LocalEdition.Server;

public sealed class TitleRulesCatalog
{
    // Native InitialAnger is the existing wire slot for source addanger. Task2 owns
    // its approved round>1 regeneration semantics; it is not an opening-anger grant.
    public const string Version="title-local-rules-v1";
    private static readonly Lazy<(TitleCatalog Catalog,Dictionary<string,string> Hashes)> Data=new(Load);
    public IReadOnlyList<TitleDefinition> Definitions=>Data.Value.Catalog.Definitions.Select(x=>x.Clone()).ToArray();
    public string SourceSha256=>Data.Value.Hashes["approved-input.json"];
    public string LuaSourceSha256=>Data.Value.Hashes["title.lua"];
    public string PolicySha256=>Data.Value.Hashes["policy.json"];
    public string CatalogSha256=>Data.Value.Hashes["TitleCatalog.json"];
    public uint MinimumPlayerLevel=>Data.Value.Catalog.MinimumPlayerLevel;
    public TitleDefinition Get(uint titleId)=>Data.Value.Catalog.Definitions.SingleOrDefault(x=>x.DefinitionId==titleId)?.Clone()
        ??throw new CommandRejectedException(DLHH.Protocol.Boot.V1.ResultCode.BadPayload,"Unknown title definition: "+titleId);
    public bool Contains(uint titleId)=>Data.Value.Catalog.Definitions.Any(x=>x.DefinitionId==titleId);
    private static (TitleCatalog,Dictionary<string,string>) Load()
    {
        byte[] Resource(string name){using var s=Assembly.GetExecutingAssembly().GetManifestResourceStream("TitleRules."+name)??throw new InvalidDataException("Missing frozen title resource: "+name);using var b=new MemoryStream();s.CopyTo(b);return b.ToArray();}
        var hashes=JsonSerializer.Deserialize<Dictionary<string,string>>(Resource("manifest.json"))??throw new InvalidDataException("Title source manifest is null.");
        foreach(var (name,sha)in hashes)if(FormationReceiptPolicy.Hash(Resource(name))!=sha)throw new InvalidDataException("Title frozen input SHA differs: "+name);
        var catalog=JsonParser.Default.Parse<TitleCatalog>(System.Text.Encoding.UTF8.GetString(Resource("TitleCatalog.json")));
        if(catalog.SchemaVersion!=1||catalog.MinimumPlayerLevel!=40||catalog.Definitions.Count!=86||catalog.Definitions.Select(x=>x.DefinitionId).Distinct().Count()!=86||catalog.Definitions.Select(x=>x.CommodityId).Distinct().Count()!=86||catalog.Definitions.Any(x=>x.DefinitionId==0||x.CommodityId==0||x.EffectiveDays==0||x.Bonus is null))throw new InvalidDataException("Title frozen rules are incomplete or ambiguous.");
        return(catalog,hashes);
    }
}
