using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Activity.V1;
using LocalEdition.PlayerActions;

namespace LocalEdition.Server;

public sealed record PrivilegeInvestmentTierCostRule(
    [property: JsonPropertyName("tierId")] uint TierId,
    [property: JsonPropertyName("rewardType")] uint RewardType,
    [property: JsonPropertyName("definitionId")] uint DefinitionId,
    [property: JsonPropertyName("quantity")] ulong Quantity);

public sealed class SourceMinePrivilegeConfig
{
    public const string RuleVersion = "source-mine-privilege-v1";
    public static readonly PrivilegeInvestmentCostSnapshot DefaultActivationCost = new(4u, 64077u, 1uL);
    private static readonly HashSet<uint> ForbiddenCollidingIds = [40664u, 40685u, 40687u, 50042u, 40677u, 40736u];

    private static readonly Lazy<SourceMinePrivilegeConfig> EmbeddedInstance = new(LoadEmbedded);
    public static SourceMinePrivilegeConfig Embedded => EmbeddedInstance.Value;

    public string SourceSha256 { get; }
    public uint LongStageSeconds { get; }
    public bool AllowCycleReset { get; }
    public PrivilegeInvestmentCostSnapshot Tier1Cost { get; }
    public PrivilegeInvestmentCostSnapshot Tier2Cost { get; }

    public SourceMinePrivilegeConfig(
        string sourceSha256,
        uint longStageSeconds,
        bool allowCycleReset,
        PrivilegeInvestmentCostSnapshot tier1Cost,
        PrivilegeInvestmentCostSnapshot tier2Cost)
    {
        ValidateCost(tier1Cost, 1u);
        ValidateCost(tier2Cost, 2u);
        SourceSha256 = sourceSha256;
        LongStageSeconds = longStageSeconds;
        AllowCycleReset = allowCycleReset;
        Tier1Cost = tier1Cost;
        Tier2Cost = tier2Cost;
    }

    public bool IsDefaultPrivilegePolicy =>
        !AllowCycleReset && Tier1Cost == DefaultActivationCost && Tier2Cost == DefaultActivationCost;

    public PrivilegeInvestmentCostSnapshot CostForTier(uint tierId) => tierId switch
    {
        1u => Tier1Cost,
        2u => Tier2Cost,
        _ => throw new ArgumentOutOfRangeException(nameof(tierId), tierId, "Privilege investment tier must be 1 or 2.")
    };

    public static bool IsDefaultCost(PrivilegeInvestmentCostSnapshot cost) => cost == DefaultActivationCost;

    public static SourceMinePrivilegeConfig Load(string? catalogRoot)
    {
        if (!string.IsNullOrWhiteSpace(catalogRoot))
        {
            var diskPath = Path.Combine(catalogRoot, "source-mine-privilege-v1", "SourceRules.json");
            if (File.Exists(diskPath))
                return Parse(File.ReadAllBytes(diskPath));
        }
        return Embedded;
    }

    private static SourceMinePrivilegeConfig LoadEmbedded()
    {
        using var stream = typeof(SourceMinePrivilegeConfig).Assembly.GetManifestResourceStream("SourceMinePrivilege.source.json")
            ?? throw new InvalidDataException("Missing embedded SourceMinePrivilege.source.json rules.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return Parse(copy.ToArray());
    }

    public static SourceMinePrivilegeConfig Parse(byte[] bytes)
    {
        var sha = Convert.ToHexString(SHA256.HashData(bytes));
        var doc = JsonSerializer.Deserialize<SourceDoc>(bytes, new JsonSerializerOptions
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip
        }) ?? throw new InvalidDataException("SourceMinePrivilege rules JSON is malformed.");

        if (doc.RuleVersion != RuleVersion || doc.SourceMine is null || doc.PrivilegeInvestment is null ||
            doc.PrivilegeInvestment.Tiers is null || doc.PrivilegeInvestment.Tiers.Length != 2)
            throw new InvalidDataException("SourceMinePrivilege rules violate 2-tier contract.");

        var byTier = new Dictionary<uint, PrivilegeInvestmentCostSnapshot>();
        foreach (var row in doc.PrivilegeInvestment.Tiers)
        {
            var cost = new PrivilegeInvestmentCostSnapshot(row.RewardType, row.DefinitionId, row.Quantity);
            ValidateCost(cost, row.TierId);
            if (!byTier.TryAdd(row.TierId, cost))
                throw new InvalidDataException($"Duplicate privilege investment tier cost rule for tier {row.TierId}.");
        }
        if (!byTier.ContainsKey(1u) || !byTier.ContainsKey(2u))
            throw new InvalidDataException("SourceMinePrivilege rules must define both tier 1 and tier 2.");

        return new SourceMinePrivilegeConfig(
            sha,
            doc.SourceMine.LongStageSeconds,
            doc.PrivilegeInvestment.AllowCycleReset,
            byTier[1u],
            byTier[2u]);
    }

    private static void ValidateCost(PrivilegeInvestmentCostSnapshot cost, uint tierId)
    {
        if (tierId is not (1u or 2u))
            throw new InvalidDataException($"Invalid privilege investment tier {tierId}.");
        if (cost.Quantity == 0uL)
            throw new InvalidDataException($"Privilege investment tier {tierId} activation cost quantity must be positive.");
        if (cost.RewardType == 4u)
        {
            if (cost.DefinitionId == 0u || ForbiddenCollidingIds.Contains(cost.DefinitionId))
                throw new InvalidDataException($"Privilege investment tier {tierId} cost item {cost.DefinitionId} violates two-version item policy.");
            return;
        }
        var walletId = AcquisitionRewards.WalletCurrencyId(cost.RewardType);
        if (walletId == 0u || walletId == 3u || cost.DefinitionId != 0u)
            throw new InvalidDataException($"Privilege investment tier {tierId} cost currency {cost.RewardType}/{cost.DefinitionId} is unsupported (non-diamond gameplay currencies only).");
    }

    // Public pass-throughs for LocalEdition.Checks without exposing internal client core directly.
    public static string FormatSourceMineHelp(uint shortStageSeconds, uint longStageSeconds, uint longEventHour) =>
        SourceMinePrivilegeCore.FormatSourceMineHelp(shortStageSeconds, longStageSeconds, longEventHour);

    public static string FormatLongMiningRule(uint longStageSeconds, uint longEventHour) =>
        SourceMinePrivilegeCore.FormatLongMiningRule(longStageSeconds, longEventHour);

    public static long[] ComputeLargeEventTimesMs(long startedMs, uint longStageSeconds) =>
        SourceMinePrivilegeCore.ComputeLargeEventTimesMs(startedMs, longStageSeconds);

    public static uint ReadLongStageSeconds(OreMiningDetail detail) =>
        SourceMinePrivilegeWire.ReadLongStageSeconds(detail);

    public static uint ReadLongStageSeconds(byte[] wire) =>
        SourceMinePrivilegeWire.ReadLongStageSeconds(wire);

    public static bool TryReadTierActivationCost(PrivilegeInvestmentTier tier, out RechargeEventReward? cost) =>
        SourceMinePrivilegeWire.TryReadTierActivationCost(tier, out cost);

    public static bool TryReadTierActivationCost(byte[] wire, out RechargeEventReward? cost) =>
        SourceMinePrivilegeWire.TryReadTierActivationCost(wire, out cost);

    public static RechargeEventReward EffectiveTierActivationCost(PrivilegeInvestmentDetail detail, PrivilegeInvestmentTier tier) =>
        SourceMinePrivilegeWire.EffectiveTierActivationCost(detail, tier);

    private sealed record SourceMineNode([property: JsonPropertyName("longStageSeconds")] uint LongStageSeconds);
    private sealed record PrivilegeNode(
        [property: JsonPropertyName("allowCycleReset")] bool AllowCycleReset,
        [property: JsonPropertyName("tiers")] PrivilegeInvestmentTierCostRule[] Tiers);
    private sealed record SourceDoc(
        [property: JsonPropertyName("ruleVersion")] string RuleVersion,
        [property: JsonPropertyName("sourceMine")] SourceMineNode SourceMine,
        [property: JsonPropertyName("privilegeInvestment")] PrivilegeNode PrivilegeInvestment);
}
