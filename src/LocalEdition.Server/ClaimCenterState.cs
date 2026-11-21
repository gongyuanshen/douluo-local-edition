namespace LocalEdition.Server;

public sealed record ClaimCenterAccountState(List<ClaimCenterEntry> Entries);
public sealed record ClaimCenterEntry(string SourceOperationKey, byte[] Reward, bool Claimed);
public sealed record ClaimCenterTransaction(string SourceSha256, byte[] BeforeAccount, byte[] Request,
    byte[][] SelectedEntryIds, string[] SourceOperationKeys, string[] SourceRecordHashes,
    int BeforeReceiptCount, string BeforeReceiptSha256, string AfterAccountSha256);
