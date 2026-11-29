using System.Text.Json.Serialization;
using DLHH.Protocol.Community.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed record CrossGroupDupActivation(
    string Version,
    string BeforeSaveSha256,
    long AtMs,
    int BeforeAuditCount,
    string BeforeAuditSha256,
    string CrossStoreIdentity);

public sealed record CrossDragonLegendActivation(
    string Version,
    string BeforeSaveSha256,
    long AtMs,
    int BeforeAuditCount,
    string BeforeAuditSha256,
    string CrossStoreIdentity);

public sealed record CrossFieldFightActivation(
    string Version,
    string SourceSha256,
    string BeforeSaveSha256,
    long AtMs,
    int BeforeAuditCount,
    string BeforeAuditSha256,
    string CrossStoreIdentity);

// ============================================================================
// F16: Cross-Server GroupDup (GD-cross-team-local-v1)
// ============================================================================

public sealed class CrossGroupDupState
{
    public required string Version { get; set; }
    public required string SourceSha256 { get; set; }
    public required long ActivatedAtMs { get; set; }
    public required long ObservedAtMs { get; set; }
    public ulong Sequence { get; set; }
    public Dictionary<string, CrossGroupDupRoomRecord> Rooms { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, CrossGroupDupInviteRecord> Invites { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<ulong, CrossGroupDupMatchTicket> Tickets { get; set; } = [];
    public Dictionary<string, CrossGroupDupBattleRecord> Battles { get; set; } = new(StringComparer.Ordinal);
}

public sealed class CrossGroupDupRoomRecord
{
    public required ulong Leader { get; init; }
    public required uint LeaderZoneId { get; init; }
    public required uint Stage { get; init; }
    public required long ExpiresAtMs { get; init; }
    public ulong Member { get; set; }
    public uint MemberZoneId { get; set; }
    public uint[] Chosen { get; set; } = [];
    public string? BattleOperation { get; set; }
    public HashSet<ulong> Acknowledged { get; set; } = [];
}

public sealed record CrossGroupDupInviteRecord(
    string RoomId,
    ulong Sender,
    uint SenderZoneId,
    ulong Target,
    uint TargetZoneId,
    long CreatedAtMs);

public sealed record CrossGroupDupMatchTicket(
    ulong CrossPlayerId,
    uint ZoneId,
    uint StageId,
    string TicketId,
    long CreatedAtMs,
    long ExpiresAtMs,
    ulong CombatPower);

public sealed record CrossGroupDupBattleRecord(
    string CrossOperationKey,
    ulong CrossSequence,
    string RoomId,
    uint StageId,
    long AtMs,
    ulong Leader,
    uint LeaderZoneId,
    ulong Member,
    uint MemberZoneId,
    byte[] BattleBytes,
    Dictionary<ulong, GroupDupPersonalReceipt> Participants,
    Dictionary<ulong, string> HomeMirrorKeys);

public sealed record GroupDupCrossSettlementReceipt(
    ulong HomeSequence,
    ulong CrossSequence,
    string CrossOperationKey,
    long AtMs,
    uint StageId,
    bool Won,
    string BeforeDomainSha256,
    string AfterDomainSha256,
    GroupDupPersonalReceipt Personal,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CrossOperationSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] byte[]? Request = null);

// ============================================================================
// F17: Cross-Server DragonLegend (DL-cross-team-local-v1) + F22 Podium Snapshot
// ============================================================================

public sealed class CrossDragonLegendState
{
    public required string Version { get; set; }
    public required long ActivatedAtMs { get; set; }
    public required long ObservedAtMs { get; set; }
    public ulong Sequence { get; set; }
    public ulong NextChatSequence { get; set; } = 1;
    public required DateOnly FirstWeek { get; set; }
    public required DateOnly NextWeek { get; set; }
    public Dictionary<uint, DragonLegendTeamRecord> Teams { get; set; } = [];
    public Dictionary<string, DragonLegendInviteRecord> Invites { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<ulong, DragonLegendMembership> Memberships { get; set; } = [];
    public Dictionary<ulong, CrossDragonLegendPlayerRecord> Players { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, DragonLegendRankEntry[]>? FrozenTitleWeeks { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<ulong, CrossDragonLegendTitleSeed>? InitialWeekHonor { get; set; }
    public Dictionary<string, CrossDragonLegendBattleFact> Battles { get; set; } = new(StringComparer.Ordinal);
    public List<CrossDragonTeamChatMessage> TeamChatMessages { get; set; } = [];
    public List<CrossDragonLegendWeekSettlement> WeekSettlements { get; set; } = [];
    public List<CrossPodiumSnapshot> PodiumSnapshots { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CrossDragonLegendBotFillActivation? BotFill { get; set; }
}

public sealed record CrossDragonLegendTitleSeed(uint Honor, long UpdatedAtMs);

public sealed class CrossDragonLegendPlayerRecord
{
    public uint ZoneId { get; set; }
    public DateOnly Day { get; set; }
    public uint Remaining { get; set; }
    public DateOnly Week { get; set; }
    public uint Honor { get; set; }
    public long HonorUpdatedAtMs { get; set; }
    public uint Wins { get; set; }
    public uint Losses { get; set; }
    public string? Pending { get; set; }
    public List<string> Recent { get; set; } = [];
    public Dictionary<string, long> Confirmed { get; set; } = new(StringComparer.Ordinal);
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InvitationsMuted { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DragonLegendPurchaseDay? Purchases { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DragonLegendShopCounters? Shop { get; set; }
}

public sealed record CrossDragonLegendBattleSeat(
    uint ZoneId,
    string ZoneName,
    string GuildName,
    DragonLegendBattleRole Role);

public sealed record CrossDragonLegendBattleFact(
    string Id,
    ulong Sequence,
    long AtMs,
    uint FirstTeamId,
    uint SecondTeamId,
    ulong FirstLeader,
    ulong SecondLeader,
    string FirstQueueId,
    string SecondQueueId,
    CrossDragonLegendBattleSeat[] First,
    CrossDragonLegendBattleSeat[] Second,
    DragonLegendFight Fight,
    string BonusRuleVersion,
    uint FirstBonusPercent,
    uint SecondBonusPercent,
    string[] MvpNames,
    Dictionary<ulong, string> HomeMirrorKeys,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BotFillRuleVersion = null);

public sealed record CrossDragonTeamChatMessage(
    ulong Sequence,
    ulong SenderCrossId,
    uint SenderZoneId,
    uint TeamId,
    ulong MembershipGeneration,
    long AtMs,
    long PreviousSentAtMs,
    byte[] Request,
    byte[] Response,
    byte[] Message,
    byte[] Speaker);

public sealed record CrossDragonLegendWeekAward(
    ulong CrossPlayerId,
    uint ZoneId,
    string ZoneName,
    int Rank,
    uint Honor,
    long HonorUpdatedAtMs,
    uint Points,
    ulong Gold,
    byte[] MailBytes,
    string HomeMirrorKey);

public sealed record CrossDragonLegendWeekSettlement(
    DateOnly Week,
    long CutoffMs,
    long CommittedAtMs,
    ulong[] BattleSequences,
    CrossDragonLegendWeekAward[] Awards,
    string PodiumPeriodId);

public sealed record CrossDragonPodiumRow(
    uint Rank,
    ulong CrossPlayerId,
    uint ZoneId,
    string ZoneName,
    string RoleName,
    uint Level,
    uint VipLevel,
    uint AvatarId,
    uint AvatarFrameId,
    uint Quality,
    uint Sex,
    uint ModelId,
    ulong CombatPower,
    uint TitleId,
    string GuildName,
    ulong Score);

public sealed record CrossPodiumSnapshot(
    string RuleVersion,
    string SourceMode,
    string PeriodId,
    long SettledAtMs,
    CrossDragonPodiumRow[] Podium,
    string SnapshotSha256,
    string Signature);

public sealed record CrossDragonLegendMirrorReceipt(
    string Kind,
    ulong CrossSequence,
    long AtMs,
    ulong DiamondCost,
    uint PointsGranted,
    ulong MailId,
    byte[]? ImmutableMailBytes,
    string? WeekText,
    int Rank,
    uint Honor,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] ulong HomeSequence = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BeforeDomainSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AfterDomainSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] byte[]? Request = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BattleId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] uint? BeforeAttempts = null);

// ============================================================================
// F21: Day-15 Cross-Server FieldFight (FF-cross-pvp-local-v1)
// ============================================================================

public sealed class CrossFieldFightState
{
    public required string Version { get; set; }
    public required string SourceSha256 { get; set; }
    public required long ActivatedAtMs { get; set; }
    public required long LastAtMs { get; set; }
    public ulong Sequence { get; set; }
    public required CrossFieldFightSlot[] Slots { get; set; }
    public Dictionary<uint, long> SwitchedZones { get; set; } = [];
}

public sealed record CrossFieldFightSlot(
    uint AreaType,
    uint Index,
    ulong Revision,
    uint OwnerZoneId,
    ulong OwnerId,
    ulong OwnerLocalAccountId,
    string OwnerZoneName,
    string OwnerName,
    string OccupationKey,
    long StartedAtMs,
    long EndsAtMs,
    long ProtectUntilMs);

public sealed record CrossFieldFightTransaction(
    string SourceSha256,
    uint CallerZoneId,
    ulong OwnerCrossId,
    byte[] Request,
    byte[] BeforeAccount,
    byte[]? BeforeDefender,
    uint DefenderZoneId,
    int? BeforeDefenderReceiptCount,
    string? BeforeDefenderReceiptSha256,
    CrossFieldFightSlot[] BeforeSlots,
    CrossFieldFightSlot[] AfterSlots,
    uint BeforeDailyUsed,
    uint AfterDailyUsed,
    int BeforeReceiptCount,
    string BeforeReceiptSha256,
    FieldFightBattle? Battle,
    string CrossOperationKey,
    string CrossOperationSha256);

public sealed record CrossFieldFightEvent(
    string SourceSha256,
    string Kind,
    uint OwnerZoneId,
    ulong OwnerLocalAccountId,
    CrossFieldFightSlot EndedSlot,
    long TerminalAtMs,
    string CauseOperationKey,
    string CrossOperationKey,
    string CrossOperationSha256,
    byte[] BeforeAccount,
    int BeforeReceiptCount,
    string BeforeReceiptSha256,
    string AfterAccountSha256);
