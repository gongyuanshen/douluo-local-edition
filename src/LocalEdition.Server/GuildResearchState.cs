using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed class GuildResearchWorldState
{
    [JsonRequired] public required string Version { get; set; }
    [JsonRequired] public required long ActivatedAtMs { get; set; }
    [JsonRequired] public required string ActivationBeforeSha256 { get; set; }
    [JsonRequired] public required long ObservedAtMs { get; set; }
    [JsonRequired] public required ulong EconomySequenceFloor { get; set; }
    [JsonRequired] public ulong NextSequence { get; set; } = 1;
    [JsonRequired] public Dictionary<ulong, GuildResearchGuildState> Guilds { get; set; } = [];
    [JsonRequired] public Dictionary<ulong, GuildResearchAccountState> Accounts { get; set; } = [];
}

public sealed class GuildResearchGuildState
{
    [JsonRequired] public ulong SpentFunds { get; set; }
    [JsonRequired] public Dictionary<uint, uint> Levels { get; set; } = [];
}

public sealed class GuildResearchAccountState
{
    [JsonRequired] public Dictionary<uint, uint> LearnedLevels { get; set; } = [];
}

public sealed record GuildResearchReceipt(string Version, string SourceSha256, ulong AccountId, ushort Command,
    ulong Sequence, long AtMs, GuildExpectation Expected, ulong EconomyNextSequence, uint ActorRole,
    string BeforeStateSha256, string AfterStateSha256, byte[] Request, byte[] Response,
    ulong FundsBefore, ulong FundsAfter, ulong ContributionBefore, ulong ContributionAfter,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] ulong? DungeonSequenceBound = null);
