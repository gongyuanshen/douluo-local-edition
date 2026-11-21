using System.Text.Json.Serialization;
namespace LocalEdition.Server;
public sealed class GuildDungeonResetWorldState
{
    [JsonRequired] public required string Version { get; set; }
    [JsonRequired] public required string SourceSha256 { get; set; }
    [JsonRequired] public required long ActivatedAtMs { get; set; }
    [JsonRequired] public required string ActivationBeforeSha256 { get; set; }
    [JsonRequired] public required string ActivationSignature { get; set; }
    [JsonRequired] public ulong DungeonSequenceFloor { get; set; }
    [JsonRequired] public required long ObservedAtMs { get; set; }
    [JsonRequired] public ulong NextSequence { get; set; } = 1;
}
public sealed record GuildDungeonResetReceipt(string Version,string SourceSha256,ulong AccountId,ushort Command,
    ulong Sequence,long AtMs,GuildExpectation Expected,ulong GuildNextSequence,ulong EconomyNextSequence,ulong ResearchNextSequence,ulong DungeonNextSequence,
    uint PlayerLevel,uint GuildLevel,uint HighestChapter,uint ResetHighestChapter,uint Style,string SettingDay,string EffectiveDay,
    string BeforeStateSha256,string AfterStateSha256,byte[] Request,byte[] Response,GuildDungeonChapterGrantInput BeforeGrant,
    string AfterWorldSha256,string AfterPartnersSha256,ulong? AfterNextHero,ulong? AfterNextEquipment);
