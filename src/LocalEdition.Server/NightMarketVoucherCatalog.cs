using System.Text.Json;

namespace LocalEdition.Server;

public sealed class NightMarketVoucherCatalog
{
    public const string Version = "NM-local-vouchers-v1";
    public const string SourceSha256 = "1010C6EB41B6001B2C685E1E6F7A08BB625508F80AB2830E4C81682841E39DE0";
    private static readonly Lazy<NightMarketVoucherCatalog> Catalog = new(() => new());
    public static NightMarketVoucherCatalog Shared => Catalog.Value;
    public IReadOnlyDictionary<(uint Fair, uint Position), Good> Goods { get; }
    public IReadOnlyDictionary<uint, Recipe> Recipes { get; }

    private NightMarketVoucherCatalog()
    {
        using var stream = typeof(NightMarketVoucherCatalog).Assembly.GetManifestResourceStream("NightMarketVoucher.source.json")
            ?? throw new InvalidDataException("Night-market voucher source is absent.");
        using var copy = new MemoryStream(); stream.CopyTo(copy);
        var bytes = copy.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != SourceSha256) throw new InvalidDataException("Night-market voucher source SHA256 differs.");
        var source = JsonSerializer.Deserialize<Source>(bytes, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Night-market voucher source is malformed.");
        if (source.RuleVersion != Version || source.SourceFoodCatalogSha256 != NightMarketService.SourceSha256 ||
            source.SourceBuffCatalogSha256 != NightMarketBuffCatalog.SourceSha256 ||
            source.SourceIdentityBoxSha256 != RemainingInventoryCatalog.IdentityManifestSha256 ||
            !source.Goods.SequenceEqual(new Good[] { new(1,5,40658,1,200,99,true),new(3,1,40663,1,100,99,true) }) ||
            !source.Recipes.SequenceEqual(new Recipe[] { new(6,new(40658,2),new(40663,1),new(40670,1),true) }))
            throw new InvalidDataException("Night-market voucher source differs from its approved two materials and recipe6.");
        Goods = source.Goods.ToDictionary(row => (row.FairType,row.Position));
        Recipes = source.Recipes.ToDictionary(row => row.DefinitionId);
    }

    public sealed record Good(uint FairType, uint Position, uint ItemId, ulong Quantity, ulong DiamondCost, uint MaxBuy, bool Enabled);
    public sealed record Ingredient(uint ItemId, ulong Quantity);
    public sealed record Recipe(uint DefinitionId, Ingredient First, Ingredient Second, Ingredient Target, bool Enabled);
    private sealed record Source(string RuleVersion,string SourceFoodCatalogSha256,string SourceBuffCatalogSha256,
        string SourceIdentityBoxSha256,Good[] Goods,Recipe[] Recipes);
}
