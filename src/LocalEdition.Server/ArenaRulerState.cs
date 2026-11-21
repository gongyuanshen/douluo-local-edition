using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed class ArenaRulerWorld
{
    [JsonRequired] public required string Version { get; set; }
    [JsonRequired] public required string SourceSha256 { get; set; }
    [JsonRequired] public required long ActivatedAtMs { get; set; }
    [JsonRequired] public required string ActivationBeforeSha256 { get; set; }
    [JsonRequired] public long ObservedAtMs { get; set; }
    [JsonRequired] public ulong NextSequence { get; set; } = 1;
    [JsonRequired] public Dictionary<string, ArenaRulerPeriod> Periods { get; set; } = [];
}

public sealed class ArenaRulerPeriod
{
    [JsonRequired] public required string Id { get; set; }
    [JsonRequired] public required long OpensAtMs { get; set; }
    [JsonRequired] public required long ClosesAtMs { get; set; }
    [JsonRequired] public required long FrozenAtMs { get; set; }
    [JsonRequired] public required string FreezeKey { get; set; }
    [JsonRequired] public required ArenaSeat FirstSeat { get; set; }
    [JsonRequired] public AccountRecord? SourceAccount { get; set; }
    [JsonRequired] public SoulCoreBattleRoleInputs? SourceInputs { get; set; }
    [JsonRequired] public byte[] Player { get; set; } = [];
    [JsonRequired] public uint Lives { get; set; }
    [JsonRequired] public Dictionary<uint, ulong> MaximumHp { get; set; } = [];
    [JsonRequired] public Dictionary<uint, ulong> CurrentHp { get; set; } = [];
    [JsonRequired] public long RestUntilMs { get; set; }
    [JsonRequired] public bool Settled { get; set; }
    [JsonRequired] public ulong[] LuckyCandidates { get; set; } = [];
    [JsonRequired] public int? LuckySample { get; set; }
    [JsonRequired] public int LuckyUpperBound { get; set; }
    [JsonRequired] public ulong LuckyWinnerAccountId { get; set; }
    [JsonRequired] public List<ArenaRulerMail> Mails { get; set; } = [];
    [JsonRequired] public Dictionary<ulong, ArenaRulerParticipant> Participants { get; set; } = [];
}

public sealed class ArenaRulerParticipant
{
    [JsonRequired] public required ulong AccountId { get; set; }
    [JsonRequired] public required byte[] Player { get; set; }
    [JsonRequired] public uint Attempts { get; set; }
    [JsonRequired] public ulong Damage { get; set; }
    [JsonRequired] public ulong ReachedSequence { get; set; }
}

public sealed record ArenaRulerMail(ulong AccountId, string Kind, uint Rank, byte[] Mail);
public sealed record ArenaRulerReceipt(string Version, string SourceSha256, string Kind, ulong AccountId,
    ulong Sequence, long AtMs, byte[] Request, byte[] Response, ArenaRulerPeriod? Before, ArenaRulerPeriod After,
    AccountRecord? BeforeAccount = null, byte[]? AfterWorld = null, SoulCoreBattleRoleInputs? RoleInputs = null,
    SeaTrialBattleEvidence? Battle = null);
