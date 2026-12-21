using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.DivineWing.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class DivineWingService
{
    private static ComposeDivineWingResponse ApplyCompose(AccountRecord account,EnterWorldResponse world,ComposeDivineWingRequest request)
    {
        var definition=Catalog.InitialDefinition(request.FragmentItemId);
        if((ulong)Items(world).Length+request.Count>Catalog.Capacity(world.Profile.Baseline.VipLevel))throw Reject(ResultCode.DivineWingMaterialNotEnough,"神翼背包容量不足。");
        Pay(world,4,request.FragmentItemId,checked((ulong)definition.FragmentComposeCount*request.Count));
        account.DivineWingState??=new(){Version=Version};
        for(uint index=0;index<request.Count;index++)
        {
            var id=account.DivineWingState.NextInstanceId;account.DivineWingState.NextInstanceId=checked(id+1);
            var item=InitialWing(id,definition.DefinitionId);
            world.DivineWings[0].BaselineChunk.DivineWings.Add(item);
            account.DivineWingState.Investments.Add(id,new(){OriginalFragmentItemId=request.FragmentItemId,OriginalFragmentQuantity=definition.FragmentComposeCount});
        }
        return new(){Mutation=new()};
    }
    private static ChangeDivineWingLoadoutResponse ApplyLoadout(AccountRecord account,EnterWorldResponse world,ChangeDivineWingLoadoutRequest request)
    {
        var hero=world.Heroes.SelectMany(x=>x.BaselineChunk.Heroes).SingleOrDefault(x=>x.HeroInstanceId==request.HeroInstanceId)
            ??throw Reject(ResultCode.DivineWingLoadoutInvalid,"神翼穿戴伙伴不存在。");
        if(PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId))throw Reject(ResultCode.DivineWingLoadoutInvalid,"经验材料不能穿戴神翼。");
        var item=Owned(world,request.DivineWingInstanceId);
        if(request.Operation==DivineWingLoadoutOperation.Equip)
        {
            if(item.OwnerHeroInstanceId!=0)throw Reject(ResultCode.DivineWingLoadoutInvalid,"神翼已穿戴，须先卸下。");
            var previous=Items(world).SingleOrDefault(x=>x.OwnerHeroInstanceId==request.HeroInstanceId);
            if(previous is not null)previous.OwnerHeroInstanceId=0;
            item.OwnerHeroInstanceId=request.HeroInstanceId;
        }
        else
        {
            if(item.OwnerHeroInstanceId!=request.HeroInstanceId)throw Reject(ResultCode.DivineWingLoadoutInvalid,"该伙伴未穿戴指定神翼。");
            item.OwnerHeroInstanceId=0;
        }
        return new(){Mutation=new()};
    }
    private static AdvanceDivineWingStrengthResponse ApplyStrength(AccountRecord account,EnterWorldResponse world,AdvanceDivineWingStrengthRequest request)
    {
        var item=Owned(world,request.DivineWingInstanceId);RequirePage(item,1);
        var action=BeginAction(account,item,88,request.ActionId,(uint)request.Mode,1);
        if(request.DesiredTotal<action.Processed[0]||action.Sealed&&request.DesiredTotal!=action.Processed[0])throw Reject(ResultCode.RequestConflict,"强化累计目标倒退或已封口。");
        var maximum=Math.Min(world.Profile.Baseline.Role.Level*2,Catalog.Source.StrengthenLevels.Max(x=>x.Level));
        var before=action.Processed[0];
        while(action.Processed[0]<request.DesiredTotal)
        {
            var breakthrough=item.StrengthenLevel>0&&item.StrengthenLevel%10==0&&item.BreakthroughLevel<item.StrengthenLevel/10;
            if(request.Mode==DivineWingStrengthMode.Strengthen?(breakthrough||item.StrengthenLevel>=maximum):!breakthrough)
            {action.Terminal=true;break;}
            var rule=Catalog.StrengthenRule(request.Mode==DivineWingStrengthMode.Strengthen?item.StrengthenLevel+1:item.StrengthenLevel,request.Mode==DivineWingStrengthMode.Breakthrough);
            PayCultivation(account,world,item,request.Mode==DivineWingStrengthMode.Strengthen?"Strengthen":"Breakthrough",rule.Costs);
            if(request.Mode==DivineWingStrengthMode.Strengthen){item.StrengthenLevel++;action.StrengthenLevelGain++;}
            else{item.BreakthroughLevel++;action.BreakthroughLevelGain++;}
            action.Processed[0]++;
        }
        if(action.Processed[0]==before&&before==0)throw Reject(ResultCode.DivineWingMaxed,"当前强化模式已达到等级或突破边界。");
        action.Sealed|=request.Seal||action.Terminal;
        return new(){Mutation=new(),ActionId=request.ActionId,ProcessedTotal=action.Processed[0],AppliedTotal=action.Processed[0],
            StrengthenLevelGain=action.StrengthenLevelGain,BreakthroughLevelGain=action.BreakthroughLevelGain,
            SealedTotal=action.Sealed?action.Processed[0]:0,ActionStatus=Status(action),TargetMaxed=item.StrengthenLevel>=maximum&&!NeedsBreakthrough(item)};
    }
    private static RefineDivineWingResponse ApplyRefine(AccountRecord account,EnterWorldResponse world,RefineDivineWingRequest request)
    {
        var item=Owned(world,request.DivineWingInstanceId);RequirePage(item,2);
        var action=BeginAction(account,item,89,request.ActionId,0,4);
        if(request.DesiredMaterialTotals.Where((total,index)=>total<action.Processed[index]||action.Sealed&&total!=action.Processed[index]).Any())
            throw Reject(ResultCode.RequestConflict,"精炼累计材料目标倒退或已封口。");
        var quality=Catalog.Definition(item.DivineWingDefinitionId).Quality;
        var maximum=Catalog.MaxRefineLevel(quality);
        if(item.RefineLevel==maximum&&request.DesiredMaterialTotals.Where((total,index)=>total>action.Processed[index]).Any())throw Reject(ResultCode.DivineWingMaxed,"神翼精炼已满级。");
        ulong gained=0;var before=item.RefineLevel;
        for(var index=0;index<4&&item.RefineLevel<maximum;index++)
        {
            var count=request.DesiredMaterialTotals[index]-action.Processed[index];var material=Catalog.Source.RefineMaterialIds[index];
            if(count!=0)
            {
                ulong remaining=0;
                for(var level=item.RefineLevel+1;level<=maximum;level++)remaining=checked(remaining+Catalog.RefineRule(level).ExperienceByQuality[checked((int)quality-1)]);
                remaining-=item.RefineExperience;var unit=Catalog.RefineMaterialExperience(material);
                var consumed=checked((uint)Math.Min(count,(remaining+unit-1)/unit));
                Pay(world,4,material,consumed);Investment(account,item.DivineWingInstanceId).Costs.Add(new("Refine",4,material,consumed));
                var experience=checked((ulong)consumed*unit);gained=checked(gained+experience);item.RefineExperience=checked(item.RefineExperience+experience);
                action.Processed[index]+=consumed;
                while(item.RefineLevel<maximum&&item.RefineExperience>=Catalog.RefineRule(item.RefineLevel+1).ExperienceByQuality[checked((int)quality-1)])
                {item.RefineExperience-=Catalog.RefineRule(item.RefineLevel+1).ExperienceByQuality[checked((int)quality-1)];item.RefineLevel++;}
            }
        }
        action.RefineLevelGain+=item.RefineLevel-before;action.GainedExperience=checked(action.GainedExperience+gained);
        action.Terminal=item.RefineLevel==maximum;action.Sealed|=request.Seal||action.Terminal;
        return new(){Mutation=new(),ActionId=request.ActionId,ProcessedMaterialTotals={action.Processed},GainedExperience=action.GainedExperience,
            LevelGain=action.RefineLevelGain,ActionStatus=Status(action),TargetMaxed=action.Terminal};
    }
    private static EcloseDivineWingResponse ApplyEclose(AccountRecord account,EnterWorldResponse world,EcloseDivineWingRequest request,Func<int,int> draw)
    {
        var item=Owned(world,request.DivineWingInstanceId);RequirePage(item,3);
        var definition=Catalog.Definition(item.DivineWingDefinitionId);
        if(item.EclosionLevel>=definition.Quality)throw Reject(ResultCode.DivineWingMaxed,"当前品质神翼羽化已满，请先执行品质进阶。");
        var before=item.EclosionLevel;var rule=Catalog.EclosionRule(definition.Series,item.EclosionLevel+1);
        PayCultivation(account,world,item,"Eclose",rule.Costs);
        var weights=Catalog.EclosionWeights(definition.Series,item.EclosionLevel+1);
        var outcome=Catalog.EclosionOutcome(definition.Series,item.EclosionLevel+1,draw(checked((int)weights.Sum(x=>(long)x))));
        item.EclosionExperience=checked(item.EclosionExperience+outcome.Experience);
        while(item.EclosionLevel<definition.Quality&&item.EclosionExperience>=Catalog.EclosionRule(definition.Series,item.EclosionLevel+1).MaximumExperience)
        {item.EclosionExperience-=Catalog.EclosionRule(definition.Series,item.EclosionLevel+1).MaximumExperience;item.EclosionLevel++;}
        if(item.EclosionLevel==definition.Quality)item.EclosionExperience=0;
        return new(){Mutation=new(),BeforeLevel=before,AfterLevel=item.EclosionLevel,GainedExperience=outcome.Experience,ExperienceMultiplierBasisPoints=outcome.MultiplierBasisPoints};
    }
    private static AdvanceDivineWingQualityResponse ApplyQuality(AccountRecord account,EnterWorldResponse world,AdvanceDivineWingQualityRequest request)
    {
        var item=Owned(world,request.DivineWingInstanceId);RequirePage(item,4);var definition=Catalog.Definition(item.DivineWingDefinitionId);
        if(definition.NextDefinitionId==0)throw Reject(ResultCode.DivineWingMaxed,"神翼已达到最高品质。");
        if(item.EclosionLevel<definition.Quality)throw Reject(ResultCode.DivineWingFeatureLocked,"进阶前须羽化达到当前品质星数。");
        var next=Catalog.Definition(definition.NextDefinitionId);PayCultivation(account,world,item,"AdvanceQuality",Catalog.AdvanceRule(next.DefinitionId).Costs);
        item.DivineWingDefinitionId=next.DefinitionId;
        var targetSlots=Math.Max(DivineWingSourceCatalog.LegacySlotCount,checked((int)Catalog.InlayRule(next.DefinitionId).UnlockedSlotCount));
        while(item.GemDefinitionIds.Count<targetSlots)item.GemDefinitionIds.Add(0u);
        return new(){Mutation=new(),BeforeDefinitionId=definition.DefinitionId,AfterDefinitionId=next.DefinitionId};
    }
    private static DivineWingAction BeginAction(AccountRecord account,DivineWingInstance item,ushort command,ByteString actionId,uint mode,int totals)
    {
        var key=$"{command}/{Convert.ToHexString(actionId.Span)}";var state=account.DivineWingState!;
        if(state.Actions.TryGetValue(key,out var action))
        {
            if(action.InstanceId!=item.DivineWingInstanceId||action.Mode!=mode||action.Fingerprint!=Fingerprint(account,item))throw Reject(ResultCode.RequestConflict,"神翼累计动作目标、模式或实际状态已改变，请创建新动作。");
            return action;
        }
        action=new(){InstanceId=item.DivineWingInstanceId,Mode=mode,Processed=new uint[totals],Fingerprint=Fingerprint(account,item)};
        state.Actions.Add(key,action);return action;
    }
    private static void CompleteAction(ushort command,IMessage request,AccountRecord account,EnterWorldResponse world)
    {
        if(command is not(88 or 89))return;
        var action=account.DivineWingState!.Actions[$"{command}/{Convert.ToHexString(OperationId(request).Span)}"];
        action.Fingerprint=Fingerprint(account,Owned(world,action.InstanceId));
    }
    private static DivineWingActionStatus Status(DivineWingAction action)=>action.Terminal?DivineWingActionStatus.Terminal:action.Sealed?DivineWingActionStatus.Sealed:DivineWingActionStatus.Open;
    private static bool NeedsBreakthrough(DivineWingInstance item)=>item.StrengthenLevel>0&&item.StrengthenLevel%10==0&&item.BreakthroughLevel<item.StrengthenLevel/10;
    private static DivineWingInstance InitialWing(ulong id,uint definition)
    {
        var item=new DivineWingInstance{DivineWingInstanceId=id,DivineWingDefinitionId=definition,StrengthenLevel=0};
        item.GemDefinitionIds.Add(new uint[7]);Catalog.Apply(item);return item;
    }
}
