using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed class DragonLegendWorldState
{
    [JsonRequired] public required string Version { get; init; }
    [JsonRequired] public required string ContractSha256 { get; init; }
    [JsonRequired] public required string SourceSha256 { get; init; }
    [JsonRequired] public required string BeforeActivationSha256 { get; init; }
    [JsonRequired] public required long ActivatedAtMs { get; init; }
    [JsonRequired] public required long ObservedAtMs { get; set; }
    [JsonRequired] public ulong Sequence { get; set; }
    [JsonRequired] public Dictionary<uint, DragonLegendTeamRecord> Teams { get; init; } = [];
    [JsonRequired] public Dictionary<string, DragonLegendInviteRecord> Invites { get; init; } = [];
    [JsonRequired] public Dictionary<ulong, DragonLegendMembership> Memberships { get; init; } = [];
    [JsonRequired] public Dictionary<ulong, DragonLegendPlayerRecord> Players { get; init; } = [];
    [JsonRequired] public Dictionary<string, DragonLegendBattleFact> Battles { get; init; } = [];
    [JsonRequired] public required string Signature { get; set; }
}

public sealed class DragonLegendTeamRecord
{
    [JsonRequired] public ulong Leader { get; set; }
    [JsonRequired] public bool Open { get; set; }
    [JsonRequired] public Dictionary<ulong, DragonLegendTeamMember> Members { get; init; } = [];
    [JsonRequired] public long CreatedAtMs { get; init; }
    [JsonRequired] public long UpdatedAtMs { get; set; }
    [JsonRequired] public long LatestInviteAtMs { get; set; }
    [JsonRequired] public long FightDeadlineAtMs { get; set; }
    [JsonRequired] public DragonLegendQueue? Queue { get; set; }
}

public sealed class DragonLegendTeamMember
{
    [JsonRequired] public required ulong Generation { get; init; }
    [JsonRequired] public required uint Position { get; set; }
    [JsonRequired] public bool Ready { get; set; }
}

public sealed record DragonLegendMembership(uint TeamId, ulong AccountId, long JoinedAtMs, ulong JoinedAfterChatSequence,
    long? LeftAtMs = null, ulong? LeftAfterChatSequence = null);

public sealed record DragonLegendQueue(string Id, long EnqueuedAtMs, long ExpiresAtMs);

public sealed record DragonLegendInviteRecord(uint TeamId, ulong Inviter, ulong InviterGeneration, ulong Target, long CreatedAtMs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Broadcast = false);

public sealed record DragonLegendReceipt(ulong AccountId, ulong Sequence, long AtMs, byte[] Request, string BeforeDomainSha256,
    string AfterDomainSha256, ulong ChatWatermark, ulong[] Online, DragonLegendBattleFact? Battle,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DragonLegendPurchaseFact? Purchase = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DragonLegendShopPurchaseFact? ShopPurchase = null);

internal sealed record DragonLegendTeamChatScope(uint TeamId, ulong MembershipGeneration, ulong JoinedAfterChatSequence);
