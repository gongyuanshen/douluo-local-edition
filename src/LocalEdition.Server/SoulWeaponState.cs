namespace LocalEdition.Server;

public sealed class SoulWeaponState
{
    public required string Version { get; set; }
    public ulong NextInstanceId { get; set; } = 1;
    public Dictionary<ulong, SoulWeaponInvestment> Investments { get; set; } = [];
    public Dictionary<string, SoulWeaponWashSession> WashSessions { get; set; } = [];
}

public sealed class SoulWeaponInvestment
{
    public required uint OriginalDefinitionId { get; set; }
    public required string Origin { get; set; }
    public List<SoulWeaponPaidCost> Costs { get; set; } = [];
}

public sealed record SoulWeaponPaidCost(string Kind, uint RewardType, uint DefinitionId, ulong Quantity);
public sealed class SoulWeaponWashSession
{
    public required ulong InstanceId { get; set; }
    public uint Processed { get; set; }
    public bool Stopped { get; set; }
    public required string Fingerprint { get; set; }
}
public sealed record SoulWeaponDraw(int Upper, int Value);
public sealed record SoulWeaponReceipt(string Version, string SourceSha256, string PolicySha256, ulong AccountId, ushort Command,
    byte[] Request, byte[] Response, byte[] WorldBefore, byte[] WorldAfter, byte[] StateBefore, byte[] StateAfter,
    SoulWeaponDraw[] Draws, long CommittedAtMs);
public sealed record SoulWeaponPreview(string Version, string SourceSha256, string PolicySha256, ulong AccountId,
    ulong ExpiresAtMs, uint Kind, ulong[] InstanceIds, uint TargetDefinitionId, string[] Fingerprints);
