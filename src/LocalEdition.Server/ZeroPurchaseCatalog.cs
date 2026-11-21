using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed class ZeroPurchaseCatalog
{
    public const string Version = "ZP-local-v1";
    public const string SourceSha256 = "9E5DD3883C5022E712DF0425F51C40EDC81CDC296277D780D2B1B12BA6088E82";
    private const long DayMs = 86_400_000;
    private static readonly Lazy<ZeroPurchaseCatalog> Instance = new(() => new());
    public static ZeroPurchaseCatalog Shared => Instance.Value;
    public uint MinimumVip { get; }
    public IReadOnlyList<Offer> Tiers { get; }

    private ZeroPurchaseCatalog()
    {
        using var stream = typeof(ZeroPurchaseCatalog).Assembly.GetManifestResourceStream("ZeroPurchase.source.json")
            ?? throw new InvalidDataException("Zero-purchase source is missing.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        var bytes = copy.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != SourceSha256)
            throw new InvalidDataException("Zero-purchase source SHA256 changed.");
        var source = JsonSerializer.Deserialize<Source>(bytes, new JsonSerializerOptions { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow })
            ?? throw new InvalidDataException("Zero-purchase source is malformed.");
        if (source.RuleVersion != Version || source.MinimumVip != 1 ||
            source.BanxiaLuaSha256 != "345C6BBA26574AD22C2506B6026EB3782E85B74B8BFF09465167174D7574FFB7" ||
            source.BanxiaUiSha256 != "FC27F17EA1FBB112A74A8F9DD1FBA145781712C382838ACC3017FEA33020A8A6" ||
            source.BanxiaDataPoolSha256 != "72E28C8E71630959E5517EE4CF4CEDA98416EFFFA281856C4CB312D829D42656" ||
            !source.Tiers.Select(row => row.Id).SequenceEqual([1u, 2u, 3u, 4u]) ||
            !source.Tiers.Select(row => row.Diamonds).SequenceEqual([2888UL, 6888UL, 12888UL, 28888UL]) ||
            !source.Tiers.Select(row => row.RefundDays).SequenceEqual([2u, 7u, 15u, 30u]) ||
            source.Tiers.Any(row => row.Rewards.Length != 3 || row.Rewards.Any(reward => reward.RewardType != 4 || reward.DefinitionId == 0 || reward.Quantity == 0)))
            throw new InvalidDataException("Zero-purchase source differs from its four-tier, twelve-item contract.");
        var policy = source.LocalPolicy;
        if (policy.EnumerateObject().Count() != 12 || policy.GetProperty("purchaseWindowDays").GetUInt32() != 30 ||
            policy.GetProperty("elapsedDayMs").GetInt64() != DayMs || !policy.GetProperty("purchaseWindowHalfOpen").GetBoolean() ||
            !policy.GetProperty("refundAtExactDue").GetBoolean() || !policy.GetProperty("lifetimeOnePurchasePerTier").GetBoolean() ||
            !policy.GetProperty("previousTierPurchased").GetBoolean() || !policy.GetProperty("independentPurchaseClocks").GetBoolean() ||
            !policy.GetProperty("newRoleWindowFromCreation").GetBoolean() || !policy.GetProperty("existingRoleWindowFromExplicitActivation").GetBoolean() ||
            !policy.GetProperty("permanentPrincipalMail").GetBoolean() || !policy.GetProperty("windowCloseKeepsDebt").GetBoolean() ||
            !policy.GetProperty("noRechargeOrVipGranted").GetBoolean())
            throw new InvalidDataException("Zero-purchase approved local policy differs.");
        MinimumVip = source.MinimumVip;
        Tiers = Array.AsReadOnly(source.Tiers.Select(row => new Offer(row.Id, row.Diamonds, row.RefundDays, Array.AsReadOnly(row.Rewards))).ToArray());
    }

    public ResourceRewardSummary PurchaseCost(uint id) => new() { RewardType = 95, DefinitionId = 0, Quantity = GetTier(id).Diamonds };

    public ResourceRewardSummary[] Rewards(uint id) => GetTier(id).Rewards.Select(row => new ResourceRewardSummary
        { RewardType = row.RewardType, DefinitionId = row.DefinitionId, Quantity = row.Quantity }).ToArray();

    public long WindowEndsAtMs(long opening)
    {
        if (opening <= 0) throw new ArgumentOutOfRangeException(nameof(opening), opening, "Zero-purchase opening timestamp must be positive.");
        return checked(opening + 30 * DayMs);
    }

    public long RefundDueAtMs(uint id, long purchase)
    {
        var tier = GetTier(id);
        if (purchase <= 0) throw new ArgumentOutOfRangeException(nameof(purchase), purchase, "Zero-purchase purchase timestamp must be positive.");
        // Independent elapsed24h clocks, never a business-day or midnight calculation.
        return checked(purchase + tier.RefundDays * DayMs);
    }

    private Offer GetTier(uint id)
    {
        if (id == 0 || id > Tiers.Count)
            throw new ArgumentOutOfRangeException(nameof(id), id, "Unknown zero-purchase tier ID.");
        return Tiers[(int)id - 1];
    }

    public sealed record Reward(uint RewardType, uint DefinitionId, ulong Quantity);
    public sealed record Offer(uint Id, ulong Diamonds, uint RefundDays, IReadOnlyList<Reward> Rewards);
    private sealed record SourceOffer(uint Id, ulong Diamonds, uint RefundDays, Reward[] Rewards);
    private sealed record Source(string RuleVersion, string BanxiaLuaSha256, string BanxiaUiSha256, string BanxiaDataPoolSha256,
        uint MinimumVip, JsonElement LocalPolicy, SourceOffer[] Tiers);
}
