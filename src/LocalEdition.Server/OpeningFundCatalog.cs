using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed class OpeningFundCatalog
{
    public const string Version = "OF-local-v1";
    public const string SourceSha256 = "2705AF833D157C562FC3D74F0DF2A6D5D1EF22F707D2C009BF6116B102C314FC";
    private static readonly Lazy<OpeningFundCatalog> Instance = new(() => new());
    public static OpeningFundCatalog Shared => Instance.Value;
    public uint MinimumVip { get; }
    public ResourceRewardSummary PurchaseCost => new() { RewardType = 95, DefinitionId = 0, Quantity = 1000 };
    public IReadOnlyList<LevelReturn> LevelReturns { get; }
    public IReadOnlyList<WelfareRow> WelfareRewards { get; }

    private OpeningFundCatalog()
    {
        using var stream = typeof(OpeningFundCatalog).Assembly.GetManifestResourceStream("OpeningFund.source.json")
            ?? throw new InvalidDataException("Opening fund source is missing.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        var bytes = copy.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != SourceSha256)
            throw new InvalidDataException("Opening fund source SHA256 changed.");
        var source = JsonSerializer.Deserialize<Source>(bytes, new JsonSerializerOptions { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow })
            ?? throw new InvalidDataException("Opening fund source is malformed.");
        if (source.RuleVersion != Version ||
            source.BanxiaUiSha256 != "F94C77A43B44569FC296E692740CC39828F4EEA9F8D1D54BA6CAA34A3CAA8D9E" ||
            source.BanxiaFundbackSha256 != "DBB1EB9DB9268D009A60D98D169252497B2EB7C61B12FB36795487D0A39E1312" ||
            source.BanxiaFundrewardSha256 != "C4A4B3960D90E2524AD67894B36E11248FD78653BF5C079AF9C6CB8FF0B4B5C8" ||
            source.TargetDefinitionId != 10000008 || source.TargetActivityId != 8000000000000008 || source.MinimumVip != 2 ||
            source.PurchaseCost != new Reward(95, 0, 1000) ||
            !source.LevelReturns.Select(row => row.Id).SequenceEqual([1u, 2u, 3u, 4u, 5u, 6u]) ||
            !source.LevelReturns.Select(row => row.RequiredLevel).SequenceEqual([10u, 25u, 35u, 45u, 55u, 60u]) ||
            !source.LevelReturns.Select(row => row.Diamonds).SequenceEqual([500UL, 1000UL, 1500UL, 2000UL, 2500UL, 2500UL]) ||
            !source.WelfareRewards.Select(row => row.Id).SequenceEqual(Enumerable.Range(1, 12).Select(id => (uint)id)) ||
            !source.WelfareRewards.Select(row => row.RequiredPurchases).SequenceEqual([10u, 30u, 50u, 100u, 200u, 300u, 500u, 1000u, 1500u, 2000u, 3000u, 5000u]) ||
            source.WelfareRewards.Any(row => !ValidReward(row.Reward)))
            throw new InvalidDataException("Opening fund source differs from its six-return, twelve-welfare contract.");
        var policy = source.LocalPolicy;
        if (policy.EnumerateObject().Count() != 11 || !policy.GetProperty("alwaysOpen").GetBoolean() ||
            policy.GetProperty("endsAtMs").GetInt64() != 0 || !policy.GetProperty("lifetimeOnePurchase").GetBoolean() ||
            !policy.GetProperty("realUniquePaidAccountsOnly").GetBoolean() || policy.GetProperty("welfareNeedsOwnPurchase").GetBoolean() ||
            policy.GetProperty("welfareNeedsVip").GetBoolean() || !policy.GetProperty("unclaimedPermanent").GetBoolean() ||
            !policy.GetProperty("noImmediatePurchaseReward").GetBoolean() || !policy.GetProperty("noRechargeOrVipGranted").GetBoolean() ||
            !policy.GetProperty("noCash151").GetBoolean() || !policy.GetProperty("noNewFundProductIn150").GetBoolean())
            throw new InvalidDataException("Opening fund approved local policy differs.");
        MinimumVip = source.MinimumVip;
        LevelReturns = Array.AsReadOnly(source.LevelReturns);
        WelfareRewards = Array.AsReadOnly(source.WelfareRewards);
    }

    public ResourceRewardSummary LevelReward(uint id)
    {
        if (id == 0 || id > LevelReturns.Count)
            throw new ArgumentOutOfRangeException(nameof(id), id, "Unknown opening-fund level return ID.");
        return new ResourceRewardSummary { RewardType = 95, DefinitionId = 0, Quantity = LevelReturns[(int)id - 1].Diamonds };
    }

    public ResourceRewardSummary WelfareReward(uint id)
    {
        if (id == 0 || id > WelfareRewards.Count)
            throw new ArgumentOutOfRangeException(nameof(id), id, "Unknown opening-fund welfare ID.");
        var reward = WelfareRewards[(int)id - 1].Reward;
        // Source51 is diamonds; only that currency changes to the existing acquisition95 mapping.
        return new ResourceRewardSummary { RewardType = reward.RewardType == 51 ? 95u : reward.RewardType, DefinitionId = reward.DefinitionId, Quantity = reward.Quantity };
    }

    private static bool ValidReward(Reward reward) => reward.Quantity != 0 && reward.RewardType switch
    {
        1 or 2 or 4 => reward.DefinitionId != 0,
        51 or 52 => reward.DefinitionId == 0,
        _ => false
    };

    public sealed record Reward(uint RewardType, uint DefinitionId, ulong Quantity);
    public sealed record LevelReturn(uint Id, uint RequiredLevel, ulong Diamonds);
    public sealed record WelfareRow(uint Id, uint RequiredPurchases, Reward Reward);
    private sealed record Source(string RuleVersion, string BanxiaUiSha256, string BanxiaFundbackSha256, string BanxiaFundrewardSha256,
        uint TargetDefinitionId, ulong TargetActivityId, uint MinimumVip, Reward PurchaseCost, JsonElement LocalPolicy,
        LevelReturn[] LevelReturns, WelfareRow[] WelfareRewards);
}
