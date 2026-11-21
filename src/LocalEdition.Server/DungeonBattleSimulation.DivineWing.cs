using DLHH.Protocol.Battle.V1;

namespace LocalEdition.Server;

public static partial class DungeonBattleSimulation
{
    private sealed partial class Engine
    {
        private bool DivineWingRoll(Fighter owner, Fighter other, uint skill, int chanceBasisPoints) =>
            Sample(owner, other, $"divine-wing:{owner.Input.DivineWing!.InstanceId}:{skill}", 10000) < chanceBasisPoints;

        private bool DivineWingDamageImmune(Fighter source, Fighter target)
        {
            var passive = source.CurrentPhysicalDamage ? 9105u : 9205u;
            if (!target.DivineWingPassives.Contains(passive) || !DivineWingRoll(target, source, passive, 1000)) return false;
            Impact(source, target, source.CurrentPhysicalDamage ? BattleEffectType.PhysicalImmune : BattleEffectType.MagicImmune,
                0, false, false, true, false);
            Audit(source, target, passive, "DivineWingDamageImmune", 0, 0, target.Hp, target.Anger, 0);
            return true;
        }

        private decimal DivineWingDefense(Fighter source, Fighter target, decimal defense)
        {
            if (!source.DivineWingPassives.Contains(8406u) || !DivineWingRoll(source, target, 8406, 3000)) return defense;
            var ignored = defense * 0.40m;
            Audit(source, target, 8406, "DivineWingDefenseIgnore", ignored, 0, target.Hp, target.Anger, 0);
            return defense - ignored;
        }

        private void DivineWingLifeSteal(Fighter source, Fighter target, ulong loss)
        {
            if (source.Hp == 0 || !source.DivineWingPassives.Contains(8705u) || !DivineWingRoll(source, target, 8705, 1500)) return;
            Heal(source, source, 8705, BattleSkillEffectKind.Lifesteal, Whole(loss * 0.12m), auditKind: "DivineWingLifeSteal");
        }
    }
}
