using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Dungeon.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.SeaTrial.V1;
using DLHH.Protocol.Task.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SeaTrialService
{
    public GetSeaTrialShopResponse GetShop(ulong accountId,GetSeaTrialShopRequest request)
    {
        if(!IsShopChapter(request.ChapterId)||!request.Equals(new GetSeaTrialShopRequest{ChapterId=request.ChapterId}))
            throw Reject(ResultCode.BadPayload,"Trial shop requires an exact source chapter.");
        var captured=_store.ReadPublished(accountId,(data,stamp)=>
        {
            var(account,world)=Read(data,accountId);ValidateState(data,account,world);
            return SeaTrialProtocol.Stamp(Shop(account,world,request.ChapterId),191,world,stamp);
        });
        return GetSeaTrialShopResponse.Parser.ParseFrom(captured.Payload.Span);
    }

    private GetSeaTrialShopResponse Shop(AccountRecord account,EnterWorldResponse world,uint chapterId)
    {
        var result=new GetSeaTrialShopResponse{ChapterId=chapterId,Open=ChapterPassed(world,chapterId)};
        result.Offers.Add(Catalog.Products.Where(row=>row.ChapterId==chapterId).Select(row=>
        {
            var purchased=account.SeaTrial!.PurchasedProducts.Contains(row.Id);
            return new SeaTrialShopOffer{ProductId=row.Id,ChapterId=row.ChapterId,OriginalPrice=row.OriginalPrice,CurrentPrice=row.Price,
                DiscountBasisPoints=row.DiscountBasisPoints,PurchaseLimit=1,PurchasedCount=purchased?1u:0,RemainingCount=purchased?0u:1,Reward=row.Reward.Clone()};
        }));
        result.SoldOut=result.Offers.All(row=>row.RemainingCount==0);return result;
    }

    public GetSeaTrialPassRecordResponse PassRecords(ulong accountId,GetSeaTrialPassRecordRequest request)
    {
        if(!IsStage(request.StageId)||!request.Equals(new GetSeaTrialPassRecordRequest{StageId=request.StageId}))
            throw Reject(ResultCode.BadPayload,"Trial records require one exact source stage.");
        var captured=_store.ReadPublished(accountId,(data,stamp)=>
        {
            var(account,world)=Read(data,accountId);ValidateState(data,account,world);
            var wins=data.Operations.Values.Select(row=>row.SeaTrialReceipt).Where(row=>row is {Command:33}&&row.Battle!.StageId==request.StageId&&
                BattleFrozenScript.Parser.ParseFrom(row.Battle.Script).Completion==BattleCompletionReason.Victory).Cast<SeaTrialReceipt>().ToArray();
            var result=new GetSeaTrialPassRecordResponse{StageId=request.StageId};
            SeaTrialPassRecord Record(SeaTrialReceipt row)=>new(){StageId=request.StageId,PlayerId=row.AccountId,PlayerName=row.PreBattleName!,BattlePower=row.PreBattlePower!.Value};
            if(wins.Length!=0)
            {
                result.Highest=Record(wins.OrderByDescending(row=>row.PreBattlePower).ThenBy(row=>row.AtMs).ThenBy(row=>row.AccountId).First());
                result.Lowest=Record(wins.OrderBy(row=>row.PreBattlePower).ThenBy(row=>row.AtMs).ThenBy(row=>row.AccountId).First());
            }
            return SeaTrialProtocol.Stamp(result,192,world,stamp);
        });
        return GetSeaTrialPassRecordResponse.Parser.ParseFrom(captured.Payload.Span);
    }

    internal static IEnumerable<TaskRow> AchievementRows(AccountRecord account,EnterWorldResponse world,SeaTrialCatalog catalog)
    {
        var passed=Enumerable.Range(17001,8).TakeWhile(id=>ChapterPassed(world,(uint)id)).Count();
        var claimed=account.SeaTrial!.ClaimedAchievements;
        return catalog.Achievements.Where(row=>row.Id<=30001u+(uint)claimed.Count).Select(row=>new TaskRow
        {
            Definition=row.Definition.Clone(),Progress=(ulong)passed,
            State=claimed.Contains(row.Id)?3u:passed>=row.ChapterOrder?2u:1u,
            Rewards={row.Rewards.Select(reward=>new TaskReward{RewardType=reward.RewardType,DefinitionId=reward.DefinitionId,Quantity=reward.Quantity})}
        });
    }

    public PurchaseSeaTrialProductResponse Purchase(ulong accountId,PurchaseSeaTrialProductRequest request)
    {
        Operation(request.OpId);
        if(!Catalog.Products.Any(row=>row.Id==request.ProductId)||!request.Equals(new PurchaseSeaTrialProductRequest{OpId=request.OpId,ProductId=request.ProductId}))
            throw Reject(ResultCode.BadPayload,"Trial purchase requires one exact source product.");
        return (PurchaseSeaTrialProductResponse)Mutate(accountId,193,request.OpId,request);
    }

    public ClaimDungeonBoxResponse ClaimBox(ulong accountId,ClaimDungeonBoxRequest request)
    {
        Operation(request.OpId);
        if(request.Kind!=DungeonBoxKind.Checkpoint||!IsChapter(request.ChapterId)||!Catalog.Boxes.ContainsKey(request.StageId)||
            Catalog.Stages.Single(row=>row.Id==request.StageId).ChapterId!=request.ChapterId||
            !request.Equals(new ClaimDungeonBoxRequest{OpId=request.OpId,Kind=DungeonBoxKind.Checkpoint,ChapterId=request.ChapterId,StageId=request.StageId}))
            throw Reject(ResultCode.BadPayload,"Trial box requires the exact source chapter endpoint and no star tier.");
        return (ClaimDungeonBoxResponse)Mutate(accountId,67,request.OpId,request);
    }

    public ClaimTaskRewardResponse ClaimAchievement(ulong accountId,ClaimTaskRewardRequest request)
    {
        Operation(request.OperationId);
        if(request.DefinitionId is <30001 or >30008||!request.Equals(new ClaimTaskRewardRequest{OperationId=request.OperationId,DefinitionId=request.DefinitionId}))
            throw Reject(ResultCode.BadPayload,"Trial achievement requires one of the exact eight source identities.");
        return (ClaimTaskRewardResponse)Mutate(accountId,237,request.OperationId,request);
    }

    private IMessage Mutate(ulong accountId,ushort command,ByteString operation,IMessage request)
    {
        var key=Key(accountId,command,operation);var hash=RequestHash(request);
        var captured=_store.CommitPublished(accountId,data=>
        {
            var(account,world)=Read(data,accountId);ValidateState(data,account,world);
            var now=_clock.GetUtcNow();ResourceRecovery.Settle(world,now);
            if(data.Operations.TryGetValue(key,out var prior))
            {
                var receipt=RequireReceipt(prior,key,hash,command);var replay=ParseMutationResponse(command,receipt.Response);
                ReconcileMutation(command,replay,account,world,now);account.World=world.ToByteArray();return replay;
            }
            var before=Copy(account.SeaTrial!);var beforeWorld=world.ToByteArray();var beforePartners=account.PartnerState!.ToArray();
            var heart=account.HeartMethods is null?null:Copy(account.HeartMethods);var daily=account.DailyTasks is null?null:Copy(account.DailyTasks);
            var response=ApplyMutation(command,request,account,world,now,DailyTaskService.CurrentCounterVersion(account));account.World=world.ToByteArray();
            var saved=new SeaTrialReceipt(SeaTrialCatalog.Version,SeaTrialCatalog.ManifestSha256,accountId,command,now.ToUnixTimeMilliseconds(),
                request.ToByteArray(),response.ToByteArray(),before,Copy(account.SeaTrial!),beforeWorld,account.World,beforePartners,account.PartnerState!,heart,
                null,null,null,null,daily,account.DailyTasks is null?null:Copy(account.DailyTasks),account.SoulCore is null?null:SoulCoreService.Copy(account.SoulCore),account.Titles);
            Save(data,key,hash,saved);
            if(response is ClaimTaskRewardResponse claim)DailyTaskService.OrderForDisplay(claim.View);
            return response;
        },(data,result,stamp)=>SeaTrialProtocol.Stamp(result,command,WorldService.ReadSavedWorld(WorldService.RequireAccount(data,accountId)),stamp));
        return ParseMutationResponse(command,captured.Payload.ToArray());
    }

    private IMessage ApplyMutation(ushort command,IMessage request,AccountRecord account,EnterWorldResponse world,DateTimeOffset now,string counterVersion)
    {
        switch(command)
        {
            case 193:
                var buy=(PurchaseSeaTrialProductRequest)request;var product=Catalog.Products.Single(row=>row.Id==buy.ProductId);
                if(!ChapterPassed(world,product.ChapterId))throw Reject(ResultCode.ActivityUnavailable,"本章八关尚未全部通过，试炼商店未开放。");
                if(account.SeaTrial!.PurchasedProducts.Contains(product.Id))throw Reject(ResultCode.ShopPurchaseLimit,"本轮该商品已购买，永久限购一次。");
                var diamonds=world.Wallet.Baseline.Currencies.Single(row=>row.CurrencyId==3);
                if(diamonds.Balance<product.Price)throw Reject(ResultCode.ShopCurrencyNotEnough,"Trial source product requires its full real diamond price.");
                diamonds.Balance-=product.Price;account.SeaTrial.PurchasedProducts.Add(product.Id);
                var grant=_rewards.Grant(account,world,now,[product.Reward]);
                return new PurchaseSeaTrialProductResponse{OpId=buy.OpId,ProductId=product.Id,Cost=product.Price,Shop=Shop(account,world,product.ChapterId),Grant=grant};
            case 67:
                var box=(ClaimDungeonBoxRequest)request;
                if(!ChapterPassed(world,box.ChapterId))throw Reject(ResultCode.DungeonBoxNotReady,"本章八关尚未全部通过。");
                var checkpoint=Checkpoint(world,box.StageId);
                if(checkpoint.CheckpointBoxClaimed)throw Reject(ResultCode.DungeonBoxAlreadyClaimed,"本章试炼箱已领取。");
                checkpoint.CheckpointBoxClaimed=true;
                var boxResponse=new ClaimDungeonBoxResponse{OpId=box.OpId,Kind=box.Kind,ChapterId=box.ChapterId,StageId=box.StageId,StageType=7,
                    Grant=_rewards.Grant(account,world,now,[Catalog.Boxes[box.StageId]])};
                ReconcileBox(boxResponse,world);return boxResponse;
            case 237:
                var claim=(ClaimTaskRewardRequest)request;var achievement=Catalog.Achievements.Single(row=>row.Id==claim.DefinitionId);
                if(claim.DefinitionId!=30001u+account.SeaTrial!.ClaimedAchievements.Count||!ChapterPassed(world,17000+achievement.ChapterOrder))
                    throw Reject(ResultCode.ActivityUnavailable,"试炼成就必须实际通关对应章节并按源顺序领取。");
                account.SeaTrial.ClaimedAchievements.Add(claim.DefinitionId);
                return new ClaimTaskRewardResponse{OperationId=claim.OperationId,DefinitionId=claim.DefinitionId,
                    Grant=_rewards.Grant(account,world,now,achievement.Rewards),View=_tasks.ProjectReceipt(account,world,now,counterVersion)};
            default:throw new InvalidDataException("Unknown trial mutation command.");
        }
    }

    private static IMessage ParseMutationRequest(ushort command,byte[] bytes)=>command switch
    {
        193=>PurchaseSeaTrialProductRequest.Parser.ParseFrom(bytes),67=>ClaimDungeonBoxRequest.Parser.ParseFrom(bytes),
        237=>ClaimTaskRewardRequest.Parser.ParseFrom(bytes),_=>throw new InvalidDataException("Unknown trial mutation request.")
    };
    private static IMessage ParseMutationResponse(ushort command,byte[] bytes)=>command switch
    {
        193=>PurchaseSeaTrialProductResponse.Parser.ParseFrom(bytes),67=>ClaimDungeonBoxResponse.Parser.ParseFrom(bytes),
        237=>ClaimTaskRewardResponse.Parser.ParseFrom(bytes),_=>throw new InvalidDataException("Unknown trial mutation response.")
    };
    private static ByteString MutationId(IMessage request)=>request switch
    {
        PurchaseSeaTrialProductRequest row=>row.OpId,ClaimDungeonBoxRequest row=>row.OpId,ClaimTaskRewardRequest row=>row.OperationId,
        _=>throw new InvalidDataException("Unknown trial mutation identity.")
    };
    private void ReconcileMutation(ushort command,IMessage response,AccountRecord account,EnterWorldResponse world,DateTimeOffset now)
    {
        switch(response)
        {
            case PurchaseSeaTrialProductResponse row when command==193:
                row.Replayed=true;row.Shop=Shop(account,world,Catalog.Products.Single(product=>product.Id==row.ProductId).ChapterId);_rewards.Reconcile(row.Grant,world);break;
            case ClaimDungeonBoxResponse row when command==67:
                row.Replayed=true;ReconcileBox(row,world);_rewards.Reconcile(row.Grant,world);break;
            case ClaimTaskRewardResponse row when command==237:
                row.Replayed=true;row.View=_tasks.Project(account,world,now);_rewards.Reconcile(row.Grant,world);break;
            default:throw new InvalidDataException("Trial mutation replay command/response mismatch.");
        }
    }
    private static void ReconcileBox(ClaimDungeonBoxResponse response,EnterWorldResponse world)
    {
        response.ChapterProgress=Chapter(world,response.ChapterId).Clone();response.ChapterProgresses.Clear();
        response.ChapterProgresses.Add(world.StageProgress.SelectMany(row=>row.BaselineChunk.Chapters).Where(row=>IsChapter(row.ChapterId)).Select(row=>row.Clone()));
    }
}
