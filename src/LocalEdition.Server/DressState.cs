using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed class DressState
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TimedDressState? Timed { get; set; }
    public required string Version { get; set; }
    public Dictionary<uint, DressInvestment> Investments { get; set; } = [];
}

public sealed class DressInvestment
{
    public required uint OriginalCommodityId { get; set; }
    // A later activation of the same definition must invalidate its former reset preview.
    public required string ActivationOperationId { get; set; }
    public List<DressPaidCost> Costs { get; set; } = [];
}

public sealed record DressPaidCost(string Kind, uint RewardType, uint DefinitionId, ulong Quantity);
public sealed record DressReceipt(string Version, string SourceSha256, string PolicySha256, ulong AccountId, ushort Command,
    byte[] Request, byte[] Response, byte[] WorldBefore, byte[] WorldAfter, byte[] StateBefore, byte[] StateAfter, long CommittedAtMs);
public sealed record DressPreview(string Version, string SourceSha256, string PolicySha256, ulong AccountId,
    uint DressId, ulong ExpiresAtMs, string PreviewOperationId, string Fingerprint);

public sealed class TimedDressState
{
    public required string SourceSha256 { get; set; }
    public ulong Sequence { get; set; }
    public long AcceptedAtMs { get; set; }
    public Dictionary<uint, byte[]> Dormant { get; set; } = [];
}
