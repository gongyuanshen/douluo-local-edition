using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed record DragonLegendShopOffer(uint Id, uint Tab, uint RewardType, uint DefinitionId, uint Quantity, uint Price,
    uint Honor, uint DailyLimit, uint LifetimeLimit, string Name)
{
    internal uint Limit => LifetimeLimit != 0 ? LifetimeLimit : DailyLimit;
    internal uint? RewardWallet => RewardType switch
    {
        4 => null, 52 => 2, 95 => 3, 58 or 61 => RewardType,
        _ => throw new InvalidDataException($"DragonLegend shop row {Id} has no target reward mapping.")
    };

    internal ResourceRewardSummary Reward(uint count) => new()
    {
        RewardType = RewardType, DefinitionId = DefinitionId, Quantity = checked((ulong)Quantity * count)
    };
}

public readonly record struct DragonLegendShopQuote(uint Maximum, ResultCode? Rejection, string Reason);

public static class DragonLegendShopCatalog
{
    public const string SourceRowsSha256 = "1C9D920359981CB453F9C92820075EF6E3C40286FC87B10803F4EA1BB34825F3";
    public const uint MinimumLevel = 65;
    private static readonly DragonLegendShopOffer[] Offers =
    [
        new(1, 1, 4, 48055, 1, 700, 0, 5, 0, "海神八翼碎片1"),
        new(2, 1, 4, 48076, 1, 700, 0, 5, 0, "毁灭之翼碎片1"),
        new(3, 1, 4, 48049, 1, 700, 0, 5, 0, "瀚海头骨碎片1"),
        new(4, 1, 4, 48082, 1, 700, 0, 5, 0, "生命之源碎片1"),
        new(5, 1, 52, 0, 100_000, 50, 0, 0, 0, "魂币"),
        new(6, 1, 4, 40313, 10, 300, 0, 100, 0, "淬魂石"),
        new(7, 1, 4, 40314, 1, 100, 0, 100, 0, "洗魂石"),
        new(8, 2, 52, 0, 1_000_000, 100, 450, 0, 1, "魂币"),
        new(9, 2, 61, 0, 1_000, 100, 900, 0, 1, "武魂"),
        new(10, 2, 58, 0, 1_000, 100, 1350, 0, 1, "神魂"),
        new(11, 2, 4, 40003, 10, 100, 2400, 0, 1, "体力香肠"),
        new(12, 2, 95, 0, 500, 100, 3000, 0, 1, "钻石"),
        new(13, 2, 4, 40199, 1, 100, 3600, 0, 1, "红色神骨礼包"),
        new(14, 2, 4, 40314, 10, 500, 4200, 0, 1, "洗魂石"),
        new(15, 1, 4, 40352, 1, 1000, 0, 5, 0, "封神丹")
    ];

    public static IReadOnlyList<DragonLegendShopOffer> Rows { get; } = Array.AsReadOnly(Offers);

    internal static bool Contains(uint id) => id != 0 && id <= Offers.Length;
    internal static DragonLegendShopOffer Get(uint id) => Offers[id - 1];

    public static DragonLegendShopQuote Quote(DragonLegendShopOffer offer, uint level, uint honor, uint purchased, ulong points)
    {
        if (level < MinimumLevel) return new(0, ResultCode.ActivityUnavailable, "需要角色等级65");
        if (honor < offer.Honor) return new(0, ResultCode.ActivityUnavailable, $"需要荣誉{offer.Honor}");
        if (offer.Limit != 0 && purchased >= offer.Limit)
            return new(0, ResultCode.ShopPurchaseLimit, offer.LifetimeLimit != 0 ? "已达购买上限" : "今日已达购买上限");
        if (points < offer.Price) return new(0, (ResultCode)103, "龙王积分不足");
        var limit = offer.Limit == 0 ? int.MaxValue : offer.Limit - purchased;
        return new(checked((uint)Math.Min(points / offer.Price, limit)), null, "");
    }
}
