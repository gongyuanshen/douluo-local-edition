using DLHH.Protocol.Resource.V1;
using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed class WorldBossWorldState
{
    [JsonRequired]
    public required string RuleVersion { get; set; }
    [JsonRequired]
    public required string SourceSha256 { get; set; }
    [JsonRequired]
    public required long ActivatedAtMs { get; set; }
    [JsonRequired]
    public required string ActivationBeforeSha256 { get; set; }
    [JsonRequired]
    public long ObservedAtMs { get; set; }
    [JsonRequired]
    public ulong StateVersion { get; set; } = 1;
    [JsonRequired]
    public ulong NextSequence { get; set; } = 1;
    [JsonRequired]
    public Dictionary<string, WorldBossPeriod> Periods { get; set; } = [];
}

public sealed class WorldBossPeriod
{
    [JsonRequired]
    public required string Id { get; set; }
    [JsonRequired]
    public required long OpensAtMs { get; set; }
    [JsonRequired]
    public required long ClosesAtMs { get; set; }
    [JsonRequired]
    public uint Level { get; set; } = 1;
    [JsonRequired]
    public uint KillCount { get; set; }
    [JsonRequired]
    public ulong[] CurrentHp { get; set; } = [40000];
    [JsonRequired]
    public long RespawnsAtMs { get; set; }
    [JsonRequired]
    public Dictionary<ulong, WorldBossParticipant> Participants { get; set; } = [];
    [JsonRequired]
    public List<WorldBossReport> Reports { get; set; } = [];
    [JsonRequired]
    public string? LastOperationKey { get; set; }
    [JsonRequired]
    public bool Settled { get; set; }
    [JsonRequired]
    public List<WorldBossMailAward> MailAwards { get; set; } = [];
}

public sealed class WorldBossParticipant
{
    [JsonRequired]
    public ulong AccountId { get; set; }
    [JsonRequired]
    public uint Faction { get; set; }
    [JsonRequired]
    public uint Attacks { get; set; }
    [JsonRequired]
    public uint BoughtTimes { get; set; }
    [JsonRequired]
    public ulong Honor { get; set; }
    [JsonRequired]
    public ulong Damage { get; set; }
    [JsonRequired]
    public ulong MaximumDamage { get; set; }
    [JsonRequired]
    public ulong HonorReachedSequence { get; set; }
    [JsonRequired]
    public ulong DamageReachedSequence { get; set; }
    [JsonRequired]
    public HashSet<uint> HonorClaims { get; set; } = [];
    [JsonRequired]
    public HashSet<uint> KillClaims { get; set; } = [];
}

public sealed record WorldBossReport(uint BossLevel, ulong AccountId, string Kind, long AtMs,
    IReadOnlyList<ResourceRewardSummary> Rewards, ulong Damage, ulong Honor, ulong WarMerit);
public sealed record WorldBossMailAward(ulong AccountId, string Kind, uint Rank, ulong MailId,
    IReadOnlyList<ResourceRewardSummary> Rewards);
public sealed record WorldBossRewardDraw(string Kind, int Upper, int Value);
public sealed record WorldBossOperationReceipt(string Version, string SourceSha256, ulong AccountId,
    long AtMs, string PeriodId, byte[] Request, byte[] Response, WorldBossPeriod Before,
    WorldBossPeriod After, IReadOnlyList<WorldBossRewardDraw> RewardDraws,
    IReadOnlyList<DungeonBattleActorSnapshot>? Actors, IReadOnlyList<DungeonBattleRandomDraw>? BattleDraws,
    SoulCoreDungeonContext? SoulCoreBefore, TitleCombatContext? TitleBefore, uint PlayerLevel, uint VipLevel,
    Dictionary<uint,ulong> CurrenciesBefore, Dictionary<uint,ulong> ItemsBefore);
