using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GuildDungeonChapterRewardService(LocalStore store,TimeProvider clock,string catalogRoot)
{
    public const string Version="GD-chapter-claim-v1";
    private readonly Lazy<AcquisitionRewards> rewards=new(()=>new(catalogRoot));
    private readonly Lazy<GuildDungeonCatalog> catalog=new(()=>new(catalogRoot));
    public static GuildDungeonChapterRewardWorldState NewState(long at,string hash)=>new()
    {
        Version=Version,SourceSha256=GuildDungeonCatalog.SourceSha256,ActivatedAtMs=at,ObservedAtMs=at,
        ActivationBeforeSha256=hash,ActivationSignature=""
    };
    public static bool IsReceipt(OperationRecord record)=>record.GuildDungeonChapterRewardReceipt is not null || record.ReceiptFormat==Version;
    private static string Hash<T>(T value)=>FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(value));
    private static string Key(ulong id,ByteString op)=>$"{id}/234/{Convert.ToHexString(op.Span)}";
    private static string ClaimKey(ulong id,uint chapter)=>FormattableString.Invariant($"{id}/{chapter}");
    private static CommandRejectedException Reject(ResultCode code,string message)=>new(code,message);
    private static GuildDungeonChapterRewardWorldState Require(SaveData data)=>data.GuildDungeonChapterRewards??throw Reject(ResultCode.ActivityUnavailable,"Dungeon chapter rewards require explicit backed-up activation.");
    private static string ActivationSignature(SaveData data,GuildDungeonChapterRewardWorldState state)=>Convert.ToHexString(HMACSHA256.HashData(
        (data.FormationReceiptAuthority??throw new InvalidDataException("Chapter activation requires independently loaded receipt authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(new { state.Version,state.SourceSha256,state.ActivatedAtMs,state.ActivationBeforeSha256 })));
    internal static void SealActivation(SaveData data)=>Require(data).ActivationSignature=ActivationSignature(data,Require(data));
    public static bool Claimed(SaveData data,ulong id,uint chapter)=>data.GuildDungeonChapterRewards?.Claims.ContainsKey(ClaimKey(id,chapter))==true;
    private static IEnumerable<GuildDungeonChapterRewardReceipt> EarnedReceipts(SaveData data) =>
        data.Operations.Values.Where(IsReceipt).Select(row=>row.GuildDungeonChapterRewardReceipt!);
    private static ulong Contribution(IEnumerable<ResourceRewardSummary> rows) =>
        rows.Where(reward=>reward.RewardType==57).Aggregate(0UL,(income,reward)=>checked(income+reward.Quantity));
    private static ulong RewardContribution(GuildDungeonChapterRewardReceipt row) =>
        Contribution(GuildFeatureActionResponse.Parser.ParseFrom(row.Response).Grant.Rewards);
    public static ulong Earned(SaveData data,ulong id,GuildExpectation expected,string? day=null) =>
        EarnedReceipts(data).Where(row=>row.AccountId==id && row.Expected==expected &&
            (day is null || GuildDungeonService.Day(DateTimeOffset.FromUnixTimeMilliseconds(row.AtMs))==day))
            .Aggregate(0UL,(sum,row)=>checked(sum+RewardContribution(row)));
    internal static ILookup<(ulong AccountId,GuildExpectation Expected),GuildDungeonChapterRewardReceipt> EarnedIndex(SaveData data) =>
        EarnedReceipts(data).ToLookup(row=>(row.AccountId,row.Expected));
    internal static (ulong Total,ulong Daily) EarnedTotals(SaveData data,ulong id,GuildExpectation expected,string day) =>
        EarnedTotals(EarnedReceipts(data).Where(row=>row.AccountId==id && row.Expected==expected),day);
    internal static (ulong Total,ulong Daily) EarnedTotals(IEnumerable<GuildDungeonChapterRewardReceipt> rows,string day)
    {
        ulong total=0,daily=0;
        foreach(var row in rows)
        {
            var earned=RewardContribution(row);
            total=checked(total+earned);
            if(GuildDungeonService.Day(DateTimeOffset.FromUnixTimeMilliseconds(row.AtMs))==day)daily=checked(daily+earned);
        }
        return(total,daily);
    }
    private static void Request(GuildFeatureActionRequest request,GuildExpectation expected)
    {
        if(request.OpId.Length!=16 || request.Kind!=GuildFeatureActionKind.ClaimDungeonReward || request.Quantity!=1 || request.TargetId is <1 or >90 ||
            GuildProtocol.Read(request)!=expected || !request.Equals(GuildProtocol.Bind(new GuildFeatureActionRequest
                { OpId=request.OpId,Kind=request.Kind,TargetId=request.TargetId,Quantity=1 },expected)))
            throw Reject(ResultCode.BadPayload,"Chapter234 requires source chapter1..90,quantity1,16-byte op_id,zero group/position/style and captured membership.");
    }
    private static void Gate(SaveData data,AccountRecord account,EnterWorldResponse world,GuildExpectation expected,long at)
    {
        var state=Require(data);GuildProtocol.Require(data,account.AccountId,expected);
        if(account.GuildDungeonChapterRewardRuleVersion!=Version || data.GuildEconomy is null || data.GuildResearch is null || data.GuildDungeon is null)
            throw new InvalidDataException("Chapter role and required guild domains are not explicitly activated.");
        if(at<state.ObservedAtMs || at<data.Guilds!.ObservedAtMs || at<data.GuildEconomy.ObservedAtMs || at<data.GuildResearch.ObservedAtMs || at<data.GuildDungeon.ObservedAtMs || (ulong)at<world.Ready.ServerTimeMs)
            throw new InvalidDataException("Chapter clock precedes an actual durable observation.");
        if(expected.GuildId==0 || !data.Guilds.Guilds.TryGetValue(expected.GuildId,out var guild) || guild.DisbandedAtMs is not null || !guild.Members.ContainsKey(account.AccountId))
            throw Reject((ResultCode)34,"Chapter reward requires current actual membership.");
        if(world.Profile.Baseline.Role.Level<38)throw Reject((ResultCode)29,"Chapter reward requires actual player level38.");
    }
    public GuildFeatureActionResponse Claim(ulong id,GuildFeatureActionRequest request,GuildExpectation expected)
    {
        Request(request,expected);var raw=request.ToByteArray();var key=Key(id,request.OpId);var requestHash=FormationReceiptPolicy.Hash(raw);
        return store.Commit(data=>
        {
            var state=Require(data);var account=WorldService.RequireAccount(data,id);var world=WorldService.ReadSavedWorld(account);var now=clock.GetUtcNow();var at=now.ToUnixTimeMilliseconds();
            Gate(data,account,world,expected,at);
            if(data.Operations.TryGetValue(key,out var old))
            {
                if(!IsReceipt(old))throw Reject(ResultCode.RequestConflict,"This234 op_id already belongs to another guild operation.");
                ValidateCommitted(data,key,old);
                if(old.RequestSha256!=requestHash || old.GuildDungeonChapterRewardReceipt!.Expected!=expected)throw Reject(ResultCode.RequestConflict,"Chapter op_id has different exact parameters.");
                var replay=GuildFeatureActionResponse.Parser.ParseFrom(old.Response);replay.Replayed=true;
                var guilds=new GuildService(store,clock,catalogRoot);
                replay.JsonPayload=Mutation(data,guilds.EconomyFeatureView(data,id,expected,world),true,old.GuildDungeonChapterRewardReceipt!.Chapter,replay.Grant.Rewards);
                rewards.Value.Reconcile(replay.Grant,world);
                replay.Grant=GuildResearchPublication.Stamp(replay.Grant,guilds.Entry(data,id),id,world.Formation.Baseline.CombatPower);return replay;
            }
            var level=GuildService.EconomyLevel(data,expected.GuildId).Level;
            if(level<2)throw Reject((ResultCode)29,"Chapter reward requires actual guild level2.");
            if(Claimed(data,id,request.TargetId))throw Reject(ResultCode.RequestConflict,"This account has permanently claimed the source chapter across all memberships.");
            if(!CompletedChapters(data,expected.GuildId,data.GuildDungeon!.NextSequence,data.GuildEconomy!.NextSequence,data.GuildResearch!.NextSequence).Contains(request.TargetId))
                throw Reject(ResultCode.RequestConflict,"Current guild has no actual same-day four-group235 completion for this chapter.");
            var rows=catalog.Value.CompletionRewards(request.TargetId);rewards.Value.Validate(rows);
            var before=Hash(state);var input=new GuildDungeonChapterGrantInput(world.ToByteArray(),account.PartnerState!,account.NextHeroInstanceId,account.NextEquipmentInstanceId,account.HeartMethods,account.SoulCore,account.Titles);
            var grant=rewards.Value.Grant(account,world,now,rows);var sequence=state.NextSequence;
            state.Claims.Add(ClaimKey(id,request.TargetId),sequence);state.NextSequence=checked(sequence+1);state.ObservedAtMs=at;
            account.ObservedWorldInteractionAtMs=(ulong)at;account.World=world.ToByteArray();
            // The new grant belongs in this projection, but not in the operation ledger before the response exists.
            var publication=new GuildService(store,new ClaimClock(now),catalogRoot);
            var entry=publication.Entry(data,id);
            var contribution=Contribution(grant.Rewards);
            entry.Membership.TotalContribution=checked(entry.Membership.TotalContribution+contribution);
            entry.Membership.DailyContribution=checked(entry.Membership.DailyContribution+contribution);
            var view=publication.EconomyFeatureViewCore(data,id,expected,world,entry);
            var response=GuildProtocol.Bind(new GuildFeatureActionResponse
            {
                Grant=GuildResearchPublication.Stamp(grant,entry,id,world.Formation.Baseline.CombatPower),
                JsonPayload=Mutation(data,view,false,request.TargetId,rows)
            },expected);
            var bytes=response.ToByteArray();
            var receipt=new GuildDungeonChapterRewardReceipt(Version,GuildDungeonCatalog.SourceSha256,id,234,sequence,at,expected,
                data.GuildEconomy!.NextSequence,data.GuildResearch!.NextSequence,data.GuildDungeon.NextSequence,world.Profile.Baseline.Role.Level,level,
                request.TargetId,before,Hash(state),raw,bytes,input,FormationReceiptPolicy.Hash(account.World),FormationReceiptPolicy.Hash(account.PartnerState!),account.NextHeroInstanceId,account.NextEquipmentInstanceId);
            var record=new OperationRecord { ReceiptFormat=Version,GuildDungeonChapterRewardReceipt=receipt,RequestSha256=requestHash,Response=bytes,CommittedAtMs=at };
            data.Operations.Add(key,record);
            store.RegisterFinalReceipt(data,key,record);return response;
        });
    }

    private sealed class ClaimClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
