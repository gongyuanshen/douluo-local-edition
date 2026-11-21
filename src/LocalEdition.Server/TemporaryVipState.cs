namespace LocalEdition.Server;

public sealed record TemporaryVipLayer(uint Level, long ExpiresAtMs);
public sealed record TemporaryVipAccountState(ulong AccountId, uint PermanentLevel, ulong PermanentExperience,
    TemporaryVipLayer[] Layers, long LastAtMs, ulong Sequence, string Signature);
public sealed record TemporaryVipActivation(string Version, string SourceSha256, string BeforeSaveSha256,
    long AtMs, int BeforeReceiptCount, string BeforeReceiptSha256, TemporaryVipAccountState[] Baselines, string Signature);
public sealed record TemporaryVipFact(string SourceSha256, string Kind, byte[] BeforeAccount, byte[] Request,
    int BeforeReceiptCount, string BeforeReceiptSha256, string AfterAccountSha256);
