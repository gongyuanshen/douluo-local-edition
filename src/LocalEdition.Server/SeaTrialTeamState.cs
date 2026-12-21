using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed class CrossSeaTrialTeamState
{
    public required string Version { get; set; }
    public required long ActivatedAtMs { get; set; }
    public long ObservedAtMs { get; set; }
    public ulong NextRoomId { get; set; } = 1;
    public ulong NextInvitationSeq { get; set; } = 1;
    public ulong Sequence { get; set; }
    public Dictionary<string, CrossSeaTrialTeamRoom> Rooms { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, CrossSeaTrialTeamInvitation> Invitations { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, CrossSeaTrialTeamBattleRecord> Battles { get; set; } = new(StringComparer.Ordinal);
}

public sealed class CrossSeaTrialTeamMember
{
    public required ulong PlayerId { get; set; }
    public required uint ZoneId { get; set; }
    public required long JoinedAtMs { get; set; }
}

public sealed class CrossSeaTrialTeamRoom
{
    public required ulong RoomId { get; set; }
    public required uint StageId { get; set; }
    public required ulong LeaderPlayerId { get; set; }
    public required uint LeaderZoneId { get; set; }
    public required ulong Version { get; set; }
    public required string Status { get; set; } // "ready" | "settled"
    public required long CreatedAtMs { get; set; }
    public required long ExpiresAtMs { get; set; }
    public required uint[] Chosen { get; set; }
    public List<CrossSeaTrialTeamMember> Members { get; set; } = [];
    public List<ulong> ClaimedPlayerIds { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BattleOperationKey { get; set; }
}

public sealed class CrossSeaTrialTeamInvitation
{
    public required string InvitationId { get; set; }
    public required ulong RoomId { get; set; }
    public required uint StageId { get; set; }
    public required ulong SenderPlayerId { get; set; }
    public required uint SenderZoneId { get; set; }
    public required ulong TargetPlayerId { get; set; }
    public required uint TargetZoneId { get; set; }
    public required long CreatedAtMs { get; set; }
    public required long ExpiresAtMs { get; set; }
}

public sealed record SeaTrialTeamActorOwner(
    ulong PlayerId,
    uint ZoneId,
    uint SourceIndex,
    uint Position,
    ulong HeroInstanceId);

public sealed record SeaTrialTeamParticipantSettlement(
    ulong PlayerId,
    uint ZoneId,
    bool OnlineAtSettlement,
    uint PassedStarMaskBefore,
    uint PassedStarMaskAfter,
    uint BattleStarMask,
    ulong StaminaBefore,
    ulong StaminaAfter,
    ulong ExperienceGranted,
    byte[] BattleResultBytes,
    string HomeOperationKey);

public sealed record CrossSeaTrialTeamBattleRecord(
    string CrossOperationKey,
    ulong CrossSequence,
    ulong RoomId,
    uint StageId,
    ulong BattleId,
    long CommittedAtMs,
    ulong LeaderPlayerId,
    uint LeaderZoneId,
    bool Won,
    uint PassedStarMask,
    SeaTrialTeamActorOwner[] Owners,
    byte[] FrozenScriptBytes,
    Dictionary<ulong, SeaTrialTeamParticipantSettlement> Participants);

public sealed record SeaTrialTeamHomeSettlementReceipt(
    ulong CrossSequence,
    string CrossOperationKey,
    string CrossOperationSha256,
    ulong RoomId,
    uint StageId,
    ulong BattleId,
    long CommittedAtMs,
    bool Won,
    uint PassedStarMask,
    uint PassedStarMaskBefore,
    uint PassedStarMaskAfter,
    bool OnlineAtSettlement,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] byte[]? Request = null);
