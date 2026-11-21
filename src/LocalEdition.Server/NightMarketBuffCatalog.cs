using System.Text.Json;

namespace LocalEdition.Server;

public sealed class NightMarketBuffCatalog
{
    public const string Version = "NM-local-buff-v1";
    public const string SourceSha256 = "A16D5CC66DD7723342ACA62CE236FE5A30CF82F245B3EBA59420D76821D711E6";
    private static readonly Lazy<NightMarketBuffCatalog> Catalog = new(() => new());
    public static NightMarketBuffCatalog Shared => Catalog.Value;
    public IReadOnlyDictionary<uint, BuffDefinition> Buffs { get; }
    public IReadOnlyDictionary<(uint Fair, uint Position), Good> Goods { get; }
    public IReadOnlyDictionary<uint, Recipe> Recipes { get; }

    private NightMarketBuffCatalog()
    {
        using var stream = typeof(NightMarketBuffCatalog).Assembly.GetManifestResourceStream("NightMarketBuff.source.json")
            ?? throw new InvalidDataException("Night-market Buff source is absent.");
        using var copy = new MemoryStream(); stream.CopyTo(copy);
        var bytes = copy.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != SourceSha256) throw new InvalidDataException("Night-market Buff source SHA256 differs.");
        var source = JsonSerializer.Deserialize<Source>(bytes, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Night-market Buff source is malformed.");
        if (source.RuleVersion != Version || source.SourceFoodCatalogSha256 != NightMarketService.SourceSha256 ||
            !source.EnabledRecipes.SequenceEqual([7u,8u,9u,10u,11u,12u]) ||
            source.Goods.Length != 6 || source.Recipes.Length != 6 || source.Buffs.Length != 6 ||
            source.Goods.Any(row => !row.Enabled || row.FairType != 2 || row.Quantity != 1 || row.DiamondCost != 250 || row.MaxBuy == 0) ||
            source.Recipes.Any(row => !row.Enabled || row.Target.Quantity != 1) ||
            !source.Buffs.OrderBy(row => row.DefinitionId).Select(row => row.DefinitionId).SequenceEqual([1u,2u,3u,4u,5u,6u]) ||
            source.Buffs.Any(row => row.DurationSeconds != 3600 || row.Attributes.Count == 0))
            throw new InvalidDataException("Night-market Buff source closure differs from the approved six recipes.");
        Buffs = source.Buffs.ToDictionary(row => row.DefinitionId);
        Goods = source.Goods.ToDictionary(row => (row.FairType,row.Position));
        Recipes = source.Recipes.ToDictionary(row => row.DefinitionId);
    }

    public sealed record BuffDefinition(uint DefinitionId, uint ItemId, string Name, string CommodityName,
        uint DurationSeconds, string Icon, IReadOnlyDictionary<string,decimal> Attributes);
    public sealed record Good(uint FairType, uint Position, uint ItemId, ulong Quantity, ulong DiamondCost, uint MaxBuy, bool Enabled);
    public sealed record Ingredient(uint ItemId, ulong Quantity);
    public sealed record Recipe(uint DefinitionId, Ingredient First, Ingredient Second, Ingredient Target, bool Enabled);
    private sealed record Source(string RuleVersion, string SourceFoodCatalogSha256, uint[] EnabledRecipes,
        Good[] Goods, Recipe[] Recipes, BuffDefinition[] Buffs);
}
