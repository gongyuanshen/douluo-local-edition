using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed record SourceMineAccountState(string SourceSha256, List<SourceMineAttempt> Attempts);
public sealed record SourceMineAttempt(uint Kind, uint Row, uint Tier, uint WireRow, long DailyDay, ulong Principal,
    string SelectionKey, long SelectedAtMs, string Status, long StartedAtMs, uint[] Rates, uint ExpiryRate,
    long SettledAtMs, ulong Proceeds, SourceMineOffer? Offer,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] uint LongStageSeconds = 0);
public sealed record SourceMineOffer(uint BandId, uint CandidateIndex, string Decision);
public sealed record SourceMineActivation(string Version, string SourceSha256, string BeforeSaveSha256, long AtMs,
    int BeforeReceiptCount, string BeforeReceiptSha256, ulong[] ExistingRoleIds);
public sealed record SourceMineTransaction(string SourceSha256, byte[] BeforeAccount, byte[] Request,
    long WindowOpenedAtMs, int[] Samples, int BeforeReceiptCount, string BeforeReceiptSha256,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] uint LongStageSeconds = 0);
public sealed record SourceMineEvent(string Kind, string SourceSha256, byte[] BeforeAccount, byte[] Cause,
    long WindowOpenedAtMs, string SelectionKey, int BeforeReceiptCount, string BeforeReceiptSha256);
