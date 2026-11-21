using System.Text.Json;
namespace LocalEdition.Server;
public sealed partial class GuildWarService
{
    public static IReadOnlyList<ulong[]> Match(IEnumerable<GuildWarSignup> signups)
    {
        var rows=signups.OrderByDescending(x=>x.Eligible.Aggregate(0UL,(sum,m)=>checked(sum+m.Power))).ThenBy(x=>x.Sequence).ThenBy(x=>x.GuildId).Select(x=>x.GuildId).ToArray();
        if(rows.Length<2)return [];
        var groups=(rows.Length+4)/5;var size=rows.Length/groups;var remainder=rows.Length%groups;var result=new List<ulong[]>();var cursor=0;
        for(var i=0;i<groups;i++){var count=size+(i<remainder?1:0);result.Add(rows.Skip(cursor).Take(count).ToArray());cursor+=count;}return result;
    }
    private bool PrepareSystem(SaveData data,DateTimeOffset now,bool settle=true)
    {
        var s=Require(data);var p=GuildWarCatalog.Period(now);var changed=false;
        if(s.Events.TryGetValue(p.EventId,out var ev)&&now>=p.RegistrationClosesAt&&now<p.SettlesAt)
        {
            if(!ev.Matched){ev.Groups=Match(ev.Signups.Values).ToList();ev.Matched=true;changed=true;}
            var day=GuildDungeonService.Day(now);var local=now.ToOffset(TimeSpan.FromHours(8));
            if(local.Hour>=9&&!ev.Days.ContainsKey(day))
            {
                var days=new Dictionary<ulong,GuildWarGuildDay>();
                foreach(var id in ev.Groups.SelectMany(x=>x))
                {
                    var signup=ev.Signups[id];var towers=new Dictionary<uint,GuildWarTowerDay>();var assigned=signup.Deployments.Values.SelectMany(x=>x).Select(x=>x.AccountId).ToHashSet();
                    var remaining=new Queue<GuildWarMemberSnapshot>(signup.Eligible.Where(x=>!assigned.Contains(x.AccountId)).OrderByDescending(x=>x.Power).ThenBy(x=>x.JoinedAtMs).ThenBy(x=>x.AccountId));
                    for(uint tower=1;tower<=4;tower++)
                    {
                        var defenders=signup.Deployments.TryGetValue(tower,out var specified)?specified.ToList():[];
                        while(defenders.Count<4&&remaining.Count!=0)defenders.Add(remaining.Dequeue());
                        towers.Add(tower,new(){Hp=catalog.Tower(tower).MaximumHp,Defenders=defenders.ToArray(),Losses=defenders.ToDictionary(x=>x.AccountId,_=>0u)});
                    }
                    days.Add(id,new(){Towers=towers,EligibleIds=signup.Eligible.Select(x=>x.AccountId).ToArray()});
                }
                ev.Days.Add(day,days);changed=true;
            }
        }
        return settle&&GuildWarFinalRewards.SettleDue(data,now,catalogRoot)||changed;
    }
    private bool Observe(SaveData data,DateTimeOffset now)
    {
        var s=Require(data);var before=Bytes(s);var sequence=s.NextSequence;
        if(now.ToUnixTimeMilliseconds()<s.ObservedAtMs)throw new InvalidDataException("War observation precedes the durable clock.");
        if(!PrepareSystem(data,now))return false;
        s.NextSequence=checked(sequence+1);s.ObservedAtMs=now.ToUnixTimeMilliseconds();var after=Bytes(s);
        var receipt=new GuildWarSystemReceipt(sequence,now.ToUnixTimeMilliseconds(),FormationReceiptPolicy.Hash(before),after,"");
        s.SystemReceipts.Add(receipt with{Signature=Sign(data,JsonSerializer.SerializeToUtf8Bytes(receipt))});return true;
    }
    public bool Observe()
    {
        var now=clock.GetUtcNow();
        if(!store.ReadActivityProjection(data=>NeedsObservation(data,now)))return false;
        return store.Commit(data=>Observe(data,clock.GetUtcNow()));
    }
    private static bool NeedsObservation(SaveData data,DateTimeOffset now)
    {
        if(data.GuildWar is not {} s)return false;
        if(s.Events.Values.Any(x=>x.SettlesAtMs<=now.ToUnixTimeMilliseconds()&&!s.FinalSettlements.Contains(x.EventId)))return true;
        var p=GuildWarCatalog.Period(now);return s.Events.TryGetValue(p.EventId,out var ev)&&now>=p.RegistrationClosesAt&&now<p.SettlesAt&&(!ev.Matched||now.ToOffset(TimeSpan.FromHours(8)).Hour>=9&&!ev.Days.ContainsKey(GuildDungeonService.Day(now)));
    }
    private static IEnumerable<GuildWarReceipt> Attacks(SaveData data,string eventId)=>Receipts(data).Where(x=>x.EventId==eventId&&x.Command==176);
    public static GuildWarFinalGuildRank[] FinalGuildRanks(SaveData data,string eventId)
    {
        if(data.GuildWar is not {} state||!state.Events.TryGetValue(eventId,out var ev))return [];
        var attacks=Attacks(data,eventId).ToArray();var played=attacks.SelectMany(x=>new[]{x.Expected.GuildId,x.Battle!.DefenderGuildId}).ToHashSet();
        return ev.Signups.Values.Where(x=>played.Contains(x.GuildId)).Select(x=>
        {
            var facts=attacks.SelectMany(a=>new[]{(Guild:a.Expected.GuildId,Score:a.Battle!.AttackerScore,a.Sequence),(Guild:a.Battle.DefenderGuildId,Score:a.Battle.DefenderScore,a.Sequence)}).Where(a=>a.Guild==x.GuildId&&a.Score>0).ToArray();
            return (Signup:x,Score:facts.Aggregate(0UL,(sum,a)=>checked(sum+a.Score)),Reached:facts.Select(a=>a.Sequence).DefaultIfEmpty(0UL).Max());
        }).OrderByDescending(x=>x.Score).ThenBy(x=>x.Reached).ThenBy(x=>x.Signup.GuildId).Select((x,i)=>new GuildWarFinalGuildRank(x.Signup.GuildId,(uint)i+1,x.Score,x.Signup.FullRoster.Select(m=>m.AccountId).ToArray())).ToArray();
    }
    public static GuildWarFinalMemberRank[] FinalMemberRanks(SaveData data,string eventId)
    {
        if(data.GuildWar is not {} state||!state.Events.TryGetValue(eventId,out var ev))return [];
        var attacks=Attacks(data,eventId).ToArray();
        return ev.Signups.Values.SelectMany(x=>x.Eligible).Select(m=>
        {
            var score=attacks.Aggregate(0UL,(sum,a)=>checked(sum+(a.AccountId==m.AccountId?a.Battle!.AttackerScore:0)+(a.Battle!.DefenderId==m.AccountId?a.Battle.DefenderScore:0)));
            return (Member:m,Score:score);
        }).Where(x=>x.Score>0).OrderByDescending(x=>x.Score).ThenBy(x=>x.Member.JoinedAtMs).ThenBy(x=>x.Member.AccountId).Select((x,i)=>new GuildWarFinalMemberRank(x.Member.AccountId,x.Member.GuildId,(uint)i+1,x.Score)).ToArray();
    }
    private static uint Destructions(SaveData data,ulong guild,string day,uint tower)=>(uint)Receipts(data).Count(x=>x.Command==176&&x.Expected.GuildId==guild&&x.BusinessDay==day&&x.Battle!.TowerId==tower&&x.Battle.HpBefore>0&&x.Battle.HpAfter==0);
}
