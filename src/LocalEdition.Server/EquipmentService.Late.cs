using System.Security.Cryptography;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Equipment.V1;
using DLHH.Protocol.Inventory.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class EquipmentService
{
    private AdvanceEquipmentGrowthResponse GrowLate(ulong accountId,AdvanceEquipmentGrowthRequest request)
    {
        RequireOperation(request.ActionId);
        if(request.EquipmentInstanceId==0 ||
            request.GrowthType==EquipmentGrowthType.Star && request.DesiredTotal is not (1 or 10) ||
            request.GrowthType==EquipmentGrowthType.Quench && request.DesiredTotal is not (1 or 5) ||
            request.GrowthType is EquipmentGrowthType.Advance or EquipmentGrowthType.GodQuench && request.DesiredTotal!=1)
            throw Reject(ResultCode.BadPayload,"Late equipment accepts source star1/10, quench1/5 or single evolution/advance requests.");
        var key=Key(accountId,CommandId.AdvanceEquipmentGrowth,request.ActionId);var hash=Hash(request);
        return store.Commit(data=>{
            var(account,world,_,partners,_)=heroes.ReadRole(data,accountId);
            if(data.Operations.TryGetValue(key,out var saved))return ReplayGrowth(saved,hash,world);
            var paidBefore=CapturePaid(account,world);
            if(request.GrowthType==EquipmentGrowthType.Quench && world.Profile.Baseline.Role.Level<60 ||
                request.GrowthType==EquipmentGrowthType.GodQuench && world.Profile.Baseline.Role.Level<120)
                throw Reject(ResultCode.EquipmentFeatureLocked,"The exact quench60 / god-quench120 source level gate is locked.");
            var item=RequireEquipment(AllEquipment(world),request.EquipmentInstanceId);
            var original=item.Clone();var investment=BeginInvestment(account,item);uint processed=0,critical=0;
            for(uint index=0;index<request.DesiredTotal;index++)
            {
                var before=EquipmentLateState.Read(item);
                if(request.GrowthType==EquipmentGrowthType.Star && item.StarLevel>=growth.Equipment.MaximumStar(item))
                    throw Reject(ResultCode.EquipmentMaxed,"The equipment has no available next source star.");
                var draw=request.GrowthType==EquipmentGrowthType.Star
                    ?RandomNumberGenerator.GetInt32(growth.Equipment.StarRule(item,item.StarLevel+1).DoubleWeights.Sum(value=>checked((int)value))):0;
                var plan=EquipmentLateRules.Plan(growth.Equipment,before,request.GrowthType,request.Option,draw);
                var affordable=plan.Currencies.All(cost=>world.Wallet.Baseline.Currencies.SingleOrDefault(row=>row.CurrencyId==cost.Key)?.Balance>=cost.Value) &&
                    plan.Items.All(cost=>world.Inventory.Baseline.Items.SingleOrDefault(row=>row.ItemId==cost.Key)?.Quantity>=cost.Value);
                if(!affordable)
                {
                    if(processed==0)throw Reject(ResultCode.EquipmentMaterialNotEnough,"The exact next late-equipment recipe is unaffordable; no partial recipe was consumed.");
                    break;
                }
                foreach(var cost in plan.Currencies)world.Wallet.Baseline.Currencies.Single(row=>row.CurrencyId==cost.Key).Balance-=cost.Value;
                foreach(var cost in plan.Items)
                {
                    var stack=world.Inventory.Baseline.Items.Single(row=>row.ItemId==cost.Key);stack.Quantity-=cost.Value;
                    if(stack.Quantity==0)world.Inventory.Baseline.Items.Remove(stack);
                }
                plan.After.Apply(item,growth.Equipment);
                investment.LateRuleVersion=EquipmentCatalog.LateVersion;investment.LateSourceSha256=EquipmentCatalog.LateManifestSha256;
                investment.LateSteps.Add(new(before,plan.After,request.GrowthType,request.Option,draw,item.Level,item.RefineLevel,false,plan.Currencies,plan.Items));
                processed++;if(plan.Critical)critical++;
                if(item.StarLevel>original.StarLevel || item.QuenchLevel>original.QuenchLevel || item.JewelLevel>original.JewelLevel)break;
            }
            growth.ApplyFormation(world,partners,HeartMethodService.Context(account,clock.GetUtcNow()));
            var result=new AdvanceEquipmentGrowthResponse{ActionId=request.ActionId,ProcessedTotal=processed,AppliedTotal=processed,
                Equipment=item.Clone(),CumulativeCriticalHits=critical,
                CumulativeLevelGain=request.GrowthType switch{EquipmentGrowthType.Star=>item.StarLevel-original.StarLevel,
                    EquipmentGrowthType.Quench=>item.JewelLevel-original.JewelLevel,EquipmentGrowthType.Advance when request.Option==7=>item.AdvanceLevel-original.AdvanceLevel,
                    EquipmentGrowthType.Advance=>item.DuanjinLevel-original.DuanjinLevel,EquipmentGrowthType.GodQuench=>item.GodQuenchLevel-original.GodQuenchLevel,_=>throw new InvalidDataException("Unknown completed late action.")},
                PreviousEquipmentDefinitionId=original.EquipmentDefinitionId,QualityUpgraded=item.Quality!=original.Quality,
                StageComplete=item.EquipmentDefinitionId!=original.EquipmentDefinitionId};
            ReconcileGrowth(result,world);account.World=world.ToByteArray();
            MarkPaid(account,item.EquipmentInstanceId);
            SavePaid(data,account,key,hash,request,result,paidBefore,EquipmentCatalog.LateVersion,EquipmentCatalog.LateManifestSha256,clock.GetUtcNow().ToUnixTimeMilliseconds());
            return result;
        });
    }
    private static void ValidateLateInvestment(EquipmentInstance item,EquipmentInvestment investment,EquipmentCatalog catalog)
    {
        if(investment.LateSteps is null)throw new InvalidDataException("Equipment late investment trail is null.");
        if(investment.LateSteps.Any(step=>step is null || step.Before is null || step.After is null))
            throw new InvalidDataException("Equipment late investment trail has an absent step or state.");
        if(investment.LateSteps.Count==0)
        {
            if(investment.LateRuleVersion is not null || investment.LateSourceSha256 is not null)
                throw new InvalidDataException("An empty late-equipment investment carries unsupported source provenance.");
            if(EquipmentLateState.Read(item)!=new EquipmentLateState(item.EquipmentDefinitionId,0,0,0,0,0,0,0,0))
                throw new InvalidDataException("A cultivated late-equipment state lacks its actual paid source trail.");
            return;
        }
        if(investment.LateRuleVersion!=EquipmentCatalog.LateVersion || investment.LateSourceSha256!=EquipmentCatalog.LateManifestSha256)
            throw new InvalidDataException("Actual late-equipment investment lacks the exact approved source provenance.");
        var first=investment.LateSteps[0].Before;
        if(first!=new EquipmentLateState(first.DefinitionId,0,0,0,0,0,0,0,0))throw new InvalidDataException("Late equipment origin invents unrecorded prior cultivation.");
        var previous=first;
        foreach(var step in investment.LateSteps)
        {
            if(step.Before!=previous || step.StrengthenLevel is 0 or >360 || step.RefineLevel>80 || step.Currencies is null || step.Items is null)
                throw new InvalidDataException("Equipment actual late trail is broken or malformed.");
            if(step.Rebirth)
            {
                var expected=previous with{Star=0,StarExperience=0,Jewel=0,Quench=0,Hole=0,Advance=0};
                if(step.After!=expected || step.Type!=0 || step.Option!=0 || step.Draw!=0 || step.Currencies.Count!=0 || step.Items.Count!=0)
                    throw new InvalidDataException("Late rebirth trail does not preserve source evolution while clearing the approved refundable cursors.");
            }
            else
            {
                EquipmentLatePlan plan;
                try{plan=EquipmentLateRules.Plan(catalog,step.Before,step.Type,step.Option,step.Draw);}
                catch(CommandRejectedException error){throw new InvalidDataException("Saved late-equipment expenditure contradicts its exact source recipe.",error);}
                if(plan.After!=step.After || !SameCosts(plan.Currencies,step.Currencies) || !SameCosts(plan.Items,step.Items))
                    throw new InvalidDataException("Late equipment state or actual expense differs from its source recipe and recorded RNG.");
            }
            previous=step.After;
        }
        if(previous!=EquipmentLateState.Read(item))throw new InvalidDataException("Current late-equipment state differs from its full actual source trail.");
    }
    private static bool SameCosts(Dictionary<uint,ulong> left,Dictionary<uint,ulong> right)=>left.OrderBy(row=>row.Key).SequenceEqual(right.OrderBy(row=>row.Key));
    private static IEnumerable<EquipmentLateStep> UnrefundedLateSteps(EquipmentInvestment investment)
    {
        var lastReset=investment.LateSteps.FindLastIndex(row=>row.Rebirth);
        return investment.LateSteps.Where((row,index)=>!row.Rebirth &&
            (index>lastReset || row.Type==EquipmentGrowthType.GodQuench || row.Type==EquipmentGrowthType.Advance && row.Option==0));
    }
    private static (ulong Coins,ulong Experience) HistoricalBasicInvestment(EquipmentInstance item,EquipmentInvestment investment,EquipmentCatalog catalog)
    {
        var steps=investment.LateSteps;var reset=steps.FindLastIndex(row=>row.Rebirth);
        var current=reset>=0?steps[reset].After.DefinitionId:steps.Count>0?steps[0].Before.DefinitionId:item.EquipmentDefinitionId;
        uint strengthen=1,refine=0;ulong coins=0,experience=item.RefineExperience;
        void Until(uint targetStrengthen,uint targetRefine)
        {
            if(targetStrengthen<strengthen || targetRefine<refine)throw new InvalidDataException("Historical basic cultivation moved backwards without a real rebirth boundary.");
            var quality=catalog.Definition(current).Quality;
            for(var level=strengthen+1;level<=targetStrengthen;level++)coins=checked(coins+catalog.StrengthenCost(level,quality));
            for(var level=refine+1;level<=targetRefine;level++)experience=checked(experience+catalog.RefineRequiredExperience(level,quality));
            strengthen=targetStrengthen;refine=targetRefine;
        }
        foreach(var step in steps.Skip(reset+1).Where(row=>row.Before.DefinitionId!=row.After.DefinitionId))
        {Until(step.StrengthenLevel,step.RefineLevel);current=step.After.DefinitionId;}
        Until(item.Level,item.RefineLevel);return(coins,experience);
    }
}
