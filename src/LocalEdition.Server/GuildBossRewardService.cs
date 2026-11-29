using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
namespace LocalEdition.Server;
public sealed partial class GuildBossRewardService(LocalStore store,TimeProvider clock,string catalogRoot)
{
    public const string Version="GB-rank-claim-v1";
    private readonly Lazy<GuildBossCatalog> catalog=new(()=>new(catalogRoot));
    private readonly Lazy<AcquisitionRewards> rewards=new(()=>new(catalogRoot));
    public static bool IsReceipt(OperationRecord record)=>record.GuildBossRewardReceipt is not null || record.ReceiptFormat==Version;
    private static IEnumerable<GuildBossRewardReceipt> Receipts(SaveData data)=>data.Operations.Values.Where(IsReceipt).Select(row=>row.GuildBossRewardReceipt!);
    private static string Hash<T>(T value)=>FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(value));
    private static string LedgerHash(GuildBossRewardWorldState state)=>Hash(new {state.Version,state.NextSequence,state.LastClaimAtMs,state.Claims});
    private static string ClaimKey(ulong id,string eventId)=>$"{id}/{eventId}";
    private static string Key(ulong id,ByteString op)=>$"{id}/168/{Convert.ToHexString(op.Span)}";
    private static CommandRejectedException Reject(ResultCode code,string message)=>new(code,message);
    private static GuildBossRewardWorldState Require(SaveData data)=>data.GuildBossRewards??throw Reject(ResultCode.ActivityUnavailable,"Boss daily rewards require explicit backed-up activation.");
    public static GuildBossRewardWorldState NewState(long at,string hash,ulong floor)=>new() {Version=Version,SourceSha256=GuildBossCatalog.SourceSha256,ActivatedAtMs=at,LastClaimAtMs=at,ActivationBeforeSha256=hash,ActivationSignature="",BossSequenceFloor=floor};
    private static string Sign<T>(SaveData data,T value)=>Convert.ToHexString(HMACSHA256.HashData((data.FormationReceiptAuthority??throw new InvalidDataException("Boss rewards require paired receipt authority.")).SigningKey,JsonSerializer.SerializeToUtf8Bytes(value)));
    private static string Signature(SaveData data,GuildBossRewardWorldState state)=>Sign(data,new {state.Version,state.SourceSha256,state.ActivatedAtMs,state.ActivationBeforeSha256,state.BossSequenceFloor});
    internal static void SealActivation(SaveData data)=>Require(data).ActivationSignature=Signature(data,Require(data));
    private static string SnapshotSignature(SaveData data,GuildBossRewardSnapshot snapshot)=>Sign(data,new {Version,SourceSha256=GuildBossCatalog.SourceSha256,snapshot.EventId,snapshot.SettlesAtMs,snapshot.ObservedAtMs,snapshot.GuildNextSequence,snapshot.BossNextSequence,snapshot.Rows});
    public static string BusinessDay(string eventId)
    {
        if(eventId is null || eventId.Length!=13 || !eventId.StartsWith("boss-",StringComparison.Ordinal) || !DateOnly.TryParseExact(eventId[5..],"yyyyMMdd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var day))throw Reject(ResultCode.BadPayload,"Boss historical event must be exactly boss-yyyyMMdd.");
        return day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
    }
    public static long SettlesAt(string eventId)=>new DateTimeOffset(DateOnly.ParseExact(BusinessDay(eventId),"yyyy-MM-dd",CultureInfo.InvariantCulture).ToDateTime(new TimeOnly(22,30)),TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
    public static GuildBossPendingReward[] Pending(SaveData data,ulong id)=>data.GuildBossRewards is not {} state?[]:state.Snapshots.Values.OrderBy(row=>row.EventId,StringComparer.Ordinal)
        .SelectMany(snapshot=>snapshot.Rows.Where(row=>row.AccountId==id && row.Rewards.Count!=0 && !state.Claims.ContainsKey(ClaimKey(id,snapshot.EventId))).Select(row=>new GuildBossPendingReward(snapshot.EventId,row.Membership.GuildId,row.Membership.MembershipGeneration,row.Rank,row.Damage,row.Rewards))).ToArray();
    public static ulong Earned(SaveData data,ulong id,GuildExpectation expected,string? day=null)=>Receipts(data).Where(row=>row.AccountId==id && row.AwardMembership==expected && (day is null || row.AwardBusinessDay==day)).Aggregate(0UL,(sum,row)=>checked(sum+row.Contribution));
    public bool Observe()
    {
        lock(store.SyncGate) return ObserveAt(clock.GetUtcNow());
    }

    internal bool ObserveAt(DateTimeOffset now)
    {
        // Keep the due decision under the commit lock so competing readers cannot publish an empty settlement.
        lock(store.SyncGate)
        {
            if(!store.ReadSettlementDecision(data=>data.GuildBossRewards is not null && Due(data,now).Length!=0))return false;
            return store.Commit(data=>SettleDue(data,now,catalogRoot));
        }
    }
    private static string[] Due(SaveData data,DateTimeOffset now)
    {
        var state=Require(data);return data.Operations.Values.Select(row=>row.GuildBossReceipt).OfType<GuildBossReceipt>().Where(row=>row.Command==167).Select(row=>GuildBossService.Event(DateTimeOffset.FromUnixTimeMilliseconds(row.AtMs))).Distinct(StringComparer.Ordinal)
            .Where(eventId=>SettlesAt(eventId)>=state.ActivatedAtMs && SettlesAt(eventId)<=now.ToUnixTimeMilliseconds() && !state.Snapshots.ContainsKey(eventId)).Order(StringComparer.Ordinal).ToArray();
    }
    public static bool SettleDue(SaveData data,DateTimeOffset now,string catalogRoot)
    {
        if(data.GuildBossRewards is null)return false;var due=Due(data,now);if(due.Length==0)return false;var changed=false;var catalog=new GuildBossCatalog(catalogRoot);var state=Require(data);
        var at=now.ToUnixTimeMilliseconds();
        var durableAt=Math.Max(Math.Max(state.ActivatedAtMs,state.LastClaimAtMs),Math.Max(data.GuildBoss!.ObservedAtMs,data.Guilds!.ObservedAtMs));
        foreach(var snapshot in state.Snapshots.Values)durableAt=Math.Max(durableAt,snapshot.ObservedAtMs);
        DurableClockBehindException.ThrowIfBehind("Guild boss reward settlement",at,durableAt);
        foreach(var eventId in due)
        {
            var snapshot=BuildSnapshot(data,catalog,eventId,at);state.Snapshots.Add(eventId,snapshot with {Signature=SnapshotSignature(data,snapshot)});changed=true;
        }
        return changed;
    }
    public static GuildBossRewardSnapshot BuildSnapshot(SaveData data,GuildBossCatalog catalog,string eventId,long observedAtMs)
    {
        var settles=SettlesAt(eventId);if(observedAtMs<settles)throw new InvalidDataException("Boss snapshot cannot precede22:30.");
        var guildPrefix=GuildService.OrganizationSequenceBefore(data,settles);
        var bossPrefix=checked(data.Operations.Values.Select(row=>row.GuildBossReceipt).OfType<GuildBossReceipt>().Where(row=>row.AtMs<settles).Select(row=>row.Sequence).DefaultIfEmpty(0UL).Max()+1);
        var day=BusinessDay(eventId);var attacks=data.Operations.Values.Select(row=>row.GuildBossReceipt).OfType<GuildBossReceipt>().Where(row=>row.Command==167 && row.BusinessDay==day && row.Sequence<bossPrefix).ToLookup(row=>row.AccountId);
        var participants=data.Accounts.Where(account=>account.World is not null).Select(account=>
        {
            var membership=GuildService.AuthorizationAt(data,account.AccountId,guildPrefix).Membership;
            var records=attacks[account.AccountId].Where(row=>row.Expected==membership).ToArray();
            var joined=membership.GuildId==0?0:data.Guilds!.MembershipHistory.Single(row=>row.AccountId==account.AccountId && row.GuildId==membership.GuildId && row.Generation==membership.MembershipGeneration).JoinedAtMs;
            return new {account.AccountId,Membership=membership,Joined=joined,Damage=records.Aggregate(0UL,(sum,row)=>checked(sum+row.Damage)),Attempts=checked((uint)records.Length)};
        }).Where(row=>row.Membership.GuildId!=0 && row.Attempts!=0).ToArray();
        var rows=participants.GroupBy(row=>row.Membership.GuildId).OrderBy(group=>group.Key).SelectMany(group=>group.OrderByDescending(row=>row.Damage).ThenBy(row=>row.Joined).ThenBy(row=>row.AccountId).Select((row,index)=>
        {
            var rank=checked((uint)index+1);var rewards=rank>100?[]:catalog.RankRewards.Single(band=>rank>=band.MinimumRank && rank<=band.MaximumRank).Rewards.Select(value=>value.Clone()).ToArray();
            return new GuildBossRewardRow(row.AccountId,row.Membership,row.Joined,row.Damage,row.Attempts,rank,rewards);
        })).ToArray();
        return new(eventId,settles,observedAtMs,guildPrefix,bossPrefix,rows,"");
    }
    private static GuildExpectation Request(GuildBossTargetRequest request)
    {
        if(request.Context is null)throw Reject(ResultCode.BadPayload,"Boss168 requires canonical captured current membership.");var expected=GuildProtocol.Read(request.Context);_=BusinessDay(request.EventId);
        if(request.Context.OpId.Length!=16 || request.Quantity!=1 || !request.Equals(new GuildBossTargetRequest {Context=GuildProtocol.Bind(new GuildCommandContext {OpId=request.Context.OpId},expected),EventId=request.EventId,Quantity=1}))throw Reject(ResultCode.BadPayload,"Boss168 requires exact historical event,16-byte op_id,quantity1 and canonical captured current membership.");return expected;
    }
    public GuildBossMutationResponse Claim(ulong id,GuildBossTargetRequest request)
    {
        var expected=Request(request);var raw=request.ToByteArray();var hash=FormationReceiptPolicy.Hash(raw);var key=Key(id,request.Context.OpId);
        new GuildService(store,clock,catalogRoot).SettleNow();
        return store.Commit(data=>
        {
            var state=Require(data);var account=WorldService.RequireAccount(data,id);var world=WorldService.ReadSavedWorld(account);var now=clock.GetUtcNow();var at=now.ToUnixTimeMilliseconds();GuildProtocol.Require(data,id,expected);
            if(account.GuildBossRewardRuleVersion!=Version || data.GuildBoss is null)throw new InvalidDataException("Boss reward role/domain activation is incomplete.");
            if(at<state.LastClaimAtMs || at<data.GuildBoss.ObservedAtMs || at<data.Guilds!.ObservedAtMs || at<data.GuildEconomy!.ObservedAtMs || at<data.GuildResearch!.ObservedAtMs || at<data.GuildDungeon!.ObservedAtMs || state.Snapshots.Values.Any(row=>row.ObservedAtMs>at) || (ulong)at<world.Ready.ServerTimeMs || account.ObservedWorldInteractionAtMs>(ulong)at)throw new InvalidDataException("Boss claim clock precedes durable observation.");
            foreach(var command in new[]{166,167})if(data.Operations.ContainsKey($"{id}/{command}/{Convert.ToHexString(request.Context.OpId.Span)}"))throw Reject(ResultCode.RequestConflict,"Boss op_id already belongs to an attack/purchase command.");
            SettleDue(data,now,catalogRoot);
            if(data.Operations.TryGetValue(key,out var old))
            {
                ValidateCommitted(data,key,old);if(old.RequestSha256!=hash || old.GuildBossRewardReceipt!.Expected!=expected)throw Reject(ResultCode.RequestConflict,"Boss168 op_id has different exact parameters.");
                var replay=GuildBossMutationResponse.Parser.ParseFrom(old.Response);replay.Replayed=true;replay.State=Projection(data,id,expected,now,request.EventId,true);rewards.Value.Reconcile(replay.Grant,world);replay.Grant=GuildResearchPublication.Stamp(replay.Grant,new GuildService(store,clock,catalogRoot).Entry(data,id),id,world.Formation.Baseline.CombatPower);return replay;
            }
            if(!state.Snapshots.TryGetValue(request.EventId,out var snapshot))throw Reject(ResultCode.ActivityUnavailable,"This Boss event has no eligible completed22:30 snapshot.");
            var award=snapshot.Rows.SingleOrDefault(row=>row.AccountId==id);if(award is null || award.Rewards.Count==0)throw Reject(ResultCode.ActivityUnavailable,"This account has no source rank reward in the frozen event.");
            if(state.Claims.ContainsKey(ClaimKey(id,request.EventId)))throw Reject(ResultCode.RequestConflict,"This permanent Boss rank reward is already claimed.");
            var before=LedgerHash(state);var input=new GuildDungeonChapterGrantInput(world.ToByteArray(),account.PartnerState!,account.NextHeroInstanceId,account.NextEquipmentInstanceId,account.HeartMethods,account.SoulCore,account.Titles);
            var grant=rewards.Value.Grant(account,world,now,award.Rewards);var sequence=state.NextSequence;state.Claims.Add(ClaimKey(id,request.EventId),sequence);state.NextSequence=checked(sequence+1);state.LastClaimAtMs=at;account.World=world.ToByteArray();account.ObservedWorldInteractionAtMs=(ulong)at;
            var receipt=new GuildBossRewardReceipt(Version,GuildBossCatalog.SourceSha256,id,168,sequence,at,expected,data.Guilds.NextSequence,data.GuildEconomy.NextSequence,data.GuildResearch.NextSequence,data.GuildDungeon.NextSequence,request.EventId,Hash(snapshot),award.Membership,BusinessDay(request.EventId),award.Rewards.Where(row=>row.RewardType==57).Aggregate(0UL,(sum,row)=>checked(sum+row.Quantity)),before,LedgerHash(state),raw,[],input,FormationReceiptPolicy.Hash(account.World),FormationReceiptPolicy.Hash(account.PartnerState!),account.NextHeroInstanceId,account.NextEquipmentInstanceId);
            var record=new OperationRecord {ReceiptFormat=Version,GuildBossRewardReceipt=receipt,RequestSha256=hash,Response=[],CommittedAtMs=at};data.Operations.Add(key,record);
            grant=GuildResearchPublication.Stamp(grant,new GuildService(store,clock,catalogRoot).Entry(data,id),id,world.Formation.Baseline.CombatPower);var response=GuildProtocol.Bind(new GuildBossMutationResponse {State=Projection(data,id,expected,now,request.EventId,true),Grant=grant},expected);record.Response=response.ToByteArray();record.GuildBossRewardReceipt=receipt with {Response=record.Response};store.RegisterFinalReceipt(data,key,record);return response;
        });
    }
    private GuildBossState Projection(SaveData data,ulong id,GuildExpectation expected,DateTimeOffset now,string eventId,bool claimed)=>new GuildBossService(store,clock,catalogRoot).Project(data,id,expected,now,eventId,claimed);
}
