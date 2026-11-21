using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed class GuildDungeonWorldState
{
    [JsonRequired] public required string Version { get; set; }
    [JsonRequired] public required string SourceSha256 { get; set; }
    [JsonRequired] public required long ActivatedAtMs { get; set; }
    [JsonRequired] public required string ActivationBeforeSha256 { get; set; }
    [JsonRequired] public required long ObservedAtMs { get; set; }
    [JsonRequired] public ulong NextSequence { get; set; } = 1;
    [JsonRequired] public Dictionary<ulong, GuildDungeonGuildState> Guilds { get; set; } = [];
    [JsonRequired] public Dictionary<ulong, Dictionary<string, GuildDungeonAccountDay>> Accounts { get; set; } = [];
}

public sealed class GuildDungeonGuildState
{
    [JsonRequired] public uint HighestChapter { get; set; } = 1;
    [JsonRequired] public Dictionary<string, GuildDungeonDay> Days { get; set; } = [];
}

public sealed class GuildDungeonDay
{
    [JsonRequired] public uint StartingChapter { get; set; }
    [JsonRequired] public uint ActiveChapter { get; set; }
    [JsonRequired] public Dictionary<uint, GuildDungeonEncounter> Encounters { get; set; } = [];
}

public sealed class GuildDungeonEncounter
{
    [JsonRequired] public required ulong[] Hp { get; set; }
    [JsonRequired] public ulong KilledAtSequence { get; set; }
    [JsonRequired] public ulong LastAttacker { get; set; }
}

public sealed class GuildDungeonAccountDay
{
    [JsonRequired] public uint Attempts { get; set; }
    [JsonRequired] public uint Purchased { get; set; }
    [JsonRequired] public ulong Damage { get; set; }
}

public sealed record GuildDungeonReceipt(string Version, string SourceSha256, ulong AccountId, ushort Command,
    ulong Sequence, long AtMs, GuildExpectation Expected, ulong EconomyNextSequence, ulong ResearchNextSequence,
    ulong Experience, string BeforeStateSha256, string AfterStateSha256, byte[] Request, byte[] Response,
    string BusinessDay, uint Chapter, uint Group, uint PlayerLevel, uint VipLevel,
    ulong[] BeforeHp, ulong[] AfterHp, ulong Damage, ulong Contribution, ulong KillContribution,
    uint AttemptsBefore, uint PurchasedBefore, ulong DiamondBefore, ulong DiamondAfter,
    ulong ContributionBefore, ulong ContributionAfter, IReadOnlyList<DungeonBattleActorSnapshot>? Actors,
    IReadOnlyList<DungeonBattleRandomDraw>? Draws, SoulCoreDungeonContext? Core,
    TitleCombatContext? Title, GuildResearchEffectContext? Research);
