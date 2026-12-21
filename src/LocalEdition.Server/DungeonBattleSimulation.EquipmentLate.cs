using DLHH.Protocol.Battle.V1;

namespace LocalEdition.Server;

public static partial class DungeonBattleSimulation
{
    internal static bool HasLateEquipment(BattleCombatant actor)=>actor.EquipmentResonance is not null || actor.EquipmentPassiveSkillIds.Any(id=>id is >=9001 and <=9305);
    internal static void ValidateLateSnapshot(DungeonBattleActorSnapshot actor)
    {
        if (actor.NightMarketBuffs is { } buffs) NightMarketBuffEffects.Validate(buffs);
        var late=actor.EquipmentResonance is not null || actor.EquipmentPassiveSkillIds?.Any(id=>id is >=9001 and <=9305)==true;
        if(late && (actor.EquipmentLateRuleVersion!=EquipmentCatalog.LateVersion || actor.EquipmentLateSourceSha256!=EquipmentCatalog.LateManifestSha256) ||
            !late && (actor.EquipmentLateRuleVersion is not null || actor.EquipmentLateSourceSha256 is not null))
            throw new InvalidDataException("Frozen late-equipment battle input has absent or contradictory approved-source provenance.");
    }
    private sealed partial class Engine
    {
        private bool _processingRainbowUltimate;
        private static uint RainbowSkill(Fighter actor)=>checked(620000u+actor.Input.EquipmentResonance!.Level);
        private static bool Below(Fighter actor,int threshold)=>
            (UInt128)actor.Hp*1_000_000u<(UInt128)actor.Hero.Health*checked((uint)threshold);
        private void RainbowOpen()
        {
            foreach(var actor in _actors.Where(row=>row.Input.EquipmentResonance is not null))
                if(actor.Input.EquipmentResonance!.OpeningDispelAll)
                {
                    var removed=actor.Statuses.Where(row=>Negative(row.Effect)).ToArray();
                    foreach(var status in removed)Remove(actor,status);
                    Audit(actor,actor,RainbowSkill(actor),"RainbowOpeningDispel",removed.Length,removed.Length,actor.Hp,actor.Anger,0);
                }
        }
        private bool RainbowControlImmune(Fighter source,Fighter target,uint skill,BattleSkillEffect effect)
        {
            if(effect.Kind is not (BattleSkillEffectKind.Stun or BattleSkillEffectKind.Freeze) || target.RainbowControlImmunity==0)return false;
            target.RainbowControlImmunity--;
            Impact(source,target,EffectType(effect),0,false,false,true,false);
            Audit(source,target,RainbowSkill(target),"RainbowControlImmune",0,0,target.Hp,target.Anger,0);return true;
        }
        private void RainbowPrimary(Fighter source,Fighter target,ulong loss,bool ordinary)
        {
            var resonance=source.Input.EquipmentResonance;if(resonance is null)return;
            if(source.Hp>0 && loss>0)
                Heal(source,source,RainbowSkill(source),BattleSkillEffectKind.Lifesteal,Whole(loss*(decimal)resonance.LifeStealRatePpm/1_000_000m),auditKind:"RainbowLifeSteal");
            if(ordinary && target.Hp>0 && Below(target,resonance.PressureHpThresholdRatePpm))
            {
                var before=target.Hp;var damage=Whole(before*(decimal)resonance.PressureCurrentHpDamageRatePpm/1_000_000m);
                var actual=Hurt(source,target,RainbowSkill(source),BattleSkillEffectKind.AdditionalDamage,damage,false,false,true,0,0,0);
                Audit(source,target,RainbowSkill(source),"RainbowPressure",damage,-checked((long)actual),before,target.Anger,0);
            }
        }
        private void RainbowDefenderHeal(Fighter target,ulong loss)
        {
            if(target.Input.EquipmentResonance is not { } resonance || target.Hp==0 || loss==0)return;
            Heal(target,target,RainbowSkill(target),BattleSkillEffectKind.ExtraHealing,Whole(loss*(decimal)resonance.DamageToHealingRatePpm/1_000_000m),auditKind:"RainbowDamageToHealing",effectType:BattleEffectType.OnHitHeal,reactive:true);
        }
        private void RainbowReflect(Fighter source,Fighter target,ulong loss)
        {
            if(target.Input.EquipmentResonance is not { } resonance || source.Hp==0)return;
            if(Sample(target,source,"rainbow:reflect:"+resonance.Level,1_000_000)>=resonance.ReflectTriggerRatePpm)return;
            var before=source.Hp;var damage=Whole(loss*(decimal)resonance.ReflectDamageRatePpm/1_000_000m);
            var actual=Hurt(target,source,RainbowSkill(target),source.CurrentPhysicalDamage?BattleSkillEffectKind.PhysicalReflect:BattleSkillEffectKind.MagicReflect,damage,false,false,true,0,0,0);
            Audit(target,source,RainbowSkill(target),"RainbowReflect",damage,-checked((long)actual),before,source.Anger,0);
        }
        private ulong RainbowProtect(Fighter target,ulong loss)
        {
            if(loss<target.Hp || target.Input.EquipmentResonance?.LethalProtection!=true || target.RainbowLethalUsed)return loss;
            target.RainbowLethalUsed=true;
            Audit(target,target,RainbowSkill(target),"RainbowLethalProtection",loss,0,target.Hp,target.Anger,0);
            return target.Hp-1;
        }
        private void RainbowRevive(Fighter target)
        {
            var resonance=target.Input.EquipmentResonance;
            if(target.Hp!=0 || resonance is null || resonance.ResurrectionHpRatePpm==0 || target.RainbowResurrectionUsed)return;
            target.RainbowResurrectionUsed=true;
            target.Hp=checked((ulong)(((UInt128)target.Hero.Health*checked((uint)resonance.ResurrectionHpRatePpm)+999_999u)/1_000_000u));
            if(resonance.ResurrectionUltimateReady)TurnAnger(target,Math.Max(target.Anger,target.Input.RageProfile.UltimateCost)-target.Anger);
            target.RainbowPendingUltimate=resonance.ResurrectionImmediateUltimate && !_processingRainbowUltimate;
            _script.Events.Add(new BattleEvent{ActorRevived=new BattleActorRevived{ActorId=target.Position,CurrentHp=target.Hp,CurrentAnger=checked((uint)target.Anger)}});
            Audit(target,target,RainbowSkill(target),"RainbowResurrection",target.Hp,checked((long)target.Hp),0,target.Anger,0);
        }
        private void CompleteRainbowAction(Fighter source,bool ultimate,Dictionary<uint,ulong> primary)
        {
            if(source.Input.EquipmentResonance is not { } resonance)return;
            if(source.RainbowBonusActions>0)source.RainbowBonusActions--;
            if(!ultimate)return;
            source.RainbowBonusActions=resonance.UltimateDamageBonusActions;
            if(source.RainbowFirstUltimate)return;
            source.RainbowFirstUltimate=true;
            if(resonance.UltimateEchoRatePpm==0)return;
            foreach(var target in _actors.Where(target=>primary.ContainsKey(target.Position) && target.Hp>0))
            {
                var before=target.Hp;var damage=Whole(primary[target.Position]*(decimal)resonance.UltimateEchoRatePpm/1_000_000m);
                var loss=Hurt(source,target,RainbowSkill(source),BattleSkillEffectKind.AdditionalDamage,damage,false,false,true,0,0,0);
                Audit(source,target,RainbowSkill(source),"RainbowUltimateEcho",damage,-checked((long)loss),before,target.Anger,0);
                if(target.Hp==0 || resonance.ExecuteNonBossOnly && target.Input.Boss || !Below(target,resonance.ExecuteHpThresholdRatePpm))continue;
                var remaining=target.Hp;
                Impact(source,target,BattleEffectType.Lethal,-checked((long)remaining),false,false,false,true);
                _impacts.Add(new(_round,_actionId,source.Position,target.Position,RainbowSkill(source),0,0,0,remaining,remaining,remaining,0){Wave=AuditWave});
                Audit(source,target,RainbowSkill(source),"RainbowExecute",remaining,-checked((long)remaining),remaining,target.Anger,0);Died(target);
            }
        }
        private void FlushRainbowUltimates()
        {
            if(_processingRainbowUltimate)return;
            var queued=_actors.Where(row=>row.RainbowPendingUltimate && row.Hp>0).ToArray();
            _processingRainbowUltimate=true;
            foreach(var actor in queued)
            {
                actor.RainbowPendingUltimate=false;
                Audit(actor,actor,RainbowSkill(actor),"RainbowFreeUltimate",0,0,actor.Hp,actor.Anger,0);
                Act(actor,true,true);
            }
            _processingRainbowUltimate=false;
        }
        private bool EquipmentDamageImmune(Fighter source,Fighter target,uint skill)
        {
            var kind=source.CurrentPhysicalDamage?EquipmentPassiveKind.PhysicalImmunity:EquipmentPassiveKind.MagicImmunity;
            foreach(var passive in target.EquipmentPassives.Where(row=>row.Kind==kind))
                if(PassiveRoll(target,source,passive))
                {
                    Impact(source,target,source.CurrentPhysicalDamage?BattleEffectType.PhysicalImmune:BattleEffectType.MagicImmune,0,false,false,true,false);
                    Audit(source,target,passive.SkillId,"EquipmentDamageImmune",0,0,target.Hp,target.Anger,0);
                    return true;
                }
            return false;
        }
        private EquipmentBattlePassive? EquipmentLethal(Fighter source,Fighter target)
        {
            foreach(var passive in source.EquipmentPassives.Where(row=>row.Kind==EquipmentPassiveKind.Lethal))
                if(PassiveRoll(source,target,passive))
                {
                    if(!target.Input.EffectImmunities.Contains(BattleEffectType.Lethal))return passive;
                    Audit(source,target,passive.SkillId,"EquipmentLethalImmune",0,0,target.Hp,target.Anger,0);
                }
            return null;
        }
        private static ulong BeltHealing(Fighter target,ulong healing)=>Whole(healing*(1m+
            target.EquipmentPassives.Where(row=>row.Kind==EquipmentPassiveKind.HealingBonus).Sum(row=>row.MagnitudePercent)/100m));
    }
}
