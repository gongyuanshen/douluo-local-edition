namespace LocalEdition.Server;

public sealed record GroupDupTitleDomainHead(ulong Sequence, string Sha256);

public sealed record GroupDupTitleActivation(string Version, string ContractSha256, string SourceSha256,
    string BeforeSaveSha256, long AtMs, int BeforeReceiptCount, string BeforeReceiptSha256,
    GroupDupTitleDomainHead BeforeGroup, GroupDupTitleDomainHead BeforeDragon, string Signature);

public sealed record GroupDupTitleBattleContext(string Version, DateOnly Week, int BeforeReceiptCount, string BeforeReceiptSha256,
    GroupDupTitleDomainHead BeforeGroup, GroupDupTitleDomainHead BeforeDragon);

public sealed record GroupDupFighterTitle(string Version, DateOnly Week, ulong AccountId, ulong Score, uint Rank,
    uint DefinitionId, uint DamageAddPpm, uint DamageReducePpm);
