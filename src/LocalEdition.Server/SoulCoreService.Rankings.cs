using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.SoulCore.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SoulCoreService
{
    public ListSoulCoreRankingsResponse Rankings(ulong accountId,ListSoulCoreRankingsRequest request)
    {
        if(!request.Equals(new ListSoulCoreRankingsRequest{CrossServer=request.CrossServer}))throw Reject(ResultCode.BadPayload,"SoulCore rankings accept only the original explicit cross-server selection.");
        var captured=_store.ReadPublished(accountId,(data,_)=>
        {
            WorldService.ReadSavedWorld(WorldService.RequireAccount(data,accountId));
            // The actual configured local service has exactly zone1. Both scopes therefore contain the same real accounts.
            var ranked=data.Accounts.Where(x=>x.World is not null&&x.SoulCore is not null&&x.SoulCore.Charts.Count>0)
                .OrderByDescending(x=>x.SoulCore!.FigureCount).ThenByDescending(x=>x.SoulCore!.Charts.Count).ThenBy(x=>x.AccountId).ToArray();
            var now=_clock.GetUtcNow();var response=new ListSoulCoreRankingsResponse();
            for(var index=0;index<ranked.Length;index++)
            {
                var account=ranked[index];var world=WorldService.ReadSavedWorld(account);var role=world.Profile.Baseline.Role;
                var protagonist=world.Heroes.SelectMany(x=>x.BaselineChunk.Heroes).Single(x=>x.HeroInstanceId==1);
                var appearance=_rewards.Growth.PartnerBattle.Appearance(protagonist.HeroDefinitionId,protagonist.BreakthroughLevel,protagonist.AscensionLevel);
                var row=new SoulCoreRankingEntry{Rank=checked((uint)index+1),PlayerId=role.PlayerId,PlayerName=role.Name,AvatarId=role.AvatarId,Color=appearance.DisplayQuality,FightFigureCount=account.SoulCore!.FigureCount,ActivatedCount=checked((uint)account.SoulCore.Charts.Count)};
                RankingTitleProtocol.Bind(row,TitleService.RankingTitleId(data,account,now));
                response.Rankings.Add(row);
            }
            return response.ToByteArray();
        });return ListSoulCoreRankingsResponse.Parser.ParseFrom(captured.Payload.Span);
    }
}
