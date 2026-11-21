namespace LocalEdition.Server;

public sealed record FestivalSendActivation(
    string Version,
    string SourceSha256,
    string NoticeSourceSha256,
    string BackupSha256,
    string BackupPath,
    long ActivatedAtMs,
    int ReceiptCountAtActivation,
    string ReceiptRegistrySha256);

public sealed record FestivalSendSupplyPurchase(
    uint OfferId,
    uint Quantity,
    byte[] BeforeAccount,
    string AfterWorldSha256,
    string AfterPartnerSha256);

public sealed record FestivalSendActorSnapshot(
    ulong PlayerId,
    string Name,
    uint Quality);

public sealed record FestivalSendUseReceipt(
    string SourceSha256,
    string NoticeSourceSha256,
    ulong SenderAccountId,
    uint ItemDefinitionId,
    byte[] Request,
    byte[] BeforeSenderAccount,
    byte[]? BeforeReceiverAccount,
    ulong[] EligibleFriendIds,
    int? FriendRoll,
    ulong? ReceiverAccountId,
    int TemplateRoll,
    uint FestivalTemplateId,
    uint Dmtype,
    int SurpriseThresholdBp,
    int? SurpriseRoll,
    bool SurpriseGranted,
    ulong? SurpriseMailId,
    byte[]? FrozenMail,
    FestivalSendActorSnapshot SenderActor,
    FestivalSendActorSnapshot? TargetActor,
    string AfterSenderWorldSha256,
    string AfterSenderPartnerSha256,
    string? AfterReceiverWorldSha256);

public sealed record FestivalCandyUseReceipt(
    string SourceSha256,
    ulong AccountId,
    uint ItemDefinitionId,
    uint Quantity,
    byte[] Request,
    byte[] BeforeAccount,
    string AfterWorldSha256,
    string AfterPartnerSha256);
