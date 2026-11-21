using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Equipment.V1;

namespace LocalEdition.Server;

public sealed record EquipmentLateState(uint DefinitionId,uint Star,ulong StarExperience,uint Jewel,uint Quench,
    uint Hole,uint Duanjin,uint God,uint Advance)
{
    public static EquipmentLateState Read(EquipmentInstance item)=>new(item.EquipmentDefinitionId,item.StarLevel,
        item.StarExperience,item.JewelLevel,item.QuenchLevel,item.QuenchCount,item.DuanjinLevel,item.GodQuenchLevel,item.AdvanceLevel);
    public void Apply(EquipmentInstance item,EquipmentCatalog catalog)
    {
        item.EquipmentDefinitionId=DefinitionId;item.Quality=catalog.Definition(DefinitionId).Quality;
        item.StarLevel=Star;item.StarExperience=StarExperience;item.JewelLevel=Jewel;item.QuenchLevel=Quench;
        item.QuenchCount=Hole;item.DuanjinLevel=Duanjin;item.GodQuenchLevel=God;item.AdvanceLevel=Advance;
        item.JewelExperience=0;item.StarLucky=0;item.StarPityDay=0;item.StarSuccessBonus=0;
    }
}
public sealed record EquipmentLateStep(EquipmentLateState Before,EquipmentLateState After,EquipmentGrowthType Type,
    uint Option,int Draw,uint StrengthenLevel,uint RefineLevel,bool Rebirth,
    Dictionary<uint,ulong> Currencies,Dictionary<uint,ulong> Items);

internal sealed record EquipmentLatePlan(EquipmentLateState After,Dictionary<uint,ulong> Currencies,
    Dictionary<uint,ulong> Items,bool Critical);

internal static class EquipmentLateRules
{
    public static EquipmentLatePlan Plan(EquipmentCatalog catalog,EquipmentLateState before,EquipmentGrowthType type,uint option,int draw)
    {
        var item=new EquipmentInstance{EquipmentDefinitionId=before.DefinitionId,Quality=catalog.Definition(before.DefinitionId).Quality,Slot=(EquipmentSlot)catalog.Definition(before.DefinitionId).Slot};
        before.Apply(item,catalog);
        var coins=new Dictionary<uint,ulong>();var items=new Dictionary<uint,ulong>();var after=before;var critical=false;
        void Item(uint id,ulong quantity){if(quantity!=0)items[id]=checked(items.GetValueOrDefault(id)+quantity);}
        switch(type)
        {
            case EquipmentGrowthType.Star:
                if(option is <1 or >3)throw Reject(ResultCode.BadPayload,"Star option must be1 soulcoins,2 diamonds or3 matching fragments.");
                if(before.Star>=catalog.MaximumStar(item))throw Reject(ResultCode.EquipmentMaxed,"The exact source star profile is at its cap or unavailable.");
                var rule=catalog.StarRule(item,before.Star+1);var baseExperience=rule.AddExperience[checked((int)option-1)];
                var cost=option switch{1=>rule.SoulCoinCost,2=>rule.DiamondCost,3=>rule.FragmentCost,_=>throw new InvalidDataException("Unreachable star option.")};
                if(cost==0 || baseExperience==0)throw Reject(ResultCode.UnsupportedCommand,"This exact star row does not publish that paid mode.");
                if(draw<0 || draw>=rule.DoubleWeights.Sum(value=>checked((int)value)))throw new InvalidDataException("Star RNG draw lies outside the exact source weighted interval.");
                var index=0;var cursor=draw;while(cursor>=rule.DoubleWeights[index])cursor-=checked((int)rule.DoubleWeights[index++]);
                var experience=checked(before.StarExperience+checked((ulong)baseExperience*(ulong)(index+2)/2));
                var star=before.Star;
                while(star<catalog.MaximumStar(item) && experience>=catalog.StarRule(item,star+1).MaximumExperience)
                {experience-=catalog.StarRule(item,star+1).MaximumExperience;star++;}
                after=before with{Star=star,StarExperience=experience};critical=index>0;
                if(option==3)Item(catalog.Definition(before.DefinitionId).FragmentItemId,cost);else coins[option==1?2u:3u]=cost;
                break;
            case EquipmentGrowthType.Quench:
                if(option!=0 || item.Quality<5)throw Reject(ResultCode.BadPayload,"Quench requires its real source profile and option0.");
                if(before.Jewel>=catalog.MaximumJewel(item))throw Reject(ResultCode.EquipmentMaxed,"The source Jewel level is at its cap.");
                if(before.Quench<5)
                {
                    var row=catalog.JewelStage(item,before.Jewel,before.Quench+1);
                    foreach(var rowCost in row.QuenchCosts)Item(rowCost.ItemId,rowCost.Quantity);
                    var hole=before.Hole+1;var tier=before.Quench;if(hole==row.HoleCount){hole=0;tier++;}
                    after=before with{Quench=tier,Hole=hole};
                }
                else
                {
                    var row=catalog.JewelStage(item,before.Jewel+1,0);
                    foreach(var rowCost in row.AdvanceCosts)Item(rowCost.ItemId,rowCost.Quantity);
                    after=before with{Jewel=before.Jewel+1,Quench=0,Hole=0};
                }
                break;
            case EquipmentGrowthType.Advance when option==0:
                if(item.Quality!=6 || before.Star<5)throw Reject(ResultCode.EquipmentFeatureLocked,"Duanjin requires red quality6 and completed star5.");
                if(before.Duanjin>=25)throw Reject(ResultCode.EquipmentMaxed,"Duanjin reached its25 source steps.");
                var advance=catalog.Duanjin(before.Duanjin+1);
                foreach(var rowCost in advance.Costs)Item(rowCost.ItemId,rowCost.Quantity);
                Item(catalog.Definition(before.DefinitionId).FragmentItemId,advance.FragmentQuantity);
                after=before with{Duanjin=before.Duanjin+1};
                if(after.Duanjin==25)after=after with{DefinitionId=catalog.Definition(before.DefinitionId).GoldDefinitionId};
                break;
            case EquipmentGrowthType.GodQuench:
                if(option!=0 || item.Quality!=7)throw Reject(ResultCode.EquipmentFeatureLocked,"God quench requires a gold quality7 body and option0.");
                if(before.God>=50)throw Reject(ResultCode.EquipmentMaxed,"God quench reached its50 source steps.");
                foreach(var rowCost in catalog.GodQuench(before.God+1).Costs)Item(rowCost.ItemId,rowCost.Quantity);
                after=before with{God=before.God+1};
                if(after.God==50)after=after with{DefinitionId=catalog.Definition(before.DefinitionId).GoldDefinitionId};
                break;
            case EquipmentGrowthType.Advance when option==7:
                if(item.Quality!=8)throw Reject(ResultCode.EquipmentFeatureLocked,"Independent rainbow advance requires quality8 and option7.");
                if(before.Advance>=20)throw Reject(ResultCode.EquipmentMaxed,"Rainbow advance reached the approved20-stage cap.");
                var costs=catalog.RainbowLevel(before.Advance+1).GetProperty("costs");
                Item(catalog.Definition(before.DefinitionId).FragmentItemId,costs.GetProperty("fragment").GetUInt64());
                foreach(var id in new uint[]{40011,40330,40385,40712})Item(id,costs.GetProperty(id.ToString(System.Globalization.CultureInfo.InvariantCulture)).GetUInt64());
                coins[2]=costs.GetProperty("soulCoins").GetUInt64();after=before with{Advance=before.Advance+1};
                break;
            default:throw Reject(ResultCode.BadPayload,"Unsupported exact late-equipment action/option.");
        }
        if(coins.Count+items.Count==0)throw new InvalidDataException("A published paid late-equipment recipe has no actual cost.");
        return new(after,coins,items,critical);
    }
    private static CommandRejectedException Reject(ResultCode code,string message)=>new(code,message);
}
