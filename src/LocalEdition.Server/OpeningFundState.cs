namespace LocalEdition.Server;

public sealed record OpeningFundAccountState(string SourceSha256, long OpeningAtMs, long PurchasedAtMs,
    List<uint> ClaimedReturns, List<uint> ClaimedWelfare);
public sealed record OpeningFundTransaction(string SourceSha256, long OpeningAtMs, byte[] BeforeAccount,
    byte[] Request, int BeforeReceiptCount, string BeforeReceiptSha256);
public sealed record OpeningFundActivation(string Version, string SourceSha256, string BeforeSaveSha256,
    long AtMs, int BeforeAuditCount, string BeforeAuditSha256);
