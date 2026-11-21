using System.Text.Json;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class TitleAcquisitionService
{
    private static ByteString Result(ulong accountId,string action,uint target,bool replayed,EnterWorldResponse world,TitleAcquisitionProgress progress,DateTimeOffset now)=>
        ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new{policy_id=TitleAcquisitionCatalog.Version,action,target_id=target,replayed,projection=Projection(accountId,world,progress,now)}));
    private static object Projection(ulong accountId,EnterWorldResponse world,TitleAcquisitionProgress stored,DateTimeOffset now)
    {
        var p=Settle(stored,now.ToUnixTimeMilliseconds());var level=world.Profile.Baseline.Role.Level;
        object Quote(uint title,uint token,string name,uint days,string route,string action,uint target,string period,ulong credit,ulong points,ulong wins,string reason)
        {
            if(reason!="blocked_s06"&&level<40)reason="level_40_required";
            return new{title_id=title,token_id=token,name,lifetime_days=days,route,action,target_id=target,period,
                available=reason=="",blocked_reason=reason,cost_credit=N(credit),cost_points=N(points),required_wins=N(wins)};
        }
        var titles=new TitleAcquisitionCatalog().Routes.Select(r=>
        {
            return r.Route switch
            {
                "local-weekly-finite-selection"=>Quote(r.TitleId,r.TokenId,r.Name,r.LifetimeDays,r.Route,"weekly-title",r.TitleId,p.BusinessWeek,0,0,100,p.WeeklyClaimed?"already_claimed":p.WeeklyWins<100?"insufficient_wins":""),
                "local-permanent-collection"=>Quote(r.TitleId,r.TokenId,r.Name,r.LifetimeDays,r.Route,"permanent-title",r.TitleId,"",200,0,200,p.PermanentClaimed.Contains(r.TitleId)?"already_claimed":p.TotalWins-p.SpentCredit<200?"insufficient_credit":""),
                "local-trial-score-store"=>Quote(r.TitleId,r.TokenId,r.Name,r.LifetimeDays,r.Route,"store-title",r.TitleId,p.BusinessDay,0,r.TitleId==111?500UL:2000UL,0,p.StoreBought.Contains(r.TitleId)?"already_claimed":p.TrialPoints<(r.TitleId==111?500UL:2000UL)?"insufficient_trial_points":""),
                "mine-normal-store"=>Quote(r.TitleId,r.TokenId,r.Name,r.LifetimeDays,r.Route,"",r.TitleId,"",0,0,0,"blocked_s06"),
                _=>throw new InvalidDataException("Unknown frozen acquisition route.")
            };
        }).ToArray();
        var gifts=TitleAcquisitionCatalog.Gifts.Select(g=>Quote(0,g.Key,"徽章试炼礼包"+(g.Key-950100),0,"local-badge-gift","badge-gift",g.Key,"",0,0,g.Value,
            p.GiftClaimed.Contains(g.Key)?"already_claimed":p.TotalWins<g.Value?"insufficient_wins":"")).ToArray();
        return new{policy_id=TitleAcquisitionCatalog.Version,source_sha256=TitleAcquisitionCatalog.SourceSha256,account_id=N(accountId),server_time_ms=N(checked((ulong)now.ToUnixTimeMilliseconds())),
            minimum_player_level=40,resource_type=65,business_day=p.BusinessDay,business_week=p.BusinessWeek,daily_wins=N(p.DailyWins),weekly_wins=N(p.WeeklyWins),total_wins=N(p.TotalWins),
            remaining_credit=N(p.TotalWins-p.SpentCredit),trial_points=N(p.TrialPoints),daily_claimed=p.DailyClaimed,weekly_claimed=p.WeeklyClaimed,
            permanent_claimed=p.PermanentClaimed,gift_claimed=p.GiftClaimed,store_bought=p.StoreBought,titles,gifts,
            daily_box=Quote(0,40422,"儿童节宝箱",0,"local-daily-box","daily-box",40422,p.BusinessDay,0,0,20,p.DailyClaimed?"already_claimed":p.DailyWins<20?"insufficient_wins":"")};
    }
}
