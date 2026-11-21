namespace LocalEdition.Server;

public sealed record GroupDupPurchaseActivation(string Version, string ContractSha256, string SourceSha256, string BeforeSaveSha256,
    ulong BeforeGroupDupSequence, string BeforeGroupDupSha256, long AtMs, string Signature);

public sealed record GroupDupPurchaseDay(string Day, uint Count);

public sealed record GroupDupPurchaseFact(string Day, uint VipLevel, uint Count, uint BoughtBefore, uint RemainingBefore, ulong ScoreBefore,
    uint Cost, ulong DiamondsBefore, ulong DiamondsAfter, ulong? WorldObservedBefore, byte[] WorldBefore, string WorldAfterSha256);
