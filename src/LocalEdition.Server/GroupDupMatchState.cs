using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed class GroupDupMatchWorldState
{
    [JsonRequired] public required string Version { get; init; }
    [JsonRequired] public required string ContractSha256 { get; init; }
    [JsonRequired] public required string BeforeSaveSha256 { get; init; }
    [JsonRequired] public required ulong BeforeGroupDupSequence { get; init; }
    [JsonRequired] public required string BeforeGroupDupSha256 { get; init; }
    [JsonRequired] public required long ActivatedAtMs { get; init; }
    [JsonRequired] public Dictionary<ulong, GroupDupMatchTicket> Tickets { get; init; } = [];
    [JsonRequired] public required string Signature { get; set; }
}

public sealed record GroupDupMatchReceipt(string BeforeTicketsSha256, string AfterTicketsSha256,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GroupDupMatchSeek? Seek = null);

public sealed record GroupDupMatchSeek(ulong[] Online, GroupDupMatchCandidate[] OrderedSources,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GroupDupMatchRoom? Room = null);

public sealed record GroupDupMatchCandidate(ulong AccountId, ulong CombatPower, byte[] Role, byte[] Formation, uint HiddenWeapon);

public sealed record GroupDupMatchRoom(string Id, uint StageId, ulong Leader, ulong Member, long ExpiresAtMs, uint[] Chosen);
