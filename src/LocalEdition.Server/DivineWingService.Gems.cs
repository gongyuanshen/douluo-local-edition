using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.DivineWing.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed partial class DivineWingService
{
    private static InlayDivineWingGemResponse ApplyInlay(EnterWorldResponse world,InlayDivineWingGemRequest request)
    {
        var item=Owned(world,request.DivineWingInstanceId);RequirePage(item,5);RequireSlot(item,request.Slot);
        var position=checked((int)request.Slot-1);var old=item.GemDefinitionIds[position];
        if(old==request.GemDefinitionId)throw Reject(ResultCode.DivineWingGemConflict,"该槽的神石未改变。");
        if(request.GemDefinitionId!=0)
        {
            var gem=Catalog.Gem(request.GemDefinitionId);
            if(item.GemDefinitionIds.Where((id,index)=>index!=position&&id!=0).Any(id=>Catalog.Gem(id).Type==gem.Type))
                throw Reject(ResultCode.DivineWingGemConflict,"同一神翼不能镶嵌重复类型的神石。");
            Pay(world,4,request.GemDefinitionId,1);
        }
        if(old!=0)
        {
            foreach(var cost in Catalog.RemoveCost(Catalog.Gem(old).Level).Costs)Pay(world,cost.RewardType,cost.DefinitionId,cost.Quantity);
            Add(world,4,old,1);
        }
        item.GemDefinitionIds[position]=request.GemDefinitionId;return new(){Mutation=new()};
    }
    private static ComposeDivineWingGemResponse ApplyGemCompose(EnterWorldResponse world,ComposeDivineWingGemRequest request,Func<int,int> draw)
    {
        var response=new ComposeDivineWingGemResponse{Mutation=new()};
        if(request.Mode==DivineWingGemComposeMode.Slotted)
        {
            var item=Owned(world,request.DivineWingInstanceId);RequirePage(item,5);RequireSlot(item,request.Slot);
            var position=checked((int)request.Slot-1);var old=item.GemDefinitionIds[position];
            if(old==0)throw Reject(ResultCode.DivineWingGemConflict,"指定槽位没有神石。");
            var gem=Catalog.Gem(old);var next=Catalog.Source.Gems.SingleOrDefault(x=>x.Type==gem.Type&&x.Level==gem.Level+1)
                ??throw Reject(ResultCode.DivineWingMaxed,"该神石已达到最高等级。");
            Pay(world,4,old,Catalog.Source.SlottedGemComposeBagCount);item.GemDefinitionIds[position]=next.DefinitionId;
            response.ResultGemDefinitionId=next.DefinitionId;response.ResultCount=1;
            response.Rewards.Add(new DivineWingRewardSummary{RewardType=4,DefinitionId=next.DefinitionId,Quantity=1});return response;
        }
        var inputs=request.Materials.Select(x=>Catalog.Gem(x.GemDefinitionId)).ToArray();
        if(inputs.Select(x=>x.Level).Distinct().Count()!=1)throw Reject(ResultCode.BadPayload,"背包神石合成要求同一等级。");
        var level=inputs[0].Level;var candidates=Catalog.Source.Gems.Where(x=>x.Level==level+1).OrderBy(x=>x.DefinitionId).ToArray();
        if(candidates.Length==0)throw Reject(ResultCode.DivineWingMaxed,"该神石已达到最高等级。");
        foreach(var material in request.Materials)Pay(world,4,material.GemDefinitionId,material.Count);
        var uniform=inputs.Select(x=>x.Type).Distinct().Count()>1;
        for(uint index=0;index<request.BatchCount;index++)
        {
            var result=uniform?candidates[draw(candidates.Length)]:candidates.Single(x=>x.Type==inputs[0].Type);
            Add(world,4,result.DefinitionId,1);AddReward(response.Rewards,4,result.DefinitionId,1);
        }
        response.ResultCount=request.BatchCount;
        if(response.Rewards.Count==1)response.ResultGemDefinitionId=response.Rewards[0].DefinitionId;
        return response;
    }
    private static DecomposeDivineWingGemResponse ApplyGemDecompose(EnterWorldResponse world,DecomposeDivineWingGemRequest request,Func<int,int> draw)
    {
        var gem=Catalog.Gem(request.GemDefinitionId);var source=Catalog.Source;
        if(world.Profile.Baseline.Role.Level<source.GemDecomposeOpenLevel)throw Reject(ResultCode.DivineWingLevelNotEnough,"神石分解等级不足。");
        if(gem.Level<source.GemDecomposeMinimumLevel)throw Reject(ResultCode.DivineWingGemConflict,"该等级神石不可分解。");
        var candidates=source.Gems.Where(x=>x.Level==gem.Level-1).OrderBy(x=>x.DefinitionId).ToArray();
        Pay(world,4,request.GemDefinitionId,request.Count);
        Pay(world,95,0,checked((ulong)source.GemDecomposeDiamondFactor*(gem.Level*gem.Level+1)*request.Count));
        var response=new DecomposeDivineWingGemResponse{Mutation=new()};
        for(ulong index=0;index<checked((ulong)request.Count*source.GemDecomposeResultCount);index++)
        {
            var result=candidates[draw(candidates.Length)];Add(world,4,result.DefinitionId,1);AddReward(response.Rewards,4,result.DefinitionId,1);
        }
        return response;
    }
    private static void RequireSlot(DivineWingInstance item,uint slot)
    {if(slot>Catalog.InlayRule(item.DivineWingDefinitionId).UnlockedSlotCount)throw Reject(ResultCode.DivineWingSlotLocked,"神翼神石槽尚未开放。");}
    private static void AddReward(Google.Protobuf.Collections.RepeatedField<DivineWingRewardSummary> rewards,uint type,uint id,ulong quantity)
    {
        var row=rewards.SingleOrDefault(x=>x.RewardType==type&&x.DefinitionId==id);
        if(row is null){row=new(){RewardType=type,DefinitionId=id};rewards.Add(row);}row.Quantity=checked(row.Quantity+quantity);
    }
}
