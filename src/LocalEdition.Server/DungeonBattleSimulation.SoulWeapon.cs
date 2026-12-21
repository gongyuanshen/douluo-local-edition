using DLHH.Protocol.Battle.V1;

namespace LocalEdition.Server;

public static partial class DungeonBattleSimulation
{
    private sealed partial class Engine
    {
        private bool SoulWeaponRoll(Fighter owner,Fighter? other,SoulWeaponBattleSkill skill)=>
            Sample(owner,other,$"soul-weapon:{owner.Input.SoulWeapon!.InstanceId}:{skill.SkillId}",10000)<skill.ChanceBasisPoints;

        private decimal SoulWeaponDefense(Fighter source,Fighter target,decimal defense)
        {
            if(source.Input.SoulWeapon?.Skill is not { Kind:SoulWeaponPassiveKind.DefenseIgnore } skill || !SoulWeaponRoll(source,target,skill))return defense;
            var ignored=defense*skill.MagnitudeBasisPoints/10000m;
            Audit(source,target,skill.SkillId,"SoulWeaponDefenseIgnore",ignored,0,target.Hp,target.Anger,0);
            return defense-ignored;
        }

        private bool SoulWeaponDouble(Fighter source,Fighter target)=>
            source.Input.SoulWeapon?.Skill is { Kind:SoulWeaponPassiveKind.DoubleDamage } skill && SoulWeaponRoll(source,target,skill);

        private void SoulWeaponDefenderHeal(Fighter defender,Fighter attacker)
        {
            if(defender.Hp==0 || defender.Input.SoulWeapon?.Skill is not { Kind:SoulWeaponPassiveKind.OnHitHeal } skill || !SoulWeaponRoll(defender,attacker,skill))return;
            Heal(defender,defender,skill.SkillId,BattleSkillEffectKind.Heal,
                Whole(defender.Hero.Health*skill.MagnitudeBasisPoints/10000m),
                auditKind:"SoulWeaponOnHitHeal",effectType:BattleEffectType.OnHitHeal,reactive:true);
        }

        private void SoulWeaponAttackAnger(Fighter actor)
        {
            if(actor.Hp==0 || actor.Input.SoulWeapon?.Skill is not { Kind:SoulWeaponPassiveKind.OnAttackAnger } skill || !SoulWeaponRoll(actor,null,skill))return;
            var before=actor.Anger;
            var delta=Math.Min(actor.Input.RageProfile.MaximumAnger-before,skill.AngerDelta);
            Impact(actor,actor,BattleEffectType.IncreaseAnger,0,false,false,false,false,delta);
            Audit(actor,actor,skill.SkillId,"SoulWeaponOnAttackAnger",skill.AngerDelta,delta,actor.Hp,before,0);
        }
    }
}
