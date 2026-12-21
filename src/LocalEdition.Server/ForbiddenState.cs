using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed class ForbiddenWorldState
{
    public required string RuleVersion { get; set; }
    public required string SourceSha256 { get; set; }
    public required ulong NextRankSequence { get; set; }
    public required ForbiddenFriendGraph Friends { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ForbiddenActivationAudit? Activation { get; set; }
}

public sealed record ForbiddenActivationAudit(string RuleVersion, string SourceSha256, long ActivatedAtMs,
    string BeforeSaveSha256, string BackupPath, string AuthoritySha256, ulong[] AccountIds, string[] AddedCounterKeys);

public sealed class ForbiddenFriendGraph
{
    public required ulong NextSequence { get; set; }
    public required List<ForbiddenFriendship> Accepted { get; set; }
    public required List<ForbiddenFriendRequest> Pending { get; set; }
}
public sealed record ForbiddenFriendship(ulong FirstAccountId, ulong SecondAccountId, long AcceptedAtMs, ulong Sequence);
public sealed record ForbiddenFriendRequest(ulong RequesterAccountId, ulong RecipientAccountId, long RequestedAtMs, ulong Sequence);
public sealed class ForbiddenFriendReceipt
{
    public required ushort Command { get; set; }
    public required ulong AccountId { get; set; }
    public required ulong TargetAccountId { get; set; }
    public required ulong Sequence { get; set; }
    public required long AtMs { get; set; }
    public required byte[] Request { get; set; }
    public required byte[] Response { get; set; }
    public required ForbiddenFriendGraph Before { get; set; }
    public required ForbiddenFriendGraph After { get; set; }
    public required AccountRecord[] BeforeAccounts { get; set; }
    public required AccountRecord[] AfterAccounts { get; set; }
}

public sealed class ForbiddenAccountState
{
    public required string RuleVersion { get; set; }
    public required string SourceSha256 { get; set; }
    // Eligible unopened is created only by actual new-role creation or explicit migration.
    public required bool Opened { get; set; }
    public required ulong StateVersion { get; set; }
    public required ulong NextOperationSequence { get; set; }
    public required ulong NextRunId { get; set; }
    public required ulong NextJobId { get; set; }
    public required uint FrozenDayVip { get; set; }
    public required uint RunsConsumedToday { get; set; }
    public required ulong NextAttributeBundleId { get; set; }
    public required ulong NextSecretShelfId { get; set; }
    public required ulong HighestAchievementSequence { get; set; }
    public required List<ForbiddenQueuedBox> PendingBoxes { get; set; }
    public ForbiddenSecretShelf? SecretShelf { get; set; }
    public ulong AttributeBundleId { get; set; }
    public uint AttributeBundleFloor { get; set; }
    public ForbiddenRunState? ActiveRun { get; set; }
    public required List<ForbiddenPatrolLandProgress> PatrolLands { get; set; }
    public required ulong WorkedMilliseconds { get; set; }
    public required List<ForbiddenPatrolDayTime> PatrolDayTimes { get; set; }
    public required List<ForbiddenPrivilegePeriod> PrivilegePeriods { get; set; }
    public required ulong LastShopOperationSequence { get; set; }
    public required long ShopOpenedAtMs { get; set; }
    public required byte[] InitialShop { get; set; }
    // Null means no saved normal privilege plan. This is an optional user setting,
    // not inferred progression, purchased quota or a migration cursor.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? SavedNormalPrivilegeSweepPlan { get; set; }
}

public sealed class ForbiddenRunState
{
    public required ulong RunId { get; set; }
    public required uint LayerId { get; set; }
    public required long StartedAtMs { get; set; }
    public required List<uint> ClaimedMilestoneIds { get; set; }
    public required List<uint> IssuedBoxIds { get; set; }
}

public sealed record ForbiddenQueuedBox(ulong RunId, uint LayerId, uint BoxId, uint OpenCount);
public sealed record ForbiddenSecretShelf(ulong ShelfId, ulong RunId, uint FloorId, uint DefinitionId,
    uint FrozenPlayerLevel, uint SourceLuaKey, uint SourceRewardType, uint SourceRewardId, uint SourceParameter,
    DLHH.Protocol.Resource.V1.ResourceRewardSummary Reward, string PoolKey, string PoolSha256,
    ForbiddenRandomDraw RowDraw, ForbiddenRandomDraw? GroupDraw, bool Purchased);
public sealed record ForbiddenRandomDraw(string Kind, uint SourceId, int UpperBound, int Value);
public sealed record ForbiddenCondition(uint SourceId, uint Type, uint Parameter, uint Rounds, string FinalHp, string InitialMaxHp, uint EverDied, bool Qualified);
public sealed record ForbiddenBattleEvidence(ulong BattleId, uint FormationId, byte[] FrozenScript,
    DungeonBattleActorSnapshot[] Actors, DungeonBattleRandomDraw[] RandomDraws, ForbiddenCondition Condition,
    ForbiddenRandomDraw[] RewardDraws);

public sealed class ForbiddenReceipt
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ulong? RankSequenceBefore { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ulong? RankSequenceAfter { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ForbiddenFriendGraph? FriendsBefore { get; set; }
    public byte[]? ShopGrant { get; set; }
    public required ushort Command { get; set; }
    public required ulong AccountId { get; set; }
    public required ulong Sequence { get; set; }
    public required long AtMs { get; set; }
    public required byte[] Request { get; set; }
    public required byte[] Response { get; set; }
    public required AccountRecord BeforeAccount { get; set; }
    public required AccountRecord AfterAccount { get; set; }
    public required ForbiddenRandomDraw[] RandomDraws { get; set; }
    public ForbiddenBattleEvidence? Battle { get; set; }
    public ForbiddenAffectedAccount[]? AffectedAccounts { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BoxRewardIdentity { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ForbiddenAssistReceiptRule? AssistRule { get; set; }
}
public sealed record ForbiddenAssistReceiptRule(
    string Version,
    string SourceSha256,
    uint DailyAssistLimit,
    uint AssistEventId,
    uint OwnerRewardType,
    uint OwnerRewardDefinitionId,
    ulong OwnerRewardQuantity,
    uint HelperRewardType,
    uint HelperRewardDefinitionId,
    ulong HelperRewardQuantity);
public sealed record ForbiddenAffectedAccount(ulong Sequence, AccountRecord Before, AccountRecord After);
