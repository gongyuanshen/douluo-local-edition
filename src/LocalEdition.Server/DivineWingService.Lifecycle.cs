using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.DivineWing.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class DivineWingService
{
    public PreviewDivineWingLifecycleResponse PreviewLifecycle(ulong accountId,PreviewDivineWingLifecycleRequest request)
    {
        ValidatePreview(request);
        var data=store.Read();var (account,world,_,_,_)=heroes.ReadRole(data,accountId);
        RequireOpen(world);ValidateInvestments(account,world);
        var quote=Quote(account,world,request);
        var expires=checked((ulong)clock.GetUtcNow().AddMinutes(5).ToUnixTimeMilliseconds());
        var preview=new DivineWingPreview(Version,DivineWingSourceCatalog.SourceSha256,DivineWingSourceCatalog.PolicySha256,accountId,expires,
            (uint)request.Kind,request.DivineWingInstanceIds.ToArray(),request.TargetDivineWingDefinitionId,request.UseMirrorTicket,
            request.DivineWingInstanceIds.Select(id=>Fingerprint(account,Owned(world,id))).ToArray());
        var payload=JsonSerializer.SerializeToUtf8Bytes(preview);
        return new(){ExpiresAtMs=expires,PreviewToken=ByteString.CopyFrom(payload.Concat(HMACSHA256.HashData(data.TicketSigningKey,payload)).ToArray()),Refunds={quote.Refunds},Costs={quote.Costs}};
    }
    private static ConfirmDivineWingLifecycleResponse ApplyLifecycle(AccountRecord account,EnterWorldResponse world,ConfirmDivineWingLifecycleRequest request,DateTimeOffset at,byte[] signingKey,bool legacy42=false)
    {
        var payload=request.PreviewToken.Span[..^32];
        if(!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(signingKey,payload),request.PreviewToken.Span[^32..]))throw Reject(ResultCode.DivineWingLifecyclePreviewInvalid,"神翼预览签名不匹配。");
        DivineWingPreview preview;
        try{preview=JsonSerializer.Deserialize<DivineWingPreview>(payload)??throw new JsonException("Null preview.");}
        catch(JsonException error){throw Reject(ResultCode.DivineWingLifecyclePreviewInvalid,"神翼预览数据无效："+error.Message);}
        var sourceMatched=legacy42
            ? DivineWingSourceCatalog.IsLegacyReceiptSources(preview.SourceSha256,preview.PolicySha256)
            : DivineWingSourceCatalog.IsCurrentReceiptSources(preview.SourceSha256,preview.PolicySha256);
        if(preview.Version!=Version||!sourceMatched||
            preview.AccountId!=account.AccountId||preview.ExpiresAtMs<=checked((ulong)at.ToUnixTimeMilliseconds())||preview.Kind!=(uint)request.Kind)
            throw Reject(ResultCode.DivineWingLifecyclePreviewInvalid,"神翼预览账号、规则、操作或有效期已改变。");
        var selectors=new PreviewDivineWingLifecycleRequest{Kind=request.Kind,TargetDivineWingDefinitionId=preview.TargetDefinitionId,UseMirrorTicket=preview.UseMirrorTicket,DivineWingInstanceIds={preview.InstanceIds}};
        ValidatePreview(selectors);
        if(!preview.InstanceIds.Select(id=>Fingerprint(account,Owned(world,id))).SequenceEqual(preview.Fingerprints))throw Reject(ResultCode.DivineWingStateChanged,"神翼或真实投入已在预览后改变。");
        var quote=Quote(account,world,selectors);
        foreach(var cost in quote.Costs)Pay(world,cost.RewardType,cost.DefinitionId,cost.Quantity);
        var result=new ConfirmDivineWingLifecycleResponse{Mutation=new(),Costs={quote.Costs},Refunds={quote.Refunds}};
        if(request.Kind==DivineWingLifecycleKind.Mirror)Owned(world,preview.InstanceIds[0]).DivineWingDefinitionId=preview.TargetDefinitionId;
        else
        {
            foreach(var id in preview.InstanceIds)
            {
                var item=Owned(world,id);var investment=Investment(account,id);
                if(request.Kind==DivineWingLifecycleKind.Rebirth)
                {
                    var series=Catalog.Definition(item.DivineWingDefinitionId).Series;
                    var initial=Catalog.Source.Definitions.Single(x=>x.Series==series&&x.Quality==1);
                    var reset=InitialWing(id,initial.DefinitionId);
                    world.DivineWings[0].BaselineChunk.DivineWings.Remove(item);world.DivineWings[0].BaselineChunk.DivineWings.Add(reset);
                    investment.Costs.Clear();
                }
                else
                {
                    world.DivineWings[0].BaselineChunk.DivineWings.Remove(item);account.DivineWingState!.Investments.Remove(id);
                    result.Mutation.RemovedDivineWingInstanceIds.Add(id);
                }
            }
            foreach(var refund in quote.Refunds)Add(world,refund.RewardType,refund.DefinitionId,refund.Quantity);
        }
        return result;
    }
    private static (DivineWingRewardSummary[] Refunds,DivineWingRewardSummary[] Costs) Quote(AccountRecord account,EnterWorldResponse world,PreviewDivineWingLifecycleRequest request)
    {
        var items=request.DivineWingInstanceIds.Select(id=>Owned(world,id)).ToArray();
        if(items.Any(x=>x.OwnerHeroInstanceId!=0))throw Reject(ResultCode.DivineWingLoadoutInvalid,"请先卸下所选神翼。");
        if(request.Kind!=DivineWingLifecycleKind.Mirror&&items.Any(x=>x.GemDefinitionIds.Any(id=>id!=0)))throw Reject(ResultCode.DivineWingGemConflict,"镶嵌神石的神翼不能重生或分解。");
        var refunds=new Google.Protobuf.Collections.RepeatedField<DivineWingRewardSummary>();
        var costs=new Google.Protobuf.Collections.RepeatedField<DivineWingRewardSummary>();var source=Catalog.Source;
        if(request.Kind==DivineWingLifecycleKind.Mirror)
        {
            if(world.Profile.Baseline.Role.Level<source.MirrorOpenLevel)throw Reject(ResultCode.DivineWingLevelNotEnough,"神翼镜像等级不足。");
            var current=Catalog.Definition(items[0].DivineWingDefinitionId);var target=Catalog.Definition(request.TargetDivineWingDefinitionId);
            if(current.Series==target.Series||current.Quality!=target.Quality)throw Reject(ResultCode.DivineWingMirrorInvalid,"镜像目标必须为另一系相同品质。");
            if(request.UseMirrorTicket)AddReward(costs,4,source.MirrorTicketItemId,1);
            else
            {
                var n=Investment(account,items[0].DivineWingInstanceId).Costs.Where(x=>(x.Kind is "Eclose" or "AdvanceQuality")&&x.RewardType==4&&(x.DefinitionId is 53001 or 53002))
                    .Aggregate(0uL,(total,cost)=>checked(total+cost.Quantity));
                var price=(n/(decimal)source.MirrorFragmentUnit+1)*source.MirrorBaseDiamondCost;
                AddReward(costs,95,0,checked((ulong)decimal.Floor(price)));
                AddReward(costs,4,source.MirrorRedEssenceItemId,checked((ulong)decimal.Floor(price/source.MirrorRedEssenceDivisor)));
            }
        }
        else
        {
            if(request.Kind==DivineWingLifecycleKind.Rebirth&&items[0].StrengthenLevel<=1)throw Reject(ResultCode.DivineWingLifecyclePreviewInvalid,"原重生资格要求强化等级大于1。");
            AddReward(costs,95,0,request.Kind==DivineWingLifecycleKind.Rebirth?source.RebirthDiamondCost:source.RecycleDiamondCost);
            foreach(var item in items)
            {
                var investment=Investment(account,item.DivineWingInstanceId);
                foreach(var cost in investment.Costs.Where(Refundable))AddReward(refunds,cost.RewardType,cost.DefinitionId,cost.Quantity);
                if(request.Kind==DivineWingLifecycleKind.Recycle)AddReward(refunds,4,investment.OriginalFragmentItemId,investment.OriginalFragmentQuantity);
            }
        }
        return (refunds.ToArray(),costs.ToArray());
    }
    private static void ValidatePreview(PreviewDivineWingLifecycleRequest request)
    {
        if(request.Kind is not(DivineWingLifecycleKind.Recycle or DivineWingLifecycleKind.Rebirth or DivineWingLifecycleKind.Mirror)||
            request.DivineWingInstanceIds.Count is <1 or >5||request.DivineWingInstanceIds.Any(id=>id==0)||request.DivineWingInstanceIds.Distinct().Count()!=request.DivineWingInstanceIds.Count||
            request.Kind!=DivineWingLifecycleKind.Recycle&&request.DivineWingInstanceIds.Count!=1||
            request.Kind!=DivineWingLifecycleKind.Mirror&&(request.TargetDivineWingDefinitionId!=0||request.UseMirrorTicket)||
            request.Kind==DivineWingLifecycleKind.Mirror&&!Catalog.Source.Definitions.Any(x=>x.DefinitionId==request.TargetDivineWingDefinitionId))
            throw Reject(ResultCode.BadPayload,"神翼生命周期需要明确操作、唯一实例及准确镜像选择。");
    }
}
