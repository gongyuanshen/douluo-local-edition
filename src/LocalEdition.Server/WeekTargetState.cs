using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed class WeekTargetAccountState
{
    public string Version { get; set; } = WeekTargetCatalog.Version;
    public Dictionary<uint, uint> ClaimedBoxMasksByWindow { get; set; } = [];
    public List<uint> SettledMailWindows { get; set; } = [];

    public uint GetClaimedMask(uint windowId) =>
        ClaimedBoxMasksByWindow.TryGetValue(windowId, out var mask) ? mask : 0u;
}

public sealed record WeekTargetFrozenRow(
    uint Rank,
    uint ZoneId,
    ulong PlayerId,
    string PlayerName,
    uint PlayerLevel,
    uint VipLevel,
    uint Color,
    uint AvatarId,
    uint AvatarFrameId,
    uint ModelId,
    uint ArtifactId,
    string ArtifactName,
    ulong Score,
    ulong CombatPower);

public sealed record WeekTargetFrozenAward(
    ulong RoleAccountId,
    uint ZoneId,
    uint Rank,
    ulong MailId,
    byte[] MailBytes);

public sealed class WeekTargetFrozenWindow
{
    public required string RuleVersion { get; set; }
    public required string SourceSha256 { get; set; }
    public required string PolicyVersion { get; set; }
    public required WeekTargetScope Scope { get; set; }
    public required uint WindowId { get; set; }
    public required uint TypeId { get; set; }
    public required ulong StartsAtMs { get; set; }
    public required ulong EndsAtMs { get; set; }
    public required long FrozenAtMs { get; set; }
    public required WeekTargetFrozenRow[] Rows { get; set; }
    public required WeekTargetFrozenAward[] Awards { get; set; }
    public required string SnapshotSha256 { get; set; }
}

public sealed class WeekTargetWorldState
{
    public required string Version { get; set; }
    public required string SourceSha256 { get; set; }
    public required uint TrackedWindowId { get; set; }
    public required uint TrackedTypeId { get; set; }
    public required ulong TrackedStartsAtMs { get; set; }
    public required ulong TrackedEndsAtMs { get; set; }
    public required long LastObservedAtMs { get; set; }
    public required Dictionary<uint, WeekTargetFrozenWindow> SettledWindows { get; set; }
}

public sealed class WeekTargetCrossState
{
    public required string Version { get; set; }
    public required string SourceSha256 { get; set; }
    public required string PolicyVersion { get; set; }
    public required uint TrackedWindowId { get; set; }
    public required uint TrackedTypeId { get; set; }
    public required ulong TrackedStartsAtMs { get; set; }
    public required ulong TrackedEndsAtMs { get; set; }
    public required long LastObservedAtMs { get; set; }
    public required Dictionary<uint, WeekTargetFrozenWindow> SettledWindows { get; set; }
}

public sealed record WeekTargetBoxClaimFact(
    uint WindowId,
    uint TypeId,
    uint BoxId,
    ulong Threshold,
    ulong Score,
    uint ClaimedMaskBefore,
    uint ClaimedMaskAfter);

public sealed partial class OperationRecord
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WeekTargetRuleVersion { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WeekTargetSourceSha256 { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WeekTargetBoxClaimFact? WeekTargetBoxClaim { get; set; }
}
