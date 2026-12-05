using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed record LuckyDrawActivation(
    string Version,
    string SourceSha256,
    string BeforeSaveSha256,
    string BackupPath,
    long AtMs,
    int BeforeReceiptCount,
    string BeforeReceiptSha256);

public sealed record LuckyDrawDrawEntry(
    int Ordinal,
    int SlotIndex,
    int Roll,
    bool Featured,
    uint RewardType,
    uint DefinitionId,
    ulong Quantity);

public sealed record LuckyDrawTransaction(
    string SourceSha256,
    long OccurredAtMs,
    ulong AccountId,
    string RoleName,
    uint RoleColor,
    uint WindowId,
    string TierId,
    int Count,
    LuckyDrawDrawEntry[] Draws,
    byte[] WireRequest,
    byte[] BeforeAccount,
    string AfterWorldSha256,
    string AfterPartnersSha256);

public sealed record LuckyDrawBoxUseReceipt(
    string SourceSha256,
    ulong AccountId,
    uint ItemId,
    uint Quantity,
    RandomBoxDrawAudit[] Draws,
    byte[] WireRequest,
    byte[] BeforeAccount,
    string AfterWorldSha256,
    string AfterPartnersSha256,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? HomePublicationRetired = null);

public sealed record LuckyDrawStageDropAudit(
    string RuleVersion,
    string SourceSha256,
    uint WindowId,
    uint StageId,
    int UpperBound,
    int Sample,
    bool Granted);

public sealed record LuckyDrawSupplyPurchase(
    uint OfferId,
    uint Quantity,
    byte[] BeforeAccount,
    string AfterWorldSha256,
    string AfterPartnersSha256);

public readonly record struct LuckyDrawWindowEvaluation(
    bool IsOpen,
    uint WindowId,
    long StartsAtMs,
    long EndsAtMs);

public sealed class LuckyDrawActionPayload
{
    [JsonPropertyName("tier_id")]
    public string TierId { get; set; } = "";

    [JsonPropertyName("count")]
    public int Count { get; set; }

    [JsonPropertyName("window_id")]
    public uint WindowId { get; set; }
}
