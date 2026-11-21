using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed class UserBarrageWorldState
{
    [JsonRequired] public required string Version { get; set; }
    [JsonRequired] public required long ActivatedAtMs { get; set; }
    [JsonRequired] public required string ActivationBeforeSha256 { get; set; }
    [JsonRequired] public required long ObservedAtMs { get; set; }
    [JsonRequired] public ulong NextSequence { get; set; } = 1;
    [JsonRequired] public List<UserBarrageMessageRecord> Messages { get; set; } = [];
}

public sealed record UserBarrageMessageRecord(ulong AccountId, ulong Sequence, byte[] Message);
public sealed record UserBarrageReceipt(string Version, ulong AccountId, ulong Sequence, long AtMs,
    long PreviousSentAtMs, uint Level, uint VipLevel, byte[] Request, byte[] Response, byte[] Message);
