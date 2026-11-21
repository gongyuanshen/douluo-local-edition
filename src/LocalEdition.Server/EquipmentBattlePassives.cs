namespace LocalEdition.Server;

public enum EquipmentPassiveKind { PhysicalImmunity=13,MagicImmunity=113,OnHitHeal = 16, DoubleDamage = 17, PhysicalReflect = 18, MagicReflect = 19,Lethal=26,HealingBonus=27 }
public sealed record EquipmentBattlePassive(uint SkillId, EquipmentPassiveKind Kind, int ChancePercent, int MagnitudePercent);

public static class EquipmentBattlePassives
{
    public const string RuleVersion = "personal-equipment-direct-hit-v1";

    // Exact skill.lua -> skillresult.lua chains, independently recorded in research/equipment/source-rules-audit.json.
    public static EquipmentBattlePassive Resolve(uint skillId) => skillId switch
    {
        8001 => new(skillId, EquipmentPassiveKind.DoubleDamage, 2, 200),
        8002 => new(skillId, EquipmentPassiveKind.DoubleDamage, 5, 200),
        8003 => new(skillId, EquipmentPassiveKind.DoubleDamage, 10, 200),
        8004 => new(skillId, EquipmentPassiveKind.DoubleDamage, 15, 200),
        8101 => new(skillId, EquipmentPassiveKind.OnHitHeal, 30, 2),
        8102 => new(skillId, EquipmentPassiveKind.OnHitHeal, 30, 5),
        8103 => new(skillId, EquipmentPassiveKind.OnHitHeal, 30, 10),
        8104 => new(skillId, EquipmentPassiveKind.OnHitHeal, 30, 15),
        8105 => new(skillId, EquipmentPassiveKind.OnHitHeal, 30, 20),
        8201 => new(skillId, EquipmentPassiveKind.PhysicalReflect, 50, 5),
        8202 => new(skillId, EquipmentPassiveKind.PhysicalReflect, 50, 10),
        8203 => new(skillId, EquipmentPassiveKind.PhysicalReflect, 50, 20),
        8204 => new(skillId, EquipmentPassiveKind.PhysicalReflect, 50, 30),
        8205 => new(skillId, EquipmentPassiveKind.PhysicalReflect, 50, 40),
        8301 => new(skillId, EquipmentPassiveKind.MagicReflect, 50, 5),
        8302 => new(skillId, EquipmentPassiveKind.MagicReflect, 50, 10),
        8303 => new(skillId, EquipmentPassiveKind.MagicReflect, 50, 20),
        8304 => new(skillId, EquipmentPassiveKind.MagicReflect, 50, 30),
        >=9001 and <=9005=>new(skillId,EquipmentPassiveKind.Lethal,checked((int)(skillId-9000)),0),
        >=9101 and <=9105=>new(skillId,EquipmentPassiveKind.PhysicalImmunity,checked((int)(skillId-9100)*2),0),
        >=9201 and <=9205=>new(skillId,EquipmentPassiveKind.MagicImmunity,checked((int)(skillId-9200)*2),0),
        >=9301 and <=9305=>new(skillId,EquipmentPassiveKind.HealingBonus,100,checked((int)(skillId-9300)*10)),
        _ => throw new InvalidDataException($"Equipment passive skill {skillId} has no verified source rule.")
    };
}
