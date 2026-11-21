using DLHH.Protocol.Guild.V1;
namespace LocalEdition.Server;
public sealed partial class GuildService
{
    public static (GuildExpectation Membership,GuildRole Role) AuthorizationAt(SaveData data,ulong id,ulong guildNextSequence)
    {
        _=Account(data,id);
        if(data.Guilds is null || guildNextSequence==0 || guildNextSequence>data.Guilds.NextSequence)throw new InvalidDataException("Guild authorization needs an exact protected organization prefix.");
        var guild=0UL;var generation=1UL;var role=GuildRole.Unspecified;
        var userEvents=data.Operations.Values.Where(IsReceipt).Select(row=>row.GuildReceipt!).Where(row=>row.Sequence<guildNextSequence)
            .Select(r=>(r.Sequence,User:(GuildReceipt?)r,Auto:(GuildAutoDissolveReceipt?)null));
        var autoEvents=(data.Guilds.AutoDissolveReceipts??[]).Where(row=>row.Sequence<guildNextSequence)
            .Select(a=>(a.Sequence,User:(GuildReceipt?)null,Auto:(GuildAutoDissolveReceipt?)a));
        foreach(var step in userEvents.Concat(autoEvents).OrderBy(row=>row.Sequence))
        {
            if(step.Auto is {} auto)
            {
                if(guild==auto.GuildId){guild=0;generation=checked(generation+1);role=GuildRole.Unspecified;}
                continue;
            }
            var r=step.User!;
            switch(r.Command)
            {
                case 18 when r.AccountId==id: guild=r.AfterMembership.GuildId;generation=checked(generation+1);role=GuildRole.Leader;break;
                case 23:
                    var review=ReviewGuildApplicationRequest.Parser.ParseFrom(r.Request);
                    if(review.Decision==GuildReviewDecision.Approve && review.ApplicantPlayerId==id){guild=r.Expected.GuildId;generation=checked(generation+1);role=GuildRole.Member;}break;
                case 24:
                    var change=ChangeGuildRoleRequest.Parser.ParseFrom(r.Request);if(change.TargetPlayerId==id)role=change.TargetRole;break;
                case 27 when r.AccountId==id: guild=0;generation=checked(generation+1);role=GuildRole.Unspecified;break;
                case 28:
                    if(GuildMemberCommandRequest.Parser.ParseFrom(r.Request).TargetPlayerId==id){guild=0;generation=checked(generation+1);role=GuildRole.Unspecified;}break;
                case 29:
                    var successor=GuildMemberCommandRequest.Parser.ParseFrom(r.Request).TargetPlayerId;
                    if(r.AccountId==id)role=GuildRole.Member;if(successor==id)role=GuildRole.Leader;break;
                case 30 when guild==r.Expected.GuildId: guild=0;generation=checked(generation+1);role=GuildRole.Unspecified;break;
                case 160:
                    var former=GuildMemberCommandRequest.Parser.ParseFrom(r.Request).TargetPlayerId;
                    if(former==id)role=GuildRole.Member;if(r.AccountId==id)role=GuildRole.Leader;break;
            }
        }
        return(new(guild,generation),role);
    }
}
