using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed class GuildDungeonChapterRewardWorldState
{
    [JsonRequired] public required string Version { get; set; }
    [JsonRequired] public required string SourceSha256 { get; set; }
    [JsonRequired] public required long ActivatedAtMs { get; set; }
    [JsonRequired] public required string ActivationBeforeSha256 { get; set; }
    [JsonRequired] public required string ActivationSignature { get; set; }
    [JsonRequired] public required long ObservedAtMs { get; set; }
    [JsonRequired] public ulong NextSequence { get; set; } = 1;
    [JsonRequired] public Dictionary<string,ulong> Claims { get; set; } = [];
}

public sealed record GuildDungeonChapterGrantInput(byte[] World,byte[] Partners,ulong? NextHero,ulong? NextEquipment,
    HeartMethodProgress? Heart,SoulCoreProgress? Core,TitleState? Titles);
public sealed record GuildDungeonChapterRewardReceipt(string Version,string SourceSha256,ulong AccountId,ushort Command,
    ulong Sequence,long AtMs,GuildExpectation Expected,ulong EconomyNextSequence,ulong ResearchNextSequence,ulong DungeonNextSequence,
    uint PlayerLevel,uint GuildLevel,uint Chapter,string BeforeStateSha256,string AfterStateSha256,byte[] Request,byte[] Response,
    GuildDungeonChapterGrantInput BeforeGrant,string AfterWorldSha256,string AfterPartnersSha256,ulong? AfterNextHero,ulong? AfterNextEquipment);
