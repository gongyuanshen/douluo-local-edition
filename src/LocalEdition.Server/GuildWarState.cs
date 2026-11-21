using System.Text.Json.Serialization;
namespace LocalEdition.Server;
public sealed class GuildWarWorldState
{
    [JsonRequired] public required string Version {get;set;}
    [JsonRequired] public required string SourceSha256 {get;set;}
    [JsonRequired] public required string PolicySha256 {get;set;}
    [JsonRequired] public required long ActivatedAtMs {get;set;}
    [JsonRequired] public required string ActivationBeforeSha256 {get;set;}
    [JsonRequired] public required string ActivationSignature {get;set;}
    [JsonRequired] public required int ActivationReceiptFloor {get;set;}
    [JsonRequired] public required long ObservedAtMs {get;set;}
    [JsonRequired] public ulong NextSequence {get;set;}=1;
    [JsonRequired] public Dictionary<string,GuildWarEventState> Events {get;set;}=[];
    [JsonRequired] public Dictionary<ulong,Dictionary<string,GuildWarAccountDay>> Accounts {get;set;}=[];
    [JsonRequired] public HashSet<string> Claims {get;set;}=[];
    [JsonRequired] public List<GuildWarSystemReceipt> SystemReceipts {get;set;}=[];
    [JsonRequired] public Dictionary<string,GuildWarFinalMailAward> FinalMailAwards {get;set;}=[];
    [JsonRequired] public HashSet<string> FinalSettlements {get;set;}=[];
}
public sealed class GuildWarEventState
{
    [JsonRequired] public required string EventId {get;set;}
    [JsonRequired] public required long SettlesAtMs {get;set;}
    [JsonRequired] public Dictionary<ulong,GuildWarSignup> Signups {get;set;}=[];
    [JsonRequired] public List<ulong[]> Groups {get;set;}=[];
    [JsonRequired] public bool Matched {get;set;}
    [JsonRequired] public Dictionary<string,Dictionary<ulong,GuildWarGuildDay>> Days {get;set;}=[];
    [JsonRequired] public List<GuildWarCommentFact> Comments {get;set;}=[];
    [JsonRequired] public Dictionary<ulong,ulong> TopComments {get;set;}=[];
}
public sealed record GuildWarMemberSnapshot(ulong AccountId,ulong GuildId,ulong Generation,long JoinedAtMs,uint Role,string Name,uint Level,uint AvatarId,uint VipLevel,ulong Power,IReadOnlyList<DungeonBattleActorSnapshot> Actors,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] byte[]? BaseAccount=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] SoulCoreBattleRoleInputs? BaseInputs=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? BaseOperationKey=null);
public sealed record GuildWarSignup(ulong GuildId,string Name,uint Icon,uint Level,ulong Sequence,long AtMs,GuildWarMemberSnapshot[] FullRoster,GuildWarMemberSnapshot[] Eligible,Dictionary<uint,GuildWarMemberSnapshot[]> Deployments);
public sealed class GuildWarGuildDay
{
    [JsonRequired] public Dictionary<uint,GuildWarTowerDay> Towers {get;set;}=[];
    [JsonRequired] public ulong[] EligibleIds {get;set;}=[];
}
public sealed class GuildWarTowerDay
{
    [JsonRequired] public ulong Hp {get;set;}
    [JsonRequired] public GuildWarMemberSnapshot[] Defenders {get;set;}=[];
    [JsonRequired] public Dictionary<ulong,uint> Losses {get;set;}=[];
}
public sealed class GuildWarAccountDay { [JsonRequired] public uint Used {get;set;} [JsonRequired] public uint Purchased {get;set;} }
public sealed record GuildWarCommentFact(ulong Id,ulong GuildId,ulong AccountId,string Name,string Message,long AtMs);
public sealed record GuildWarSystemReceipt(ulong Sequence,long AtMs,string BeforeStateSha256,byte[] AfterState,string Signature);
public sealed record GuildWarBattleFact(ulong DefenderId,ulong DefenderGuildId,ulong DefenderGeneration,uint TowerId,ulong HpBefore,ulong HpAfter,bool Won,ulong Damage,ulong Contribution,ulong Experience,ulong AttackerScore,ulong DefenderScore,IReadOnlyList<DungeonBattleActorSnapshot> Actors,IReadOnlyList<DungeonBattleRandomDraw> Draws,byte[] Script,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] NightMarketBuffState? DefenderBuffState=null);
public sealed record GuildWarReceipt(string Version,string SourceSha256,string PolicySha256,ulong AccountId,ushort Command,ulong Sequence,long AtMs,GuildExpectation Expected,ulong GuildNextSequence,ulong EconomyNextSequence,ulong ResearchNextSequence,ulong DungeonNextSequence,string EventId,string BusinessDay,byte[] Request,byte[] Response,byte[] BeforeState,byte[] AfterState,GuildDungeonChapterGrantInput BeforeGrant,string AfterWorldSha256,string AfterPartnersSha256,ulong? AfterNextHero,ulong? AfterNextEquipment,GuildWarMemberSnapshot[]? SignupRoster,GuildWarMemberSnapshot[]? Deployment,GuildWarBattleFact? Battle);
public sealed record GuildWarExperienceIncome(ulong Sequence,ulong EconomyNextSequence,ulong ResearchNextSequence,ulong DungeonNextSequence,ulong Experience);
