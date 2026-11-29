using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.DragonTreasure.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed record DragonTreasureWeightedEntry(int Index, uint RewardType, uint DefinitionId, ulong Quantity, int Weight)
{
    public DragonTreasureReward ToProto() => new() { RewardType = RewardType, DefinitionId = DefinitionId, Quantity = Quantity };
    public ResourceRewardSummary ToSummary() => new() { RewardType = RewardType, DefinitionId = DefinitionId, Quantity = Quantity };
    public DragonTreasureSavedSlot ToSavedSlot(uint position) => new(position, RewardType, DefinitionId, Quantity);
}

public sealed record DragonTreasureDrawConfig(uint DefinitionId, uint Quantity, uint Points, bool ActivatesChest, ulong DiamondCost);

public sealed record DragonTreasureRankTierConfig(uint DefinitionId, uint MinimumRank, uint MaximumRank,
    DragonTreasureReward[] NormalRewards, DragonTreasureReward[] HighRewards)
{
    public DragonTreasureRankReward ToProto()
    {
        var proto = new DragonTreasureRankReward { DefinitionId = DefinitionId, MinimumRank = MinimumRank, MaximumRank = MaximumRank };
        proto.NormalRewards.AddRange(NormalRewards.Select(r => r.Clone()));
        proto.HighRewards.AddRange(HighRewards.Select(r => r.Clone()));
        return proto;
    }
}

public sealed record DragonTreasureWindow(
    string WindowId,
    ulong StartsAtMs,
    ulong EndsAtMs,
    ulong ClosesAtMs,
    bool ActionOpen,
    bool SettlementOpen,
    bool IsBeforeAnchor);

public sealed class DragonTreasureCatalog
{
    public const string Version = DragonTreasureWireSchema.Version;
    public const string SourceSha256 = DragonTreasureWireSchema.SourceSha256;
    public const string ResourceName = "DragonTreasure.source.json";

    public const int SlotCount = 8;
    public const int InitialSlotsTotalWeight = 6430;
    public const int ReplacementCount = 19;
    public const int ReplacementTotalWeight = 16150;
    public const int ChestCount = 8;
    public const int ChestTotalWeight = 6430;
    public const int RankTierCount = 14;

    public const uint AncientDragonCoinRewardType = 91;
    public const uint AncientDragonCoinWalletId = 91;
    public const uint AncientDragonCoinDisplayItemId = 50033;
    public const uint DiamondRewardType = 95;
    public const uint DiamondWalletId = 3;

    private static readonly DragonTreasureCatalog PersonalV1 = Load();
    public static DragonTreasureCatalog Shared => PersonalV1;

    internal static DragonTreasureCatalog ForFrozenReceipt(string version, string sourceSha256) =>
        (version, sourceSha256) switch
        {
            (Version, SourceSha256) => PersonalV1,
            _ => throw new InvalidDataException("Dragon-treasure receipt source, version, or structural fields are invalid.")
        };

    internal ulong? ActionDiamondCost(DragonTreasureAction action) => action switch
    {
        DragonTreasureAction.View or DragonTreasureAction.ClaimChest => 0UL,
        DragonTreasureAction.DrawOne => Draws[0].DiamondCost,
        DragonTreasureAction.DrawTen => Draws[1].DiamondCost,
        _ => null
    };

    public uint MinimumPlayerLevel { get; }
    public uint MinimumVipLevel { get; }
    public string HelpTitle { get; }
    public string HelpDescription { get; }
    public long AnchorStartsAtMs { get; }
    public long DrawDurationMs { get; }
    public long SettlementDurationMs { get; }
    public long CycleDurationMs { get; }
    public IReadOnlyList<DragonTreasureDrawConfig> Draws { get; }
    public IReadOnlyList<DragonTreasureWeightedEntry> InitialSlots { get; }
    public IReadOnlyList<DragonTreasureWeightedEntry> ReplacementPool { get; }
    public IReadOnlyList<DragonTreasureWeightedEntry> ChestPool { get; }
    public IReadOnlyList<DragonTreasureRankTierConfig> RankRewards { get; }

    private DragonTreasureCatalog(
        uint minimumPlayerLevel,
        uint minimumVipLevel,
        string helpTitle,
        string helpDescription,
        long anchorStartsAtMs,
        long drawDurationMs,
        long settlementDurationMs,
        long cycleDurationMs,
        DragonTreasureDrawConfig[] draws,
        DragonTreasureWeightedEntry[] initialSlots,
        DragonTreasureWeightedEntry[] replacementPool,
        DragonTreasureWeightedEntry[] chestPool,
        DragonTreasureRankTierConfig[] rankRewards)
    {
        MinimumPlayerLevel = minimumPlayerLevel;
        MinimumVipLevel = minimumVipLevel;
        HelpTitle = helpTitle;
        HelpDescription = helpDescription;
        AnchorStartsAtMs = anchorStartsAtMs;
        DrawDurationMs = drawDurationMs;
        SettlementDurationMs = settlementDurationMs;
        CycleDurationMs = cycleDurationMs;
        Draws = Array.AsReadOnly(draws);
        InitialSlots = initialSlots;
        ReplacementPool = replacementPool;
        ChestPool = chestPool;
        RankRewards = rankRewards;
    }

    private static DragonTreasureCatalog Load()
    {
        byte[] bytes;
        using (var stream = typeof(DragonTreasureCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException($"Embedded resource {ResourceName} is missing."))
        using (var buffer = new MemoryStream())
        {
            stream.CopyTo(buffer);
            bytes = buffer.ToArray();
        }
        var actualSha = Convert.ToHexString(SHA256.HashData(bytes));
        if (actualSha != SourceSha256)
            throw new InvalidDataException($"Dragon-treasure source digest mismatch: expected {SourceSha256}, actual {actualSha}.");

        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        if (root.GetProperty("ruleVersion").GetString() != Version ||
            root.GetProperty("activityKey").GetString() != DragonTreasureWireSchema.ActivityKey ||
            root.GetProperty("featureDefineId").GetUInt32() != 108)
            throw new InvalidDataException("Dragon-treasure source identity header is invalid.");

        var minLevel = root.GetProperty("minimumPlayerLevel").GetUInt32();
        var minVip = root.GetProperty("minimumVipLevel").GetUInt32();
        var helpTitle = root.GetProperty("helpTitle").GetString() ?? "";
        var helpDesc = root.GetProperty("helpDescription").GetString() ?? "";
        if (minLevel != 100 || minVip != 0 || string.IsNullOrWhiteSpace(helpTitle) || string.IsNullOrWhiteSpace(helpDesc))
            throw new InvalidDataException("Dragon-treasure level/VIP or help text is invalid.");

        var schedule = root.GetProperty("schedule");
        if (schedule.GetProperty("timezoneOffsetHours").GetInt32() != 8 ||
            schedule.GetProperty("windowIdPrefix").GetString() != DragonTreasureWireSchema.WindowIdPrefix)
            throw new InvalidDataException("Dragon-treasure schedule timezone or window prefix is invalid.");
        var anchorStartsAtMs = schedule.GetProperty("anchorStartsAtMs").GetInt64();
        var drawDurationMs = schedule.GetProperty("drawDurationMs").GetInt64();
        var settlementDurationMs = schedule.GetProperty("settlementDurationMs").GetInt64();
        var cycleDurationMs = schedule.GetProperty("cycleDurationMs").GetInt64();
        var anchorLocal = DateTimeOffset.FromUnixTimeMilliseconds(anchorStartsAtMs).ToOffset(TimeSpan.FromHours(8));
        if (anchorLocal != new DateTimeOffset(2026, 11, 16, 0, 0, 0, TimeSpan.FromHours(8)) ||
            anchorLocal.DayOfWeek != DayOfWeek.Monday ||
            drawDurationMs != 6L * 86_400_000L ||
            settlementDurationMs != 86_400_000L ||
            cycleDurationMs != drawDurationMs + settlementDurationMs)
            throw new InvalidDataException("Dragon-treasure weekly schedule constants are invalid.");

        var draws = root.GetProperty("draws").EnumerateArray().Select(row =>
        {
            var sourceCost = row.GetProperty("sourceCost");
            var targetCost = row.GetProperty("targetCost");
            if (sourceCost.GetProperty("rewardType").GetUInt32() != 51 || sourceCost.GetProperty("definitionId").GetUInt32() != 0 ||
                targetCost.GetProperty("rewardType").GetUInt32() != DiamondRewardType || targetCost.GetProperty("definitionId").GetUInt32() != 0 ||
                sourceCost.GetProperty("quantity").GetUInt64() != targetCost.GetProperty("quantity").GetUInt64())
                throw new InvalidDataException("Dragon-treasure draw cost mapping disagrees.");
            return new DragonTreasureDrawConfig(
                row.GetProperty("definitionId").GetUInt32(),
                row.GetProperty("quantity").GetUInt32(),
                row.GetProperty("points").GetUInt32(),
                row.GetProperty("activatesChest").GetBoolean(),
                targetCost.GetProperty("quantity").GetUInt64());
        }).ToArray();
        if (draws.Length != 2 ||
            draws[0] is not { DefinitionId: 1, Quantity: 1, Points: 100, ActivatesChest: false, DiamondCost: > 0 } ||
            draws[1] is not { DefinitionId: 2, Quantity: 10, Points: 1000, ActivatesChest: true, DiamondCost: > 0 })
            throw new InvalidDataException("Dragon-treasure draw configurations do not match pinned 1/10 rules.");

        static DragonTreasureWeightedEntry[] ParsePool(JsonElement array, int expectedCount, int expectedTotal)
        {
            var rows = array.EnumerateArray().Select(row => new DragonTreasureWeightedEntry(
                row.GetProperty("index").GetInt32(),
                row.GetProperty("rewardType").GetUInt32(),
                row.GetProperty("definitionId").GetUInt32(),
                row.GetProperty("quantity").GetUInt64(),
                row.GetProperty("weight").GetInt32())).ToArray();
            if (rows.Length != expectedCount ||
                rows.Where((r, i) => r.Index != i + 1 || r.Weight <= 0 || r.Quantity == 0 || !IsSupportedPoolReward(r.RewardType, r.DefinitionId)).Any() ||
                rows.Sum(r => r.Weight) != expectedTotal)
                throw new InvalidDataException("Dragon-treasure weighted pool failed structural or weight-sum validation.");
            return rows;
        }

        var initialSlots = ParsePool(root.GetProperty("initialSlots"), SlotCount, InitialSlotsTotalWeight);
        var replacementPool = ParsePool(root.GetProperty("replacementPool"), ReplacementCount, ReplacementTotalWeight);
        var chestPool = ParsePool(root.GetProperty("chestPool"), ChestCount, ChestTotalWeight);
        if (!initialSlots.SequenceEqual(chestPool))
            throw new InvalidDataException("Dragon-treasure initialSlots and chestPool must match Banxia ball.lua[1].");

        static DragonTreasureReward[] ParseRewardArray(JsonElement array)
        {
            var list = array.EnumerateArray().Select(r => new DragonTreasureReward
            {
                RewardType = r.GetProperty("rewardType").GetUInt32(),
                DefinitionId = r.GetProperty("definitionId").GetUInt32(),
                Quantity = r.GetProperty("quantity").GetUInt64()
            }).ToArray();
            if (list.Length == 0 || list.Any(r => r.Quantity == 0 || (r.RewardType == AncientDragonCoinRewardType ? r.DefinitionId != 0 : r.RewardType != 4 || r.DefinitionId == 0)))
                throw new InvalidDataException("Dragon-treasure static rank reward row has invalid entry.");
            return list;
        }

        var rankRewards = root.GetProperty("rankRewards").EnumerateArray().Select(row => new DragonTreasureRankTierConfig(
            row.GetProperty("definitionId").GetUInt32(),
            row.GetProperty("minimumRank").GetUInt32(),
            row.GetProperty("maximumRank").GetUInt32(),
            ParseRewardArray(row.GetProperty("normalRewards")),
            ParseRewardArray(row.GetProperty("highRewards")))).ToArray();
        ValidateRankRewardRanges(rankRewards);

        return new DragonTreasureCatalog(
            minLevel, minVip, helpTitle, helpDesc,
            anchorStartsAtMs, drawDurationMs, settlementDurationMs, cycleDurationMs,
            draws, initialSlots, replacementPool, chestPool, rankRewards);
    }

    internal static void ValidateRankRewardRanges(DragonTreasureRankTierConfig[] rankRewards)
    {
        if (rankRewards.Length != RankTierCount || rankRewards[^1].MaximumRank != 100)
            throw new InvalidDataException("Dragon-treasure 14-tier rank reward catalog must end at rank 100.");
        ulong nextRank = 1;
        for (var i = 0; i < rankRewards.Length; i++)
        {
            var tier = rankRewards[i];
            if (tier.DefinitionId != i + 1 || tier.MinimumRank != nextRank || tier.MaximumRank < tier.MinimumRank)
                throw new InvalidDataException($"Dragon-treasure rank reward tier {i + 1} must start at rank {nextRank} without a gap or overlap.");
            nextRank = (ulong)tier.MaximumRank + 1;
        }
    }

    public static bool IsSupportedPoolReward(uint rewardType, uint definitionId) =>
        rewardType == AncientDragonCoinRewardType && definitionId == 0 ||
        rewardType == 4 && definitionId is 40063 or 40368 or 40369 or 40370 or 40531;

    public DragonTreasureWindow ResolveWindow(DateTimeOffset now)
    {
        var nowMs = now.ToUnixTimeMilliseconds();
        if (nowMs <= 0)
            throw new InvalidDataException("Dragon-treasure server clock must be a positive Unix millisecond timestamp.");
        if (nowMs < AnchorStartsAtMs)
        {
            var anchorStart = checked((ulong)AnchorStartsAtMs);
            var anchorEnd = checked(anchorStart + (ulong)DrawDurationMs);
            var anchorClose = checked(anchorStart + (ulong)CycleDurationMs);
            return new DragonTreasureWindow($"{DragonTreasureWireSchema.WindowIdPrefix}20261116", anchorStart, anchorEnd, anchorClose, false, false, true);
        }
        var weekIndex = (nowMs - AnchorStartsAtMs) / CycleDurationMs;
        var startsAtMs = checked((ulong)(AnchorStartsAtMs + weekIndex * CycleDurationMs));
        var endsAtMs = checked(startsAtMs + (ulong)DrawDurationMs);
        var closesAtMs = checked(startsAtMs + (ulong)CycleDurationMs);
        var monday = DateTimeOffset.FromUnixTimeMilliseconds(checked((long)startsAtMs)).ToOffset(TimeSpan.FromHours(8));
        var windowId = string.Create(CultureInfo.InvariantCulture, $"{DragonTreasureWireSchema.WindowIdPrefix}{monday:yyyyMMdd}");
        var uNow = checked((ulong)nowMs);
        var actionOpen = uNow >= startsAtMs && uNow < endsAtMs;
        var settlementOpen = uNow >= endsAtMs && uNow < closesAtMs;
        return new DragonTreasureWindow(windowId, startsAtMs, endsAtMs, closesAtMs, actionOpen, settlementOpen, false);
    }

    public DragonTreasureSavedSlot[] CreateInitialBoard() =>
        InitialSlots.Select((entry, idx) => entry.ToSavedSlot(checked((uint)(idx + 1)))).ToArray();

    public DragonTreasureWeightedEntry PickReplacement(int sample) => PickWeighted(ReplacementPool, ReplacementTotalWeight, sample);

    public DragonTreasureWeightedEntry PickChest(int sample) => PickWeighted(ChestPool, ChestTotalWeight, sample);

    public IEnumerable<DragonTreasureDrawRule> BuildProtoDraws() => Draws.Select(d =>
    {
        var proto = new DragonTreasureDrawRule { DefinitionId = d.DefinitionId, Quantity = d.Quantity, Points = d.Points };
        proto.Costs.Add(new DragonTreasureReward { RewardType = DiamondRewardType, DefinitionId = 0, Quantity = d.DiamondCost });
        return proto;
    });

    public IEnumerable<DragonTreasureRankReward> BuildProtoRankRewards() => RankRewards.Select(r => r.ToProto());

    private static DragonTreasureWeightedEntry PickWeighted(IReadOnlyList<DragonTreasureWeightedEntry> pool, int expectedTotal, int sample)
    {
        if (sample < 0 || sample >= expectedTotal)
            throw new InvalidDataException($"Dragon-treasure weighted sample {sample} is outside [0, {expectedTotal}).");
        var cumulative = 0;
        foreach (var entry in pool)
        {
            cumulative = checked(cumulative + entry.Weight);
            if (sample < cumulative) return entry;
        }
        throw new InvalidDataException("Dragon-treasure weighted pool sample fell through cumulative bounds.");
    }
}
