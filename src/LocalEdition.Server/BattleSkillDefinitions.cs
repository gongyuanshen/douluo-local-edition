namespace LocalEdition.Server;

public enum BattleTargetKind
{
    EnemiesSingle, EnemiesFront, EnemiesBack, EnemiesBackSingle, EnemiesColumn, EnemiesAll,
    EnemiesRandom, EnemiesAdjacent, EnemiesMainAndRandom, EnemiesLowest,
    AlliesLowest, AlliesAll, AlliesRandom, Self, MainTargets, MainTargetsOrNext,
    AlliesLowestCurrentHp, EnemiesHighestCurrentHp
}

public sealed record BattleTargetSpec(BattleTargetKind Kind, int Count);

public enum BattleSkillEffectKind
{
    Damage, Heal, ExtraHealing, AdditionalDamage, RepeatDamage, Stun, Burn, Poison, Freeze,
    HealOverTime, Property, Invincible, Immunity, DispelBuffs, ClearDebuffs, ClearDamageOverTime,
    Anger, Lifesteal, PhysicalReflect, MagicReflect, FixedDamage, Lethal, HiddenWeaponDamage
}

public enum BattleSkillAttribute { None, Attack, Defense, DamageAdd, DamageReduce, Hit, Critical, AntiCritical, Dodge, PhysicalDefense, MagicDefense }
public enum BattleEffectBasis { None, SourceAttack, PrimaryHealing, PreviousTheoreticalDamage, ActualHpLoss }
public enum BattleDurationSource { None, SourceExplicit, ApprovedOneOpportunity }

// Every number is explicit in the compiled entry. Zero means inapplicable to this
// effect kind, never an engine fallback for a missing source parameter.
public sealed record BattleSkillEffect(
    BattleSkillEffectKind Kind, BattleTargetSpec Target, int TargetGroup,
    int Percent, long Flat, int ChancePercent, int Duration, BattleDurationSource DurationSource,
    BattleSkillAttribute Attribute, int AttributePercent, int AngerDelta, int HealthThresholdPercent,
    BattleEffectBasis Basis, bool RequiresHit, bool Undispellable, string SourceClause);

public sealed record BattleSkillDefinition(
    uint Id, uint Tier, string Name, string SourceDescription, string RuleVersion, string DescriptionPolicy,
    BattleTargetSpec PrimaryTarget, IReadOnlyList<BattleSkillEffect> Effects,
    int HitBonusPercent, int CriticalBonusPercent, bool GuaranteedHit, bool GuaranteedCritical,
    int SourceHealingCriticalBonusPercent, IReadOnlyList<string> LocalDecisions);

public sealed record BattlePartnerSkillSet(
    uint DefinitionId, uint Faction, bool PhysicalDamage, IReadOnlyList<uint> FusionPartnerIds,
    BattleSkillDefinition Normal, BattleSkillDefinition Ultimate, BattleSkillDefinition? Combined)
{
    public BattleSkillDefinition? SuperCombined { get; init; }
}

public sealed record BattlePartnerAppearance(uint ModelId, uint DisplayQuality);
