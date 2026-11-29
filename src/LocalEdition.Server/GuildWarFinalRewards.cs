using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.Resource.V1;
using Google.Protobuf;
using System.Text.Json;
namespace LocalEdition.Server;

public sealed record GuildWarFinalGuildRank(ulong GuildId,uint Rank,ulong Score,ulong[] AwardMemberIds);
public sealed record GuildWarFinalMemberRank(ulong AccountId,ulong GuildId,uint Rank,ulong Score);
public sealed record GuildWarFinalMailAward(string Key,string EventId,string Scope,ulong AccountId,ulong GuildId,uint Rank,
    ulong MailId,IReadOnlyList<ResourceRewardSummary> Rewards);

public static class GuildWarFinalRewards
{
    private static IEnumerable<(string Scope,ulong AccountId,ulong GuildId,uint Rank,IReadOnlyList<ResourceRewardSummary> Rewards)> Expected(GuildWarEventState period,string eventId,GuildWarCatalog catalog,GuildWarService.AttackHistory history)
    {
        var scores=new GuildWarService.AttackScores(history.ForEvent(eventId));
        foreach(var row in scores.GuildRanks(period))
        {
            if(row.Rank>100)continue;var reward=catalog.GuildRankRewards.Single(x=>row.Rank>=x.MinimumRank&&row.Rank<=x.MaximumRank);
            foreach(var id in row.AwardMemberIds)yield return ("guild-rank",id,row.GuildId,row.Rank,reward.Rewards);
        }
        foreach(var row in scores.MemberRanks(period))
        {
            if(row.Rank>100)continue;var reward=catalog.MemberRankRewards.Single(x=>row.Rank>=x.MinimumRank&&row.Rank<=x.MaximumRank);
            yield return ("member-rank",row.AccountId,row.GuildId,row.Rank,reward.Rewards);
        }
    }
    private static string Key(string eventId,string scope,ulong id)=>$"war/{eventId}/{scope}/{id}";
    private static uint Display(ResourceRewardSummary reward)=>reward.RewardType==95?50038u:reward.DefinitionId;
    public static bool SettleDue(SaveData data,DateTimeOffset now,string catalogRoot)
    {
        if(data.GuildWar is not {} state)return false;
        var due=state.Events.Values.Where(x=>x.SettlesAtMs<=now.ToUnixTimeMilliseconds()&&!state.FinalSettlements.Contains(x.EventId)).OrderBy(x=>x.SettlesAtMs).ToArray();
        if(due.Length==0)return false;var catalog=new GuildWarCatalog(catalogRoot);
        var history=new GuildWarService.AttackHistory(data);
        foreach(var period in due)
        {
            foreach(var row in Expected(period,period.EventId,catalog,history))
            {
                var key=Key(period.EventId,row.Scope,row.AccountId);
                if(state.FinalMailAwards.ContainsKey(key))throw new InvalidDataException("Guild War source award already exists before its unique settlement.");
                var account=WorldService.RequireAccount(data,row.AccountId);var world=WorldService.ReadSavedWorld(account);
                var mailId=checked(world.Mailbox.Baseline.Mails.Select(x=>x.MailId).DefaultIfEmpty(0UL).Max()+1);
                var mail=new MailEntry {MailId=mailId,Category=MailCategory.Battle,Title="宗门战排名奖励",
                    Content=$"{period.EventId} {(row.Scope=="guild-rank"?"宗门":"成员")}排名{row.Rank}，按本期冻结名单发放，奖励长期保留。",
                    CreatedAtMs=checked((ulong)period.SettlesAtMs),ExpiresAtMs=BeastService.PermanentRankMailExpiryMs};
                foreach(var reward in row.Rewards)mail.Attachments.Add(new MailAttachment {RewardType=reward.RewardType,DefinitionId=Display(reward),Quantity=reward.Quantity});
                world.Mailbox.Baseline.Mails.Add(mail);MailService.ValidateMailbox(world.Mailbox);account.World=world.ToByteArray();
                state.FinalMailAwards.Add(key,new(key,period.EventId,row.Scope,row.AccountId,row.GuildId,row.Rank,mailId,row.Rewards.Select(x=>x.Clone()).ToArray()));
            }
            state.FinalSettlements.Add(period.EventId);
        }
        return true;
    }
    public static void Validate(SaveData data,string catalogRoot)
    {
        if(data.GuildWar is not {} state)return;
        if(state.FinalMailAwards.Count==0&&state.FinalSettlements.Count==0)return;
        var catalog=new GuildWarCatalog(catalogRoot);var expectedKeys=new HashSet<string>(StringComparer.Ordinal);
        var history=new GuildWarService.AttackHistory(data);
        foreach(var eventId in state.FinalSettlements.Order(StringComparer.Ordinal))
        {
            if(!state.Events.TryGetValue(eventId,out var period))throw new InvalidDataException("Guild War final settlement references a missing event.");
            foreach(var row in Expected(period,eventId,catalog,history))
            {
                var key=Key(eventId,row.Scope,row.AccountId);expectedKeys.Add(key);
                if(!state.FinalMailAwards.TryGetValue(key,out var award)||award.Key!=key||award.EventId!=eventId||award.Scope!=row.Scope||award.AccountId!=row.AccountId||award.GuildId!=row.GuildId||award.Rank!=row.Rank||!award.Rewards.SequenceEqual(row.Rewards))throw new InvalidDataException("Guild War final mail differs from the actual source rank or frozen signup recipient.");
                var mail=WorldService.ReadSavedWorld(WorldService.RequireAccount(data,row.AccountId)).Mailbox.Baseline.Mails.SingleOrDefault(x=>x.MailId==award.MailId);
                if(mail is null||mail.CreatedAtMs!=checked((ulong)period.SettlesAtMs)||mail.ExpiresAtMs!=BeastService.PermanentRankMailExpiryMs||
                    !mail.Attachments.Select(x=>(x.RewardType,x.DefinitionId,x.Quantity)).SequenceEqual(row.Rewards.Select(x=>(x.RewardType,DefinitionId:Display(x),x.Quantity))))throw new InvalidDataException("Guild War actual mailbox differs from its source award anchor.");
            }
        }
        if(!expectedKeys.SetEquals(state.FinalMailAwards.Keys))throw new InvalidDataException("Guild War final mail has fabricated, duplicate or missing source recipients.");
        if(state.FinalMailAwards.Values.GroupBy(x=>x.AccountId).Any(group=>group.Select(x=>x.MailId).Distinct().Count()!=group.Count()))throw new InvalidDataException("Guild War scopes share a mailbox identity.");
    }
}
