using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

internal sealed record LevelGiftExchangeOffer(uint Index, ulong Price, LevelGiftReward[] Rewards)
{
    internal IEnumerable<ResourceRewardSummary> Summaries() => Rewards.Select(reward => new ResourceRewardSummary
        { RewardType = reward.RewardType, DefinitionId = reward.DefinitionId, Quantity = reward.Quantity });

    internal ValueSaleOffer Project(bool purchasable, uint bought) => new()
    {
        OfferId = Index, Price = Configured(new LevelGiftReward(95, 0, Price, 3)), PersonalLimit = 1,
        PurchasedCount = bought, Purchasable = purchasable,
        Rewards = { Rewards.Select(Configured) }
    };

    private static ActivityConfiguredReward Configured(LevelGiftReward reward) => new()
    {
        Kind = reward.CurrencyId == 0 ? ActivityConfiguredReward.Types.Kind.Item : ActivityConfiguredReward.Types.Kind.Currency,
        RewardType = reward.RewardType, DefinitionId = reward.CurrencyId == 0 ? reward.DefinitionId : reward.CurrencyId,
        Quantity = reward.Quantity
    };
}

internal sealed record LevelGiftExchangeTier(uint TierId, uint Level, LevelGiftExchangeOffer[] Offers);

internal sealed class LevelGiftExchangeCatalog
{
    internal const string SourceSha256 = "96F26DED411E75D73C1C1FB64B108237F402A4A597333C3718B8679DD080C9D7";
    internal const long WindowMs = 72L * 60 * 60 * 1000;
    internal static LevelGiftExchangeCatalog Shared { get; } = new();
    internal LevelGiftExchangeTier[] Tiers { get; }

    private LevelGiftExchangeCatalog()
    {
        using var stream = typeof(LevelGiftExchangeCatalog).Assembly.GetManifestResourceStream("LevelGiftExchange.source.json")
            ?? throw new InvalidDataException("Level-gift exchange source was not embedded.");
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        var raw = bytes.ToArray();
        if (FormationReceiptPolicy.Hash(raw) != SourceSha256) throw new InvalidDataException("Level-gift exchange source differs from its exact Banxia catalog.");
        using var doc = JsonDocument.Parse(raw);
        Tiers = doc.RootElement.EnumerateArray().Select(ReadTier).ToArray();
        if (!Tiers.Select(tier => tier.Level).SequenceEqual(new uint[] { 10, 20, 30, 35, 40, 45, 50, 55, 60 }))
            throw new InvalidDataException("Level-gift exchange levels do not match the original nine tiers.");
    }

    internal LevelGiftExchangeTier Tier(uint id) => Tiers[checked((int)id - 1)];

    private static LevelGiftExchangeTier ReadTier(JsonElement row, int index)
    {
        var offers = row.GetProperty("exchange").EnumerateArray().Select(ReadOffer).ToArray();
        if (row.GetProperty("effectiveTime").GetUInt32() != 3 || !offers.Select(offer => offer.Index).SequenceEqual(new uint[] { 1, 2, 3 }))
            throw new InvalidDataException("Level-gift exchange source tier lacks three exact rows or a three-day setting.");
        return new((uint)index + 1, row.GetProperty("level").GetUInt32(), offers);
    }

    private static LevelGiftExchangeOffer ReadOffer(JsonElement row)
    {
        var cost = row.GetProperty("cost").EnumerateArray().Single();
        var price = cost.GetProperty("quantity").GetUInt64();
        var rewards = row.GetProperty("rewards").EnumerateArray().Select(ReadReward).ToArray();
        if (row.GetProperty("limit").GetUInt32() != 1 || cost.GetProperty("rewardType").GetUInt32() != 51 ||
            cost.GetProperty("definitionId").GetUInt32() != 0 || price == 0 || rewards.Length == 0)
            throw new InvalidDataException("Level-gift exchange row must have a unique source diamond cost and one purchase.");
        return new(row.GetProperty("index").GetUInt32(), price, rewards);
    }

    private static LevelGiftReward ReadReward(JsonElement row)
    {
        var type = row.GetProperty("rewardType").GetUInt32();
        var id = row.GetProperty("definitionId").GetUInt32();
        var quantity = row.GetProperty("quantity").GetUInt64();
        var wallet = type switch
        {
            1 or 3 or 4 => 0u, 51 => 3u, 52 => 2u, 58 or 61 => type,
            _ => throw new InvalidDataException($"Level-gift exchange reward type {type} has no exact target mapping.")
        };
        if (quantity == 0 || (wallet == 0 ? id == 0 : id != 0))
            throw new InvalidDataException("Level-gift exchange source reward has an invalid item or quantity.");
        return new(type == 51 ? 95u : type, id, quantity, wallet);
    }
}
