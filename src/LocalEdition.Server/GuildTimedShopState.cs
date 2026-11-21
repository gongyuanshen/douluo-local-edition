using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed class GuildTimedShopWorldState
{
    [JsonRequired] public required string Version { get; set; }
    [JsonRequired] public required string SourceSha256 { get; set; }
    [JsonRequired] public required long ActivatedAtMs { get; set; }
    [JsonRequired] public required string ActivationBeforeSha256 { get; set; }
    [JsonRequired] public required string SeedHex { get; set; }
    [JsonRequired] public required string ActivationSignature { get; set; }
    [JsonRequired] public required long ObservedAtMs { get; set; }
    [JsonRequired] public ulong NextSequence { get; set; } = 1;
    [JsonRequired] public Dictionary<string,uint> PublicCounts { get; set; } = [];
    [JsonRequired] public Dictionary<string,uint> PersonalCounts { get; set; } = [];
}

public sealed record GuildTimedShopDraw(uint Group,uint SourceId,uint Sample,uint Attempt);
public sealed record GuildTimedShopWindow(long Sequence,long StartSeconds,long NextSeconds);
public sealed record GuildTimedShopGrantInput(byte[] World,byte[] Partners,ulong? NextHero,ulong? NextEquipment,
    HeartMethodProgress? Heart,SoulCoreProgress? Core,TitleState? Titles);
public sealed record GuildTimedShopReceipt(string Version,string SourceSha256,ulong AccountId,ushort Command,
    ulong Sequence,long AtMs,GuildExpectation Expected,ulong EconomyNextSequence,ulong ResearchNextSequence,ulong DungeonNextSequence,
    uint PlayerLevel,uint GuildLevel,long WindowSequence,uint SourceId,GuildTimedShopDraw[] Draws,
    uint PublicBefore,uint PersonalBefore,string BeforeStateSha256,string AfterStateSha256,byte[] Request,byte[] Response,
    GuildTimedShopGrantInput BeforeGrant,string AfterWorldSha256,string AfterPartnersSha256,ulong? AfterNextHero,ulong? AfterNextEquipment);
