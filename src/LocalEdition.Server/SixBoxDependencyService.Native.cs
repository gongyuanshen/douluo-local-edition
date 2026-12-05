using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SixBoxDependencyService
{
    public const uint HomeDefinitionId=30;
    public const ulong ActivityId=8000000000000030;
    public const uint WindowId=1;
    public static readonly IReadOnlyDictionary<uint,uint[]> NativeRituals=new Dictionary<uint,uint[]>{
        [60030001]=[42263],[60030002]=[42264],[60030003]=[42265],
        [60030004]=[42263,42263],[60030005]=[42263,42264],[60030006]=[42263,42265],[60030007]=[42264,42264],[60030008]=[42264,42265],[60030009]=[42265,42265],
        [60030010]=[42263,42263,42263],[60030011]=[42263,42263,42264],[60030012]=[42263,42263,42265],[60030013]=[42263,42264,42264],
        [60030014]=[42263,42264,42265],[60030015]=[42263,42265,42265],[60030016]=[42264,42264,42264],[60030017]=[42264,42264,42265],
        [60030018]=[42264,42265,42265],[60030019]=[42265,42265,42265]};

    public static void RefreshHome(EnterWorldResponse world)
    {
        var entry=world.Home.Baseline.Activities.SingleOrDefault(row=>row.DefinitionId==HomeDefinitionId);
        if(entry is null)world.Home.Baseline.Activities.Add(new ActivityEntry{DefinitionId=HomeDefinitionId,ActivityId=ActivityId,WindowId=WindowId});
        else if(entry.ActivityId!=ActivityId||entry.WindowId!=WindowId)throw new InvalidDataException("Resource-exchange Home identity collides with another activity.");
    }

    public GetHomeActivityDetailResponse GetNativeDetail(ulong accountId,GetHomeActivityDetailRequest request)
    {
        RequireNativeIdentity(request.ActivityId,request.WindowId);
        return store.Commit(data=>{
            var(account,world,progress)=Read(data,accountId);Settle(progress,clock.GetUtcNow());ResourceRecovery.Settle(world,clock.GetUtcNow());RefreshHome(world);
            var detail=new ValueSaleDetail{ActivityId=ActivityId,WindowId=WindowId};
            var retired = data.FormationReceiptAudit?.BanxiaRetirement is not null;
            if (!retired)
            {
                var supply=new ValueSaleOffer{OfferId=MedalSupplyOfferId,Purchasable=Count(world,95,0)>=120,
                    Price=Configured(new(){RewardType=95,Quantity=120})};
                supply.Costs.Add(supply.Price.Clone());supply.Rewards.Add(Configured(new(){RewardType=4,DefinitionId=64080,Quantity=1}));
                detail.Offers.Add(supply);
            }
            foreach(var offer in catalog.Offers.Values)
            {
                if (retired && BanxiaRetirement.RetiredOffer(offer)) continue;
                var used=(offer.Daily?progress.ShopDailyBought:progress.MedalLifetimeBought)[offer.Id];
                var row=new ValueSaleOffer{OfferId=NativeOfferId(offer),PersonalLimit=offer.Limit,PurchasedCount=used,
                    Purchasable=used<offer.Limit&&world.Profile.Baseline.Role.Level>=offer.MinimumLevel&&offer.Costs.All(cost=>Count(world,cost.RewardType,cost.DefinitionId)>=cost.Quantity)};
                row.Costs.Add(offer.Costs.Select(Configured));row.Price=row.Costs[0].Clone();row.Rewards.Add(offer.Rewards.Select(Configured));detail.Offers.Add(row);
            }
            foreach(var (id,inputs) in NativeRituals)
            {
                var costs=inputs.GroupBy(value=>value).Select(group=>new ResourceRewardSummary{RewardType=4,DefinitionId=group.Key,Quantity=checked((ulong)group.Count())}).ToArray();
                var row=new ValueSaleOffer{OfferId=id,PersonalLimit=1,Purchasable=world.Profile.Baseline.Role.Level>=60&&costs.All(cost=>Count(world,4,cost.DefinitionId)>=cost.Quantity)};
                row.Costs.Add(costs.Select(Configured));row.Price=row.Costs[0].Clone();detail.Offers.Add(row);
            }
            account.World=world.ToByteArray();return new GetHomeActivityDetailResponse{ValueSale=detail};
        });
    }

    public PurchaseValueSaleOfferResponse PurchaseNative(ulong accountId,PurchaseValueSaleOfferRequest request)
    {
        var domain=NativeRequest(request);var response=ExecuteCore(accountId,domain,158,request.ToByteArray());
        using var result=JsonDocument.Parse(response.ResultJson.Memory);
        uint used=0;
        if(domain.Action=="exchange")
        {
            var projection=result.RootElement.GetProperty("projection");var id=JsonSerializer.Deserialize<SixBoxDependencyPayload>(domain.PayloadJson.Span,PayloadJson)!.offer_id;
            used=result.RootElement.TryGetProperty("retired_purchased_count", out var retainedCount) ? retainedCount.GetUInt32() :
                projection.GetProperty("shop_offers").EnumerateArray().Concat(projection.GetProperty("medal_offers").EnumerateArray()).Single(row=>row.GetProperty("id").GetString()==id).GetProperty("used").GetUInt32();
        }
        return new PurchaseValueSaleOfferResponse{OpId=request.OpId,ActivityId=ActivityId,WindowId=WindowId,OfferId=request.OfferId,Quantity=request.Quantity,
            PurchasedCount=used,Grant=response.Grant,Replayed=result.RootElement.GetProperty("replayed").GetBoolean()};
    }

    private static ExecuteFeatureActionRequest NativeRequest(PurchaseValueSaleOfferRequest request)
    {
        RequireNativeIdentity(request.ActivityId,request.WindowId);
        if(request.OpId.Length!=16||request.Quantity==0)throw Reject(ResultCode.BadPayload,"Resource exchange requires a16-byte operation ID and positive exact quantity.");
        if(request.OfferId==MedalSupplyOfferId)
            return new ExecuteFeatureActionRequest{OperationId=request.OpId,Feature=Feature,Action="medal-supply",
                PayloadJson=ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new SixBoxDependencyPayload{quantity=request.Quantity}))};
        if(NativeRituals.TryGetValue(request.OfferId,out var inputs))
        {
            if(request.Quantity!=1)throw Reject(ResultCode.BadPayload,"Each native occult action executes exactly one selected one-to-three-slot group.");
            return new ExecuteFeatureActionRequest{OperationId=request.OpId,Feature=Feature,Action="occult",PayloadJson=ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new SixBoxDependencyPayload{items=inputs}))};
        }
        var offer=SixBoxDependencyCatalog.ExpectedOffers.Values.SingleOrDefault(row=>NativeOfferId(row)==request.OfferId)
            ??throw Reject(ResultCode.BadPayload,"Unknown published source exchange offer.");
        return new ExecuteFeatureActionRequest{OperationId=request.OpId,Feature=Feature,Action="exchange",
            PayloadJson=ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new SixBoxDependencyPayload{offer_id=offer.Id,quantity=request.Quantity}))};
    }

    public static uint NativeOfferId(DependencyOffer offer)
    {
        if(offer.Daily)return checked(60010000+offer.SourceRow);
        var coin=offer.Id.Split('-')[1];var group=coin switch{"100013"=>0u,"42282"=>1u,"64080"=>2u,_=>throw new InvalidDataException("Unknown independently published medal.")};
        return checked(60020000+group*1000+offer.SourceRow);
    }

    private static ActivityConfiguredReward Configured(ResourceRewardSummary reward)=>new(){
        Kind=reward.RewardType==4?ActivityConfiguredReward.Types.Kind.Item:ActivityConfiguredReward.Types.Kind.Currency,
        RewardType=reward.RewardType,DefinitionId=reward.RewardType is >=1095 and <=1097?checked(50039+reward.RewardType-1095):reward.DefinitionId,Quantity=reward.Quantity};
    private static void RequireNativeIdentity(ulong activityId,uint windowId)
    {if(activityId!=ActivityId||windowId!=WindowId)throw Reject(ResultCode.BadPayload,"Unknown resource-exchange activity or window.");}
}
