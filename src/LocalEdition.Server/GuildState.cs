using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed class GuildWorldState
{
    [JsonRequired] public required string Version { get; set; }
    [JsonRequired] public required long ActivatedAtMs { get; set; }
    [JsonRequired] public required string ActivationBeforeSha256 { get; set; }
    [JsonRequired] public required long ObservedAtMs { get; set; }
    [JsonRequired] public ulong NextGuildId { get; set; } = 1;
    [JsonRequired] public ulong NextSequence { get; set; } = 1;
    [JsonRequired] public Dictionary<ulong, GuildRecord> Guilds { get; set; } = [];
    [JsonRequired] public Dictionary<ulong, GuildAccountState> Accounts { get; set; } = [];
    [JsonRequired] public List<GuildMembershipPeriod> MembershipHistory { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<GuildAutoDissolveReceipt>? AutoDissolveReceipts { get; set; }
}

public sealed class GuildRecord
{
    [JsonRequired] public ulong GuildId { get; set; }
    [JsonRequired] public required string Name { get; set; }
    [JsonRequired] public uint EmblemId { get; set; }
    [JsonRequired] public uint BorderId { get; set; }
    [JsonRequired] public long CreatedAtMs { get; set; }
    [JsonRequired] public long LastRenamedAtMs { get; set; }
    [JsonRequired] public long? DisbandedAtMs { get; set; }
    [JsonRequired] public string InternalNotice { get; set; } = "";
    [JsonRequired] public string Declaration { get; set; } = "";
    [JsonRequired] public Dictionary<ulong, GuildMemberRecord> Members { get; set; } = [];
    [JsonRequired] public Dictionary<ulong, long> Applications { get; set; } = [];
    [JsonRequired] public List<byte[]> Activity { get; set; } = [];
}

public sealed class GuildAccountState
{
    [JsonRequired] public ulong GuildId { get; set; }
    [JsonRequired] public ulong MembershipGeneration { get; set; } = 1;
    [JsonRequired] public long JoinedAtMs { get; set; }
    [JsonRequired] public ulong JoinedChatSequence { get; set; }
    [JsonRequired] public long RejoinAllowedAtMs { get; set; }
}

public sealed record GuildMemberRecord(uint Role, long JoinedAtMs);
public sealed record GuildMembershipIdentity(ulong GuildId, ulong Generation, long JoinedAtMs, ulong JoinedChatSequence);
public sealed record GuildMembershipPeriod(ulong AccountId, ulong GuildId, ulong Generation, long JoinedAtMs, ulong JoinedChatSequence, long? LeftAtMs);
public sealed record GuildExpectation(ulong GuildId, ulong MembershipGeneration);
public sealed record GuildReceipt(string Version, ulong AccountId, ushort Command, ulong Sequence, long AtMs,
    GuildExpectation Expected, GuildMembershipIdentity BeforeMembership, GuildMembershipIdentity AfterMembership,
    ulong DiamondBefore, ulong DiamondAfter, string BeforeStateSha256, string AfterStateSha256, byte[] Request, byte[] Response);
public sealed record GuildAutoDissolveActivation(
    string Version,
    string BeforeSaveSha256,
    long AtMs,
    ulong GuildSequenceFloor,
    int BeforeAuditCount,
    string BeforeAuditSha256);
public sealed record GuildAutoDissolveReceipt(
    string Version,
    ulong Sequence,
    ulong GuildId,
    long CreatedAtMs,
    long UnqualifiedSinceMs,
    long DueAtMs,
    long AtMs,
    ulong EconomyNextSequence,
    ulong ResearchNextSequence,
    ulong DungeonNextSequence,
    ulong WarNextSequence,
    ulong[] DepartedMemberIds,
    byte[] BeforeState,
    byte[] AfterState,
    string BeforeStateSha256,
    string AfterStateSha256,
    string Signature);
