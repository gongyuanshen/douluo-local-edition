using System.Text.Json.Serialization;
using DLHH.Protocol.Title.V1;
namespace LocalEdition.Server;

public sealed record TitleState(string Version,byte[] RawBaseline)
{
    [JsonIgnore] public uint SelectedTitleId=>TitleBaseline.Parser.ParseFrom(RawBaseline).ActiveTitleId;
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public TitleBadgeState? Badges {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public RoleProfileState? Profile {get;init;}
}
public sealed record TitleBadgeState(uint[] OwnedIds,uint EquippedId);
public sealed record RoleProfileAvatarUnlock(uint AvatarId,ulong ExpiresAtMs);
public sealed record RoleProfileState(uint RenameCount,uint AvatarFrameId,RoleProfileAvatarUnlock[] AvatarUnlocks);
public sealed record TitleStateTransition(TitleState Before,TitleState After,long AtMs);
public sealed record TitleBadgeReceipt(string Version,string SourceSha256,string PolicySha256,ulong AccountId,byte[] Request,
    TitleState Before,TitleState After,byte[] WorldBefore,byte[] WorldAfter,byte[] Response,long AtMs,WorldPublicationStamp Publication,TitleGrowthInputs Growth);
public sealed record TitleImportedAccount(ulong AccountId,byte[] RawBaseline);
public sealed record TitleActivation(string Version,string SourceSha256,string PolicySha256,string CatalogSha256,
    string BeforeSaveSha256,string BackupPath,long AtMs,TitleImportedAccount[] Accounts);
public sealed record TitleReceipt(string Version,string SourceSha256,string PolicySha256,ulong AccountId,byte[] Request,
    TitleState Before,TitleState After,byte[] WorldBefore,byte[] WorldAfter,byte[] Response,long AtMs,WorldPublicationStamp Publication)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public TitleGrowthInputs? Growth {get;init;}
}
public sealed record TitleGrowthInputs(byte[] Partners,HeartMethodProgress? HeartMethods,SoulCoreCombatContext? SoulCore);
