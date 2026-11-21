using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed class ChatWorldState
{
    [JsonRequired] public required string Version { get; set; }
    [JsonRequired] public required long ActivatedAtMs { get; set; }
    [JsonRequired] public required string ActivationBeforeSha256 { get; set; }
    [JsonRequired] public required long ObservedAtMs { get; set; }
    [JsonRequired] public ulong NextSequence { get; set; } = 1;
    [JsonRequired] public List<ChatMessageRecord> Messages { get; set; } = [];
}

public sealed record ChatMessageRecord(ulong AccountId, ulong TargetAccountId, ulong Sequence, byte[] Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ulong? GuildId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ulong? MembershipGeneration = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] uint? TeamId = null);
public sealed record ChatReceipt(string Version, ulong AccountId, ulong TargetAccountId, ulong Sequence,
    long AtMs, long PreviousSentAtMs, byte[] Request, byte[] Response, byte[] Message, byte[] Speaker, byte[]? Target,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ulong? GuildId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ulong? MembershipGeneration = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] uint? TeamId = null);
