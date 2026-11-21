namespace LocalEdition.Server;

public sealed record TitleAcquisitionProgress(string Version,long LastAtMs,string BusinessDay,string BusinessWeek,
    ulong DailyWins,ulong WeeklyWins,ulong TotalWins,ulong SpentCredit,ulong TrialPoints,
    bool DailyClaimed,bool WeeklyClaimed,uint[] PermanentClaimed,uint[] GiftClaimed,uint[] StoreBought);
public sealed record TitleAcquisitionActivation(string Version,string SourceSha256,string PolicySha256,
    string BeforeSaveSha256,string BackupPath,long AtMs,int ExistingReceiptCount,ulong[] ExistingRoleIds);
public sealed record TitleAcquisitionWin(string Version,string SourceSha256,ulong AccountId,long AtMs,
    uint StageId,uint StageType,byte[] RoleBefore,bool Won,TitleAcquisitionProgress Before,TitleAcquisitionProgress After);
public sealed record TitleAcquisitionReceipt(string Version,string SourceSha256,ulong AccountId,long AtMs,
    byte[] Request,byte[] Response,TitleAcquisitionProgress Before,TitleAcquisitionProgress After,
    byte[] WorldBefore,byte[] WorldAfter,uint GrantedItem,uint[] InventoryDefinitionIds,WorldPublicationStamp Publication);
