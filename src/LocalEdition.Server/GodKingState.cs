using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed class GodKingWorldState
{
    [JsonRequired] public required string Version { get; set; }
    [JsonRequired] public required string SourceSha256 { get; set; }
    [JsonRequired] public required long ActivatedAtMs { get; set; }
    [JsonRequired] public required string ActivationBeforeSha256 { get; set; }
    [JsonRequired] public long ObservedAtMs { get; set; }
    [JsonRequired] public ulong NextSequence { get; set; } = 1;
    [JsonRequired] public Dictionary<ulong, ulong> HighestObservedPower { get; set; } = [];
    [JsonRequired] public Dictionary<string, GodKingSeason> Seasons { get; set; } = [];
}

public sealed class GodKingSeason
{
    [JsonRequired] public required string Id { get; set; }
    [JsonRequired] public required long OpensAtMs { get; set; }
    [JsonRequired] public required long SettlesAtMs { get; set; }
    [JsonRequired] public required long ClosesAtMs { get; set; }
    [JsonRequired] public required long NextDailyAtMs { get; set; }
    [JsonRequired] public bool Settled { get; set; }
    [JsonRequired] public Dictionary<ulong, GodKingParticipant> Participants { get; set; } = [];
    [JsonRequired] public List<GodKingDailyAward> DailyAwards { get; set; } = [];
    [JsonRequired] public List<GodKingAwardMail> Mails { get; set; } = [];
}

public sealed class GodKingParticipant
{
    [JsonRequired] public required ulong AccountId { get; set; }
    [JsonRequired] public required byte[] Player { get; set; }
    [JsonRequired] public int Points { get; set; }
    [JsonRequired] public uint Wins { get; set; }
    [JsonRequired] public uint Losses { get; set; }
    [JsonRequired] public uint Matches { get; set; }
    [JsonRequired] public ulong? BaselinePower { get; set; }
    [JsonRequired] public ulong PeakPower { get; set; }
    [JsonRequired] public ulong ReachedSequence { get; set; }
    [JsonRequired] public ulong SprintReachedSequence { get; set; }
    [JsonRequired] public Dictionary<string, GodKingQuota> Quotas { get; set; } = [];
}

public sealed class GodKingQuota
{
    [JsonRequired] public uint FreeUsed { get; set; }
    [JsonRequired] public uint Bought { get; set; }
    [JsonRequired] public uint BoughtUsed { get; set; }
}

public sealed class GodKingDailyAward
{
    [JsonRequired] public required ulong AccountId { get; set; }
    [JsonRequired] public required long CutoffMs { get; set; }
    [JsonRequired] public required uint GradeId { get; set; }
    [JsonRequired] public bool Claimed { get; set; }
}

public sealed record GodKingAwardMail(ulong AccountId, bool Sprint, uint Rank, byte[] Mail);
public sealed record GodKingMatchCandidate(AccountRecord Account, SoulCoreBattleRoleInputs RoleInputs);
public sealed record GodKingReceipt(string Version, string SourceSha256, string Kind, ulong AccountId,
    ulong Sequence, long AtMs, byte[] Request, byte[] Response, GodKingWorldState Before, GodKingWorldState After,
    AccountRecord? BeforeAccount = null, AccountRecord? BeforeTarget = null, byte[]? AfterWorld = null,
    SoulCoreBattleRoleInputs? RoleInputs = null, SoulCoreBattleRoleInputs? TargetRoleInputs = null,
    SeaTrialBattleEvidence? Battle = null, GodKingMatchCandidate[]? MatchCandidates = null);
