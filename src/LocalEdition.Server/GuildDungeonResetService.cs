using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Resource.V1;
using Google.Protobuf;
namespace LocalEdition.Server;
public sealed partial class GuildDungeonResetService(LocalStore store,TimeProvider clock,string catalogRoot)
{
    public const string Version="GD-reset-v1";
    private readonly Lazy<GuildDungeonCatalog> catalog=new(()=>new(catalogRoot));
    private readonly Lazy<AcquisitionRewards> rewards=new(()=>new(catalogRoot));
    public static bool IsReceipt(OperationRecord operation)=>operation.GuildDungeonResetReceipt is not null || operation.ReceiptFormat==Version;
    private static string Hash<T>(T value)=>FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(value));
    private static CommandRejectedException Reject(ResultCode code,string message)=>new(code,message);
    private static GuildDungeonResetWorldState Require(SaveData data)=>data.GuildDungeonReset??throw Reject(ResultCode.ActivityUnavailable,"Dungeon reset requires explicit backed-up activation.");
    public static GuildDungeonResetWorldState NewState(long at,string hash,ulong floor)=>new()
    {Version=Version,SourceSha256=GuildDungeonCatalog.SourceSha256,ActivatedAtMs=at,ObservedAtMs=at,ActivationBeforeSha256=hash,ActivationSignature="",DungeonSequenceFloor=floor};
    private static string Signature(SaveData data,GuildDungeonResetWorldState state)=>Convert.ToHexString(HMACSHA256.HashData(
        (data.FormationReceiptAuthority??throw new InvalidDataException("Reset activation requires independently loaded authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(new {state.Version,state.SourceSha256,state.ActivatedAtMs,state.ActivationBeforeSha256,state.DungeonSequenceFloor})));
    internal static void SealActivation(SaveData data)=>Require(data).ActivationSignature=Signature(data,Require(data));
    private static IEnumerable<GuildDungeonResetReceipt> Receipts(SaveData data)=>data.Operations.Values.Where(IsReceipt).Select(row=>row.GuildDungeonResetReceipt!);
    public static uint SelectedStyle(SaveData data,ulong guild)=>Receipts(data).Where(row=>row.Expected.GuildId==guild).OrderBy(row=>row.Sequence).Select(row=>row.Style).LastOrDefault();
    public static uint StyleAt(SaveData data,ulong guild,string day)=>Receipts(data).Where(row=>row.Expected.GuildId==guild && string.CompareOrdinal(row.EffectiveDay,day)<=0).OrderBy(row=>row.Sequence).Select(row=>row.Style).LastOrDefault();
    public static uint EligibleHighest(GuildDungeonCatalog source,uint highest,uint level)=>source.Chapters.Values.Where(row=>row.Id<=highest && row.MinimumGuildLevel<=level).Max(row=>row.Id);
    public static uint Target(uint highest,uint style)=>style==0?highest:Math.Max(1u,highest-1);
    public static uint HighestAt(SaveData data,ulong guild,ulong economy,ulong research,ulong dungeon)=>Math.Min(90u,checked(GuildDungeonChapterRewardService.CompletedChapters(data,guild,dungeon,economy,research).DefaultIfEmpty(0u).Max()+1));
    internal static uint DayStart(SaveData data,GuildDungeonCatalog source,ulong guild,uint highest,uint level,string day,ulong sequence)=>
        data.GuildDungeonReset is not { } state || sequence<state.DungeonSequenceFloor ? highest : Target(EligibleHighest(source,highest,level),StyleAt(data,guild,day));
    internal static void ValidateDungeonClock(SaveData data,ulong sequence,long at)
    {
        if(data.GuildDungeonReset is not { } state || sequence<state.DungeonSequenceFloor)return;
        var observed=Receipts(data).Where(row=>row.DungeonNextSequence<=sequence).Select(row=>row.AtMs).Append(state.ActivatedAtMs).Max();
        if(at<observed)throw new InvalidDataException("Dungeon operation precedes its exact reset journal prefix observation.");
    }
    private static string Tomorrow(string day)=>DateOnly.ParseExact(day,"yyyy-MM-dd",CultureInfo.InvariantCulture).AddDays(1).ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
    private static void Request(GuildFeatureActionRequest request,GuildExpectation expected)
    {
        if(request.OpId.Length!=16 || request.Kind!=GuildFeatureActionKind.SetDungeonResetTarget || request.Quantity!=1 || request.Style>1 || GuildProtocol.Read(request)!=expected ||
            !request.Equals(GuildProtocol.Bind(new GuildFeatureActionRequest {OpId=request.OpId,Kind=request.Kind,Quantity=1,Style=request.Style},expected)))
            throw Reject(ResultCode.BadPayload,"Reset234 requires kind6/style0or1/quantity1/16-byte op_id, zero target/group/position and captured membership.");
    }
    private static void Gate(SaveData data,AccountRecord account,DLHH.Protocol.World.V1.EnterWorldResponse world,GuildExpectation expected,long at)
    {
        var state=Require(data);GuildProtocol.Require(data,account.AccountId,expected);
        if(account.GuildDungeonResetRuleVersion!=Version || data.GuildDungeon is null || data.GuildEconomy is null || data.GuildResearch is null)throw new InvalidDataException("Reset role and required domains are not activated.");
        if(at<state.ObservedAtMs || at<data.Guilds!.ObservedAtMs || at<data.GuildDungeon.ObservedAtMs || at<data.GuildEconomy.ObservedAtMs || at<data.GuildResearch.ObservedAtMs ||
            (ulong)at<world.Ready.ServerTimeMs || account.ObservedWorldInteractionAtMs>checked((ulong)at))throw new InvalidDataException("Reset clock precedes an actual durable observation.");
        if(expected.GuildId==0 || !data.Guilds.Guilds.TryGetValue(expected.GuildId,out var guild) || guild.DisbandedAtMs is not null || !guild.Members.TryGetValue(account.AccountId,out var member))throw Reject((ResultCode)34,"Reset requires current actual membership.");
        if(member.Role!=(uint)GuildRole.Leader)throw Reject((ResultCode)40,"Only the current actual leader may set or replay a reset policy.");
        if(world.Profile.Baseline.Role.Level<38 || GuildService.EconomyLevel(data,expected.GuildId).Level<2)throw Reject((ResultCode)29,"Reset requires role38 and guild2.");
    }
    private ByteString Mutation(SaveData data,ulong id,GuildExpectation expected,bool replayed)
    {
        using var body=JsonDocument.Parse(new GuildService(store,clock,catalogRoot).EconomyFeatureView(data,id,expected).JsonPayload.Memory);
        return ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new {version=Require(data).NextSequence-1,idempotency_replayed=replayed,
            guild=body.RootElement.GetProperty("guild").Clone(),membership=body.RootElement.GetProperty("membership").Clone(),rewards=Array.Empty<object>(),
            reset=new {rule_version=Version,next_target_style=SelectedStyle(data,expected.GuildId)} }));
    }
    public GuildFeatureActionResponse Set(ulong id,GuildFeatureActionRequest request,GuildExpectation expected)
    {
        Request(request,expected);var raw=request.ToByteArray();var key=$"{id}/234/{Convert.ToHexString(request.OpId.Span)}";var requestHash=FormationReceiptPolicy.Hash(raw);
        return store.Commit(data=>
        {
            var state=Require(data);var account=WorldService.RequireAccount(data,id);var world=WorldService.ReadSavedWorld(account);var now=clock.GetUtcNow();var at=now.ToUnixTimeMilliseconds();Gate(data,account,world,expected,at);
            if(data.Operations.TryGetValue(key,out var old))
            {
                if(!IsReceipt(old))throw Reject(ResultCode.RequestConflict,"This234 op_id belongs to another guild feature.");ValidateCommitted(data,key,old);
                if(old.RequestSha256!=requestHash || old.GuildDungeonResetReceipt!.Expected!=expected)throw Reject(ResultCode.RequestConflict,"Reset op_id has different exact parameters.");
                var replay=GuildFeatureActionResponse.Parser.ParseFrom(old.Response);replay.Replayed=true;rewards.Value.Reconcile(replay.Grant,world);
                replay.Grant=GuildResearchPublication.Stamp(replay.Grant,new GuildService(store,clock,catalogRoot).Entry(data,id),id,world.Formation.Baseline.CombatPower);replay.JsonPayload=Mutation(data,id,expected,true);return replay;
            }
            var level=GuildService.EconomyLevel(data,expected.GuildId).Level;var highest=data.GuildDungeon!.Guilds.GetValueOrDefault(expected.GuildId)?.HighestChapter??1;
            var selected=EligibleHighest(catalog.Value,highest,level);var day=GuildDungeonService.Day(now);var sequence=state.NextSequence;var before=Hash(state);
            var input=new GuildDungeonChapterGrantInput(world.ToByteArray(),account.PartnerState!,account.NextHeroInstanceId,account.NextEquipmentInstanceId,account.HeartMethods,account.SoulCore,account.Titles);
            var grant=rewards.Value.Grant(account,world,now,[]);account.World=world.ToByteArray();account.ObservedWorldInteractionAtMs=checked((ulong)at);
            state.NextSequence=checked(sequence+1);state.ObservedAtMs=at;
            var receipt=new GuildDungeonResetReceipt(Version,GuildDungeonCatalog.SourceSha256,id,234,sequence,at,expected,data.Guilds!.NextSequence,data.GuildEconomy!.NextSequence,data.GuildResearch!.NextSequence,data.GuildDungeon.NextSequence,
                world.Profile.Baseline.Role.Level,level,highest,selected,request.Style,day,Tomorrow(day),before,Hash(state),raw,[],input,
                FormationReceiptPolicy.Hash(account.World),FormationReceiptPolicy.Hash(account.PartnerState!),account.NextHeroInstanceId,account.NextEquipmentInstanceId);
            var record=new OperationRecord {ReceiptFormat=Version,GuildDungeonResetReceipt=receipt,RequestSha256=requestHash,Response=[],CommittedAtMs=at};data.Operations.Add(key,record);
            grant=GuildResearchPublication.Stamp(grant,new GuildService(store,clock,catalogRoot).Entry(data,id),id,world.Formation.Baseline.CombatPower);
            var response=GuildProtocol.Bind(new GuildFeatureActionResponse {Grant=grant,JsonPayload=Mutation(data,id,expected,false)},expected);var bytes=response.ToByteArray();record.Response=bytes;record.GuildDungeonResetReceipt=receipt with {Response=bytes};
            FormationReceiptPolicy.AddCurrent(data,key,record);return response;
        });
    }
}
