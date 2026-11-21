using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed class GroupDupWorldState
{
    [JsonRequired] public required string Version { get; init; }
    [JsonRequired] public required string SourceSha256 { get; init; }
    [JsonRequired] public required string BeforeActivationSha256 { get; init; }
    [JsonRequired] public required long ActivatedAtMs { get; init; }
    [JsonRequired] public required long ObservedAtMs { get; set; }
    [JsonRequired] public ulong Sequence { get; set; }
    [JsonRequired] public Dictionary<string, GroupDupRoomRecord> Rooms { get; init; } = [];
    [JsonRequired] public Dictionary<string, GroupDupInviteRecord> Invites { get; init; } = [];
    [JsonRequired] public Dictionary<ulong, GroupDupPlayerRecord> Players { get; init; } = [];
    [JsonRequired] public required string Signature { get; set; }
}

public sealed class GroupDupRoomRecord
{
    [JsonRequired] public required ulong Leader { get; init; }
    [JsonRequired] public required uint Stage { get; init; }
    [JsonRequired] public required long ExpiresAtMs { get; init; }
    [JsonRequired] public ulong Member { get; set; }
    [JsonRequired] public uint[] Chosen { get; set; } = [];
    [JsonRequired] public string? BattleOperation { get; set; }
    [JsonRequired] public HashSet<ulong> Acknowledged { get; init; } = [];
}

public sealed record GroupDupInviteRecord(string RoomId, ulong Target, long CreatedAtMs);
public sealed class GroupDupPlayerRecord
{
    [JsonRequired] public Dictionary<uint, uint> SoloProgress { get; init; } = [];
    [JsonRequired] public ulong Score { get; set; }
    [JsonRequired] public string Day { get; set; } = "";
    [JsonRequired] public uint Remaining { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public GroupDupPurchaseDay? Purchases { get; set; }
}

public sealed record GroupDupReceipt(ulong AccountId, ulong Sequence, long AtMs, byte[] Request,
    string BeforeDomainSha256, string AfterDomainSha256, byte[]? Battle, Dictionary<ulong, GroupDupPersonalReceipt> Participants,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GroupDupMatchReceipt? Match = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GroupDupPurchaseFact? Purchase = null);

public sealed record GroupDupPersonalReceipt(byte[] Settlement, uint BeforeTimes, uint AfterTimes,
    ulong BeforeScore, ulong AfterScore, ulong BeforeCurrency, ulong AfterCurrency, ulong BeforeBox, ulong AfterBox);
