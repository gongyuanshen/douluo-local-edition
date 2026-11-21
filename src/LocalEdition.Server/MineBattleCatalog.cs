using System.Text.Json;
using DLHH.Protocol.Formation.V1;
namespace LocalEdition.Server;

// Builds only the approved original six-member formations. No level scaling or substitute fusion actor.
public sealed class MineBattleCatalog
{
 private readonly IReadOnlyDictionary<uint,BattleCombatant[]> _formations;
 public MineBattleCatalog(MineCatalog catalog)
 {
  _formations=catalog.Formations.Values.ToDictionary(row=>row.Id,row=>row.MonsterIds.Select((id,index)=>
  {
   var monster=catalog.Monsters[id];var s=monster.SourceRow;var ids=monster.SkillIds;var position=checked((uint)index+7);
   var physical=U(s,"occupation") switch{1 or 3=>true,2 or 4=>false,_=>throw new InvalidDataException($"Mine monster{id} has an unapproved source occupation.")};
   if(U(s,"maxanger")!=1000)throw new InvalidDataException($"Mine monster{id} has a changed source anger cap.");
   var hero=new HeroSummary{HeroInstanceId=position,HeroDefinitionId=id,Level=1,DestinyLevel=1,
    Health=s.GetProperty("maxhp").GetUInt64(),Attack=s.GetProperty("atk").GetUInt64(),PhysicalDefense=s.GetProperty("def").GetUInt64(),MagicDefense=s.GetProperty("mdef").GetUInt64(),
    DodgePartsPerMillion=Ppm(s,"dodge"),CriticalChancePartsPerMillion=Ppm(s,"crichance"),AntiCriticalChancePartsPerMillion=Ppm(s,"anticrichance"),DamageAddPartsPerMillion=Ppm(s,"damadd"),DamageReducePartsPerMillion=Ppm(s,"hurtsub"),AdvancedAttributesConfirmed=true};
   var skills=new BattlePartnerSkillSet(id,U(s,"faction"),physical,monster.FusionPartnerIds,catalog.Skills[ids[0]],catalog.Skills[ids[1]],ids.Count>=3?catalog.Skills[ids[2]]:null)
    {SuperCombined=ids.Count==4?catalog.Skills[ids[3]]:null};
   return new BattleCombatant(hero,position,U(s,"faction"),U(s,"modelID"),U(s,"color"),physical,skills,s.GetProperty("anger").GetInt32(),0,new(1000,4,2),
    checked((long)((s.GetProperty("hit").GetDecimal()-1m)*1_000_000m)),monster.FusionIdentityId)
    {SuperCombinedActivation=monster.SuperCombinedEnabled?BattleSuperCombinedActivation.Enabled:BattleSuperCombinedActivation.NotApplicable};
  }).ToArray());
 }
 public IReadOnlyList<BattleCombatant> Enemies(uint formationId)=>_formations[formationId].Select(actor=>actor with{Hero=actor.Hero.Clone()}).ToArray();
 private static uint U(JsonElement row,string name)=>row.GetProperty(name).GetUInt32();
 private static uint Ppm(JsonElement row,string name)=>checked((uint)(row.GetProperty(name).GetDecimal()*1_000_000m));
}
