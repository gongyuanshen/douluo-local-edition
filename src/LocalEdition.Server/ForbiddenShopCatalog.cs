using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Shop.V1;
using Google.Protobuf;
using System.Text.Json;
using System.Security.Cryptography;

namespace LocalEdition.Server;

public sealed class ForbiddenShopCatalog
{
    public const string Version = "personal-forbidden-shop-v1";
    public const uint FirstOfferId = 1002001;
    public const uint LastOfferId = 1002081;
    public IReadOnlyDictionary<uint, NormalShopOffer> Offers { get; }
    public ForbiddenShopCatalog(string root)
    {
        ValidateLegacyRows(root);
        var source = new ForbiddenCatalog(root);
        var original = ShopCatalog.Parser.ParseFrom(new BanxiaResourceCatalog(root).ReadCatalog("ShopCatalog.bytes"))
            .Offers.Where(row => row.OriginalShopType == 2).ToDictionary(row => row.OfferId);
        if (original.Count != 80 || !original.Keys.Order().SequenceEqual(source.Table("shenzhuangshop").Keys.Select(id => checked(1002000u + id)).Order()))
            throw new InvalidDataException("Original native forbidden-shop mapping is not the complete80source type2 IDs.");
        var offers = new Dictionary<uint, NormalShopOffer>();
        foreach (var (id, row) in source.Table("shenzhuangshop").OrderBy(pair => pair.Key))
        {
            var old = original[checked(1002000 + id)];
            var offer = new ShopRuntimeOffer { OfferId = old.OfferId, ShopKey = "forbidden-land", OriginalShopType = 2,
                Reward = old.Reward.Clone(), Tab = ForbiddenCatalog.U(row, "tabno"), SortWeight = ForbiddenCatalog.U(row, "sortweight"),
                MinimumPlayerLevel = Math.Max(22, ForbiddenCatalog.U(row, "needlevel")), Condition = ForbiddenCatalog.U(row, "cond"),
                DailyLimit = ForbiddenCatalog.U(row, "maxbuy"), TotalLimit = ForbiddenCatalog.U(row, "totalmaxbuy"), Enabled = true };
            var reward = ForbiddenCatalog.Reward(ForbiddenCatalog.U(row, "itemtype"), ForbiddenCatalog.U(row, "itemid"), row.GetProperty("num").GetUInt64());
            offer.Reward.RewardType = reward.RewardType; offer.Reward.DefinitionId = reward.DefinitionId; offer.Reward.Quantity = reward.Quantity;
            for (var index = 1; index <= 2; index++)
            {
                var type = ForbiddenCatalog.U(row, "mtype" + index); var quantity = row.GetProperty("mnum" + index).GetUInt64(); var item = ForbiddenCatalog.U(row, "mid" + index);
                if (type == 0)
                {
                    if (quantity != 0 || item != 0) throw new InvalidDataException("A forbidden source empty price component contains an unexplained amount/item.");
                    continue;
                }
                if (quantity == 0) throw new InvalidDataException("A forbidden source price component has no positive exact amount.");
                offer.Costs.Add(new ShopCostDefinition { RewardType = type == 51 ? 95u : type, DefinitionId = item, Quantity = quantity });
            }
            offers.Add(offer.OfferId, new(offer, [], [], Version, ForbiddenCatalog.ManifestSha256));
        }
        Offers = offers;
    }
    public static bool IsOffer(uint id) => id is >= FirstOfferId and <= LastOfferId && id != 1002072;
    private static void ValidateLegacyRows(string root)
    {
        foreach (var (folder, expectedManifest) in new[] { ("historical-normal-shops", NormalShopCatalog.ManifestSha256), ("banxia-normal-shops", NormalShopCatalog.LegacyManifestSha256) })
        {
            var directory = Path.Combine(root, folder); var manifestBytes = File.ReadAllBytes(Path.Combine(directory, "manifest.json"));
            if (Convert.ToHexString(SHA256.HashData(manifestBytes)) != expectedManifest) throw new InvalidDataException("Historical forbidden-shop source manifest changed.");
            using var manifest = JsonDocument.Parse(manifestBytes);
            var bytes = File.ReadAllBytes(Path.Combine(directory, "NormalShopRules.json"));
            if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(manifest.RootElement.GetProperty("outputs").GetProperty("NormalShopRules.json").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Historical forbidden-shop actual eight-row source table changed.");
            using var document = JsonDocument.Parse(bytes);
            var rows = document.RootElement.GetProperty("offers").EnumerateArray().Select(row => JsonParser.Default.Parse<ShopRuntimeOffer>(row.GetProperty("runtime").GetRawText()))
                .Where(row => row.OriginalShopType == 2).OrderBy(row => row.OfferId).ToArray();
            if (rows.Length != 8 || rows.Where((row, index) => row.OfferId != 1002002u + index || row.Reward.RewardType != 4 || row.Reward.DefinitionId != 47009u + index ||
                row.Reward.Quantity != 1 || row.Costs.Count != 1 || row.Costs[0].RewardType != 62 || row.Costs[0].DefinitionId != 0 || row.Costs[0].Quantity != 100 ||
                row.Condition != 0 || row.DailyLimit != 0 || row.TotalLimit != 0).Any())
                throw new InvalidDataException("Historical eight forbidden-shop rows no longer support their exact original68 receipt identity mapping.");
        }
    }
}
