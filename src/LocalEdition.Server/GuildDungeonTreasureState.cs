using System.Text.Json.Serialization;
namespace LocalEdition.Server;
public sealed class GuildDungeonTreasureWorldState
{
    [JsonRequired] public required string Version { get; set; }
    [JsonRequired] public required string SourceSha256 { get; set; }
    [JsonRequired] public required long ActivatedAtMs { get; set; }
    [JsonRequired] public required string ActivationBeforeSha256 { get; set; }
    [JsonRequired] public required string ActivationSignature { get; set; }
    [JsonRequired] public required string SeedHex { get; set; }
    [JsonRequired] public required long ObservedAtMs { get; set; }
    [JsonRequired] public ulong NextSequence { get; set; } = 1;
    [JsonRequired] public Dictionary<string,GuildDungeonTreasurePool> Pools { get; set; } = [];
    [JsonRequired] public Dictionary<string,ulong> Claims { get; set; } = [];
}
public sealed class GuildDungeonTreasurePool
{
    [JsonRequired] public uint[] Used { get; set; } = new uint[5];
    [JsonRequired] public Dictionary<uint,ulong> Positions { get; set; } = [];
}
public sealed record GuildDungeonTreasureDraw(uint Sample,uint Attempt,uint Ticket,uint Tier);
public sealed record GuildDungeonTreasureReceipt(string Version,string SourceSha256,ulong AccountId,ushort Command,
    ulong Sequence,long AtMs,GuildExpectation Expected,ulong EconomyNextSequence,ulong ResearchNextSequence,ulong DungeonNextSequence,
    uint PlayerLevel,uint GuildLevel,string BusinessDay,uint Chapter,uint Group,uint Position,GuildDungeonTreasureDraw Draw,
    string BeforeStateSha256,string AfterStateSha256,byte[] Request,byte[] Response,
    GuildDungeonChapterGrantInput BeforeGrant,string AfterWorldSha256,string AfterPartnersSha256,ulong? AfterNextHero,ulong? AfterNextEquipment);
