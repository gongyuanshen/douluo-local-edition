using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed record PrivateShopGood(uint GoodsId, uint RewardType, uint DefinitionId, ulong Quantity,
    uint MoneyType, ulong Price, uint RecommendationType, string Name, uint Color, string IconPath,
    uint MinimumPlayerLevel, uint DailyLimit);
public sealed record PrivateShopRule(uint ShopType, string Name, uint OpenLevel, uint EssenceRewardType,
    string EssenceName, string TitleImagePath, string EssenceImagePath, IReadOnlyDictionary<uint, int> QualityWeights,
    IReadOnlyDictionary<uint, PrivateShopGood> Goods);

public sealed class PrivateShopCatalog
{
    public const string Version = "banxia-private-shops-local-v1";
    public const string ManifestSha256 = "0F53781FE1F3C922855ADEA04B71A7A1E5E1C9850F95EDD9AA19145173EF981D";
    public IReadOnlyDictionary<uint, PrivateShopRule> Shops { get; }
    public IReadOnlyDictionary<uint, uint> PaidLimitsByVip { get; }
    public const uint FreeLimit = 10, TokenItemId = 40042;
    public const ulong RefreshPrice = 20;
    public const long IntervalMilliseconds = 7_200_000;

    public PrivateShopCatalog(string catalogRoot)
    {
        var root = Path.Combine(catalogRoot, "private-shops");
        using var manifest = JsonDocument.Parse(Read(root, "manifest.json", ManifestSha256));
        var outputs = manifest.RootElement.GetProperty("outputs");
        Read(root, "source-audit.json", outputs.GetProperty("source-audit.json").GetString()!);
        using var doc = JsonDocument.Parse(Read(root, "PrivateShopRules.json", outputs.GetProperty("PrivateShopRules.json").GetString()!));
        var json = doc.RootElement;
        if (json.GetProperty("ruleVersion").GetString() != Version || json.GetProperty("freeRefreshLimit").GetUInt32() != FreeLimit ||
            json.GetProperty("freeRefreshIntervalSeconds").GetInt64() * 1000 != IntervalMilliseconds ||
            json.GetProperty("refreshTokenItemId").GetUInt32() != TokenItemId || json.GetProperty("refreshEssenceCost").GetUInt64() != RefreshPrice)
            throw new InvalidDataException("Private-shop frozen source header differs from its published contract.");
        PaidLimitsByVip = json.GetProperty("vipPaidRefreshLimits").EnumerateArray()
            .ToDictionary(row => row.GetProperty("vipLevel").GetUInt32(), row => row.GetProperty("limit").GetUInt32());
        Shops = json.GetProperty("shops").EnumerateArray().Select(row => new PrivateShopRule(
            row.GetProperty("shopType").GetUInt32(), row.GetProperty("name").GetString()!, row.GetProperty("openLevel").GetUInt32(),
            row.GetProperty("essenceRewardType").GetUInt32(), row.GetProperty("essenceName").GetString()!,
            row.GetProperty("titleImagePath").GetString()!, row.GetProperty("essenceImagePath").GetString()!,
            row.GetProperty("qualityWeights").EnumerateArray().ToDictionary(value => value.GetProperty("color").GetUInt32(), value => value.GetProperty("weight").GetInt32()),
            row.GetProperty("goods").EnumerateArray().Select(value => new PrivateShopGood(
                value.GetProperty("goodsId").GetUInt32(), value.GetProperty("rewardType").GetUInt32(), value.GetProperty("definitionId").GetUInt32(),
                value.GetProperty("quantity").GetUInt64(), value.GetProperty("moneyType").GetUInt32(), value.GetProperty("price").GetUInt64(),
                value.GetProperty("recommendationType").GetUInt32(), value.GetProperty("name").GetString()!, value.GetProperty("color").GetUInt32(),
                value.GetProperty("iconPath").GetString()!, value.GetProperty("minimumPlayerLevel").GetUInt32(), value.GetProperty("dailyLimit").GetUInt32()))
                .ToDictionary(value => value.GoodsId))).ToDictionary(row => row.ShopType);
    }

    private static byte[] Read(string root, string name, string expected)
    {
        var data = File.ReadAllBytes(Path.Combine(root, name));
        if (!Convert.ToHexString(SHA256.HashData(data)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Private-shop source {name} differs from {Version}.");
        return data;
    }
}
