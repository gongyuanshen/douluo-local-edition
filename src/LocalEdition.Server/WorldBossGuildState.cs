using System.Text.Json.Serialization;
namespace LocalEdition.Server;
public sealed class WorldBossGuildWorldState
{
    [JsonRequired] public required string Version {get;set;}
    [JsonRequired] public required string SourceSha256 {get;set;}
    [JsonRequired] public long ActivatedAtMs {get;set;}
    [JsonRequired] public required string ActivationBeforeSha256 {get;set;}
    [JsonRequired] public required string[] LegacyAttackKeys {get;set;}
    [JsonRequired] public Dictionary<string,WorldBossGuildContribution> Contributions {get;set;}=[];
    [JsonRequired] public Dictionary<string,WorldBossGuildSettlement> Settlements {get;set;}=[];
    [JsonRequired] public string Signature {get;set;}="";
}
public sealed record WorldBossGuildContribution(string OperationKey,string RecordHash,string PeriodId,ulong AccountId,
    ulong GuildNextSequence,GuildExpectation Membership,ulong Honor);
public sealed record WorldBossGuildRank(ulong GuildId,string Name,long CreatedAtMs,ulong Honor,ulong[] Members);
public sealed record WorldBossGuildAward(ulong AccountId,ulong GuildId,uint Rank,uint ItemId,ulong MailId);
public sealed record WorldBossGuildSettlement(string PeriodId,long ClosesAtMs,ulong GuildNextSequence,
    WorldBossGuildRank[] Ranks,WorldBossGuildAward[] Awards);
