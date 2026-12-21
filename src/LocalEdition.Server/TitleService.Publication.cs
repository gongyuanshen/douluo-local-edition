using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class TitleService
{
    private readonly Lazy<MineService> _publicationMine=new(()=>new(store,clock,catalogRoot));
    internal void WarmPublicationSources(SaveData data)
    {
        _ = _growth.Value;
        if(data.FormationReceiptAudit?.Mine is not null) _ = _publicationMine.Value;
    }
    internal byte[] PublishMine(SaveData data,ulong accountId,IMessage response,uint command,WorldPublicationStamp stamp,DateTimeOffset now)
    {
        if(command is not(142 or 143))throw new InvalidDataException("Mine current publication uses the existing commands142/143.");
        return PublishAt(data,accountId,response,command,stamp,now);
    }
    internal byte[] PublishItemUse(SaveData data,ulong accountId,IMessage response,uint command,WorldPublicationStamp stamp,DateTimeOffset now)
    {
        if(command is not(54 or 55 or 56))throw new InvalidDataException("Title source item consumers use the existing fixed, choice and random box commands54/55/56.");
        return PublishAt(data,accountId,response,command,stamp,now);
    }
    internal byte[] PublishAcquisition(SaveData data,ulong accountId,IMessage response,uint command,WorldPublicationStamp stamp,DateTimeOffset now)
    {
        if(command is not(258 or 259))throw new InvalidDataException("Title acquisition uses the existing feature-view commands258/259.");
        return PublishAt(data,accountId,response,command,stamp,now);
    }
    // The original operation stays byte-frozen. Commit the current projection with
    // its capture time so an acknowledged expiry survives reopen and clock rollback.
    private byte[] Publish(SaveData data,ulong accountId,IMessage response,uint command,WorldPublicationStamp stamp)
        =>PublishAt(data,accountId,response,command,stamp,clock.GetUtcNow());
    private byte[] PublishAt(SaveData data,ulong accountId,IMessage response,uint command,WorldPublicationStamp stamp,DateTimeOffset now)
    {
        if(data.FormationReceiptAudit?.Mine is not null)_publicationMine.Value.SettleDueInTransaction(data,now);
        var account=WorldService.RequireAccount(data,accountId);RequireInitialized(account);
        var world=WorldService.ReadSavedWorld(account);ResourceRecovery.Settle(world,now);world.Title.Baseline=Project(account.Titles!,now);
        world.Profile.Baseline.Role.AvatarId=EffectiveAvatarId(account.Titles!,world,now);
        ApplyGrowth(world,accountId,account.Titles!,new(account.PartnerState!,account.HeartMethods,SoulCoreService.CombatContext(account.SoulCore)),now);
        if(data.FormationReceiptAudit?.Mine is not null)_publicationMine.Value.RefreshWorld(data,account,world,now,stamp);
        var payload=TitleProtocol.Stamp(response,command,world,BadgeView(account.Titles!,world,now),stamp);
        account.World=world.ToByteArray();return payload;
    }
}
