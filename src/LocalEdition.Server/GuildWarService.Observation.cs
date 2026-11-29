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
        var s=Require(data);
        DurableClockBehindException.ThrowIfBehind("GuildWar",now.ToUnixTimeMilliseconds(),s.ObservedAtMs);
        var before=Bytes(s);var sequence=s.NextSequence;
        if(!PrepareSystem(data,now))return false;
        s.NextSequence=checked(sequence+1);s.ObservedAtMs=now.ToUnixTimeMilliseconds();var after=Bytes(s);
        var receipt=new GuildWarSystemReceipt(sequence,now.ToUnixTimeMilliseconds(),FormationReceiptPolicy.Hash(before),after,"");
        s.SystemReceipts.Add(receipt with{Signature=Sign(data,JsonSerializer.SerializeToUtf8Bytes(receipt))});return true;
    }
    public bool Observe()
    {
        if(!store.ReadSettlementDecision(data=>
        {
            var now=clock.GetUtcNow();
            if(!NeedsObservation(data,now))return false;
            DurableClockBehindException.ThrowIfBehind("GuildWar",now.ToUnixTimeMilliseconds(),Require(data).ObservedAtMs);
            return true;
        }))return false;
        return store.Commit(data=>Observe(data,clock.GetUtcNow()));
    }
    private static bool NeedsObservation(SaveData data,DateTimeOffset now)
    {
        if(data.GuildWar is not {} s)return false;
        if(s.Events.Values.Any(x=>x.SettlesAtMs<=now.ToUnixTimeMilliseconds()&&!s.FinalSettlements.Contains(x.EventId)))return true;
        var p=GuildWarCatalog.Period(now);return s.Events.TryGetValue(p.EventId,out var ev)&&now>=p.RegistrationClosesAt&&now<p.SettlesAt&&(!ev.Matched||now.ToOffset(TimeSpan.FromHours(8)).Hour>=9&&!ev.Days.ContainsKey(GuildDungeonService.Day(now)));
    }
    internal sealed class AttackHistory
    {
        private readonly ILookup<string,GuildWarReceipt> _events;
        private readonly Lazy<Dictionary<(ulong Guild,string Day,uint Tower),ulong[]>> _destructions;

        internal AttackHistory(SaveData data)
        {
            _events=Receipts(data).Where(row=>row.Command==176)
                .Select(row=>row.Battle is null?throw new InvalidDataException("War attack lacks its frozen score facts."):row)
                .ToLookup(row=>row.EventId,StringComparer.Ordinal);
            _destructions=new(()=>_events.SelectMany(group=>group).Where(row=>row.Battle is {HpBefore:>0,HpAfter:0})
                .GroupBy(row=>(row.Expected.GuildId,row.BusinessDay,row.Battle!.TowerId))
                .ToDictionary(group=>group.Key,group=>group.Select(row=>row.Sequence).Order().ToArray()));
        }

        internal IEnumerable<GuildWarReceipt> ForEvent(string eventId)=>_events[eventId];

        internal uint Destructions(ulong guild,string day,uint tower,ulong? beforeSequence=null)
        {
            if(!_destructions.Value.TryGetValue((guild,day,tower),out var rows))return 0;
            if(beforeSequence is null)return (uint)rows.Length;
            var lo=0;var hi=rows.Length;
            while(lo<hi)
            {
                var mid=lo+(hi-lo)/2;
                if(rows[mid]<beforeSequence.Value)lo=mid+1;else hi=mid;
            }
            return (uint)lo;
        }
    }

    internal sealed class AttackScores
    {
        private readonly Dictionary<ulong,(ulong Score,ulong Reached)> _guilds=[];
        private readonly Dictionary<ulong,ulong> _members=[];
        private readonly Dictionary<ulong,ulong> _today=[];

        internal AttackScores(IEnumerable<GuildWarReceipt> attacks,string? day=null)
        {
            foreach(var row in attacks)
            {
                var battle=row.Battle??throw new InvalidDataException("War attack lacks its frozen score facts.");
                AddGuild(row.Expected.GuildId,battle.AttackerScore,row.Sequence);
                AddGuild(battle.DefenderGuildId,battle.DefenderScore,row.Sequence);
                AddMember(_members,row.AccountId,battle.AttackerScore);
                AddMember(_members,battle.DefenderId,battle.DefenderScore);
                if(row.BusinessDay==day)
                {
                    AddMember(_today,row.AccountId,battle.AttackerScore);
                    AddMember(_today,battle.DefenderId,battle.DefenderScore);
                }
            }
        }

        private void AddGuild(ulong id,ulong score,ulong sequence)
        {
            var old=_guilds.GetValueOrDefault(id);
            _guilds[id]=(checked(old.Score+score),score>0?Math.Max(old.Reached,sequence):old.Reached);
        }

        private static void AddMember(Dictionary<ulong,ulong> scores,ulong id,ulong score) =>
            scores[id]=checked(scores.GetValueOrDefault(id)+score);

        internal ulong Today(ulong id)=>_today.GetValueOrDefault(id);

        internal GuildWarFinalGuildRank[] GuildRanks(GuildWarEventState ev) =>
            ev.Signups.Values.Where(row=>_guilds.ContainsKey(row.GuildId)).Select(row=>(Signup:row,Facts:_guilds[row.GuildId]))
                .OrderByDescending(row=>row.Facts.Score).ThenBy(row=>row.Facts.Reached).ThenBy(row=>row.Signup.GuildId)
                .Select((row,index)=>new GuildWarFinalGuildRank(row.Signup.GuildId,(uint)index+1,row.Facts.Score,
                    row.Signup.FullRoster.Select(member=>member.AccountId).ToArray())).ToArray();

        internal GuildWarFinalMemberRank[] MemberRanks(GuildWarEventState ev) =>
            ev.Signups.Values.SelectMany(row=>row.Eligible).Select(member=>(Member:member,Score:_members.GetValueOrDefault(member.AccountId)))
                .Where(row=>row.Score>0).OrderByDescending(row=>row.Score).ThenBy(row=>row.Member.JoinedAtMs).ThenBy(row=>row.Member.AccountId)
                .Select((row,index)=>new GuildWarFinalMemberRank(row.Member.AccountId,row.Member.GuildId,(uint)index+1,row.Score)).ToArray();
    }

    public static GuildWarFinalGuildRank[] FinalGuildRanks(SaveData data,string eventId) =>
        data.GuildWar is {} state && state.Events.TryGetValue(eventId,out var ev)
            ? new AttackScores(Receipts(data).Where(row=>row.Command==176 && row.EventId==eventId)).GuildRanks(ev) : [];

    public static GuildWarFinalMemberRank[] FinalMemberRanks(SaveData data,string eventId) =>
        data.GuildWar is {} state && state.Events.TryGetValue(eventId,out var ev)
            ? new AttackScores(Receipts(data).Where(row=>row.Command==176 && row.EventId==eventId)).MemberRanks(ev) : [];
    private static uint Destructions(SaveData data,ulong guild,string day,uint tower)=>(uint)Receipts(data).Count(x=>x.Command==176&&x.Expected.GuildId==guild&&x.BusinessDay==day&&x.Battle!.TowerId==tower&&x.Battle.HpBefore>0&&x.Battle.HpAfter==0);
}
