using System.Text.Json.Serialization;
using DLHH.Protocol.DragonTreasure.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed record DragonTreasureSavedSlot(uint Position, uint RewardType, uint DefinitionId, ulong Quantity)
{
    public DragonTreasureReward ToProtoReward() => new() { RewardType = RewardType, DefinitionId = DefinitionId, Quantity = Quantity };
    public DragonTreasureSlot ToProtoSlot() => new() { Position = Position, Reward = ToProtoReward() };
    public ResourceRewardSummary ToSummary() => new() { RewardType = RewardType, DefinitionId = DefinitionId, Quantity = Quantity };
}

public sealed class DragonTreasureWindowState
{
    public required string WindowId { get; set; }
    public required ulong StartsAtMs { get; set; }
    public required ulong EndsAtMs { get; set; }
    public required ulong ClosesAtMs { get; set; }
    public required ulong Points { get; set; }
    public required ulong DrawCount { get; set; }
    public required bool ChestReady { get; set; }
    public required bool Viewed { get; set; }
    public required DragonTreasureSavedSlot[] Slots { get; set; }
    public required long OpenedAtMs { get; set; }
    public required long LastUpdatedAtMs { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? PointsReachedAtMs { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NormalRankClaimed { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HighRankClaimed { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? RankClaimAtMs { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HighRankEntered { get; set; }
}

public sealed record DragonTreasureArchivedWindow(
    string WindowId,
    ulong StartsAtMs,
    ulong EndsAtMs,
    ulong ClosesAtMs,
    ulong Points,
    ulong DrawCount,
    bool ForfeitedPendingChest,
    bool Viewed,
    DragonTreasureSavedSlot[] FinalSlots,
    long OpenedAtMs,
    long LastUpdatedAtMs,
    long ArchivedAtMs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? PointsReachedAtMs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool NormalRankClaimed = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool HighRankClaimed = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? RankClaimAtMs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool HighRankEntered = false);

public sealed class DragonTreasureAccountState
{
    public required string RuleVersion { get; set; }
    public required string SourceSha256 { get; set; }
    public required ulong Sequence { get; set; }
    public required long LastAcceptedAtMs { get; set; }
    public required DragonTreasureWindowState Current { get; set; }
    public required DragonTreasureArchivedWindow[] ArchivedWindows { get; set; }
}

public sealed record DragonTreasureRngSample(string Kind, int Step, int UpperBound, int Value);

public sealed class DragonTreasureReceipt
{
    public required string Version { get; set; }
    public required string SourceSha256 { get; set; }
    public required ulong AccountId { get; set; }
    public required long CommittedAtMs { get; set; }
    public required string WindowId { get; set; }
    public required ulong DiamondCost { get; set; }
    public required byte[] Request { get; set; }
    public required byte[] Response { get; set; }
    public required byte[] BeforeAccount { get; set; }
    public required byte[] AfterAccount { get; set; }
    public required DragonTreasureRngSample[] Samples { get; set; }
    public required int BeforeReceiptCount { get; set; }
    public required string BeforeReceiptSha256 { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RankRuleVersion { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReturnedNormalRankClaimable { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReturnedHighRankClaimable { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HighRankEntryAllowed { get; set; }
}

public sealed class DragonTreasureRankClaimReceipt
{
    public required string Version { get; set; }
    public required string SourceSha256 { get; set; }
    public required ulong AccountId { get; set; }
    public required uint ZoneId { get; set; }
    public required long CommittedAtMs { get; set; }
    public required string WindowId { get; set; }
    public required string FrozenWindowSha256 { get; set; }
    public required uint NormalRank { get; set; }
    public required uint HighRank { get; set; }
    public required byte[] Request { get; set; }
    public required byte[] Response { get; set; }
    public required byte[] BeforeAccount { get; set; }
    public required byte[] AfterAccount { get; set; }
    public required int BeforeReceiptCount { get; set; }
    public required string BeforeReceiptSha256 { get; set; }
}
