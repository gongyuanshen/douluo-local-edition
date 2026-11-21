using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed class LuckyDrawCatalog
{
    public const string Version = "LD-personal-local-v1";
    public const string SupplyVersion = "lucky-draw-supply-local-v1";
    public const string SourceSha256 = "BA71B56CB5817F8BF5603B24DA5C232363F073395741734F9DAE051159CC9CC6";
    public const string Feature = "lucky-draw";
    public const string ActivityKey = "lucky_draw";
    public const uint DefinitionId = 1060;
    public const ulong ActivityId = 8000000000001060UL;
    public const uint MinimumLevel = 14;
    public const uint MinimumVip = 0;
    public const uint LuckyTicketItemId = 40304;
    public const uint HolidayBoxItemId = 40305;
    public const uint SupremeKeyItemId = 40716;
    public const long AnchorStartsAtMs = 1_794_585_600_000L; // 2026-11-14T00:00:00+08:00 (Saturday)
    public const long CycleDurationMs = 604_800_000L;        // 7 days
    public const long OpenDurationMs = 172_800_000L;         // 48 hours (Saturday 00:00+08 .. Monday 00:00+08)
    public const int StageDropWeight = 2500;
    public const int StageDropTotalWeight = 10000;

    private static readonly Lazy<LuckyDrawCatalog> Instance = new(() => new());
    public static LuckyDrawCatalog Shared => Instance.Value;

    public string Title { get; }
    public IReadOnlyList<int> Pages { get; }
    public IReadOnlyList<SupplyItemRule> ShopSupply { get; }
    public IReadOnlyList<TierRule> Tiers { get; }
    private readonly Dictionary<string, TierRule> _tiersById;

    private LuckyDrawCatalog()
    {
        using var stream = typeof(LuckyDrawCatalog).Assembly.GetManifestResourceStream("LuckyDraw.source.json")
            ?? throw new InvalidDataException("LuckyDraw source rules resource is missing.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        var bytes = copy.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != SourceSha256)
            throw new InvalidDataException("LuckyDraw source rules SHA256 changed.");

        var source = JsonSerializer.Deserialize<SourceDocument>(bytes, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        }) ?? throw new InvalidDataException("LuckyDraw source rules JSON is null.");

        if (source.RuleVersion != Version ||
            source.SupplyRuleVersion != SupplyVersion ||
            source.ActivityKey != ActivityKey ||
            source.Feature != Feature ||
            string.IsNullOrWhiteSpace(source.Title) ||
            source.DefinitionId != DefinitionId ||
            source.ActivityId != ActivityId ||
            source.MinimumLevel != MinimumLevel ||
            source.MinimumVip != MinimumVip ||
            !source.Pages.SequenceEqual([1060, 1061, 1062]))
            throw new InvalidDataException("LuckyDraw header identity differs from the approved LD-personal-local-v1 contract.");

        var schedule = source.Schedule;
        var anchorParsed = DateTimeOffset.Parse(schedule.AnchorStartsAtIso, CultureInfo.InvariantCulture);
        if (schedule.AnchorStartsAtMs != AnchorStartsAtMs ||
            anchorParsed.ToUnixTimeMilliseconds() != AnchorStartsAtMs ||
            anchorParsed.Offset != TimeSpan.FromHours(8) ||
            anchorParsed.DayOfWeek != DayOfWeek.Saturday ||
            anchorParsed.TimeOfDay != TimeSpan.Zero ||
            schedule.CycleDurationMs != CycleDurationMs ||
            schedule.OpenDurationMs != OpenDurationMs ||
            schedule.UtcOffsetHours != 8 ||
            !schedule.PersistUnusedTicketsAcrossWindows)
            throw new InvalidDataException("LuckyDraw schedule anchor or duration differs from Saturday 00:00+08 to Monday 00:00+08.");

        var drop = source.StageDrop;
        if (drop.BoxItemId != HolidayBoxItemId ||
            drop.DropQuantity != 1 ||
            drop.DropWeight != StageDropWeight ||
            drop.TotalWeight != StageDropTotalWeight ||
            !drop.EligibleStageTypes.SequenceEqual([1u, 2u]) ||
            drop.MinimumStageQuality != 2)
            throw new InvalidDataException("LuckyDraw stage-drop rule differs from approved 40305 25% Color>1 contract.");

        if (source.ShopSupply.Length != 2 ||
            source.ShopSupply[0] is not { OfferId: 63040304, ItemId: LuckyTicketItemId, DiamondPrice: 100, DailyLimit: 99, MinimumLevel: MinimumLevel, SortWeight: LuckyTicketItemId } ||
            source.ShopSupply[1] is not { OfferId: 63040716, ItemId: SupremeKeyItemId, DiamondPrice: 300, DailyLimit: 99, MinimumLevel: MinimumLevel, SortWeight: SupremeKeyItemId })
            throw new InvalidDataException("LuckyDraw shop supply rows differ from approved 40304@100 / 40716@300 contract.");

        if (source.Tiers.Length != 2 ||
            source.Tiers[0].Id != "weekend_lucky" || source.Tiers[0].ChestStyle != "lucky" ||
            source.Tiers[0].Cost is not { RewardType: 4, DefinitionId: LuckyTicketItemId, Quantity: 1 } ||
            source.Tiers[1].Id != "supreme_key" || source.Tiers[1].ChestStyle != "supreme" ||
            source.Tiers[1].Cost is not { RewardType: 4, DefinitionId: SupremeKeyItemId, Quantity: 1 })
            throw new InvalidDataException("LuckyDraw tier definitions differ from weekend_lucky / supreme_key contract.");

        var tiers = new List<TierRule>(source.Tiers.Length);
        foreach (var tier in source.Tiers)
        {
            if (string.IsNullOrWhiteSpace(tier.Name) || tier.TotalWeight != 10000 || tier.Pool.Length == 0)
                throw new InvalidDataException($"LuckyDraw tier {tier.Id} has invalid weight header.");
            var weightSum = 0;
            var featuredWeight = 0;
            var slots = new List<PoolSlotRule>(tier.Pool.Length);
            for (var index = 0; index < tier.Pool.Length; index++)
            {
                var entry = tier.Pool[index];
                if (entry.SlotIndex != index || entry.Weight <= 0 || entry.Reward.RewardType != 4 ||
                    entry.Reward.DefinitionId == 0 || entry.Reward.Quantity == 0)
                    throw new InvalidDataException($"LuckyDraw tier {tier.Id} slot {index} is invalid.");
                var lower = weightSum;
                weightSum = checked(weightSum + entry.Weight);
                if (entry.Featured) featuredWeight = checked(featuredWeight + entry.Weight);
                slots.Add(new PoolSlotRule(entry.SlotIndex, entry.Featured, entry.Weight, lower, weightSum,
                    new RewardSpec(entry.Reward.RewardType, entry.Reward.DefinitionId, entry.Reward.Quantity)));
            }
            if (weightSum != 10000 || featuredWeight != 1000)
                throw new InvalidDataException($"LuckyDraw tier {tier.Id} weights must sum to 10000 (1000 featured + 9000 normal).");
            tiers.Add(new TierRule(tier.Id, tier.Name, tier.ChestStyle,
                new RewardSpec(tier.Cost.RewardType, tier.Cost.DefinitionId, tier.Cost.Quantity),
                tier.TotalWeight, slots.AsReadOnly()));
        }

        Title = source.Title;
        Pages = Array.AsReadOnly(source.Pages.ToArray());
        ShopSupply = Array.AsReadOnly(source.ShopSupply.Select(row =>
            new SupplyItemRule(row.OfferId, row.ItemId, row.DiamondPrice, row.DailyLimit, row.MinimumLevel, row.SortWeight)).ToArray());
        Tiers = tiers.AsReadOnly();
        _tiersById = tiers.ToDictionary(row => row.Id, StringComparer.Ordinal);
    }

    public bool TryGetTier(string tierId, out TierRule tier) => _tiersById.TryGetValue(tierId ?? "", out tier!);

    public TierRule RequireTier(string tierId) =>
        _tiersById.TryGetValue(tierId, out var tier)
            ? tier
            : throw new InvalidDataException($"Unknown LuckyDraw tier '{tierId}'.");

    public PoolSlotRule SelectSlot(string tierId, int roll)
    {
        var tier = RequireTier(tierId);
        if (roll < 0 || roll >= tier.TotalWeight)
            throw new InvalidDataException($"LuckyDraw roll {roll} is outside [0, {tier.TotalWeight}).");
        return tier.Pool.Single(slot => roll >= slot.LowerWeight && roll < slot.UpperWeight);
    }

    public LuckyDrawWindowEvaluation EvaluateWindow(DateTimeOffset timestamp) => EvaluateWindow(timestamp.ToUnixTimeMilliseconds());

    public LuckyDrawWindowEvaluation EvaluateWindow(long atMs)
    {
        var delta = checked(atMs - AnchorStartsAtMs);
        var cycleIndex = delta >= 0 ? delta / CycleDurationMs : (delta - (CycleDurationMs - 1)) / CycleDurationMs;
        var startsAtMs = checked(AnchorStartsAtMs + cycleIndex * CycleDurationMs);
        var endsAtMs = checked(startsAtMs + OpenDurationMs);
        if (atMs >= startsAtMs && atMs < endsAtMs)
        {
            var saturdayUtc8 = DateTimeOffset.FromUnixTimeMilliseconds(startsAtMs).ToOffset(TimeSpan.FromHours(8));
            if (saturdayUtc8.DayOfWeek != DayOfWeek.Saturday || saturdayUtc8.TimeOfDay != TimeSpan.Zero)
                throw new InvalidDataException("Computed LuckyDraw window start is not Saturday 00:00:00+08:00.");
            var windowId = checked((uint)(saturdayUtc8.Year * 10000 + saturdayUtc8.Month * 100 + saturdayUtc8.Day));
            return new LuckyDrawWindowEvaluation(true, windowId, startsAtMs, endsAtMs);
        }
        var nextStartsAtMs = checked(startsAtMs + CycleDurationMs);
        var nextEndsAtMs = checked(nextStartsAtMs + OpenDurationMs);
        return new LuckyDrawWindowEvaluation(false, 0, nextStartsAtMs, nextEndsAtMs);
    }

    public static bool IsEligibleStageDrop(uint stageType, uint stageQuality) =>
        stageType is 1 or 2 && stageQuality >= 2;

    public sealed record RewardSpec(uint RewardType, uint DefinitionId, ulong Quantity)
    {
        public ResourceRewardSummary ToSummary(ulong multiplier = 1) => new()
        {
            RewardType = RewardType,
            DefinitionId = DefinitionId,
            Quantity = checked(Quantity * multiplier)
        };
    }

    public sealed record PoolSlotRule(
        int SlotIndex,
        bool Featured,
        int Weight,
        int LowerWeight,
        int UpperWeight,
        RewardSpec Reward);

    public sealed record TierRule(
        string Id,
        string Name,
        string ChestStyle,
        RewardSpec Cost,
        int TotalWeight,
        IReadOnlyList<PoolSlotRule> Pool);

    public sealed record SupplyItemRule(
        uint OfferId,
        uint ItemId,
        ulong DiamondPrice,
        uint DailyLimit,
        uint MinimumLevel,
        uint SortWeight);

    private sealed record SourceDocument(
        string RuleVersion,
        string SupplyRuleVersion,
        string ActivityKey,
        string Feature,
        string Title,
        uint DefinitionId,
        ulong ActivityId,
        uint MinimumLevel,
        uint MinimumVip,
        int[] Pages,
        ScheduleSource Schedule,
        StageDropSource StageDrop,
        SupplySource[] ShopSupply,
        TierSource[] Tiers);

    private sealed record ScheduleSource(
        string AnchorStartsAtIso,
        long AnchorStartsAtMs,
        long CycleDurationMs,
        long OpenDurationMs,
        int UtcOffsetHours,
        bool PersistUnusedTicketsAcrossWindows);

    private sealed record StageDropSource(
        uint BoxItemId,
        ulong DropQuantity,
        int DropWeight,
        int TotalWeight,
        uint[] EligibleStageTypes,
        uint MinimumStageQuality);

    private sealed record SupplySource(
        uint OfferId,
        uint ItemId,
        ulong DiamondPrice,
        uint DailyLimit,
        uint MinimumLevel,
        uint SortWeight);

    private sealed record RewardSource(uint RewardType, uint DefinitionId, ulong Quantity);

    private sealed record PoolEntrySource(int SlotIndex, bool Featured, int Weight, RewardSource Reward);

    private sealed record TierSource(string Id, string Name, string ChestStyle, RewardSource Cost, int TotalWeight, PoolEntrySource[] Pool);
}
