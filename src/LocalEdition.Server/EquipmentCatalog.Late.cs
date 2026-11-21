using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Equipment.V1;

namespace LocalEdition.Server;

public sealed record EquipmentResonance(uint Level,int AttributeBonusRatePpm,int LifeStealRatePpm,
    int UltimateDamageBonusRatePpm,int UltimateDamageBonusActions,int ReflectTriggerRatePpm,int ReflectDamageRatePpm,
    int PressureHpThresholdRatePpm,int PressureCurrentHpDamageRatePpm,int DamageToHealingRatePpm,int OpeningAnger,
    bool OpeningDispelAll,int OpeningControlImmunityCount,bool LethalProtection,int UltimateEchoRatePpm,
    int ExecuteHpThresholdRatePpm,bool ExecuteNonBossOnly,int ResurrectionHpRatePpm,bool ResurrectionUltimateReady,
    bool ResurrectionImmediateUltimate)
{
    // Exact four approved rows, expressed as whole parts-per-million; no arbitrary configured resonance is accepted.
    internal static EquipmentResonance Expected(uint level)
    {
        if(level is not (5 or 10 or 15 or 20))throw new InvalidDataException("Unknown approved rainbow resonance level.");
        var tier=checked((int)level/5);var final=tier==4;
        return new(level,tier*100000,tier*20000,tier*50000,tier<3?1:2,tier*20000,tier*100000,
            150000+tier*50000,tier*10000,tier*20000,tier switch{1=>0,2=>1,3=>2,4=>4,_=>throw new InvalidDataException()},
            tier>=3,tier>=3?1:0,tier==3,final?250000:0,final?50000:0,final,final?250000:0,final,final);
    }
}

public sealed partial class EquipmentCatalog
{
    public const string LateVersion="approved-late-equipment-v2";
    public const string LateManifestSha256="5C75B47DC9BEB3C3EFBD1ECC59F253911EF15273CAE501CE43D63A4CF7D05217";
    private Dictionary<(uint,uint),EquipmentStarRuleDefinition> _star=[];
    private Dictionary<(uint,uint,uint,uint),EquipmentJewelStageDefinition> _jewel=[];
    private Dictionary<uint,EquipmentAdvanceLevelDefinition> _advance=[];
    private Dictionary<uint,EquipmentGodQuenchLevelDefinition> _god=[];
    private JsonElement _rainbow;
    private JsonElement _supply;
    private EquipmentResonance[] _resonances=[];
    private void InitializeLate(ClientGameCatalog game,byte[] bytes,byte[] policy)
    {
        if(Convert.ToHexString(SHA256.HashData(bytes))!=LateManifestSha256)throw new InvalidDataException("Approved late-equipment manifest changed.");
        using var manifest=JsonDocument.Parse(bytes);
        if(!Convert.ToHexString(SHA256.HashData(policy)).Equals(manifest.RootElement.GetProperty("outputs").GetProperty("Policy.json").GetString(),StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Approved late-equipment policy changed.");
        using var document=JsonDocument.Parse(policy);
        _rainbow=document.RootElement.GetProperty("rainbow").Clone();
        _supply=document.RootElement.GetProperty("normalSupply").Clone();
        _resonances=_rainbow.GetProperty("resonances").EnumerateArray().Select(row=>JsonSerializer.Deserialize<EquipmentResonance>(row.GetRawText(),new JsonSerializerOptions{PropertyNameCaseInsensitive=true})!).ToArray();
        if(_resonances.Length!=4 || !_resonances.Select(row=>row.Level).SequenceEqual(new uint[]{5,10,15,20}) ||
            _resonances.Any(row=>row!=EquipmentResonance.Expected(row.Level)))throw new InvalidDataException("Approved rainbow resonance rows differ from their exact nineteen-parameter contract.");
        _star=game.EquipmentStarRules.ToDictionary(row=>(row.EquipmentDefinitionId,row.Star));
        _jewel=game.EquipmentJewelStages.ToDictionary(row=>((uint)row.Slot,row.Quality,row.Level,row.QuenchLevel));
        _advance=game.EquipmentAdvanceLevels.ToDictionary(row=>row.Level);
        _god=game.EquipmentGodQuenchLevels.ToDictionary(row=>row.Level);
    }
    public uint StarSourceId(EquipmentInstance item)=>item.Quality==8?Definition(item.EquipmentDefinitionId).RedDefinitionId:item.EquipmentDefinitionId;
    public uint MaximumStar(EquipmentInstance item)=>_star.TryGetValue((StarSourceId(item),1),out var row)?row.MaximumStar:0;
    public EquipmentStarRuleDefinition StarRule(EquipmentInstance item,uint next)=>_star[(StarSourceId(item),next)];
    public EquipmentJewelStageDefinition JewelStage(EquipmentInstance item,uint level,uint tier)=>_jewel[((uint)item.Slot,item.Quality==8?7:item.Quality,level,tier)];
    public uint MaximumJewel(EquipmentInstance item)=>item.Quality>=7?15u:10u;
    public EquipmentAdvanceLevelDefinition Duanjin(uint next)=>_advance[next];
    public EquipmentGodQuenchLevelDefinition GodQuench(uint next)=>_god[next];
    public JsonElement RainbowLevel(uint next)=>_rainbow.GetProperty("levels")[checked((int)next-1)];
    public DLHH.Protocol.Shop.V1.ShopRuntimeOffer GodQuenchSupply()
    {
        var row=_supply;
        return new(){OfferId=row.GetProperty("offerId").GetUInt32(),Enabled=true,
            ShopKey=row.GetProperty("shopKey").GetString()!,OriginalShopType=row.GetProperty("originalShopType").GetUInt32(),
            Tab=row.GetProperty("tab").GetUInt32(),MinimumPlayerLevel=row.GetProperty("minimumPlayerLevel").GetUInt32(),
            Reward=new(){RewardType=4,DefinitionId=row.GetProperty("rewardItemId").GetUInt32(),Quantity=row.GetProperty("rewardQuantity").GetUInt64()},
            Costs={new ShopCostDefinition{RewardType=row.GetProperty("currencyId").GetUInt32(),Quantity=row.GetProperty("unitPrice").GetUInt64()}}};
    }
    public IReadOnlyList<uint> GrowthMaterialIds=>RefineMaterials.Select(row=>row.ItemId)
        .Concat(_jewel.Values.SelectMany(row=>row.QuenchCosts.Concat(row.AdvanceCosts)).Select(row=>row.ItemId))
        .Concat(_advance.Values.SelectMany(row=>row.Costs).Select(row=>row.ItemId))
        .Concat(_god.Values.SelectMany(row=>row.Costs).Select(row=>row.ItemId))
        .Concat(Definitions.Select(row=>row.FragmentItemId).Where(id=>id!=0)).Distinct().Order().ToArray();
    public EquipmentResonance? Resonance(IEnumerable<EquipmentInstance> worn)
    {
        var items=worn.ToArray();
        if(items.Length!=4 || items.Any(item=>item.Quality!=8))return null;
        var minimum=items.Min(item=>item.AdvanceLevel);
        return _resonances.LastOrDefault(row=>row.Level<=minimum);
    }
    private void ValidateLate(EquipmentInstance item)
    {
        var maximum=MaximumStar(item);
        if(item.StarLevel>maximum || item.StarLevel==0 && maximum==0 && item.StarExperience!=0 ||
            item.StarLevel<maximum && item.StarExperience>=StarRule(item,item.StarLevel+1).MaximumExperience ||
            item.StarLucky!=0 || item.StarPityDay!=0 || item.StarSuccessBonus!=0 || item.JewelExperience!=0 ||
            item.AdvanceLevel>20 || item.AdvanceLevel!=0 && item.Quality!=8 || item.DuanjinLevel>25 ||
            item.DuanjinLevel!=0 && item.Quality<6 || item.DuanjinLevel==25 && item.Quality==6 ||
            item.Quality>=7 && item.DuanjinLevel!=0 && item.DuanjinLevel!=25 ||
            item.GodQuenchLevel>50 || item.GodQuenchLevel!=0 && item.Quality<7 || item.GodQuenchLevel==50 && item.Quality!=8)
            throw new InvalidDataException($"Equipment {item.EquipmentInstanceId} has a late cursor outside its exact source profile.");
        if(item.Quality==8 && item.GodQuenchLevel!=0 && item.GodQuenchLevel!=50)
            throw new InvalidDataException("Rainbow equipment retains only a fully completed real God50 lineage or an uninvested direct body.");
        if(item.Quality<5)
        {
            if(item.JewelLevel!=0 || item.QuenchLevel!=0 || item.QuenchCount!=0)throw new InvalidDataException("A source-ineligible equipment has Jewel cultivation.");
            return;
        }
        if(item.JewelLevel>MaximumJewel(item) || item.QuenchLevel>5 ||
            item.QuenchCount>=JewelStage(item,item.JewelLevel,0).HoleCount || item.QuenchLevel==5 && item.QuenchCount!=0 ||
            item.JewelLevel==MaximumJewel(item) && (item.QuenchLevel!=0 || item.QuenchCount!=0))
            throw new InvalidDataException($"Equipment {item.EquipmentInstanceId} has invalid Jewel level/tier/hole state.");
    }
    private void AddLateAttributes(Dictionary<string,decimal> result,EquipmentInstance item)
    {
        for(uint level=1;level<=item.StarLevel;level++)
        {
            var rule=StarRule(item,level);Add(result,[rule.PrimaryPerExperience],rule.MaximumExperience);Add(result,[rule.ExtraAttribute]);
        }
        if(item.StarLevel<MaximumStar(item))Add(result,[StarRule(item,item.StarLevel+1).PrimaryPerExperience],item.StarExperience);
        if(item.Quality>=5)
        {
            Add(result,JewelStage(item,item.JewelLevel,0).Attributes);
            for(uint level=1;level<=item.JewelLevel;level++)Add(result,JewelStage(item,level,0).ExtraAttributes);
            var holes=JewelStage(item,item.JewelLevel,0).HoleCount;
            for(uint tier=1;tier<=item.QuenchLevel;tier++)Add(result,JewelStage(item,item.JewelLevel,tier).Attributes,holes);
            if(item.QuenchCount>0)Add(result,JewelStage(item,item.JewelLevel,item.QuenchLevel+1).Attributes,item.QuenchCount);
        }
        Add(result,Definition(item.EquipmentDefinitionId).AdvancePerLevel,item.DuanjinLevel);
        for(uint level=5;level<=item.DuanjinLevel;level+=5)Add(result,_skills[DuanjinSkill(item,Duanjin(level))].Attributes);
        for(uint level=1;level<=item.GodQuenchLevel;level++)
        {
            var row=GodQuench(level);
            Add(result,item.Slot switch{EquipmentSlot.Weapon=>row.WeaponAttributes,EquipmentSlot.Armor=>row.ArmorAttributes,EquipmentSlot.Helmet=>row.HelmetAttributes,EquipmentSlot.Belt=>row.BeltAttributes,_=>throw new InvalidDataException("Unknown source equipment slot.")});
        }
        foreach(var attribute in RainbowAttributes(item))result[attribute.Key]=result.GetValueOrDefault(attribute.Key)+attribute.Value;
    }
    private static uint DuanjinSkill(EquipmentInstance item,EquipmentAdvanceLevelDefinition row)=>item.Slot switch{EquipmentSlot.Weapon=>row.WeaponSkillId,EquipmentSlot.Armor=>row.ArmorSkillId,EquipmentSlot.Helmet=>row.HelmetSkillId,EquipmentSlot.Belt=>row.BeltSkillId,_=>throw new InvalidDataException("Unknown Duanjin slot.")};
    private IEnumerable<uint> DuanjinPassive(EquipmentInstance item)=>item.DuanjinLevel<5?[]:[_skills[DuanjinSkill(item,Duanjin(item.DuanjinLevel/5*5))].PassiveSkillId];
    private IReadOnlyDictionary<string,decimal> RainbowAttributes(EquipmentInstance item)
    {
        var result=new Dictionary<string,decimal>();
        var (source,key)=item.Slot switch{EquipmentSlot.Weapon=>("weapon","atk"),EquipmentSlot.Armor=>("body","def"),EquipmentSlot.Helmet=>("head","mdef"),EquipmentSlot.Belt=>("gridle","maxhp"),_=>throw new InvalidDataException("Unknown rainbow slot.")};
        for(uint level=1;level<=item.AdvanceLevel;level++)result[key]=result.GetValueOrDefault(key)+RainbowLevel(level).GetProperty("incrementalAttributes").GetProperty(source).GetUInt64();
        return result;
    }
}
