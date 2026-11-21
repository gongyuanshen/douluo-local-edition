using System.Globalization;
using DLHH.Protocol.Formation.V1;

namespace LocalEdition.Server;

public sealed class SoulCoreEnemies(SoulCoreCatalog catalog)
{
    public IReadOnlyList<BattleCombatant> Actors(uint formationId)=>catalog.ChallengeFormations[formationId].Slots.Select((id,index)=>
    {
        var row=catalog.MonsterDefinitions[id];
        uint U(string key)=>row.GetProperty(key).GetUInt32();
        ulong Amount(string key)=>row.GetProperty(key).GetUInt64();
        long Scale(string key,decimal offset=0)
        {
            var amount=(row.GetProperty(key).GetDecimal()-offset)*1000000m;
            if(amount!=decimal.Truncate(amount))throw new InvalidDataException("SoulCore monster source attribute cannot be exactly represented: "+id+"/"+key);
            return checked((long)amount);
        }
        var ids=row.GetProperty("skilllist").EnumerateObject().OrderBy(x=>uint.Parse(x.Name,CultureInfo.InvariantCulture)).Select(x=>x.Value.GetUInt32()).ToArray();
        var physical=U("occupation") is 1 or 3;
        var skills=new BattlePartnerSkillSet(id,U("faction"),physical,[],catalog.SkillDefinitions[ids[0]],catalog.SkillDefinitions[ids[1]],null);
        var hero=new HeroSummary{HeroInstanceId=checked((ulong)index+7),HeroDefinitionId=id,Level=1,DestinyLevel=1,
            Health=Amount("maxhp"),Attack=Amount("atk"),PhysicalDefense=Amount("def"),MagicDefense=Amount("mdef"),
            DodgePartsPerMillion=checked((uint)Scale("dodge")),CriticalChancePartsPerMillion=checked((uint)Scale("crichance")),
            AntiCriticalChancePartsPerMillion=checked((uint)Scale("anticrichance")),DamageAddPartsPerMillion=checked((uint)Scale("damadd")),
            DamageReducePartsPerMillion=checked((uint)Scale("hurtsub")),AdvancedAttributesConfirmed=true};
        // Source all156: normal first effect100/param1=2; ultimate101/param1=4. Player configuration remains+1.
        return new BattleCombatant(hero,checked((uint)index+7),U("faction"),U("modelID"),U("color"),physical,skills,
            checked((int)U("anger")),0,new(checked((int)U("maxanger")),4,2),Scale("hit",1),U("bothmark"),U("isboss")==1)
            {SuperCombinedActivation=BattleSuperCombinedActivation.NotApplicable};
    }).ToArray();
}
