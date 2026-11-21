using System.Text.Json.Serialization;
using DLHH.Protocol.Resource.V1;
namespace LocalEdition.Server;
public sealed class GuildBossRewardWorldState
{
    [JsonRequired] public required string Version {get;set;}
    [JsonRequired] public required string SourceSha256 {get;set;}
    [JsonRequired] public required long ActivatedAtMs {get;set;}
    [JsonRequired] public required string ActivationBeforeSha256 {get;set;}
    [JsonRequired] public required string ActivationSignature {get;set;}
    [JsonRequired] public ulong BossSequenceFloor {get;set;}
    [JsonRequired] public long LastClaimAtMs {get;set;}
    [JsonRequired] public ulong NextSequence {get;set;}=1;
    [JsonRequired] public Dictionary<string,GuildBossRewardSnapshot> Snapshots {get;set;}=[];
    [JsonRequired] public Dictionary<string,ulong> Claims {get;set;}=[];
}
public sealed record GuildBossRewardRow(ulong AccountId,GuildExpectation Membership,long JoinedAtMs,ulong Damage,uint Attempts,uint Rank,IReadOnlyList<ResourceRewardSummary> Rewards);
public sealed record GuildBossRewardSnapshot(string EventId,long SettlesAtMs,long ObservedAtMs,ulong GuildNextSequence,ulong BossNextSequence,
    IReadOnlyList<GuildBossRewardRow> Rows,string Signature);
public sealed record GuildBossPendingReward(string EventId,ulong GuildId,ulong MembershipGeneration,uint Rank,ulong Damage,IReadOnlyList<ResourceRewardSummary> Rewards);
public sealed record GuildBossRewardReceipt(string Version,string SourceSha256,ulong AccountId,ushort Command,ulong Sequence,long AtMs,
    GuildExpectation Expected,ulong GuildNextSequence,ulong EconomyNextSequence,ulong ResearchNextSequence,ulong DungeonNextSequence,
    string EventId,string SnapshotSha256,GuildExpectation AwardMembership,string AwardBusinessDay,ulong Contribution,
    string BeforeStateSha256,string AfterStateSha256,byte[] Request,byte[] Response,GuildDungeonChapterGrantInput BeforeGrant,
    string AfterWorldSha256,string AfterPartnersSha256,ulong? AfterNextHero,ulong? AfterNextEquipment);
