using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed record FestivalOfferCost(
    [property: JsonPropertyName("rewardType")] uint RewardType,
    [property: JsonPropertyName("definitionId")] uint DefinitionId,
    [property: JsonPropertyName("quantity")] ulong Quantity);

public sealed record FestivalOfferReward(
    [property: JsonPropertyName("rewardType")] uint RewardType,
    [property: JsonPropertyName("sourceDefinitionId")] uint SourceDefinitionId,
    [property: JsonPropertyName("definitionId")] uint DefinitionId,
    [property: JsonPropertyName("wireKind")] uint WireKind,
    [property: JsonPropertyName("wireDefinitionId")] uint WireDefinitionId,
    [property: JsonPropertyName("quantity")] ulong Quantity);

public sealed record FestivalOfferRule(
    [property: JsonPropertyName("offerId")] uint OfferId,
    [property: JsonPropertyName("sourceRow")] uint SourceRow,
    [property: JsonPropertyName("personalLimit")] uint PersonalLimit,
    [property: JsonPropertyName("cost")] FestivalOfferCost Cost,
    [property: JsonPropertyName("reward")] FestivalOfferReward Reward);

public sealed record FestivalSpecialDropRule(
    [property: JsonPropertyName("sourceIndex")] uint SourceIndex,
    [property: JsonPropertyName("rewardType")] uint RewardType,
    [property: JsonPropertyName("sourceDefinitionId")] uint SourceDefinitionId,
    [property: JsonPropertyName("definitionId")] uint DefinitionId,
    [property: JsonPropertyName("quantity")] ulong Quantity,
    [property: JsonPropertyName("odds")] int Odds);

public sealed record FestivalSpecialRewardTable(
    [property: JsonPropertyName("sourceActivityId")] uint SourceActivityId,
    [property: JsonPropertyName("activityType")] uint ActivityType,
    [property: JsonPropertyName("drops")] FestivalSpecialDropRule[] Drops);

public sealed record FestivalCycleRule(
    [property: JsonPropertyName("cycleIndex")] int CycleIndex,
    [property: JsonPropertyName("sourceActivityId")] uint SourceActivityId,
    [property: JsonPropertyName("sourceFixTime")] string SourceFixTime,
    [property: JsonPropertyName("sourceDays")] uint SourceDays,
    [property: JsonPropertyName("tokenItemId")] uint TokenItemId,
    [property: JsonPropertyName("tokenName")] string TokenName,
    [property: JsonPropertyName("offers")] FestivalOfferRule[] Offers,
    [property: JsonPropertyName("specialRewards")] FestivalSpecialRewardTable[] SpecialRewards,
    [property: JsonPropertyName("deduplicatedSixBoxRows")] uint[]? DeduplicatedSixBoxRows = null)
{
    public FestivalSpecialRewardTable SpecialReward(uint activityType) =>
        SpecialRewards.Single(row => row.ActivityType == activityType);
}

public sealed record FestivalIdRemap(
    [property: JsonPropertyName("banxiaId")] uint BanxiaId,
    [property: JsonPropertyName("huanghunId")] uint HuanghunId,
    [property: JsonPropertyName("reason")] string Reason);

public sealed record FestivalWindow(
    uint WindowId,
    long WeekIndex,
    int CycleIndex,
    ulong StartsAtMs,
    ulong EndsAtMs,
    FestivalCycleRule Cycle);

public sealed class FestivalActivityCatalog
{
    public const string Version = "FE-personal-local-v1";
    public const string SourceSha256 = "57D5F4A52BE517D0C32F3E8E8D8B80FBF66D5E13ABC5B55E753F0F217A0EE500";
    public const uint DefinitionId = 12;
    public const ulong ActivityId = 8000000000000012UL;
    public const long AnchorAtMs = 1794758400000L; // 2026-11-16T00:00:00+08:00 (Monday)
    public const long WindowDurationMs = 604800000L; // 7 * 86400 * 1000

    private static readonly Lazy<FestivalActivityCatalog> Instance = new(Load);
    public static FestivalActivityCatalog Shared => Instance.Value;

    public IReadOnlyList<FestivalCycleRule> Cycles { get; }
    public IReadOnlyList<FestivalIdRemap> IdRemaps { get; }
    public IReadOnlyDictionary<uint, uint> ColoredNormalStages { get; }
    public IReadOnlyDictionary<uint, uint> ColoredEliteStages { get; }
    public string BanxiaActivityLuaSha256 { get; }
    public string BanxiaDupCheckPointLuaSha256 { get; }

    private FestivalActivityCatalog(
        FestivalCycleRule[] cycles,
        FestivalIdRemap[] idRemaps,
        Dictionary<uint, uint> coloredNormalStages,
        Dictionary<uint, uint> coloredEliteStages,
        string activityLuaSha,
        string checkpointLuaSha)
    {
        Cycles = cycles;
        IdRemaps = idRemaps;
        ColoredNormalStages = coloredNormalStages;
        ColoredEliteStages = coloredEliteStages;
        BanxiaActivityLuaSha256 = activityLuaSha;
        BanxiaDupCheckPointLuaSha256 = checkpointLuaSha;
    }

    public FestivalWindow ActiveWindow(DateTimeOffset now)
    {
        var nowMs = now.ToUnixTimeMilliseconds();
        var deltaMs = checked(nowMs - AnchorAtMs);
        var weekIndex = deltaMs >= 0
            ? deltaMs / WindowDurationMs
            : -((-deltaMs + WindowDurationMs - 1) / WindowDurationMs);
        var startMs = checked(AnchorAtMs + weekIndex * WindowDurationMs);
        var endMs = checked(startMs + WindowDurationMs);
        if (startMs <= 0 || endMs <= startMs)
            throw new InvalidDataException("Festival exchange window bounds must be strictly positive.");
        var startLocal = DateTimeOffset.FromUnixTimeMilliseconds(startMs).ToOffset(TimeSpan.FromHours(8));
        if (startLocal.DayOfWeek != DayOfWeek.Monday || startLocal.TimeOfDay != TimeSpan.Zero)
            throw new InvalidDataException("Festival exchange window start is not aligned to UTC+8 Monday 00:00.");
        var windowId = checked((uint)(startLocal.Year * 10000 + startLocal.Month * 100 + startLocal.Day));
        var cycleIndex = (int)(((weekIndex % 3) + 3) % 3);
        return new FestivalWindow(windowId, weekIndex, cycleIndex, checked((ulong)startMs), checked((ulong)endMs), Cycles[cycleIndex]);
    }

    public uint StageColor(uint stageType, uint stageId, uint stageQuality)
    {
        uint expected;
        if (stageType == 2 && EliteChapterExtension.IsStage(stageId))
        {
            expected = stageId % 100 == 4 ? 4u : 2u;
        }
        else
        {
            var map = stageType switch
            {
                1 => ColoredNormalStages,
                2 => ColoredEliteStages,
                _ => throw new InvalidDataException($"Unsupported festival stage type {stageType}.")
            };
            expected = map.TryGetValue(stageId, out var color) ? color : 1u;
        }
        if (stageQuality != expected)
            throw new InvalidDataException($"Stage {stageId} quality {stageQuality} disagrees with pinned Banxia checkpoint Color {expected}.");
        return expected;
    }

    private static FestivalActivityCatalog Load()
    {
        using var stream = typeof(FestivalActivityCatalog).Assembly.GetManifestResourceStream("FestivalActivity.source.json")
            ?? throw new InvalidDataException("Embedded FestivalActivity.source.json is missing.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != SourceSha256)
            throw new InvalidDataException("Embedded FestivalActivity.source.json SHA256 differs from pinned FE-personal-local-v1 source.");

        var doc = JsonSerializer.Deserialize<SourceDocument>(bytes)
            ?? throw new InvalidDataException("Embedded FestivalActivity.source.json deserialized to null.");
        var expectedAnchor = new DateTimeOffset(2026, 11, 16, 0, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
        if (doc.SchemaVersion != 1 || doc.RuleVersion != Version || doc.DefinitionId != DefinitionId ||
            doc.ActivityId != ActivityId || doc.AnchorAtMs != AnchorAtMs || doc.AnchorAtMs != expectedAnchor ||
            doc.WindowDurationMs != WindowDurationMs || doc.Cycles is not { Length: 3 } || doc.IdRemaps is not { Length: 3 } ||
            doc.SourcePins is null || doc.ColoredStages?.Normal is null || doc.ColoredStages.Elite is null)
            throw new InvalidDataException("FestivalActivity.source.json header or cycle count is invalid.");

        if (!doc.IdRemaps.Select(r => (r.BanxiaId, r.HuanghunId)).SequenceEqual([(40680u, 40697u), (40685u, 40718u), (40687u, 60040687u)]))
            throw new InvalidDataException("FestivalActivity.source.json ID remaps differ from mandatory Banxia->Huanghun rules.");

        var forbiddenItems = new HashSet<uint> { 40566, 40282, 40203, 40278, 40393, 100023, 100025, 100026, 100028, 100029, 42288 };
        (int Index, uint ActivityId, uint TokenId, int OfferCount)[] expectedCycles =
        [
            (0, 403087u, 40269u, 47),
            (1, 403047u, 40275u, 46),
            (2, 403393u, 64081u, 45)
        ];

        var seenOfferIds = new HashSet<uint>();
        for (var i = 0; i < 3; i++)
        {
            var cycle = doc.Cycles[i];
            var exp = expectedCycles[i];
            if (cycle.CycleIndex != exp.Index || cycle.SourceActivityId != exp.ActivityId || cycle.TokenItemId != exp.TokenId ||
                cycle.Offers is null || cycle.Offers.Length != exp.OfferCount || cycle.SpecialRewards is not { Length: 4 })
                throw new InvalidDataException($"Festival cycle {i} metadata or offer count differs from FE-personal-local-v1.");

            if (i == 2)
            {
                var expectedDedup = new uint[] { 1, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58 };
                if (cycle.DeduplicatedSixBoxRows is null || !cycle.DeduplicatedSixBoxRows.SequenceEqual(expectedDedup) ||
                    !cycle.Offers.Select(o => o.SourceRow).SequenceEqual(Enumerable.Range(2, 45).Select(x => (uint)x)))
                    throw new InvalidDataException("Festival cycle 2 (403393) rows do not match exact 2..46 SixBox deduplication.");
            }
            else if (!cycle.Offers.Select(o => o.SourceRow).SequenceEqual(Enumerable.Range(1, exp.OfferCount).Select(x => (uint)x)))
            {
                throw new InvalidDataException($"Festival cycle {i} source rows are not contiguous 1..{exp.OfferCount}.");
            }

            foreach (var offer in cycle.Offers)
            {
                if (offer.OfferId != checked(cycle.SourceActivityId * 100u + offer.SourceRow) || !seenOfferIds.Add(offer.OfferId) ||
                    offer.PersonalLimit == 0 || offer.Cost is null || offer.Reward is null ||
                    offer.Cost.RewardType != 4 || offer.Cost.DefinitionId != cycle.TokenItemId || offer.Cost.Quantity == 0 ||
                    forbiddenItems.Contains(offer.Cost.DefinitionId) || forbiddenItems.Contains(offer.Reward.DefinitionId) ||
                    offer.Reward.Quantity == 0 || offer.Reward.WireDefinitionId == 0)
                    throw new InvalidDataException($"Festival offer {offer.OfferId} violates personal-exchange or wire invariants.");

                if (offer.Reward.RewardType == 52)
                {
                    if (offer.Reward.SourceDefinitionId != 50001 || offer.Reward.DefinitionId != 0 ||
                        offer.Reward.WireKind != 2 || offer.Reward.WireDefinitionId != 2 || offer.Reward.Quantity != 1_000_000UL)
                        throw new InvalidDataException($"Festival soul-coin offer {offer.OfferId} violates ValueSaleQuantityModal wire contract.");
                }
                else if (offer.Reward.RewardType == 4)
                {
                    if (offer.Reward.DefinitionId == 0 || offer.Reward.WireKind != 1 || offer.Reward.WireDefinitionId != offer.Reward.DefinitionId ||
                        offer.Reward.DefinitionId is 40680 or 40685 or 40687)
                        throw new InvalidDataException($"Festival item offer {offer.OfferId} carries unmapped or invalid item ID.");
                }
                else
                {
                    throw new InvalidDataException($"Festival offer {offer.OfferId} uses unsupported reward type {offer.Reward.RewardType}.");
                }
            }

            if (!cycle.SpecialRewards.Select(s => s.ActivityType).SequenceEqual([2000u, 2001u, 2002u, 2003u]))
                throw new InvalidDataException($"Festival cycle {i} lacks exact 2000..2003 special reward tables.");
            foreach (var sr in cycle.SpecialRewards)
            {
                if (sr.SourceActivityId == 0 || sr.Drops is not { Length: 2 } ||
                    !sr.Drops.Select(d => d.SourceIndex).SequenceEqual([1u, 2u]) ||
                    sr.Drops.Any(d => d.RewardType != 4 || d.DefinitionId == 0 || d.Quantity != 1 || d.Odds is <= 0 or > 10000 || forbiddenItems.Contains(d.DefinitionId)))
                    throw new InvalidDataException($"Festival special reward {sr.SourceActivityId} has invalid drop entries.");
            }
        }

        var normalMap = doc.ColoredStages.Normal.ToDictionary(
            kv => uint.Parse(kv.Key, CultureInfo.InvariantCulture),
            kv => kv.Value > 1 ? kv.Value : throw new InvalidDataException("Colored normal stage must have Color > 1."));
        var eliteMap = doc.ColoredStages.Elite.ToDictionary(
            kv => uint.Parse(kv.Key, CultureInfo.InvariantCulture),
            kv => kv.Value > 1 ? kv.Value : throw new InvalidDataException("Colored elite stage must have Color > 1."));
        if (normalMap.Count != 795 || eliteMap.Count != 336)
            throw new InvalidDataException("Pinned colored stage counts differ from Banxia dup_check_point.lua.");

        return new FestivalActivityCatalog(
            doc.Cycles,
            doc.IdRemaps,
            normalMap,
            eliteMap,
            doc.SourcePins.BanxiaActivityLuaSha256,
            doc.SourcePins.BanxiaDupCheckPointLuaSha256);
    }

    private sealed record SourcePinsDocument(
        [property: JsonPropertyName("banxiaActivityLuaSha256")] string BanxiaActivityLuaSha256,
        [property: JsonPropertyName("banxiaDupCheckPointLuaSha256")] string BanxiaDupCheckPointLuaSha256);

    private sealed record ColoredStagesDocument(
        [property: JsonPropertyName("normal")] Dictionary<string, uint> Normal,
        [property: JsonPropertyName("elite")] Dictionary<string, uint> Elite);

    private sealed record SourceDocument(
        [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
        [property: JsonPropertyName("ruleVersion")] string RuleVersion,
        [property: JsonPropertyName("definitionId")] uint DefinitionId,
        [property: JsonPropertyName("activityId")] ulong ActivityId,
        [property: JsonPropertyName("anchorAtMs")] long AnchorAtMs,
        [property: JsonPropertyName("windowDurationMs")] long WindowDurationMs,
        [property: JsonPropertyName("sourcePins")] SourcePinsDocument SourcePins,
        [property: JsonPropertyName("idRemaps")] FestivalIdRemap[] IdRemaps,
        [property: JsonPropertyName("cycles")] FestivalCycleRule[] Cycles,
        [property: JsonPropertyName("coloredStages")] ColoredStagesDocument ColoredStages);
}
