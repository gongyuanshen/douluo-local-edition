using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed class GuildEconomyWorldState
{
    [JsonRequired] public required string Version { get; set; }
    [JsonRequired] public required long ActivatedAtMs { get; set; }
    [JsonRequired] public required string ActivationBeforeSha256 { get; set; }
    [JsonRequired] public required long ObservedAtMs { get; set; }
    [JsonRequired] public ulong NextSequence { get; set; } = 1;
    [JsonRequired] public Dictionary<ulong, GuildEconomyGrowth> Guilds { get; set; } = [];
    [JsonRequired] public Dictionary<ulong, GuildEconomyAccount> Accounts { get; set; } = [];
}

public sealed class GuildEconomyGrowth
{
    [JsonRequired] public ulong EarnedExperience { get; set; }
    [JsonRequired] public ulong ResearchFunds { get; set; }
}

public sealed class GuildEconomyAccount
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, ulong>? MilestoneClaims { get; set; }
    [JsonRequired] public ulong EarnedContribution { get; set; }
    [JsonRequired] public uint RewardCards { get; set; }
    [JsonRequired] public uint DealCount { get; set; }
    [JsonRequired] public ulong RewardCardsReachedSequence { get; set; }
    [JsonRequired] public long RankingReachedAtMs { get; set; }
    [JsonRequired] public ulong ActiveHand { get; set; }
    [JsonRequired] public Dictionary<uint, GuildEconomyDay> Days { get; set; } = [];
    [JsonRequired] public Dictionary<uint, uint> ShopTotalCounts { get; set; } = [];
    [JsonRequired] public Dictionary<ulong, GuildFlipHand> Hands { get; set; } = [];
    [JsonRequired] public Dictionary<string, ulong> MembershipContribution { get; set; } = [];
}

public sealed class GuildEconomyDay
{
    [JsonRequired] public uint Deals { get; set; }
    [JsonRequired] public ulong EarnedContribution { get; set; }
    [JsonRequired] public Dictionary<uint, uint> ShopCounts { get; set; } = [];
    [JsonRequired] public Dictionary<string, ulong> MembershipContribution { get; set; } = [];
}

public sealed class GuildFlipHand
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public ulong? DungeonSequenceBound { get; set; }
    [JsonRequired] public ulong Id { get; set; }
    [JsonRequired] public required GuildExpectation Membership { get; set; }
    [JsonRequired] public uint BusinessDay { get; set; }
    [JsonRequired] public uint Level { get; set; }
    [JsonRequired] public uint RatePerMillion { get; set; }
    [JsonRequired] public ulong Experience { get; set; }
    [JsonRequired] public bool[] Cards { get; set; } = [];
    [JsonRequired] public List<GuildFlipDraw> Draws { get; set; } = [];
    [JsonRequired] public byte[][] RewardPools { get; set; } = [];
    [JsonRequired] public ulong[] ChangeCosts { get; set; } = [];
    [JsonRequired] public uint Changes { get; set; }
    [JsonRequired] public ulong ClaimedSequence { get; set; }
    [JsonRequired] public ulong AbandonedSequence { get; set; }
}

public sealed record GuildFlipDraw(ulong Sequence, int[] Positions, int[] Samples);
public sealed record GuildEconomyReceipt(string Version, string SourceSha256, ulong AccountId, ushort Command,
    ulong Sequence, long AtMs, GuildExpectation Expected, string BeforeStateSha256, string AfterStateSha256,
    byte[] Request, byte[] Response, byte[] Grant, byte[][] Costs, ulong DiamondBefore, ulong DiamondAfter,
    ulong ContributionBefore, ulong ContributionAfter, uint Action, ulong HandId);
