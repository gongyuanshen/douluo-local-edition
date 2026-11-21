using System.Text.Json.Serialization;
namespace LocalEdition.Server;
public sealed class GuildBossWorldState
{
    [JsonRequired] public required string Version {get;set;}
    [JsonRequired] public required string SourceSha256 {get;set;}
    [JsonRequired] public required string PolicySha256 {get;set;}
    [JsonRequired] public required long ActivatedAtMs {get;set;}
    [JsonRequired] public required string ActivationBeforeSha256 {get;set;}
    [JsonRequired] public required string ActivationSignature {get;set;}
    [JsonRequired] public required string SeedHex {get;set;}
    [JsonRequired] public required long ObservedAtMs {get;set;}
    [JsonRequired] public ulong NextSequence {get;set;}=1;
    [JsonRequired] public Dictionary<ulong,Dictionary<string,GuildBossAccountDay>> Accounts {get;set;}=[];
}
public sealed class GuildBossAccountDay
{
    [JsonRequired] public uint Attempts {get;set;}
    [JsonRequired] public uint Purchased {get;set;}
}
public sealed record GuildBossReceipt(string Version,string SourceSha256,string PolicySha256,ulong AccountId,ushort Command,
    ulong Sequence,long AtMs,GuildExpectation Expected,ulong GuildNextSequence,ulong EconomyNextSequence,ulong ResearchNextSequence,ulong DungeonNextSequence,
    string BusinessDay,uint BossId,uint PlayerLevel,uint VipLevel,uint AttemptsBefore,uint PurchasedBefore,
    string BeforeStateSha256,string AfterStateSha256,byte[] Request,byte[] Response,GuildDungeonChapterGrantInput BeforeGrant,
    string AfterWorldSha256,string AfterPartnersSha256,ulong? AfterNextHero,ulong? AfterNextEquipment,
    ulong Damage,ulong Contribution,ulong[] AfterHp,uint DamageNumerator,
    IReadOnlyList<DungeonBattleActorSnapshot>? Actors,IReadOnlyList<DungeonBattleRandomDraw>? Draws,
    SoulCoreDungeonContext? Core,TitleCombatContext? Title,GuildResearchEffectContext? Research);
