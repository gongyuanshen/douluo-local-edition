using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Shop.V1;

namespace LocalEdition.Server;

public sealed class HeartMethodShopCatalog
{
    public const string Version = "heart-method-source-shop-v1";
    public const string SourceSha256 = "B8585F20FAAF20710712AB1F2174FF25ACC1ACD6E7A4EDD5C563BC980B55A1EF";
    public const uint OfferId = 1001039;
    public ShopRuntimeOffer Offer { get; }
    public HeartMethodShopCatalog(string root)
    {
        var folder = Path.Combine(root, "heart-method-shop"); var manifest = File.ReadAllBytes(Path.Combine(folder, "manifest.json"));
        if (Hash(manifest) != SourceSha256) throw new InvalidDataException("Heart-method source shop manifest changed.");
        using var document = JsonDocument.Parse(manifest);
        foreach (var output in document.RootElement.GetProperty("outputs").EnumerateObject())
            if (!Hash(File.ReadAllBytes(Path.Combine(folder, output.Name))).Equals(output.Value.GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Heart-method source shop source audit changed.");
        var bytes = File.ReadAllBytes(Path.Combine(root, "ShopCatalog.bytes"));
        if (Hash(bytes) != "DC6397D1431C81576F422433272FDA2BA7ADE783B91F3D7DA6D466A75C90A468")
            throw new InvalidDataException("Heart-method native original shop catalog changed.");
        var row = ShopCatalog.Parser.ParseFrom(bytes).Offers.Single(value => value.OfferId == OfferId);
        if (row.Reward.RewardType != 4 || row.Reward.DefinitionId != 40677 || row.Reward.Quantity != 10 ||
            row.MinimumPlayerLevel != 120 || row.Costs.Count != 1 || row.Costs[0].RewardType != 59 || row.Costs[0].DefinitionId != 0 ||
            row.Costs[0].Quantity != 300 || row.DailyLimit != 0 || row.TotalLimit != 0 || row.Condition != 0 || row.PriceSchedule.Count != 0)
            throw new InvalidDataException("Native heart-method reputation offer is not the exact unchanged source row39.");
        Offer = new ShopRuntimeOffer { OfferId = row.OfferId, Reward = row.Reward.Clone(), Enabled = true, ShopKey = row.ShopKey,
            OriginalShopType = row.OriginalShopType, Tab = row.Tab, SortWeight = row.SortWeight, MinimumPlayerLevel = row.MinimumPlayerLevel };
        Offer.Costs.Add(row.Costs.Select(value => value.Clone()));
    }
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
