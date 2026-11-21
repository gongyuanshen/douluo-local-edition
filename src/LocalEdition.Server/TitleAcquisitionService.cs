using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class TitleAcquisitionService(LocalStore store,TimeProvider clock,string catalogRoot)
{
    public const string Feature="title-sources";
    public const string ReceiptFormat="title-acquisition-claim-v1";
    private readonly TitleAcquisitionCatalog catalog=new();
    private readonly Lazy<AcquisitionRewards> rewards=new(()=>new(catalogRoot));
    private readonly Lazy<MineService> mine=new(()=>new(store,clock,catalogRoot));
    private readonly Lazy<TitleService> publisher=new(()=>new(store,clock,catalogRoot));
    private TitleService Publisher=>publisher.Value;

    public GetFeatureViewResponse GetView(ulong accountId,GetFeatureViewRequest request)
    {
        if(!request.Equals(new GetFeatureViewRequest{Feature=Feature,View="state"}))throw Reject(ResultCode.BadPayload,"Title source view requires the exact published feature/state request.");
        var capture=store.CommitPublished(accountId,data=>
        {
            _=Read(data,accountId);var now=clock.GetUtcNow();
            if(data.FormationReceiptAudit?.Mine is not null)mine.Value.SettleDueInTransaction(data,now);
            return now;
        },(data,now,stamp)=>
        {
            var(account,world)=Read(data,accountId);
            var response=new GetFeatureViewResponse{ProjectionJson=ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(CurrentProjection(account,world,now)))};
            return Publisher.PublishAcquisition(data,accountId,response,258,stamp,now);
        });return GetFeatureViewResponse.Parser.ParseFrom(capture.Payload.Span);
    }

    public ExecuteFeatureActionResponse Execute(ulong accountId,ExecuteFeatureActionRequest request)
    {
        var payload=Parse(request);var hash=FormationReceiptPolicy.Hash(request.ToByteArray());var key=$"{accountId}/259/{Convert.ToHexString(request.OperationId.Span)}";
        var capture=store.CommitPublished(accountId,data=>
        {
            var now=clock.GetUtcNow();
            if(data.FormationReceiptAudit?.Mine is not null)mine.Value.SettleDueInTransaction(data,now);
            var(account,world)=Read(data,accountId);
            if(data.Operations.TryGetValue(key,out var old))
            {
                if(old.ReceiptFormat!=ReceiptFormat||old.RequestSha256!=hash)throw Reject(ResultCode.RequestConflict,"Title source operation ID belongs to another exact request.");
                ValidateReceipt(key,old);var replay=ExecuteFeatureActionResponse.Parser.ParseFrom(old.Response);
                ResourceRecovery.Settle(world,now);rewards.Value.Reconcile(replay.Grant,world);Absolute(replay,world);
                replay.ResultJson=Result(accountId,request.Action,payload.Target,true,world,account.TitleAcquisition!,now);
                account.World=world.ToByteArray();return (Response:replay,At:now);
            }
            var before=Copy(account.TitleAcquisition!);ResourceRecovery.Settle(world,now);var worldBefore=world.ToByteArray();
            var (after,item)=Apply(before,world.Profile.Baseline.Role.Level,request.Action,payload.Target,payload.Period,now);
            var reward=new ResourceRewardSummary{RewardType=4,DefinitionId=item,Quantity=1};rewards.Value.Validate([reward]);
            var grant=rewards.Value.Grant(account,world,now,[reward]);account.TitleAcquisition=after;account.World=world.ToByteArray();
            var response=new ExecuteFeatureActionResponse{Grant=grant,ResultJson=Result(accountId,request.Action,payload.Target,false,world,after,now)};Absolute(response,world);
            var state=data.PublicationState??throw new InvalidDataException("Title sources need the actual shared publication.");
            var receipt=new TitleAcquisitionReceipt(ReceiptFormat,TitleAcquisitionCatalog.SourceSha256,accountId,now.ToUnixTimeMilliseconds(),request.ToByteArray(),response.ToByteArray(),before,Copy(after),worldBefore,account.World,item,grant.ItemStacks.Select(x=>x.ItemId).ToArray(),new(state.ActivationId,state.CommitSequence,accountId));
            var record=new OperationRecord{ReceiptFormat=ReceiptFormat,TitleAcquisitionReceipt=receipt,RequestSha256=hash,CommittedAtMs=receipt.AtMs,Response=response.ToByteArray()};
            ValidateReceipt(key,record);data.Operations.Add(key,record);FormationReceiptPolicy.AddCurrent(data,key,record);return (Response:response,At:now);
        },(data,captured,stamp)=>
        {
            // Rebuild only the current projection in the same capture; frozen operation evidence stays unchanged.
            var response=captured.Response;var now=captured.At;
            var account=WorldService.RequireAccount(data,accountId);var world=WorldService.ReadSavedWorld(account);
            using var body=JsonDocument.Parse(response.ResultJson.Memory);var replayed=body.RootElement.GetProperty("replayed").GetBoolean();
            response.ResultJson=ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new{policy_id=TitleAcquisitionCatalog.Version,action=request.Action,target_id=payload.Target,replayed,projection=CurrentProjection(account,world,now)}));
            return Publisher.PublishAcquisition(data,accountId,response,259,stamp,now);
        });return ExecuteFeatureActionResponse.Parser.ParseFrom(capture.Payload.Span);
    }

    private static (AccountRecord,EnterWorldResponse) Read(SaveData data,ulong accountId)
    {
        if(data.FormationReceiptAudit?.TitleAcquisition is null)throw Reject(ResultCode.RequestConflict,"Title sources require explicit backed-up policy activation.");
        var account=WorldService.RequireAccount(data,accountId);
        if(account.World is null)throw Reject(ResultCode.RoleRequired,"Title sources require a created role.");
        if(account.TitleAcquisition is null)throw new InvalidDataException("Activated title source policy lacks actual role progress.");
        return(account,WorldService.ReadSavedWorld(account));
    }
    internal static TitleAcquisitionProgress Initial(long at)=>new(TitleAcquisitionCatalog.Version,at,Day(at),Week(at),0,0,0,0,0,false,false,[],[],[]);
    internal static void InitializeNewRole(SaveData data,AccountRecord account)
    {
        if(data.FormationReceiptAudit?.TitleAcquisition is not{} activation)return;
        if(account.TitleAcquisition is not null)throw new InvalidDataException("New title-source role already has progress.");
        account.TitleAcquisition=Initial(activation.AtMs);
    }
    internal static TitleAcquisitionProgress Settle(TitleAcquisitionProgress before,long at)
    {
        if(at<before.LastAtMs)throw new InvalidDataException("Title source business clock moved backwards.");
        var day=Day(at);var week=Week(at);return before with{LastAtMs=at,BusinessDay=day,BusinessWeek=week,
            DailyWins=day==before.BusinessDay?before.DailyWins:0,DailyClaimed=day==before.BusinessDay&&before.DailyClaimed,
            StoreBought=day==before.BusinessDay?before.StoreBought.ToArray():[],WeeklyWins=week==before.BusinessWeek?before.WeeklyWins:0,WeeklyClaimed=week==before.BusinessWeek&&before.WeeklyClaimed};
    }
    internal static (TitleAcquisitionProgress,uint) Apply(TitleAcquisitionProgress before,uint level,string action,uint target,string period,DateTimeOffset now)
    {
        if(level<40)throw Reject(ResultCode.RequestConflict,"Title sources require player level40.");
        var progress=Settle(before,now.ToUnixTimeMilliseconds());uint item;
        var route=new TitleAcquisitionCatalog().Routes.SingleOrDefault(x=>x.TitleId==target);
        switch(action)
        {
            case "daily-box":
                if(target!=40422||period!=progress.BusinessDay)throw Reject(ResultCode.RequestConflict,"Daily box request refers to another exact business day or target.");
                if(progress.DailyWins<20||progress.DailyClaimed)throw Reject(ResultCode.RequestConflict,"Daily box requires20 actual wins and an unused daily claim.");
                progress=progress with{DailyClaimed=true};item=40422;break;
            case "weekly-title":
                if(route?.Route!="local-weekly-finite-selection"||period!=progress.BusinessWeek)throw Reject(ResultCode.RequestConflict,"Weekly selection requires an approved finite title and current week.");
                if(progress.WeeklyWins<100||progress.WeeklyClaimed)throw Reject(ResultCode.RequestConflict,"Weekly title needs100 actual wins and the shared unused selection.");
                progress=progress with{WeeklyClaimed=true};item=route.TokenId;break;
            case "permanent-title":
                if(route?.Route!="local-permanent-collection"||period!="")throw Reject(ResultCode.BadPayload,"Permanent selection requires an exact approved title and no period.");
                if(progress.PermanentClaimed.Contains(target)||progress.TotalWins-progress.SpentCredit<200)throw Reject(ResultCode.RequestConflict,"Permanent selection is already claimed or lacks200 actual credit.");
                progress=progress with{SpentCredit=checked(progress.SpentCredit+200),PermanentClaimed=[..progress.PermanentClaimed,target]};item=route.TokenId;break;
            case "store-title":
                if(route?.Route!="local-trial-score-store"||period!=progress.BusinessDay)throw Reject(ResultCode.RequestConflict,"Trial store requires an approved row and current day.");
                var cost=target==111?500UL:2000UL;
                if(progress.StoreBought.Contains(target)||progress.TrialPoints<cost)throw Reject(ResultCode.RequestConflict,"Trial row daily quota is used or resource65 is insufficient.");
                progress=progress with{TrialPoints=progress.TrialPoints-cost,StoreBought=[..progress.StoreBought,target]};item=route.TokenId;break;
            case "badge-gift":
                if(!TitleAcquisitionCatalog.Gifts.TryGetValue(target,out var threshold)||period!="")throw Reject(ResultCode.BadPayload,"Badge gift requires an approved package and no period.");
                if(progress.GiftClaimed.Contains(target)||progress.TotalWins<threshold)throw Reject(ResultCode.RequestConflict,"Badge package lifetime quota is used or actual wins are insufficient.");
                progress=progress with{GiftClaimed=[..progress.GiftClaimed,target]};item=target;break;
            default:throw Reject(ResultCode.BadPayload,"Unknown title-source action; mine sources remain blocked_s06.");
        }
        return(progress,item);
    }
    private static (uint Target,string Period) Parse(ExecuteFeatureActionRequest request)
    {
        if(request.Feature!=Feature||request.Action is not("daily-box"or"weekly-title"or"permanent-title"or"store-title"or"badge-gift")||request.OperationId.Length!=16)
            throw Reject(ResultCode.BadPayload,"Title source action requires the published feature/action and16-byte operation ID.");
        try
        {
            using var document=JsonDocument.Parse(request.PayloadJson.Memory);var root=document.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||root.EnumerateObject().Select(x=>x.Name).Order().SequenceEqual(new[]{"period","target_id"})==false||
                !root.GetProperty("target_id").TryGetUInt32(out var target)||target==0||root.GetProperty("period").ValueKind!=JsonValueKind.String)
                throw new JsonException("Expected exactly target_id:uint and period:string.");
            return(target,root.GetProperty("period").GetString()!);
        }
        catch(Exception error)when(error is JsonException or InvalidOperationException or KeyNotFoundException)
        {throw Reject(ResultCode.BadPayload,"Invalid title-source payload: "+error.Message);}
    }
    private static void Absolute(ExecuteFeatureActionResponse response,EnterWorldResponse world)
    {response.CurrencyBalances.Clear();response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(x=>x.Clone()));response.ItemStacks.Clear();response.ItemStacks.Add(response.Grant.ItemStacks.Select(x=>x.Clone()));}
    internal static TitleAcquisitionProgress Copy(TitleAcquisitionProgress value)=>value with{PermanentClaimed=value.PermanentClaimed.ToArray(),GiftClaimed=value.GiftClaimed.ToArray(),StoreBought=value.StoreBought.ToArray()};
    internal static byte[] Bytes<T>(T value)=>JsonSerializer.SerializeToUtf8Bytes(value);
    private static string Day(long at)=>DateTimeOffset.FromUnixTimeMilliseconds(at).ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
    private static string Week(long at){var local=DateTimeOffset.FromUnixTimeMilliseconds(at).ToOffset(TimeSpan.FromHours(8));return local.AddDays(-(((int)local.DayOfWeek+6)%7)).ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);}
    private static string N(ulong value)=>value.ToString(CultureInfo.InvariantCulture);
    private static CommandRejectedException Reject(ResultCode code,string message)=>new(code,message);
}
