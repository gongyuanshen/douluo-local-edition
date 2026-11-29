using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed record SevenDayRebateWindow(ulong AccountId, long OpeningAtMs, bool ExistingRole, string CreationRequestHash);
public sealed record SevenDayRebateSpend(string OperationKey, string RecordSha256, byte[] BeforeAccount, ulong GrossCost,
    // Omitting false preserves the byte layout and HMAC of existing ledger rows.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ActualGuildDungeonDebit = false);
public sealed record SevenDayRebateState(string Version, string SourceSha256, string BeforeSaveSha256,
    long ActivatedAtMs, string[] BaselineOperationKeys, SevenDayRebateSpendingRules Rules,
    SevenDayRebateWindow[] Windows, SevenDayRebateSpend[] Spends, string Signature);
public sealed record SevenDayRebateClaim(string SourceSha256, long OpeningAtMs, ulong Spent, byte[] BeforeAccount,
    byte[] Request, int BeforeReceiptCount, string BeforeReceiptSha256);
