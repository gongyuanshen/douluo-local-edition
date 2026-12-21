using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed record LuckyCarnivalRewardEntry(
    uint EntryId,
    uint SourceRewardType,
    uint GrantRewardType,
    uint DefinitionId,
    uint CurrencyId,
    ulong Quantity,
    int Weight)
{
    public ActivityConfiguredReward Configured() => GrantRewardType == 4u
        ? new ActivityConfiguredReward
        {
            Kind = ActivityConfiguredReward.Types.Kind.Item,
            RewardType = 4u,
            DefinitionId = DefinitionId,
            Quantity = Quantity
        }
        : new ActivityConfiguredReward
        {
            Kind = ActivityConfiguredReward.Types.Kind.Currency,
            RewardType = 0u,
            DefinitionId = CurrencyId,
            Quantity = Quantity
        };

    public ResourceRewardSummary Summary() => new()
    {
        RewardType = GrantRewardType,
        DefinitionId = DefinitionId,
        Quantity = Quantity
    };

    public LuckyCarnivalPreviewReward Preview() => new()
    {
        EntryId = EntryId,
        Reward = Configured()
    };
}

public sealed record LuckyCarnivalPeriod(
    uint VariantId,
    string Art,
    string Special,
    uint SingleLuckyGain,
    uint MaximumLucky,
    LuckyCarnivalRewardEntry[] Pool,
    int PoolTotalWeight,
    LuckyCarnivalRewardEntry[] LuckyRewards,
    int LuckyTotalWeight)
{
    public LuckyCarnivalRewardEntry SelectPool(int roll) => Select(Pool, PoolTotalWeight, roll, "pool");

    public LuckyCarnivalRewardEntry SelectLuckyReward(int roll) => Select(LuckyRewards, LuckyTotalWeight, roll, "luckyreward");

    private static LuckyCarnivalRewardEntry Select(LuckyCarnivalRewardEntry[] entries, int totalWeight, int roll, string label)
    {
        if (roll < 0 || roll >= totalWeight)
            throw new InvalidDataException($"LuckyCarnival {label} roll {roll} is outside [0, {totalWeight}).");
        var cursor = 0;
        foreach (var entry in entries)
        {
            cursor = checked(cursor + entry.Weight);
            if (roll < cursor) return entry;
        }
        throw new InvalidDataException($"LuckyCarnival {label} weight table ended before roll {roll}.");
    }
}

public readonly record struct LuckyCarnivalWindow(
    uint WindowId,
    long CycleIndex,
    DateTimeOffset Start,
    DateTimeOffset End,
    LuckyCarnivalPeriod Period)
{
    public ulong StartsAtMs => checked((ulong)Start.ToUnixTimeMilliseconds());
    public ulong EndsAtMs => checked((ulong)End.ToUnixTimeMilliseconds());
}

// Clean internal extension structure aligned with 6.0 LuckyCarnivalHitSelection (repeated uint32 slots = 1).
public sealed record LuckyCarnivalHitSelectionPlan(uint[] Slots);

public sealed class LuckyCarnivalCatalog
{
    public const string Version = "lucky-carnival-v1";
    public const string SourceResourceName = "LuckyCarnival.source.json";
    public const string SourceSha256 = "B911494F91B99DA7612656CF8EE4EA280D3C75A772C2CA61E605E76F9AF20F79";

    public const uint ActivityDefinitionId = 28u;
    public const ulong ActivityId = 8000000000000028UL;
    public const ActivityActionKind HitActionKind = ActivityActionKind.LuckyCarnivalHit;
    public const string HitRuleId = "lucky-hit";

    public const int DurationDays = 2;
    public const int SlotCount = 4;
    public const ulong DiamondCostPerHit = 50UL;
    public const uint MaximumLucky = 100u;
    public const ulong DrawLimit = 400UL;
    public const int ExpectedPeriodCount = 141;

    private static readonly TimeSpan UtcPlus8 = TimeSpan.FromHours(8);
    // Period 1 opentime in lucky.lua ("20180905000000") anchors the UTC+8 2-day cycle rotation.
    private static readonly DateTimeOffset RotationEpoch = new(2018, 9, 5, 0, 0, 0, UtcPlus8);
    private static readonly HashSet<string> ForbiddenCashFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "rmb", "price", "priceyuan", "pay", "paytype", "recharge", "rechargeid",
        "charge", "cash", "productid", "orderid", "vip", "firstcharge", "sdk"
    };

    public static LuckyCarnivalCatalog Shared { get; } = Load();

    public IReadOnlyList<LuckyCarnivalPeriod> Periods { get; }
    public IReadOnlyDictionary<uint, LuckyCarnivalPeriod> PeriodsByVariant { get; }

    private LuckyCarnivalCatalog(LuckyCarnivalPeriod[] periods)
    {
        Periods = periods;
        PeriodsByVariant = periods.ToDictionary(p => p.VariantId);
    }

    public LuckyCarnivalWindow EvaluateWindow(DateTimeOffset now)
    {
        var local = now.ToOffset(UtcPlus8);
        var dayStart = new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, UtcPlus8);
        var elapsedDays = checked((long)(dayStart - RotationEpoch).TotalDays);
        var cycleIndex = elapsedDays >= 0
            ? elapsedDays / DurationDays
            : -((-elapsedDays + DurationDays - 1) / DurationDays);
        var start = RotationEpoch.AddDays(checked(cycleIndex * DurationDays));
        var end = start.AddDays(DurationDays);
        var windowId = checked((uint)(start.Year * 10000 + start.Month * 100 + start.Day));
        var periodIdx = (int)(((cycleIndex % Periods.Count) + Periods.Count) % Periods.Count);
        return new LuckyCarnivalWindow(windowId, cycleIndex, start, end, Periods[periodIdx]);
    }

    public LuckyCarnivalPeriod RequireVariant(uint variantId) =>
        PeriodsByVariant.TryGetValue(variantId, out var period)
            ? period
            : throw new InvalidDataException($"Unknown LuckyCarnival variant {variantId}.");

    public void ValidateAgainstRewards(AcquisitionRewards rewards)
    {
        var seen = new HashSet<(uint Type, uint Def, ulong Qty)>();
        var batch = new List<ResourceRewardSummary>();
        foreach (var period in Periods)
        {
            foreach (var entry in period.Pool.Concat(period.LuckyRewards))
            {
                if (seen.Add((entry.GrantRewardType, entry.DefinitionId, entry.Quantity)))
                    batch.Add(entry.Summary());
            }
        }
        rewards.Validate(batch);
    }

    private static LuckyCarnivalCatalog Load()
    {
        var bytes = ReadEmbeddedBytes();
        var actualSha = Convert.ToHexString(SHA256.HashData(bytes));
        if (!actualSha.Equals(SourceSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"LuckyCarnival source SHA-256 mismatch: expected {SourceSha256}, got {actualSha}.");

        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        if (root.GetProperty("ruleVersion").GetString() != Version ||
            root.GetProperty("activityDefinitionId").GetUInt32() != ActivityDefinitionId ||
            root.GetProperty("activityId").GetString() != ActivityId.ToString() ||
            root.GetProperty("actionKindLuckyCarnivalHit").GetUInt32() != (uint)HitActionKind ||
            !root.GetProperty("cashChannelsStripped").GetBoolean())
            throw new InvalidDataException("LuckyCarnival source header disagrees with M10 pinned identity or non-cash policy.");

        var policy = root.GetProperty("defaultPolicy");
        if (policy.GetProperty("durationDays").GetInt32() != DurationDays ||
            policy.GetProperty("diamondCostPerHit").GetUInt64() != DiamondCostPerHit ||
            policy.GetProperty("maximumLucky").GetUInt32() != MaximumLucky ||
            !policy.GetProperty("guaranteeSpecialOnMaxLucky").GetBoolean() ||
            !policy.GetProperty("autoRefreshBoardWhenAllOpened").GetBoolean() ||
            !policy.GetProperty("registerInSevenDayRebateSpending").GetBoolean())
            throw new InvalidDataException("LuckyCarnival defaultPolicy disagrees with pinned M10 gameplay rules.");

        var periodNodes = root.GetProperty("periods");
        if (periodNodes.GetArrayLength() != ExpectedPeriodCount ||
            root.GetProperty("periodCount").GetInt32() != ExpectedPeriodCount)
            throw new InvalidDataException($"LuckyCarnival expected {ExpectedPeriodCount} periods.");

        var periods = new List<LuckyCarnivalPeriod>(ExpectedPeriodCount);
        var seenVariants = new HashSet<uint>();
        foreach (var node in periodNodes.EnumerateArray())
        {
            foreach (var prop in node.EnumerateObject())
            {
                if (ForbiddenCashFields.Contains(prop.Name))
                    throw new InvalidDataException($"LuckyCarnival period contains forbidden cash field '{prop.Name}'.");
            }
            var variantId = node.GetProperty("defineid").GetUInt32();
            if (variantId == 0 || !seenVariants.Add(variantId))
                throw new InvalidDataException($"LuckyCarnival invalid or duplicate defineid {variantId}.");
            var art = node.GetProperty("art").GetString() ?? "";
            var special = node.GetProperty("special").GetString() ?? "";
            if (string.IsNullOrWhiteSpace(art) || string.IsNullOrWhiteSpace(special))
                throw new InvalidDataException($"LuckyCarnival period {variantId} missing art/special asset key.");
            var single = node.GetProperty("single").GetUInt32();
            var maxLucky = node.GetProperty("maxlucky").GetUInt32();
            if (single == 0 || maxLucky != MaximumLucky)
                throw new InvalidDataException($"LuckyCarnival period {variantId} has unsupported single={single}/maxlucky={maxLucky}.");

            var (pool, poolWeight) = ParseRewardList(node.GetProperty("Reward"), variantId, "Reward");
            var (luckyRewards, luckyWeight) = ParseRewardList(node.GetProperty("luckyreward"), variantId, "luckyreward");
            periods.Add(new LuckyCarnivalPeriod(variantId, art, special, single, maxLucky, pool, poolWeight, luckyRewards, luckyWeight));
        }

        return new LuckyCarnivalCatalog(periods.ToArray());
    }

    private static (LuckyCarnivalRewardEntry[] Entries, int TotalWeight) ParseRewardList(JsonElement array, uint variantId, string fieldName)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() == 0)
            throw new InvalidDataException($"LuckyCarnival period {variantId} {fieldName} must be non-empty.");

        var list = new List<LuckyCarnivalRewardEntry>(array.GetArrayLength());
        var totalWeight = 0;
        var entryId = 0u;
        foreach (var row in array.EnumerateArray())
        {
            entryId++;
            var srcType = row.GetProperty("RewardType").GetUInt32();
            var defId = row.GetProperty("DefineID").GetUInt32();
            var qty = row.GetProperty("Count").GetUInt64();
            var weight = row.GetProperty("Weight").GetInt32();
            if (qty == 0 || weight <= 0)
                throw new InvalidDataException($"LuckyCarnival period {variantId} {fieldName}[{entryId}] has invalid count/weight.");

            (uint grantType, uint mappedDefId, uint currencyId) = srcType switch
            {
                4u when defId > 0 => (4u, defId, 0u),
                52u when defId == 0 => (52u, 0u, 2u),
                51u when defId == 0 => (95u, 0u, 3u),
                _ => throw new InvalidDataException($"LuckyCarnival period {variantId} {fieldName}[{entryId}] has unsupported RewardType={srcType}/DefineID={defId}.")
            };

            totalWeight = checked(totalWeight + weight);
            list.Add(new LuckyCarnivalRewardEntry(entryId, srcType, grantType, mappedDefId, currencyId, qty, weight));
        }

        return (list.ToArray(), totalWeight);
    }

    private static byte[] ReadEmbeddedBytes()
    {
        var assembly = typeof(LuckyCarnivalCatalog).Assembly;
        using var stream = assembly.GetManifestResourceStream(SourceResourceName)
            ?? throw new InvalidDataException($"Missing embedded resource {SourceResourceName}.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}
