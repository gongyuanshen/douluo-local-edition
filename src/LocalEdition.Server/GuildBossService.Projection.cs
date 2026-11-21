using DLHH.Protocol.Guild.V1;
namespace LocalEdition.Server;
public sealed partial class GuildBossService
{
    public GuildBossState GetState(ulong id,GuildBossStateRequest request)
    {
        var expected=GuildProtocol.Read(request);
        if(!request.Equals(GuildProtocol.Bind(new GuildBossStateRequest {EventId=request.EventId},expected)))throw Reject(DLHH.Protocol.Boot.V1.ResultCode.BadPayload,"Boss165 requires exact event and canonical captured membership.");
        new GuildService(store,clock,catalogRoot).SettleNow();
        var data=store.Read();var account=WorldService.RequireAccount(data,id);var now=clock.GetUtcNow();Gate(data,account,WorldService.ReadSavedWorld(account),expected,now.ToUnixTimeMilliseconds(),data.GuildBossRewards is not null);CurrentEvent(request.EventId,now);
        if(new GuildBossRewardService(store,clock,catalogRoot).Observe()){data=store.Read();account=WorldService.RequireAccount(data,id);Gate(data,account,WorldService.ReadSavedWorld(account),expected,now.ToUnixTimeMilliseconds(),true);}
        return State(data,id,expected,now);
    }
    private GuildBossState State(SaveData data,ulong id,GuildExpectation expected,DateTimeOffset now)=>Project(data,id,expected,now);
    public GuildBossState Project(SaveData data,ulong id,GuildExpectation expected,DateTimeOffset now,string? eventId=null,bool claimed=false)
    {
        eventId??=Event(now);var state=Require(data);var day=GuildBossRewardService.BusinessDay(eventId);var midnight=new DateTimeOffset(DateOnly.ParseExact(day,"yyyy-MM-dd").ToDateTime(TimeOnly.MinValue),TimeSpan.FromHours(8));
        var boss=catalog.Value.Boss(GuildBossCatalog.SelectBoss(day,Convert.FromHexString(state.SeedHex)));var player=state.Accounts.GetValueOrDefault(id)?.GetValueOrDefault(day);var purchased=player?.Purchased??0;var used=player?.Attempts??0;
        var guild=expected.GuildId==0?null:data.Guilds!.Guilds[expected.GuildId];var ranks=guild is null?[]:Ranks(data,expected.GuildId,day);var member=ranks.SingleOrDefault(row=>row.PlayerId==id);
        var result=new GuildBossState {Window=new() {EventId=eventId,OpensAtMs=(ulong)midnight.AddHours(6).ToUnixTimeMilliseconds(),ClosesAtMs=(ulong)midnight.AddHours(22).ToUnixTimeMilliseconds(),SettlesAtMs=(ulong)midnight.AddHours(22.5).ToUnixTimeMilliseconds()},
            BossDefinitionId=boss.Id,BossVisualId=boss.DisplayId,BossColor=boss.Color,BossName=boss.Name,MaximumHp=boss.MaximumHp,RemainingHp=boss.MaximumHp,
            AttackOpen=expected.GuildId!=0 && eventId==Event(now) && Open(now),ServerTimeMs=(ulong)now.ToUnixTimeMilliseconds(),PageClosesAtMs=(ulong)midnight.AddDays(1).ToUnixTimeMilliseconds(),RewardClaimed=claimed,
            GuildId=expected.GuildId,GuildName=guild?.Name??"",GuildLevel=guild is null?0:GuildService.EconomyLevel(data,expected.GuildId).Level,GuildDamage=ranks.Aggregate(0UL,(sum,row)=>checked(sum+row.Damage)),
            MemberDamage=member?.Damage??0,MemberRank=member?.Rank??0,RemainingAttempts=checked(3+purchased-used),PurchasedAttempts=purchased,PurchaseLimit=10,RemainingPurchases=checked(10-purchased)};
        result.PurchaseCosts.Add(Enumerable.Repeat(50UL,checked((int)(10-purchased))));result.MemberRanks.Add(ranks);
        result.RankRewards.Add(catalog.Value.RankRewards.Select(row=>new GuildRankRewardRule {MinimumRank=row.MinimumRank,MaximumRank=row.MaximumRank,Rewards={row.Rewards.Select(reward=>reward.Clone())}}));
        return GuildBossRewardEventsProtocol.Bind(GuildProtocol.Bind(result,expected),id,data.GuildBossRewards is not null,GuildBossRewardService.Pending(data,id));
    }
    private static GuildBossMemberRankEntry[] Ranks(SaveData data,ulong guild,string day)
    {
        var attacks=Receipts(data).Where(row=>row.Command==167 && row.Expected.GuildId==guild && row.BusinessDay==day).ToLookup(row=>row.AccountId);
        return data.Guilds!.Guilds[guild].Members.OrderBy(row=>row.Value.JoinedAtMs).ThenBy(row=>row.Key).Select(row=>
        {
            var identity=GuildService.CurrentMembership(data,row.Key);var receipts=attacks[row.Key].Where(r=>r.Expected.MembershipGeneration==identity.Generation).ToArray();
            var world=WorldService.ReadSavedWorld(WorldService.RequireAccount(data,row.Key));var role=world.Profile.Baseline.Role;
            return (Count:receipts.Length,Entry:new GuildBossMemberRankEntry {PlayerId=row.Key,PlayerName=role.Name,PlayerLevel=role.Level,AvatarId=role.AvatarId,CombatPower=world.Formation.Baseline.CombatPower,Damage=receipts.Aggregate(0UL,(sum,r)=>checked(sum+r.Damage))});
        }).Where(row=>row.Count!=0).OrderByDescending(row=>row.Entry.Damage).Select((row,index)=>{row.Entry.Rank=checked((uint)index+1);return row.Entry;}).ToArray();
    }
}
