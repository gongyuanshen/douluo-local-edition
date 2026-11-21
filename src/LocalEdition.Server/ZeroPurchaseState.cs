namespace LocalEdition.Server;

public sealed record ZeroPurchaseAccountState(string SourceSha256, long WindowOpenedAtMs, List<ZeroPurchaseDebt> Purchases);
public sealed record ZeroPurchaseDebt(uint TierId, string PurchaseKey, long PurchasedAtMs, long DueAtMs, ulong Principal);
public sealed record ZeroPurchaseActivation(string Version, string SourceSha256, string BeforeSaveSha256, long AtMs,
    int BeforeReceiptCount, string BeforeReceiptSha256, ulong[] ExistingRoleIds);
public sealed record ZeroPurchaseTransaction(string SourceSha256, byte[] BeforeAccount, byte[] Request,
    int BeforeReceiptCount, string BeforeReceiptSha256);
public sealed record ZeroPurchaseEvent(string Kind, string SourceSha256, byte[] BeforeAccount, byte[] Cause,
    string PurchaseKey, int BeforeReceiptCount, string BeforeReceiptSha256);
public sealed record ZeroPurchaseMailClaim(string SourceSha256, byte[] BeforeAccount, byte[] Request,
    ulong[] ReadIds, ulong[] ClaimedIds, int BeforeReceiptCount, string BeforeReceiptSha256, string AfterAccountSha256);
