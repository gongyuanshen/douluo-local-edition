using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Resource.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record DependencyOffer(string Id,uint SourceRow,uint Limit,bool Daily,uint MinimumLevel,
    IReadOnlyList<ResourceRewardSummary> Costs,IReadOnlyList<ResourceRewardSummary> Rewards);
public sealed record DependencyEnergyInput(uint ItemId,int Minimum,int Maximum);
public sealed record DependencyEnergyResult(int Minimum,int Maximum,IReadOnlyList<ResourceRewardSummary> Rewards);

public sealed class SixBoxDependencyCatalog
{
    public const string Version="source-six-box-dependencies-local-v1";
    public const string ManifestSha256="808FF5EB4A1EA653F48B050376302616E7313645F1C471BA62AEDAE659831FA4";
    public const string Folder="six-box-dependencies-v1";
    public IReadOnlyList<ClientItemDefinition> Definitions{get;}
    public IReadOnlyDictionary<string,DependencyOffer> Offers{get;}
    public IReadOnlyDictionary<uint,DependencyEnergyInput> EnergyInputs{get;}
    public IReadOnlyList<DependencyEnergyResult> EnergyResults{get;}
    public static readonly uint[] ResourceWalletIds=[1095,1096,1097];
    public static readonly byte[] FrozenEconomy=EmbeddedEconomy();
    public static readonly IReadOnlyDictionary<string,DependencyOffer> ExpectedOffers=ReadOffers(JsonDocument.Parse(FrozenEconomy).RootElement);
    public static readonly IReadOnlyDictionary<uint,DependencyEnergyInput> ExpectedEnergyInputs=ReadInputs(JsonDocument.Parse(FrozenEconomy).RootElement);
    public static readonly IReadOnlyList<DependencyEnergyResult> ExpectedEnergyResults=ReadResults(JsonDocument.Parse(FrozenEconomy).RootElement);

    public SixBoxDependencyCatalog(string catalogRoot)
    {
        var root=Path.Combine(catalogRoot,Folder);
        var manifestBytes=File.ReadAllBytes(Path.Combine(root,"manifest.json"));
        Verify(manifestBytes,ManifestSha256,"manifest.json");
        using var manifest=JsonDocument.Parse(manifestBytes);
        if(manifest.RootElement.GetProperty("ruleVersion").GetString()!=Version)throw new InvalidDataException("Unknown six-box source version.");
        foreach(var output in manifest.RootElement.GetProperty("outputs").EnumerateObject())
            Verify(File.ReadAllBytes(Path.Combine(root,output.Name)),output.Value.GetString()!,output.Name);
        using var items=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root,"ItemDefinitions.json")));
        Definitions=items.RootElement.EnumerateArray().Select(row=>JsonParser.Default.Parse<ClientItemDefinition>(row.GetRawText())).ToArray();
        using var economy=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root,"DependencyEconomy.json")));
        if(!File.ReadAllBytes(Path.Combine(root,"DependencyEconomy.json")).AsSpan().SequenceEqual(FrozenEconomy))throw new InvalidDataException("Dependency economy differs from the frozen compiled source.");
        var rows=economy.RootElement;
        Offers=ReadOffers(rows);EnergyInputs=ReadInputs(rows);EnergyResults=ReadResults(rows);
        if(Definitions.Count!=19 || Definitions.Select(row=>row.DefinitionId).Distinct().Count()!=Definitions.Count || Offers.Count!=42 ||
            EnergyInputs.Count!=3 || EnergyResults.Count!=4 || Offers.Values.Any(row=>row.Limit==0 || row.Rewards.Count!=1 || row.Costs.Count==0))
            throw new InvalidDataException("Six-box definitions, offers or energy rules are incomplete.");
    }

    private static IReadOnlyDictionary<string,DependencyOffer> ReadOffers(JsonElement rows)=>rows.GetProperty("shopOffers").EnumerateArray().Where(row=>row.GetProperty("enabled").GetBoolean())
        .Select(row=>Offer(row,true)).Concat(rows.GetProperty("medalOffers").EnumerateArray().Select(row=>Offer(row,false))).ToDictionary(row=>row.Id,StringComparer.Ordinal);
    private static IReadOnlyDictionary<uint,DependencyEnergyInput> ReadInputs(JsonElement rows)=>rows.GetProperty("energyInputs").EnumerateArray().Select(row=>new DependencyEnergyInput(
        row.GetProperty("itemId").GetUInt32(),row.GetProperty("minimum").GetInt32(),row.GetProperty("maximum").GetInt32())).ToDictionary(row=>row.ItemId);
    private static IReadOnlyList<DependencyEnergyResult> ReadResults(JsonElement rows)=>rows.GetProperty("energyResults").EnumerateArray().Select(row=>new DependencyEnergyResult(
        row.GetProperty("minimum").GetInt32(),row.GetProperty("maximum").GetInt32(),Rewards(row.GetProperty("rewards")))).ToArray();
    private static byte[] EmbeddedEconomy()
    {using var stream=typeof(SixBoxDependencyCatalog).Assembly.GetManifestResourceStream("SixBox.economy.json")??throw new InvalidDataException("Dependency economy was not embedded.");using var output=new MemoryStream();stream.CopyTo(output);return output.ToArray();}

    public void AppendItems(ClientItemCatalog catalog)
    {
        foreach(var definition in Definitions)
        {
            if(catalog.Definitions.Any(row=>row.DefinitionId==definition.DefinitionId))
                throw new InvalidDataException("A six-box definition collides with a retained original item: "+definition.DefinitionId);
            catalog.Definitions.Add(definition.Clone());
        }
    }

    private static DependencyOffer Offer(JsonElement row,bool daily)=>new(row.GetProperty("id").GetString()!,row.GetProperty("sourceRow").GetUInt32(),
        row.GetProperty(daily?"dailyLimit":"lifetimeLimit").GetUInt32(),daily,daily?row.GetProperty("minimumLevel").GetUInt32():0,
        Rewards(row.GetProperty("costs")),Rewards(row.GetProperty("rewards")));
    private static ResourceRewardSummary[] Rewards(JsonElement rows)=>rows.EnumerateArray().Select(row=>new ResourceRewardSummary{
        RewardType=row.GetProperty("rewardType").GetUInt32(),DefinitionId=row.GetProperty("definitionId").GetUInt32(),Quantity=row.GetProperty("quantity").GetUInt64()}).ToArray();
    private static void Verify(byte[] bytes,string expected,string name)
    {if(!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expected,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Six-box source differs from its pinned manifest: "+name);}
}
