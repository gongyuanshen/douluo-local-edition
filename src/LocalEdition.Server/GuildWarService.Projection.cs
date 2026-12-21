using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Guild.V1;
using Google.Protobuf;
namespace LocalEdition.Server;
public sealed partial class GuildWarService
{
    private static T Bind<T>(T message,ulong id,GuildExpectation e,string eventId)where T:IMessage<T>,new()=>GuildWarProtocol.Bind(message,id,e,eventId);
    public GuildWarState GetState(ulong id,GuildWarStateRequest q)
    {
        var e=GuildProtocol.Read(q);if(!q.Equals(GuildProtocol.Bind(new GuildWarStateRequest{EventId=q.EventId},e)))throw Reject(ResultCode.BadPayload,"War169 requires exact event and canonical captured membership.");
        var data=store.Read();var now=clock.GetUtcNow();var a=WorldService.RequireAccount(data,id);Gate(data,a,WorldService.ReadSavedWorld(a),e,now.ToUnixTimeMilliseconds());
        if(q.EventId!=GuildWarCatalog.Event(now)&&!Require(data).Events.ContainsKey(q.EventId))throw Reject(ResultCode.ActivityUnavailable,"Unknown War event.");
        Observe();return Project(store.Read(),id,e,now,q.EventId);
    }
    public GuildWarCityState GetCity(ulong id,GuildWarCityRequest q)
    {
        var e=GuildProtocol.Read(q);if(q.CityId!=1||q.TargetGuildId==0||!q.Equals(GuildProtocol.Bind(new GuildWarCityRequest{EventId=q.EventId,TargetGuildId=q.TargetGuildId,CityId=1},e)))throw Reject(ResultCode.BadPayload,"War170 requires exact event,target city1 and canonical membership.");
        var data=store.Read();var now=clock.GetUtcNow();var a=WorldService.RequireAccount(data,id);Gate(data,a,WorldService.ReadSavedWorld(a),e,now.ToUnixTimeMilliseconds());
        if(q.EventId!=GuildWarCatalog.Event(now)&&!Require(data).Events.ContainsKey(q.EventId))throw Reject(ResultCode.ActivityUnavailable,"Unknown War event.");
        Observe();return City(store.Read(),id,e,q.EventId,q.TargetGuildId,now);
    }
    private GuildWarCityState City(SaveData data,ulong id,GuildExpectation e,string eventId,ulong target,DateTimeOffset now)
    {
        var s=Require(data);var result=new GuildWarCityState{CityId=1,TargetGuildId=target,OwnerGuildId=target};
        var ev=s.Events.GetValueOrDefault(eventId);
        if(target!=e.GuildId&&(ev is null||!ev.Groups.Any(x=>x.Contains(e.GuildId)&&x.Contains(target))))throw Reject(ResultCode.BadPayload,"City target is outside the real matched group.");
        var day=ev?.Days.GetValueOrDefault(GuildDungeonService.Day(now))?.GetValueOrDefault(target);var signup=ev?.Signups.GetValueOrDefault(target);
        foreach(var rule in catalog.Towers.Values.OrderBy(x=>x.Id))
        {
            var actual=day?.Towers[rule.Id];var tower=new GuildWarTowerState{TowerId=rule.Id,MaximumHp=rule.MaximumHp,RemainingHp=actual?.Hp??rule.MaximumHp};
            var defenders=actual?.Defenders??signup?.Deployments.GetValueOrDefault(rule.Id)??[];
            foreach(var m in defenders.Where(x=>actual is null||actual.Losses[x.AccountId]<5))tower.Defenders.Add(new GuildWarDispatchEntry{DispatchId=m.AccountId,GuildId=target,PlayerId=m.AccountId,PlayerName=m.Name,PlayerLevel=m.Level,AvatarId=m.AvatarId,CityId=1,TowerId=rule.Id,CombatPower=m.Power,CreatedAtMs=(ulong)(signup?.AtMs??0),VipLevel=m.VipLevel});
            result.Towers.Add(tower);
        }
        return Bind(result,id,e,eventId);
    }
    public GuildWarState Project(SaveData data,ulong id,GuildExpectation e,DateTimeOffset now,string eventId)
    {
        var s=Require(data);var ev=s.Events.GetValueOrDefault(eventId);var currentPeriod=GuildWarCatalog.Period(now);var period=eventId==currentPeriod.EventId?currentPeriod:GuildWarCatalog.Period(new DateTimeOffset(DateOnly.ParseExact(eventId[4..],"yyyyMMdd").ToDateTime(new TimeOnly(9,1)),TimeSpan.FromHours(8)));var entry=new GuildService(store,clock,catalogRoot).Entry(data,id);var w=WorldService.ReadSavedWorld(WorldService.RequireAccount(data,id));
        var day=GuildDungeonService.Day(now);var player=s.Accounts.GetValueOrDefault(id)?.GetValueOrDefault(day);var used=player?.Used??0;var bought=player?.Purchased??0;var limit=catalog.MaximumPurchases(w.Profile.Baseline.VipLevel);var remainingPurchases=bought<limit?limit-bought:0u;
        var history=new AttackHistory(data);
        var attacks=history.ForEvent(eventId);
        var scores=new AttackScores(attacks,day);
        var finalGuild=ev is null?[]:scores.GuildRanks(ev);
        var finalMember=(ev is null?[]:scores.MemberRanks(ev)).ToDictionary(row=>row.AccountId);
        var ownGuild=finalGuild.SingleOrDefault(x=>x.GuildId==e.GuildId);var ownMember=finalMember.GetValueOrDefault(id);
        var result=new GuildWarState{Window=new(){EventId=eventId,OpensAtMs=(ulong)period.RegistrationOpensAt.ToUnixTimeMilliseconds(),ClosesAtMs=(ulong)period.SettlesAt.ToUnixTimeMilliseconds(),SettlesAtMs=(ulong)(ev?.SettlesAtMs??period.SettlesAt.ToUnixTimeMilliseconds())},Settled=ev is not null&&now.ToUnixTimeMilliseconds()>=ev.SettlesAtMs,SettledAtMs=ev is not null&&now.ToUnixTimeMilliseconds()>=ev.SettlesAtMs?(ulong)ev.SettlesAtMs:0,ServerTimeMs=(ulong)now.ToUnixTimeMilliseconds(),Guild=entry.Guild.Clone(),Membership=entry.Membership.Clone(),Registered=ev?.Signups.ContainsKey(e.GuildId)??false,GuildRank=ownGuild?.Rank??0,GuildScore=ownGuild?.Score??0,MemberRank=ownMember?.Rank??0,MemberTotalScore=ownMember?.Score??0,AttacksUsed=used,RemainingAttacks=checked(5+bought-used),PurchasedAttacks=bought,PurchaseLimit=limit,RemainingPurchases=remainingPurchases,TopCommentId=ev?.TopComments.GetValueOrDefault(e.GuildId)??0,OpponentAlgorithmId="GW-match-v1",OpponentBoundary=ev is not null&&ev.Matched&&ev.Signups.Count<2?"insufficient-real-guilds":"",Phase=eventId==currentPeriod.EventId?period.Phase:"settled",NextPhaseAtMs=(ulong)(eventId==currentPeriod.EventId?period.NextPhaseAt.ToUnixTimeMilliseconds():ev!.SettlesAtMs)};
        result.PurchaseCosts.Add(Enumerable.Range((int)bought,(int)remainingPurchases).Select(i=>(ulong)catalog.PurchasePrice((uint)i)));
        if(ev is not null)
        {
            if(ev.Signups.TryGetValue(e.GuildId,out var own))
            {
                var frozenDay=ev.Days.GetValueOrDefault(day)?.GetValueOrDefault(e.GuildId);result.DispatchesUsed=(uint)(frozenDay is null?own.Deployments.Values.Sum(x=>x.Length):frozenDay.Towers.Values.Sum(x=>x.Defenders.Length));result.RemainingDispatches=16-result.DispatchesUsed;
            }
            foreach(var row in finalGuild){var g=ev.Signups[row.GuildId];result.GuildRanks.Add(new GuildWarRankEntry{Rank=row.Rank,GuildId=row.GuildId,GuildName=g.Name,Score=row.Score,ZoneId=1,Icon=g.Icon,Level=g.Level});}
            var warAccounts=data.Accounts.ToDictionary(account=>account.AccountId);
            foreach(var g in ev.Signups.Values)foreach(var m in g.Eligible)
            {
                var row=finalMember.GetValueOrDefault(m.AccountId);var daily=scores.Today(m.AccountId);
                var rank=new GuildWarMemberRankEntry{Rank=row?.Rank??0,PlayerId=m.AccountId,PlayerName=m.Name,PlayerLevel=m.Level,AvatarId=m.AvatarId,CombatPower=m.Power,Role=(GuildRole)m.Role,TotalScore=row?.Score??0,DailyScore=daily,ZoneId=1,VipLevel=m.VipLevel};
                if(warAccounts.TryGetValue(m.AccountId,out var warAccount)&&warAccount.World is not null)
                    RankingTitleProtocol.Bind(rank,TitleService.RankingTitleId(data,warAccount,now));
                result.MemberRanks.Add(rank);if(g.GuildId==e.GuildId)result.GuildMemberScores.Add(rank.Clone());if(m.AccountId==id)result.MemberDailyScore=daily;
            }
            var group=ev.Groups.SingleOrDefault(x=>x.Contains(e.GuildId));
            foreach(var other in group??[]){result.Cities.Add(City(data,id,e,eventId,other,now));if(other==e.GuildId)continue;var g=ev.Signups[other];result.Opponents.Add(new GuildWarOpponentEntry{GuildId=other,ZoneId=1,GuildName=g.Name,Icon=g.Icon,Level=g.Level,MemberCount=(uint)g.FullRoster.Length,MemberLimit=(uint)g.FullRoster.Length});}
            foreach(var comment in ev.Comments.Where(x=>x.GuildId==e.GuildId).OrderByDescending(x=>x.Id==result.TopCommentId).ThenBy(x=>x.Id))result.Comments.Add(new GuildWarComment{CommentId=comment.Id,PlayerId=comment.AccountId,PlayerName=comment.Name,Message=comment.Message,CreatedAtMs=(ulong)comment.AtMs});
            foreach(var a in attacks.Where(x=>x.Expected.GuildId==e.GuildId||x.Battle!.DefenderGuildId==e.GuildId).OrderBy(x=>x.Sequence))
            {
                var b=a.Battle!;var attacker=ev.Signups[a.Expected.GuildId];var target=ev.Signups[b.DefenderGuildId];var m=attacker.Eligible.Single(x=>x.AccountId==a.AccountId);var record=new GuildWarBattleRecord{RecordId=a.Sequence,AttackerGuildId=attacker.GuildId,AttackerGuildName=attacker.Name,AttackerGuildIcon=attacker.Icon,AttackerPlayerId=a.AccountId,AttackerName=m.Name,TargetGuildId=target.GuildId,TargetGuildName=target.Name,TargetGuildIcon=target.Icon,CityId=1,TowerId=b.TowerId,Damage=b.HpBefore-b.HpAfter,RemainingHp=b.HpAfter,MaximumHp=catalog.Tower(b.TowerId).MaximumHp,Won=b.Won,CreatedAtMs=(ulong)a.AtMs};
                if(a.Expected.GuildId==e.GuildId)result.AttackRecords.Add(record);else result.DefenseRecords.Add(record);
                if(a.BusinessDay==day){if(a.Expected.GuildId==e.GuildId){result.GuildDailyScore+=b.AttackerScore;result.GuildDailyExperience+=b.Experience;}else result.GuildDailyScore+=b.DefenderScore;}
            }
        }
        foreach(var rule in catalog.AttackRewards)
        {
            var claimed=s.Claims.Contains($"{id}/{day}/{rule.Id}");var progress=history.Destructions(e.GuildId,day,rule.TowerId);var eligible=ev?.Days.GetValueOrDefault(day)?.GetValueOrDefault(e.GuildId)?.EligibleIds.Contains(id)??false;
            result.AttackRewards.Add(new GuildWarAttackRewardState{RewardId=rule.Id,TowerId=rule.TowerId,RequiredDestructions=rule.RequiredDestructions,Rewards={rule.Rewards.Select(x=>x.Clone())},Progress=progress,Claimed=claimed,Claimable=eligible&&progress>=rule.RequiredDestructions&&!claimed&&period.Phase=="active"});
        }
        var members=result.MemberRanks.OrderByDescending(x=>x.TotalScore).ThenBy(x=>ev!.Signups.Values.SelectMany(g=>g.Eligible).Single(m=>m.AccountId==x.PlayerId).JoinedAtMs).ThenBy(x=>x.PlayerId).ToArray();result.MemberRanks.Clear();result.GuildMemberScores.Clear();
        for(var index=0;index<members.Length;index++){var row=members[index];row.Rank=(uint)index+1;result.MemberRanks.Add(row);if(ev!.Signups.TryGetValue(e.GuildId,out var ownSignup)&&ownSignup.Eligible.Any(m=>m.AccountId==row.PlayerId))result.GuildMemberScores.Add(row.Clone());}
        var self=members.SingleOrDefault(x=>x.PlayerId==id);result.MemberRank=self?.Rank??0;result.MemberTotalScore=self?.TotalScore??0;
        result.RankRewards.Add(catalog.GuildRankRewards.Select(x=>new GuildRankRewardRule{MinimumRank=x.MinimumRank,MaximumRank=x.MaximumRank,Rewards={x.Rewards.Select(r=>r.Clone())}}));result.MemberRankRewards.Add(catalog.MemberRankRewards.Select(x=>new GuildRankRewardRule{MinimumRank=x.MinimumRank,MaximumRank=x.MaximumRank,Rewards={x.Rewards.Select(r=>r.Clone())}}));return Bind(result,id,e,eventId);
    }
}
