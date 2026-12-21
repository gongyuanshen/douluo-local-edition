namespace LocalEdition.Server;

public sealed class BeastWorldState
{
    public required string RuleVersion { get; set; }
    public required string SourceSha256 { get; set; }
    public required ulong StateVersion { get; set; }
    public required ulong NextInvasionId { get; set; }
    public required ulong NextRankSequence { get; set; }
    public required Dictionary<ulong, BeastInvasionState> Invasions { get; set; }
    public required Dictionary<string, BeastRankingDay> Days { get; set; }
}

public sealed class BeastInvasionState
{
    public required ulong InvasionId { get; set; }
    public required ulong OwnerAccountId { get; set; }
    public required uint DefinitionId { get; set; }
    public required uint MonsterLevel { get; set; }
    public required ulong[] CurrentHp { get; set; }
    public required long CreatedAtMs { get; set; }
    public required long ExpiresAtMs { get; set; }
    public bool Shared { get; set; }
    public ulong LastAttackerAccountId { get; set; }
}

// Per-account claims and purchases; scores have one canonical home in the shared day's participants.
public sealed class BeastDayState
{
    public required string RuleVersion { get; set; }
    public required string SourceSha256 { get; set; }
    public required string BusinessDay { get; set; }
    public required HashSet<uint> ClaimedMeritIds { get; set; }
    public required Dictionary<uint, ulong> ShopDailyPurchases { get; set; }
    public required Dictionary<uint, ulong> ShopLifetimePurchases { get; set; }
}

public sealed class BeastRankingDay
{
    public required string BusinessDay { get; set; }
    public required Dictionary<ulong, BeastParticipation> Participants { get; set; }
    public bool Settled { get; set; }
    public required Dictionary<ulong, ulong[]> AwardMailIds { get; set; }
}

public sealed class BeastParticipation
{
    public required ulong AccountId { get; set; }
    public required uint FrozenPlayerLevel { get; set; }
    public required ulong Merit { get; set; }
    public required ulong Damage { get; set; }
    public required ulong MeritReachedSequence { get; set; }
    public required ulong DamageReachedSequence { get; set; }
}

public sealed class BeastAutoSettingsState
{
    public required int[] Strength { get; set; }
    public bool AutoUseTokens { get; set; }
}
