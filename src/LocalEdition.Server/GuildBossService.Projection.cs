using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Profile.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
namespace LocalEdition.Server;
public sealed partial class GuildBossService
{
    public GuildBossState GetState(ulong id,GuildBossStateRequest request)
    {
        var expected=GuildProtocol.Read(request);
        if(!request.Equals(GuildProtocol.Bind(new GuildBossStateRequest {EventId=request.EventId},expected)))throw Reject(DLHH.Protocol.Boot.V1.ResultCode.BadPayload,"Boss165 requires exact event and canonical captured membership.");
        SaveData data;
        DateTimeOffset now;
        lock (store.SyncGate)
        {
            new GuildService(store,clock,catalogRoot).SettleNow();
            data = store.Read();
            now = clock.GetUtcNow();
            Authorize(data, now);
            CurrentEvent(request.EventId, now);
            // The page must not return a snapshot captured before another request settled the same event.
            if (new GuildBossRewardService(store,clock,catalogRoot).ObserveAt(now))
            {
                data = store.Read();
                Authorize(data, now);
            }
        }
        return State(data,id,expected,now);

        void Authorize(SaveData snapshot, DateTimeOffset observedAt)
        {
            var account = WorldService.RequireAccount(snapshot,id);
            Gate(snapshot,account,WorldService.ReadSavedWorld(account),expected,observedAt.ToUnixTimeMilliseconds(),
                snapshot.GuildBossRewards is not null);
        }
    }
    private GuildBossState State(SaveData data,ulong id,GuildExpectation expected,DateTimeOffset now)=>Project(data,id,expected,now);
    public GuildBossState Project(SaveData data,ulong id,GuildExpectation expected,DateTimeOffset now,string? eventId=null,bool claimed=false)
    {
        eventId??=Event(now);var state=Require(data);var day=GuildBossRewardService.BusinessDay(eventId);var midnight=new DateTimeOffset(DateOnly.ParseExact(day,"yyyy-MM-dd").ToDateTime(TimeOnly.MinValue),TimeSpan.FromHours(8));
        var boss=catalog.Value.Boss(GuildBossCatalog.SelectBoss(day,Convert.FromHexString(state.SeedHex)));var player=state.Accounts.GetValueOrDefault(id)?.GetValueOrDefault(day);var purchased=player?.Purchased??0;var used=player?.Attempts??0;
        var guild=expected.GuildId==0?null:data.Guilds!.Guilds[expected.GuildId];var ranks=guild is null?[]:Ranks(data,expected.GuildId,day,now);var member=ranks.SingleOrDefault(row=>row.PlayerId==id);
        var result=new GuildBossState {Window=new() {EventId=eventId,OpensAtMs=(ulong)midnight.AddHours(6).ToUnixTimeMilliseconds(),ClosesAtMs=(ulong)midnight.AddHours(22).ToUnixTimeMilliseconds(),SettlesAtMs=(ulong)midnight.AddHours(22.5).ToUnixTimeMilliseconds()},
            BossDefinitionId=boss.Id,BossVisualId=boss.DisplayId,BossColor=boss.Color,BossName=boss.Name,MaximumHp=boss.MaximumHp,RemainingHp=boss.MaximumHp,
            AttackOpen=expected.GuildId!=0 && eventId==Event(now) && Open(now),ServerTimeMs=(ulong)now.ToUnixTimeMilliseconds(),PageClosesAtMs=(ulong)midnight.AddDays(1).ToUnixTimeMilliseconds(),RewardClaimed=claimed,
            GuildId=expected.GuildId,GuildName=guild?.Name??"",GuildLevel=guild is null?0:GuildService.EconomyLevel(data,expected.GuildId).Level,GuildDamage=ranks.Aggregate(0UL,(sum,row)=>checked(sum+row.Damage)),
            MemberDamage=member?.Damage??0,MemberRank=member?.Rank??0,RemainingAttempts=checked(3+purchased-used),PurchasedAttempts=purchased,PurchaseLimit=10,RemainingPurchases=checked(10-purchased)};
        result.PurchaseCosts.Add(Enumerable.Repeat(50UL,checked((int)(10-purchased))));result.MemberRanks.Add(ranks);
        result.RankRewards.Add(catalog.Value.RankRewards.Select(row=>new GuildRankRewardRule {MinimumRank=row.MinimumRank,MaximumRank=row.MaximumRank,Rewards={row.Rewards.Select(reward=>reward.Clone())}}));
        return GuildBossRewardEventsProtocol.Bind(GuildProtocol.Bind(result,expected),id,data.GuildBossRewards is not null,GuildBossRewardService.Pending(data,id));
    }
    private static GuildBossMemberRankEntry[] Ranks(SaveData data,ulong guild,string day,DateTimeOffset now)
    {
        var attacks=Receipts(data).Where(row=>row.Command==167 && row.Expected.GuildId==guild && row.BusinessDay==day)
            .ToLookup(row=>(row.AccountId,row.Expected.MembershipGeneration));
        var participants=data.Guilds!.Guilds[guild].Members.OrderBy(row=>row.Value.JoinedAtMs).ThenBy(row=>row.Key)
            .Select(row=>(Id:row.Key,Key:(row.Key,GuildService.CurrentMembership(data,row.Key).Generation)))
            .Where(row=>attacks.Contains(row.Key)).ToArray();
        var owners=participants.Select(row=>row.Id).ToHashSet();
        var accounts=data.Accounts.Where(account=>owners.Contains(account.AccountId)).ToDictionary(account=>account.AccountId);
        return participants.Select(row=>
        {
            if(!accounts.TryGetValue(row.Id,out var account))throw Reject(ResultCode.InvalidCredentials,"World account is absent from the save.");
            var entry=ReadRankIdentity(account);
            entry.Damage=attacks[row.Key].Aggregate(0UL,(sum,receipt)=>checked(sum+receipt.Damage));
            RankingTitleProtocol.Bind(entry,TitleService.RankingTitleId(data,account,now));
            return entry;
        }).OrderByDescending(entry=>entry.Damage).Select((entry,index)=>{entry.Rank=checked((uint)index+1);return entry;}).ToArray();
    }

    private static GuildBossMemberRankEntry ReadRankIdentity(AccountRecord account)
    {
        if(account.World is null)throw Reject(ResultCode.RoleRequired,"The account has not created a role.");
        using var input=new CodedInputStream(account.World);
        ProfileDomainBlock? profile=null;
        FormationDomainBlock? formation=null;
        WorldReadyBarrier? ready=null;
        var profileTag=WireFormat.MakeTag(EnterWorldResponse.ProfileFieldNumber,WireFormat.WireType.LengthDelimited);
        var formationTag=WireFormat.MakeTag(EnterWorldResponse.FormationFieldNumber,WireFormat.WireType.LengthDelimited);
        var readyTag=WireFormat.MakeTag(EnterWorldResponse.ReadyFieldNumber,WireFormat.WireType.LengthDelimited);
        uint tag;
        while((tag=input.ReadTag())!=0)
        {
            if(tag==profileTag)input.ReadMessage(profile??=new());
            else if(tag==formationTag)input.ReadMessage(formation??=new());
            else if(tag==readyTag)input.ReadMessage(ready??=new());
            else input.SkipLastField();
        }
        var role=profile?.Baseline?.Role;
        var baseline=formation?.Baseline;
        if(role is null || role.PlayerId!=account.AccountId || ready is null || baseline is null)
            throw new InvalidDataException($"Saved world for guild boss participant {account.AccountId} lacks its role, formation or Ready barrier.");
        return new(){PlayerId=account.AccountId,PlayerName=role.Name,PlayerLevel=role.Level,AvatarId=role.AvatarId,
            CombatPower=baseline.CombatPower};
    }
}
