using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Formation.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record BattleRageProfile(int MaximumAnger, int UltimateCost, int NormalActionGain);
public sealed record BattleScenario(uint StageId, string RuleVersion)
{
    public uint BattleType { get; init; } = 1;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public uint? WorldBossFaction { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public uint? GuildDungeonFaction { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public uint? GuildBossDamageNumerator { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public uint? CrossQualifierPlayerCamp { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public uint? CrossQualifierEnemyCamp { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? MultiwaveRuleVersion { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? HiddenWeaponRuleVersion { get; init; }
}
public enum BattleSuperCombinedActivation { NotApplicable, Disabled, Enabled }

public sealed record BattleCombatant(HeroSummary Hero, uint Position, uint Faction, uint ModelId,
    uint DisplayQuality, bool PhysicalDamage, BattlePartnerSkillSet Skills, int InitialRage, int RoundRage,
    BattleRageProfile RageProfile, long HitBonusPartsPerMillion, uint FusionIdentityId, bool Boss = false)
{
    internal FoeInvasionBattleCatalog? FoeSource { get; init; }
    public BattleSuperCombinedActivation SuperCombinedActivation { get; init; }
    public IReadOnlyList<uint> EquipmentPassiveSkillIds { get; init; } = [];
    public EquipmentResonance? EquipmentResonance { get; init; }
    public IReadOnlyList<SoulBoneBattlePassive> SoulBonePassives { get; init; } = [];
    public ulong? InitialCurrentHp { get; init; }
    public IReadOnlyList<BattleEffectType> EffectImmunities { get; init; } = [];
    public IReadOnlyList<BattleSkillDefinition> NormalActionCycle { get; init; } = [];
    public HiddenWeaponBattleProfile? HiddenWeapon { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DivineWingBattleProfile? DivineWing { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SoulWeaponBattleProfile? SoulWeapon { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DressBattleProfile? Dress { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SoulCoreBattleBase? SoulCoreBase {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TitleActorContext? Title {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NightMarketBuffState? NightMarketBuffs {get;init;}
    internal DragonLegendFighterTitle? DragonLegendTitle { get; init; }
    internal GroupDupFighterTitle? GroupDupTitle { get; init; }
    internal bool HitBonusFromHero { get; init; }
    internal long EffectiveHitBonusPartsPerMillion => HitBonusFromHero ? Hero.HitPartsPerMillion : HitBonusPartsPerMillion;
    internal bool FusionIdentityFromHero { get; init; }
    internal uint EffectiveFusionIdentityId => FusionIdentityFromHero ? Hero.HeroDefinitionId : FusionIdentityId;

    // Existing callers explicitly retain the approved stage101/v3 actor contract.
    public BattleCombatant(HeroSummary Hero, uint Position, uint Faction, uint ModelId, uint DisplayQuality,
        bool PhysicalDamage, BattlePartnerSkillSet Skills, int InitialRage, int RoundRage, bool Boss = false)
        : this(Hero, Position, Faction, ModelId, DisplayQuality, PhysicalDamage, Skills, InitialRage, RoundRage,
            new BattleRageProfile(4, 4, 1), Hero.HitPartsPerMillion, Hero.HeroDefinitionId, Boss)
        { HitBonusFromHero = true; FusionIdentityFromHero = true; }
}
public sealed record DungeonBattleActorSnapshot(byte[] HeroSnapshot, uint Position, uint Faction, uint ModelId,
    uint DisplayQuality, bool PhysicalDamage, BattlePartnerSkillSet Skills, int InitialRage, int RoundRage, bool Boss)
{
    // Frozen v3 JSON predates these fields; replay does not reconstruct actors from it.
    public BattleRageProfile? RageProfile { get; init; }
    public long? HitBonusPartsPerMillion { get; init; }
    public uint? FusionIdentityId { get; init; }
    public BattleSuperCombinedActivation? SuperCombinedActivation { get; init; }
    public IReadOnlyList<uint>? EquipmentPassiveSkillIds { get; init; }
    public string? EquipmentPassiveRuleVersion { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public EquipmentResonance? EquipmentResonance { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? EquipmentLateRuleVersion { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? EquipmentLateSourceSha256 { get; init; }
    public IReadOnlyList<SoulBoneBattlePassive>? SoulBonePassives { get; init; }
    public string? SoulBonePassiveRuleVersion { get; init; }
    public string? SoulBonePassiveSourceSha256 { get; init; }
    public ulong? InitialCurrentHp { get; init; }
    public IReadOnlyList<BattleEffectType>? EffectImmunities { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BattleSkillDefinition>? NormalActionCycle { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public HiddenWeaponBattleProfile? HiddenWeapon { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DivineWingBattleProfile? DivineWing { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SoulWeaponBattleProfile? SoulWeapon { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DressBattleProfile? Dress { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SoulCoreBattleBase? SoulCoreBase {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TitleActorContext? Title {get;init;}
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NightMarketBuffState? NightMarketBuffs {get;init;}
}
public sealed record DungeonBattleRandomDraw(uint Round, ulong ActionId, ulong SourceActorId, ulong TargetActorId,
    string Kind, int UpperBound, int Value)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public uint Wave { get; init; }
}
public sealed record DungeonBattleTargets(uint Round, ulong ActionId, ulong SourceActorId, uint SkillId, int Group,
    IReadOnlyList<ulong> TargetActorIds)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public uint Wave { get; init; }
}
public sealed record DungeonBattleEffect(uint Round, ulong ActionId, ulong SourceActorId, ulong TargetActorId,
    uint SkillId, string Kind, decimal Theoretical, long Actual, ulong HpBefore, ulong HpAfter,
    int AngerBefore, int AngerAfter, ulong StatusInstanceId)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public uint Wave { get; init; }
}
public sealed record DungeonBattleWaveActorState(uint Position, ulong HeroInstanceId, ulong Hp, int Anger,
    int NormalActionIndex, IReadOnlyList<ulong> StatusInstanceIds)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public uint HiddenWeaponActions { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long TitleAngerRemainderPartsPerMillion {get;init;}
}
public sealed record DungeonBattleClearedStatus(uint Position, ulong StatusInstanceId, uint SourcePosition,
    uint SkillId, string Kind, int Remaining);
public sealed record DungeonBattleWaveAudit(uint Wave, uint Rounds,
    IReadOnlyList<DungeonBattleWaveActorState> StartedActors,
    IReadOnlyList<DungeonBattleWaveActorState> EndedActors,
    IReadOnlyList<DungeonBattleClearedStatus> ClearedStatuses);
public sealed record DungeonMultiwaveAudit(string RuleVersion,
    IReadOnlyList<IReadOnlyList<DungeonBattleActorSnapshot>> EnemyWaves,
    IReadOnlyList<DungeonBattleWaveAudit> Waves, uint TotalRounds, uint ActualWaves);
public sealed record DungeonBattleRun(BattleFrozenScript Script,
    IReadOnlyList<DungeonBattleDraw> Draws, IReadOnlyList<DungeonBattleImpact> Impacts,
    IReadOnlyList<DungeonBattleAttributeDraw> AttributeDraws)
{
    public IReadOnlyList<DungeonBattleActorSnapshot> Actors { get; init; } = [];
    public IReadOnlyList<DungeonBattleRandomDraw> RandomDraws { get; init; } = [];
    public IReadOnlyList<DungeonBattleTargets> Targets { get; init; } = [];
    public IReadOnlyList<DungeonBattleEffect> Effects { get; init; } = [];
    public BattleScenario? Scenario { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DungeonMultiwaveAudit? MultiwaveAudit { get; init; }
    public IReadOnlyDictionary<uint, ulong> FinalHealthByPosition { get; init; } = new Dictionary<uint, ulong>();
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<uint, uint> EnemyStunnedRoundsByPosition { get; init; } = new Dictionary<uint, uint>();
}
public sealed record DungeonBattleDraw(uint Round, ulong ActionId, ulong SourceActorId,
    ulong TargetActorId, int Value, bool Stunned)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public uint Wave { get; init; }
}
public sealed record DungeonBattleAttributeDraw(uint Round, ulong ActionId, ulong SourceActorId,
    ulong TargetActorId, string Kind, uint ChancePartsPerMillion, int Value, bool Applied)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public uint Wave { get; init; }
}
public sealed record DungeonBattleImpact(uint Round, ulong ActionId, ulong SourceActorId,
    ulong TargetActorId, uint SkillId, decimal Attack, int Percent, decimal Defense,
    ulong TheoreticalDamage, ulong HpBefore, ulong HpLoss, ulong HpAfter)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public uint Wave { get; init; }
}

public static partial class DungeonBattleSimulation
{
    public const string RuleVersion = "personal-pve-101-v3";
    public const string MultiwaveRuleVersion = "memory-multiwave-v1";

    public static IReadOnlyList<DungeonBattleActorSnapshot> CaptureActors(IReadOnlyList<BattleCombatant> actors) =>
        actors.OrderBy(actor=>actor.Position).Select(Engine.CaptureActor).ToArray();

    public static uint PositionOf(FormationSnapshot formation, ulong heroId)
    {
        var rosterSlot = checked((uint)formation.MainHeroInstanceIds.IndexOf(heroId) + 1);
        return checked((uint)formation.BattlePositions.Select((slot, index) => (slot, index))
            .Single(row => row.slot == rosterSlot).index + 1);
    }

    // Compatibility entry point: the former single-protagonist input now uses the same actor engine.
    public static DungeonBattleRun Run(ulong battleId, HeroSummary protagonist, uint position,
        Func<int> stunDraw, Func<int> attributeDraw)
    {
        ArgumentNullException.ThrowIfNull(protagonist);
        ArgumentNullException.ThrowIfNull(stunDraw);
        ArgumentNullException.ThrowIfNull(attributeDraw);
        if (position is < 1 or > 6) throw new ArgumentOutOfRangeException(nameof(position));
        if (protagonist.HeroInstanceId != 1 || !DivinitySourceCatalog.IsProtagonistDefinition(protagonist.HeroDefinitionId) ||
            protagonist.Level is < 1 or > 180 || protagonist.DestinyLevel is < 1 or > 18 ||
            protagonist.BreakthroughLevel > 1 || protagonist.Health is 0 or > long.MaxValue)
            throw new ArgumentException("Stage101 requires the supported living protagonist snapshot.", nameof(protagonist));
        var skills = StarterSkills(protagonist);
        return Run(battleId, [new(protagonist, position, 0, protagonist.HeroDefinitionId, 2,
            skills.PhysicalDamage, skills, 1, 0)], upper => upper switch
            {
                100 => stunDraw(), 1_000_000 => attributeDraw(),
                _ => throw new InvalidOperationException("The single-protagonist stage101 input must not draw random targets.")
            });
    }

    public static DungeonBattleRun Run(ulong battleId, IReadOnlyList<BattleCombatant> players, Func<int, int> draw)
    {
        if (players.Any(actor => actor.Position is < 1 or > 6 && !(actor.Position == 13 && actor.HiddenWeapon is not null)))
            throw new ArgumentException("Stage101 player positions must be 1 through 6.", nameof(players));
        return Simulate(battleId, players.Concat(new[] { Enemy(7), Enemy(8), Enemy(9) }).ToArray(), draw);
    }

    public static DungeonBattleRun Simulate(ulong battleId, IReadOnlyList<BattleCombatant> actors, Func<int, int> draw) =>
        Simulate(battleId, new BattleScenario(101, RuleVersion), actors, draw);

    public static DungeonBattleRun Simulate(ulong battleId, BattleScenario scenario,
        IReadOnlyList<BattleCombatant> actors, Func<int, int> draw)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        if (scenario.BattleType == 4 || scenario.MultiwaveRuleVersion is not null)
            throw new ArgumentException("Story dungeon requires the explicit multiwave entry point and contract.", nameof(scenario));
        ValidateInput(battleId, scenario, actors, draw);
        return new Engine(battleId, scenario, actors, draw).Run();
    }

    public static DungeonBattleRun SimulateMultiwave(ulong battleId, BattleScenario scenario,
        IReadOnlyList<BattleCombatant> players, IReadOnlyList<IReadOnlyList<BattleCombatant>> enemyWaves,
        Func<int, int> draw)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        ArgumentNullException.ThrowIfNull(enemyWaves);
        if (scenario.BattleType != 4 || scenario.MultiwaveRuleVersion != MultiwaveRuleVersion)
            throw new ArgumentException("Story dungeon requires the approved explicit multiwave rule version.", nameof(scenario));
        if (enemyWaves.Count == 0 || players.Count == 0 || players.Any(actor => actor.Position is < 1 or > 6 && !(actor.Position == 13 && actor.HiddenWeapon is not null)) ||
            enemyWaves.Any(wave => wave.Count == 0 || wave.Any(actor => actor.Position is < 7 or > 12)))
            throw new ArgumentException("Multiwave battle requires players and every complete nonempty enemy team in source order.", nameof(enemyWaves));
        foreach (var wave in enemyWaves) ValidateInput(battleId, scenario, players.Concat(wave).ToArray(), draw);
        return new Engine(battleId, scenario, players.Concat(enemyWaves[0]).ToArray(), draw, enemyWaves).Run();
    }

    private static void ValidateInput(ulong battleId, BattleScenario scenario,
        IReadOnlyList<BattleCombatant> actors, Func<int, int> draw)
    {
        ArgumentNullException.ThrowIfNull(draw);
        ArgumentNullException.ThrowIfNull(scenario);
        if (battleId == 0) throw new ArgumentOutOfRangeException(nameof(battleId));
        var foe = scenario.BattleType == FoeInvasionBattleCatalog.BattleType;
        if (foe != (scenario.RuleVersion == FoeInvasionBattleCatalog.Version) ||
            actors.Any(a => a.FoeSource is not null && (!foe || a.Position is < 7 or > 12)) ||
            foe && actors.FirstOrDefault(a => a.Position == 7)?.FoeSource?.Matches(scenario.StageId,
                actors.Where(a => a.Position is >= 7 and <= 12 or 14)) != true)
            throw new ArgumentException("External invasion requires its original foe ID, rule, and complete source formation.", nameof(scenario));
        var forbidden = scenario.BattleType is 5 or 9 or 14 && scenario.RuleVersion == ForbiddenCatalog.Version;
        var mine = scenario.BattleType == 20 && scenario.RuleVersion == MineCatalog.RuleVersion;
        var ancient = scenario.BattleType == 18 && scenario.RuleVersion == AncientRuinsCatalog.Version;
        var worldBoss = scenario.BattleType == 11 && scenario.RuleVersion == WorldBossCatalog.Version && scenario.StageId == 9000001 && scenario.WorldBossFaction is >= 1 and <= 4;
        var ruler = scenario.BattleType == 23 && scenario.RuleVersion == ArenaRulerCatalog.Version && scenario.StageId == 9000002;
        var godKing = scenario.BattleType == 26 && scenario.RuleVersion == GodKingCatalog.Version && scenario.StageId == 9000003;
        var guildDungeon = scenario.BattleType == 10 && scenario.RuleVersion == GuildDungeonService.Version && scenario.StageId is >=1 and <=90 && scenario.GuildDungeonFaction is >=1 and <=4;
        var guildBoss = scenario.BattleType == 24 && scenario.RuleVersion == GuildBossCatalog.Version && scenario.StageId is >=1 and <=3 && scenario.GuildBossDamageNumerator is 5 or 6;
        var guildWar = scenario.BattleType == 19 && scenario.RuleVersion == GuildWarCatalog.Version && scenario.StageId == GuildWarCatalog.StageId;
        var groupDup = scenario.BattleType == GroupDupBattleRules.BattleType && scenario.RuleVersion == GroupDupBattleRules.Version && scenario.StageId is >= 1 and <= 140;
        var dailyDungeon = scenario.BattleType == 3 && scenario.RuleVersion == DailyDungeonCatalog.Version && DailyDungeonCatalog.IsStage(scenario.StageId);
        var peakRoad = scenario.BattleType == PeakRoadRules.BattleType && scenario.RuleVersion == PeakRoadRules.Version && scenario.StageId == PeakRoadRules.StageId;
        var peakArena = scenario.BattleType == PeakArenaCatalog.BattleType && scenario.RuleVersion == PeakArenaCatalog.Version && scenario.StageId == PeakArenaCatalog.StageId;
        var crossQualifier = scenario.BattleType == CrossServerHegemonyCatalog.QualifierBattleType && scenario.RuleVersion == CrossServerHegemonyCatalog.Version && scenario.StageId == CrossServerHegemonyCatalog.QualifierStageId && scenario.CrossQualifierPlayerCamp is >= 1 and <= 4 && scenario.CrossQualifierEnemyCamp is >= 1 and <= 4;
        var crossArena = scenario.BattleType == CrossServerHegemonyCatalog.ArenaBattleType && scenario.RuleVersion == CrossServerHegemonyCatalog.Version && scenario.StageId == CrossServerHegemonyCatalog.ArenaStageId;
        var wonderland = scenario.BattleType == 28 &&
            (scenario.RuleVersion == WonderlandCheckpointCatalog.Version && scenario.StageId is 1 or 2 ||
             scenario.RuleVersion == WonderlandCheckpointService.ExpansionVersion && scenario.StageId is >= 1 and <= 4 ||
             scenario.RuleVersion == WonderlandCheckpointService.ContinuationVersion && scenario.StageId is >= 1 and <= 6 ||
             scenario.RuleVersion == WonderlandCheckpointService.RegionCompletionVersion && scenario.StageId is >= 1 and <= 10 ||
             scenario.RuleVersion == WonderlandCheckpointService.RegionsVersion && scenario.StageId is >= 1 and <= 40);
        if (scenario.StageId == 0 || !foe && !peakRoad && !peakArena && !crossQualifier && !crossArena && !dailyDungeon && !forbidden && !mine && !ancient && !worldBoss && !ruler && !godKing && !guildDungeon && !guildBoss && !guildWar && !groupDup && !wonderland && scenario.BattleType is not (1 or 2 or 4 or 6 or 7 or 8 or 21) || string.IsNullOrWhiteSpace(scenario.RuleVersion) ||
            scenario.BattleType != 11 && scenario.WorldBossFaction is not null || !guildDungeon && scenario.GuildDungeonFaction is not null || !guildBoss && scenario.GuildBossDamageNumerator is not null || !crossQualifier && (scenario.CrossQualifierPlayerCamp is not null || scenario.CrossQualifierEnemyCamp is not null))
            throw new ArgumentException("Battle scenario requires an explicit stage and rule version.", nameof(scenario));
        if (actors.Any(actor => (actor.DragonLegendTitle is not null || actor.GroupDupTitle is not null) &&
                (scenario.BattleType != 8 || scenario.RuleVersion != DragonLegendService.Version || actor.HiddenWeapon is not null)))
            throw new ArgumentException("Seasonal PvP titles require an ordinary fighter in a DragonLegend battle.", nameof(actors));
        if (actors.Count is < 2 or > 14 || actors.Select(actor => actor.Position).Distinct().Count() != actors.Count ||
            !actors.Any(actor => actor.Position <= 6) || !actors.Any(actor => actor.Position is >= 7 and <= 12) ||
            actors.Any(actor => actor.Position is < 1 or > 14 || (actor.Position > 12) != (actor.HiddenWeapon is not null) || actor.Faction > 4 ||
                actor.Hero.Health is 0 or > long.MaxValue || actor.RageProfile is null ||
                actor.InitialCurrentHp > actor.Hero.Health ||
                (actor.RageProfile.MaximumAnger==0
                    ? !guildDungeon || actor.Position<=6 || actor.InitialRage!=0 || actor.RoundRage!=0 || actor.RageProfile.UltimateCost!=0 || actor.RageProfile.NormalActionGain!=0
                    : actor.RageProfile.MaximumAnger < 1 || actor.RageProfile.UltimateCost < 1) ||
                actor.RageProfile.UltimateCost > actor.RageProfile.MaximumAnger || actor.RageProfile.NormalActionGain < 0 ||
                actor.InitialRage < 0 || actor.InitialRage > actor.RageProfile.MaximumAnger || actor.RoundRage < 0 ||
                actor.ModelId == 0 || actor.Hero.HeroDefinitionId == 0 ||
                actor.Skills.DefinitionId != actor.Hero.HeroDefinitionId || actor.Skills.Normal.Tier != 1 ||
                actor.Skills.Ultimate.Tier != 2 || actor.Skills.Combined is { Tier: not 3 }))
            throw new ArgumentException("Battle requires unique living actors on both armies with explicit matching skill sets.", nameof(actors));
        foreach (var actor in actors)
        {
            TitleEffects.ValidateActor(actor.Title,actor.Hero);
            if (actor.NightMarketBuffs is { } buffs) NightMarketBuffEffects.Validate(buffs);
            actor.DivineWing?.Validate(actor.Hero.HeroInstanceId, actor.Position);
            actor.SoulWeapon?.Validate(actor.Hero.HeroInstanceId, actor.Position);
            actor.Dress?.Validate(actor.Hero, actor.Position, actor.Skills, actor.ModelId, actor.RageProfile, actor.SuperCombinedActivation, groupDup);
            if (actor.HiddenWeapon is { } weapon && (weapon.RuleVersion != HiddenWeaponBattleCatalog.Version ||
                weapon.SourceSha256 != HiddenWeaponBattleCatalog.SourceSha256 || weapon.ExecutionPolicySha256 != HiddenWeaponBattleCatalog.PolicySha256 ||
                weapon.UltimateChancePercent is < 0 or > 100 || weapon.MaximumActions != 99 ||
                actor.EquipmentPassiveSkillIds.Count != 0 || actor.SoulBonePassives.Count != 0))
                throw new ArgumentException("Hidden-weapon actor lacks its exact approved source/policy or has unrelated equipment passives.", nameof(actors));
            var sourceCycle = forbidden && actor.Position is >= 7 and <= 12;
            if (actor.NormalActionCycle is null || actor.NormalActionCycle.Count != 0 &&
                (actor.NormalActionCycle[0].Id != actor.Skills.Normal.Id || (sourceCycle
                    ? !actor.NormalActionCycle.Select(skill => skill.Tier).SequenceEqual(new uint[] { 1, 3, 4 }.Take(actor.NormalActionCycle.Count))
                    : actor.NormalActionCycle.Any(skill => skill.Tier != 1))))
                throw new ArgumentException("A normal-action cycle must retain the explicit battle policy's ordered source tiers.", nameof(actors));
            foreach (var skill in actor.NormalActionCycle) ValidateSkill(skill);
            actor.SoulCoreBase?.Validate();
            if(actor.SoulCoreBase is not null&&actor.HiddenWeapon is not null)throw new InvalidDataException("Hidden weapon cannot carry a hero Core base.");
            if (actor.EffectImmunities.Distinct().Count() != actor.EffectImmunities.Count ||
                actor.EffectImmunities.Any(value => value is not (BattleEffectType.DecreaseAnger or BattleEffectType.Stun or BattleEffectType.Lethal)))
                throw new ArgumentException("Battle actors contain an unsupported or duplicate permanent effect immunity.", nameof(actors));
            if (actor.EquipmentPassiveSkillIds.Distinct().Count() != actor.EquipmentPassiveSkillIds.Count)
                throw new ArgumentException($"Actor {actor.Position} has duplicate equipment passive identities.", nameof(actors));
            foreach (var passive in actor.EquipmentPassiveSkillIds) _ = EquipmentBattlePassives.Resolve(passive);
            if(actor.EquipmentPassiveSkillIds.Where(id=>id>=9000).Select(EquipmentBattlePassives.Resolve).GroupBy(row=>row.Kind).Any(group=>group.Count()>1))
                throw new ArgumentException("A battle actor must use only the highest reached Duanjin passive for each worn slot.",nameof(actors));
            if(actor.EquipmentResonance is { } resonance && resonance!=EquipmentResonance.Expected(resonance.Level))
                throw new InvalidDataException("Battle actor contains a resonance outside the exact approved source rows.");
            foreach (var passive in actor.SoulBonePassives) SoulBoneBattlePassives.Validate(passive);
            if (actor.SoulBonePassives.Count(passive => passive.DefenseIgnoreBasisPoints != 0) > 1 ||
                actor.SoulBonePassives.Count(passive => passive.LifeStealBasisPoints != 0) > 1)
                throw new ArgumentException($"Actor {actor.Position} has multiple soul-bone passives from the same exclusive slot family.", nameof(actors));
            ValidateSkill(actor.Skills.Normal); ValidateSkill(actor.Skills.Ultimate);
            if (actor.Skills.Combined is { } combined) ValidateSkill(combined);
            if (actor.Skills.SuperCombined is { } super)
            {
                if (super.Tier != 4 || actor.SuperCombinedActivation is not
                    (BattleSuperCombinedActivation.Enabled or BattleSuperCombinedActivation.Disabled))
                    throw new ArgumentException($"Actor {actor.Position} Type4 skill {super.Id} requires its exact tier and explicit activation policy.", nameof(actors));
                ValidateSkill(super);
            }
            else if (actor.SuperCombinedActivation != BattleSuperCombinedActivation.NotApplicable)
                throw new ArgumentException($"Actor {actor.Position} declares a Type4 activation policy without a Type4 skill.", nameof(actors));
        }
    }

    public static BattlePartnerSkillSet StarterSkills(HeroSummary hero)
    {
        if (!DivinitySourceCatalog.IsProtagonistDefinition(hero.HeroDefinitionId) || hero.DestinyLevel is < 1 or > 18)
            throw new ArgumentException("Starter skills require a sourced protagonist definition and destiny level.", nameof(hero));
        var male = DivinitySourceCatalog.IsMaleDefinition(hero.HeroDefinitionId);
        return new(hero.HeroDefinitionId, 0, male, [],
            FixedSkill(male ? 1043u : 1045u, 1, BattleTargetKind.EnemiesSingle, 1, 100),
            FixedSkill(male ? 1044u : 1046u, 2, BattleTargetKind.EnemiesRandom, 3,
                checked(150 + 3 * ((int)hero.DestinyLevel - 1))), null);
    }

    private static BattleSkillDefinition FixedSkill(uint id, uint tier, BattleTargetKind target, int count, int percent,
        bool stun = false)
    {
        var effects = new List<BattleSkillEffect>
        {
            new(BattleSkillEffectKind.Damage, new(BattleTargetKind.MainTargets, count), 0, percent, 0, 100, 0,
                BattleDurationSource.None, BattleSkillAttribute.None, 0, 0, 0, BattleEffectBasis.SourceAttack, true, false,
                "Approved stage101 source skill damage")
        };
        if (stun) effects.Add(new(BattleSkillEffectKind.Stun, new(BattleTargetKind.MainTargets, count), 0, 0, 0, 19, 1,
            BattleDurationSource.SourceExplicit, BattleSkillAttribute.None, 0, 0, 0, BattleEffectBasis.None, true, false,
            "Approved stage101 boss 19% stun for the next action opportunity"));
        return new(id, tier, "Stage101 " + id, "Approved stage101 protagonist/enemy skill", RuleVersion,
            "Explicit previously approved stage101 rule", new(target, count), effects, 0, 0, false, false, 0, []);
    }

    private static BattleCombatant Enemy(uint position)
    {
        var boss = position == 8;
        var definition = boss ? 11570u : 10001u;
        var hero = new HeroSummary
        {
            HeroInstanceId = position, HeroDefinitionId = definition, Level = 1, DestinyLevel = 1,
            Attack = boss ? 140uL : 110uL, Health = boss ? 120uL : 70uL,
            PhysicalDefense = boss ? 65uL : 45uL, MagicDefense = boss ? 65uL : 45uL
        };
        var target = boss ? BattleTargetKind.EnemiesFront : BattleTargetKind.EnemiesSingle;
        var skills = new BattlePartnerSkillSet(definition, 4, false, [],
            FixedSkill(boss ? 4019u : 6001u, 1, target, boss ? 3 : 1, boss ? 70 : 100),
            FixedSkill(boss ? 4020u : 6101u, 2, target, boss ? 3 : 1, boss ? 159 : 150, boss), null);
        return new(hero, position, 4, boss ? 22101u : 21451u, boss ? 4u : 2u, false, skills, 1, 0, boss);
    }

    private sealed class Fighter(BattleCombatant input)
    {
        public BattleCombatant Input { get; } = input with
        {
            Hero = input.Hero.Clone(), HitBonusPartsPerMillion = input.EffectiveHitBonusPartsPerMillion,
            HitBonusFromHero = false, FusionIdentityId = input.EffectiveFusionIdentityId, FusionIdentityFromHero = false
        };
        public uint Position => Input.Position;
        public bool Weapon => Input.HiddenWeapon is not null;
        public bool Friend => Position <= 6 || Position == 13;
        public uint LocalPosition => Weapon ? 7 : Friend ? Position : Position - 6;
        public HeroSummary Hero => Input.Hero;
        public ulong Hp { get; set; } = input.InitialCurrentHp ?? input.Hero.Health;
        public int Anger { get; set; } = Math.Min(input.RageProfile.MaximumAnger,checked(input.InitialRage+(input.EquipmentResonance?.OpeningAnger??0)));
        public long TitleAngerRemainderPartsPerMillion {get;set;}
        public int NormalActionIndex { get; set; }
        public bool CurrentPhysicalDamage { get; set; } = input.PhysicalDamage;
        public uint HiddenWeaponActions { get; set; }
        public int RainbowBonusActions { get; set; }
        public int RainbowControlImmunity { get; set; }=input.EquipmentResonance?.OpeningControlImmunityCount??0;
        public bool RainbowFirstUltimate { get; set; }
        public bool RainbowLethalUsed { get; set; }
        public bool RainbowResurrectionUsed { get; set; }
        public bool RainbowPendingUltimate { get; set; }
        public IReadOnlyList<EquipmentBattlePassive> EquipmentPassives { get; } = input.EquipmentPassiveSkillIds.Select(EquipmentBattlePassives.Resolve).ToArray();
        public IReadOnlyList<uint> DivineWingPassives { get; } = input.DivineWing?.PassiveIds() ?? [];
        public List<Status> Statuses { get; } = [];
        public bool Has(BattleSkillEffectKind kind) => Statuses.Any(status => status.Effect.Kind == kind);
        public int Modifier(BattleSkillAttribute attribute) => Statuses
            .Where(status => status.Effect.Kind == BattleSkillEffectKind.Property && status.Effect.Attribute == attribute)
            .Sum(status => status.Effect.AttributePercent);
        public decimal Attack => Hero.Attack * Math.Max(0m, 1m + Modifier(BattleSkillAttribute.Attack) / 100m);
        public decimal Defense(bool physical) => (physical ? Hero.PhysicalDefense : Hero.MagicDefense) *
            Math.Max(0m, 1m + (Modifier(BattleSkillAttribute.Defense) +
                Modifier(physical ? BattleSkillAttribute.PhysicalDefense : BattleSkillAttribute.MagicDefense)) / 100m);
    }

    private sealed class Status(ulong id, Fighter source, uint skillId, BattleSkillEffect effect, ulong magnitude)
    {
        public ulong Id { get; } = id;
        public Fighter Source { get; } = source;
        public uint SkillId { get; } = skillId;
        public BattleSkillEffect Effect { get; } = effect;
        public ulong Magnitude { get; } = magnitude;
        public int Remaining { get; set; } = effect.Duration;
    }

    private sealed partial class Engine
    {
        private Fighter[] _actors;
        private Fighter[] _order;
        private readonly DungeonBattleActorSnapshot[] _initialActors;
        private readonly Fighter[][]? _enemyWaves;
        private readonly List<DungeonBattleWaveAudit> _waves = [];
        private IReadOnlyList<DungeonBattleWaveActorState> _waveStart;
        private readonly Func<int, int> _draw;
        private readonly BattleFrozenScript _script;
        private readonly BattleScenario _scenario;
        private readonly List<DungeonBattleDraw> _stuns = [];
        private readonly List<DungeonBattleAttributeDraw> _attributes = [];
        private readonly List<DungeonBattleImpact> _impacts = [];
        private readonly List<DungeonBattleRandomDraw> _random = [];
        private readonly List<DungeonBattleTargets> _targets = [];
        private readonly List<DungeonBattleEffect> _effects = [];
        private ulong _actionId;
        private ulong _statusId;
        private uint _round;
        private uint _wave = 1;
        private uint _totalRounds;
        private uint AuditWave => _enemyWaves is null ? 0 : _wave;
        private bool _actionOpen;
        private uint MaximumRounds => _scenario.BattleType==24?5u:20u;

        public Engine(ulong battleId, BattleScenario scenario, IReadOnlyList<BattleCombatant> actors, Func<int, int> draw,
            IReadOnlyList<IReadOnlyList<BattleCombatant>>? enemyWaves = null)
        {
            _actors = actors.OrderBy(actor => actor.Position).Select(actor => new Fighter(actor)).ToArray();
            _enemyWaves = enemyWaves?.Select(wave => wave.OrderBy(actor => actor.Position).Select(actor => new Fighter(actor)).ToArray()).ToArray();
            if (_enemyWaves is not null)
                _actors = _actors.Where(actor => actor.Friend).Concat(_enemyWaves[0]).OrderBy(actor => actor.Position).ToArray();
            _order = _actors.OrderBy(ActionOrder).ToArray();
            _initialActors = _actors.Select(Snapshot).ToArray();
            _waveStart = WaveState();
            _draw = draw;
            _scenario = scenario with { HiddenWeaponRuleVersion = _actors.Any(actor => actor.Weapon) ? HiddenWeaponBattleCatalog.Version : null };
            _script = new BattleFrozenScript { BattleId = battleId };
            var started = new BattleStarted { BattleType = scenario.BattleType, StageId = scenario.StageId, MaximumRounds = MaximumRounds, MaximumWaves = 1 };
            foreach (var actor in _actors)
            {
                started.Actors.Add(Baseline(actor));
            }
            SeaTrialChapter9Open(started);
            _script.Events.Add(new BattleEvent { Started = started });
            RainbowOpen();
        }

        public DungeonBattleRun Run()
        {
            for (_round = 1; _round <= MaximumRounds; _round++)
            {
                _totalRounds++;
                _script.Events.Add(new BattleEvent { RoundStarted = new BattleRoundStarted { Round = _round } });
                SeaTrialChapter9RoundStart();
                if (_round > 1)
                    foreach (var actor in _order.Where(actor => actor.Hp > 0 && (actor.Input.RoundRage > 0 || actor.Input.Title?.RoundAngerPartsPerMillion > 0)))
                    {
                        var amount=checked(actor.Input.RoundRage*1_000_000L+(actor.Input.Title?.RoundAngerPartsPerMillion??0)+actor.TitleAngerRemainderPartsPerMillion);
                        actor.TitleAngerRemainderPartsPerMillion=amount%1_000_000;
                        TurnAnger(actor,checked((int)(amount/1_000_000)));
                    }
                foreach (var actor in _order)
                {
                    if (actor.Hp == 0 || actor.Weapon && actor.HiddenWeaponActions == actor.Input.HiddenWeapon!.MaximumActions) continue;
                    // States present at the start consume this opportunity. Newly applied states begin on the next one.
                    var atStart = actor.Statuses.ToArray();
                    foreach (var status in atStart)
                        if (actor.Hp > 0 && actor.Statuses.Contains(status) && IsTick(status.Effect.Kind)) Tick(actor, status);
                    FlushRainbowUltimates();
                    if (actor.Hp > 0 && !actor.Has(BattleSkillEffectKind.Stun)) Act(actor);
                    else RecordSeaTrialStunnedTurn(actor);
                    foreach (var status in atStart)
                        if (actor.Statuses.Contains(status) && --status.Remaining == 0) Remove(actor, status);
                    if (_actors.Where(value => value.Friend && !value.Weapon).All(value => value.Hp == 0)) return Finish(BattleCompletionReason.Defeat);
                    if (_actors.Where(value => !value.Friend && !value.Weapon).All(value => value.Hp == 0))
                    {
                        if (_enemyWaves is null || _wave == _enemyWaves.Length) return Finish(BattleCompletionReason.Victory);
                        StartNextWave();
                        break;
                    }
                }
            }
            _round = MaximumRounds;
            return Finish(BattleCompletionReason.Draw);
        }

        private IReadOnlyList<DungeonBattleWaveActorState> WaveState() => _actors.Select(actor =>
            new DungeonBattleWaveActorState(actor.Position, actor.Hero.HeroInstanceId, actor.Hp, actor.Anger,
                actor.NormalActionIndex, actor.Statuses.Select(status => status.Id).ToArray()) { HiddenWeaponActions = actor.HiddenWeaponActions,TitleAngerRemainderPartsPerMillion=actor.TitleAngerRemainderPartsPerMillion }).ToArray();

        private void StartNextWave()
        {
            var cleared = _actors.SelectMany(actor => actor.Statuses.Select(status =>
                new DungeonBattleClearedStatus(actor.Position, status.Id, status.Source.Position,
                    status.SkillId, status.Effect.Kind.ToString(), status.Remaining))).ToArray();
            _waves.Add(new(_wave, _round, _waveStart, WaveState(), cleared));
            var friends = _actors.Where(actor => actor.Friend).ToArray();
            foreach (var actor in friends)
            {
                actor.Statuses.Clear();
                actor.NormalActionIndex = 0;
            }
            _wave++;
            _actors = friends.Concat(_enemyWaves![checked((int)_wave - 1)]).OrderBy(actor => actor.Position).ToArray();
            _order = _actors.OrderBy(ActionOrder).ToArray();
            _waveStart = WaveState();
            var next = new BattleWaveStarted { Wave = _wave };
            next.FriendActors.Add(friends.Select(Baseline));
            next.EnemyActors.Add(_actors.Where(actor => !actor.Friend).Select(Baseline));
            _script.Events.Add(new BattleEvent { WaveStarted = next });
            // The for-loop increment starts the new independent wave at round one.
            _round = 0;
        }

        private static uint ActionOrder(Fighter actor) => actor.Weapon ? actor.Friend ? 21u : 23u :
            (actor.Friend ? actor.Position * 2 - 2 : (actor.Position - 7) * 2 + 1) * 2;

        private BattleActorBaseline Baseline(Fighter actor)
        {
            var baseline = new BattleActorBaseline
            {
                ActorId = actor.Position, Army = actor.Friend ? BattleArmy.Friend : BattleArmy.Enemy,
                Kind = actor.Weapon ? (BattleActorKind)3 : actor.Input.Boss ? BattleActorKind.Boss : BattleActorKind.Hero,
                Slot = actor.Weapon ? 7 : actor.Friend ? actor.Position + (_actors.Any(value => value.Weapon) ? 0u : 1u) : actor.Position - 6,
                DefinitionId = actor.Hero.HeroDefinitionId, ModelId = actor.Input.ModelId,
                Level = actor.Hero.Level, BreakthroughLevel = actor.Hero.BreakthroughLevel,
                DisplayQuality = actor.Input.DisplayQuality, MaximumHp = actor.Hero.Health, CurrentHp = actor.Hp,
                MaximumAnger = checked((uint)actor.Input.RageProfile.MaximumAnger),
                CurrentAnger = checked((uint)actor.Anger), Boss = actor.Input.Boss
            };
            baseline.SkillDefinitionIds.Add(actor.Input.Skills.Normal.Id);
            baseline.SkillDefinitionIds.Add(actor.Input.Skills.Ultimate.Id);
            if (actor.Input.Skills.Combined is { } combined) baseline.SkillDefinitionIds.Add(combined.Id);
            if (actor.Input.Skills.SuperCombined is { } super) baseline.SkillDefinitionIds.Add(super.Id);
            foreach (var skill in actor.Input.NormalActionCycle)
                if (!baseline.SkillDefinitionIds.Contains(skill.Id)) baseline.SkillDefinitionIds.Add(skill.Id);
            return SoulCoreBattleBaseProtocol.Stamp(baseline,actor.Input.SoulCoreBase);
        }

        public static DungeonBattleActorSnapshot CaptureActor(BattleCombatant actor)=>Snapshot(new Fighter(actor));
        private static DungeonBattleActorSnapshot Snapshot(Fighter actor) => new(actor.Hero.ToByteArray(), actor.Position,
            actor.Input.Faction, actor.Input.ModelId, actor.Input.DisplayQuality, actor.Input.PhysicalDamage,
            actor.Input.Skills, actor.Input.InitialRage, actor.Input.RoundRage, actor.Input.Boss)
        {
            RageProfile = actor.Input.RageProfile, HitBonusPartsPerMillion = actor.Input.HitBonusPartsPerMillion,
            FusionIdentityId = actor.Input.FusionIdentityId, SuperCombinedActivation = actor.Input.SuperCombinedActivation,
            EquipmentPassiveSkillIds = actor.Input.EquipmentPassiveSkillIds.ToArray(),
            EquipmentResonance=actor.Input.EquipmentResonance,
            EquipmentLateRuleVersion=HasLateEquipment(actor.Input)?EquipmentCatalog.LateVersion:null,
            EquipmentLateSourceSha256=HasLateEquipment(actor.Input)?EquipmentCatalog.LateManifestSha256:null,
            EquipmentPassiveRuleVersion = EquipmentBattlePassives.RuleVersion,
            SoulBonePassives = actor.Input.SoulBonePassives.ToArray(), SoulBonePassiveRuleVersion = SoulBoneBattlePassives.RuleVersion,
            SoulBonePassiveSourceSha256 = SoulBoneCatalog.ManifestSha256, InitialCurrentHp = actor.Input.InitialCurrentHp,
            NormalActionCycle = actor.Input.NormalActionCycle.Count == 0 ? null : actor.Input.NormalActionCycle.ToArray(),
            EffectImmunities = actor.Input.EffectImmunities.ToArray()
            ,HiddenWeapon = actor.Input.HiddenWeapon,SoulCoreBase=actor.Input.SoulCoreBase,Title=actor.Input.Title,NightMarketBuffs=actor.Input.NightMarketBuffs,DivineWing=actor.Input.DivineWing,SoulWeapon=actor.Input.SoulWeapon,Dress=actor.Input.Dress
        };

        private void Act(Fighter actor,bool forceUltimate=false,bool freeUltimate=false)
        {
            if (actor.Weapon) _actionId++;
            var ultimate = actor.Weapon ? Sample(actor, null, "hidden-weapon-ultimate", 100) < actor.Input.HiddenWeapon!.UltimateChancePercent :
                actor.Input.RageProfile.MaximumAnger>0 && (forceUltimate || actor.Anger >= actor.Input.RageProfile.UltimateCost);
            if (actor.Weapon) actor.HiddenWeaponActions++;
            var skill = ultimate ? actor.Input.Skills.Ultimate : actor.Input.Skills.Normal;
            if (!ultimate && actor.Input.NormalActionCycle.Count != 0)
            {
                skill = actor.Input.NormalActionCycle[actor.NormalActionIndex];
                actor.NormalActionIndex = (actor.NormalActionIndex + 1) % actor.Input.NormalActionCycle.Count;
            }
            var partners = Array.Empty<Fighter>();
            if (ultimate && (actor.Input.Skills.Combined is not null || actor.Input.Skills.SuperCombined is not null))
            {
                partners = actor.Input.Skills.FusionPartnerIds.Select(id =>
                {
                    var candidates = _actors.Where(other => other.Friend == actor.Friend && other != actor &&
                        id != 0 && other.Input.FusionIdentityId == id && other.Hp > 0 && !other.Has(BattleSkillEffectKind.Stun));
                    // Two GroupDup accounts can legitimately supply the same eligible template.
                    return _scenario.BattleType == GroupDupBattleRules.BattleType ? candidates.FirstOrDefault() : candidates.SingleOrDefault();
                })
                    .Where(other => other is not null).Cast<Fighter>().ToArray();
                if (partners.Length > 0 && partners.Length == actor.Input.Skills.FusionPartnerIds.Count)
                {
                    if (actor.Input.SuperCombinedActivation == BattleSuperCombinedActivation.Enabled)
                        skill = actor.Input.Skills.SuperCombined!;
                    else if (actor.Input.Skills.Combined is { } combined) skill = combined;
                }
            }
            actor.CurrentPhysicalDamage = actor.Input.Dress is { OwnerHeroId: 1 } dress && dress.Worn() is not null
                ? dress.PhysicalDamage(skill.Id) : actor.Input.PhysicalDamage;
            if (ultimate && !actor.Weapon && !freeUltimate) TurnAnger(actor, -actor.Input.RageProfile.UltimateCost);
            if (!actor.Weapon) _actionId++;
            var main = Select(actor, skill.PrimaryTarget, []);
            var groups = new Dictionary<int, Fighter[]> { [0] = main };
            foreach (var effect in skill.Effects.Where(effect => effect.TargetGroup > 0 &&
                         effect.Kind is not (BattleSkillEffectKind.AdditionalDamage or BattleSkillEffectKind.RepeatDamage)))
                if (!groups.ContainsKey(effect.TargetGroup)) groups.Add(effect.TargetGroup, Select(actor, effect.Target, main));
            foreach (var (group, targets) in groups) RecordTargets(actor, skill, group, targets);
            var action = new BattleActionStarted
            {
                ActionId = _actionId, SourceActorId = actor.Position, SkillId = skill.Id,
                SkillTier = (BattleSkillTier)skill.Tier, TargetAnchorKind = BattleTargetAnchorKind.FirstTarget
            };
            action.ParticipantActorIds.Add(actor.Position);
            if (skill.Tier is 3 or 4) action.ParticipantActorIds.Add(partners.Select(partner => (ulong)partner.Position));
            action.TargetActorIds.Add(main.Select(target => (ulong)target.Position));
            _script.Events.Add(new BattleEvent { ActionStarted = action });
            _actionOpen = true;
            var hit = new Dictionary<uint, bool>();
            var divineWingImmune = new HashSet<uint>();
            var theories = new Dictionary<uint, ulong>();
            var healing = new Dictionary<uint, (ulong Before, ulong Theory)>();
            ulong lastTheory = 0;
            ulong actualDamage = 0;
            var rainbowPrimary=new Dictionary<uint,ulong>();
            var rainbowBonus=actor.RainbowBonusActions>0?actor.Input.EquipmentResonance!.UltimateDamageBonusRatePpm:0;
            var soulWeaponAttack=false;
            foreach (var effect in skill.Effects)
            {
                if (effect.Kind == BattleSkillEffectKind.RepeatDamage && !hit.Values.Any(landed => landed)) continue;
                var targets = effect.Kind is BattleSkillEffectKind.AdditionalDamage or BattleSkillEffectKind.RepeatDamage
                    ? Select(actor, effect.Target, main)
                    : effect.Target.Kind == BattleTargetKind.MainTargets ? groups[effect.TargetGroup]
                    : effect.TargetGroup > 0 ? groups[effect.TargetGroup] : Select(actor, effect.Target, main);
                if (effect.Kind is BattleSkillEffectKind.AdditionalDamage or BattleSkillEffectKind.RepeatDamage)
                    RecordTargets(actor, skill, effect.TargetGroup, targets);
                foreach (var target in targets.Where(target => target.Hp > 0))
                {
                    if (effect.Kind == BattleSkillEffectKind.HiddenWeaponDamage)
                    {
                        var theory = Whole((actor.Attack * effect.Percent / 100m + effect.Flat) *
                            Math.Max(0m, 1m + actor.Hero.DamageAddPartsPerMillion / 1_000_000m));
                        var loss = Hurt(actor, target, skill.Id, effect.Kind, theory, false, false, false,
                            actor.Attack, effect.Percent, 0);
                        hit[target.Position] = true; actualDamage = checked(actualDamage + loss);
                        // The source client rejects every impact targeting a Pet, including reflected damage.
                        EquipmentReactions(actor, target, loss);
                        continue;
                    }
                    if (effect.Kind is BattleSkillEffectKind.Damage or BattleSkillEffectKind.AdditionalDamage or BattleSkillEffectKind.RepeatDamage or BattleSkillEffectKind.FixedDamage or BattleSkillEffectKind.Lethal)
                    {
                        soulWeaponAttack=true;
                        if (!Chance(actor, target, skill, effect)) continue;
                        var landed = Hit(actor, target, skill);
                        hit[target.Position] = landed;
                        if (landed && DivineWingDamageImmune(actor, target))
                        {
                            divineWingImmune.Add(target.Position);
                            hit[target.Position] = false;
                            SoulBoneLifeSteal(actor, target, 0);
                            DivineWingLifeSteal(actor, target, 0);
                            EquipmentReactions(actor, target, 0);
                            continue;
                        }
                        if(landed && EquipmentDamageImmune(actor,target,skill.Id))
                        {
                            // Source13 suppresses direct loss only; the approved landed-zero-hit reaction sequence still runs.
                            SoulBoneLifeSteal(actor,target,0);DivineWingLifeSteal(actor,target,0);EquipmentReactions(actor,target,0);continue;
                        }
                        var equipmentLethal=landed && !target.Has(BattleSkillEffectKind.Invincible)
                            ?EquipmentLethal(actor,target):null;
                        if (landed && effect.Kind == BattleSkillEffectKind.Lethal && target.Input.EffectImmunities.Contains(BattleEffectType.Lethal))
                        {
                            Impact(actor, target, BattleEffectType.Lethal, 0, false, false, true, false);
                            Audit(actor, target, skill.Id, "LethalImmune", 0, 0, target.Hp, target.Anger, 0);
                            continue;
                        }
                        var critical = equipmentLethal is null && effect.Kind is not (BattleSkillEffectKind.RepeatDamage or BattleSkillEffectKind.FixedDamage or BattleSkillEffectKind.Lethal) && landed &&
                            (skill.GuaranteedCritical || AttributeRoll(actor, target, "critical",
                                SeaTrialChapter9CriticalChancePpm(actor, target, skill)));
                        var defense = effect.Kind is BattleSkillEffectKind.FixedDamage or BattleSkillEffectKind.Lethal ? 0m : target.Defense(actor.CurrentPhysicalDamage);
                        if (landed && !target.Has(BattleSkillEffectKind.Invincible) && effect.Kind is not (BattleSkillEffectKind.RepeatDamage or BattleSkillEffectKind.FixedDamage or BattleSkillEffectKind.Lethal))
                        {
                            foreach (var passive in actor.Input.SoulBonePassives.Where(passive => passive.DefenseIgnoreBasisPoints != 0))
                                if (SoulBoneRoll(actor, target, passive))
                                {
                                    var ignored = defense * passive.DefenseIgnoreBasisPoints / 10000m;
                                    defense -= ignored;
                                    Audit(actor, target, passive.SkillId, "SoulBoneDefenseIgnore", ignored, 0, target.Hp, target.Anger, 0);
                                }
                            defense = DivineWingDefense(actor, target, defense);
                            defense = SoulWeaponDefense(actor, target, defense);
                        }
                        var baseTheory = effect.Kind == BattleSkillEffectKind.RepeatDamage ? lastTheory :
                            effect.Kind == BattleSkillEffectKind.FixedDamage ? checked((ulong)effect.Flat) :
                            effect.Kind == BattleSkillEffectKind.Lethal ? target.Hp : Damage(actor, target, effect.Percent, effect.Flat, critical, defense);
                        if(rainbowBonus>0 && effect.Kind is BattleSkillEffectKind.Damage or BattleSkillEffectKind.AdditionalDamage)
                            baseTheory=Whole(baseTheory*(1m+rainbowBonus/1_000_000m));
                        var canDouble=equipmentLethal is null && landed && effect.Kind is not (BattleSkillEffectKind.FixedDamage or BattleSkillEffectKind.Lethal) && !target.Has(BattleSkillEffectKind.Invincible);
                        var soulWeaponDouble=canDouble && SoulWeaponDouble(actor,target);
                        var doubled = soulWeaponDouble || canDouble && actor.EquipmentPassives
                            .Where(passive => passive.Kind == EquipmentPassiveKind.DoubleDamage)
                            .Any(passive => PassiveRoll(actor, target, passive));
                        var theoretical = doubled ? checked(baseTheory * 2) : baseTheory;
                        if(equipmentLethal is not null)theoretical=target.Hp;
                        if (!landed) theoretical = 0;
                        var loss = Hurt(actor, target, equipmentLethal?.SkillId??skill.Id,
                            equipmentLethal is null?effect.Kind:BattleSkillEffectKind.Lethal, theoretical, critical, !landed, false,
                            actor.Attack, effect.Percent, defense, doubled);
                        theories[target.Position] = theoretical; lastTheory = baseTheory; actualDamage = checked(actualDamage + loss);
                        if(landed && effect.Kind is BattleSkillEffectKind.Damage or BattleSkillEffectKind.FixedDamage or BattleSkillEffectKind.Lethal)
                        {
                            rainbowPrimary[target.Position]=checked(rainbowPrimary.GetValueOrDefault(target.Position)+loss);
                            RainbowPrimary(actor,target,loss,effect.Kind==BattleSkillEffectKind.Damage && equipmentLethal is null);
                        }
                        if (landed && (effect.Kind == BattleSkillEffectKind.FixedDamage || !target.Has(BattleSkillEffectKind.Invincible)))
                        {
                            SoulBoneLifeSteal(actor, target, loss);
                            DivineWingLifeSteal(actor, target, loss);
                            EquipmentReactions(actor, target, loss);
                        }
                        if (landed && loss > 0) Reflect(actor, target, skill, loss);
                        continue;
                    }
                    if (divineWingImmune.Contains(target.Position) && Negative(effect))
                    {
                        Impact(actor, target, EffectType(effect), 0, false, false, true, false);
                        Audit(actor, target, skill.Id, "DivineWingAttachedEffectImmune", 0, 0, target.Hp, target.Anger, 0);
                        continue;
                    }
                    if (effect.RequiresHit && actor.Friend != target.Friend)
                    {
                        if (!hit.TryGetValue(target.Position, out var landed)) hit[target.Position] = landed = Hit(actor, target, skill);
                        if (!landed) continue;
                    }
                    if (Negative(effect) && (target.Has(BattleSkillEffectKind.Invincible) || target.Has(BattleSkillEffectKind.Immunity) ||
                        SeaTrialChapter9NegativeImmune(target, effect) ||
                        effect.Kind == BattleSkillEffectKind.Stun && target.Input.EffectImmunities.Contains(BattleEffectType.Stun) ||
                        effect.Kind == BattleSkillEffectKind.Anger && effect.AngerDelta < 0 && target.Input.EffectImmunities.Contains(BattleEffectType.DecreaseAnger)))
                    {
                        Impact(actor, target, EffectType(effect), 0, false, false, true, false);
                        Audit(actor, target, skill.Id, effect.Kind + "Immune", 0, 0, target.Hp, target.Anger, 0);
                        continue;
                    }
                    if(Negative(effect) && RainbowControlImmune(actor,target,skill.Id,effect))continue;
                    if (!Chance(actor, target, skill, effect)) continue;
                    switch (effect.Kind)
                    {
                        case BattleSkillEffectKind.Heal:
                        {
                            var healingCritical = skill.SourceHealingCriticalBonusPercent > 0 &&
                                AttributeRoll(actor, target, "healing-critical", actor.Hero.CriticalChancePartsPerMillion +
                                    (actor.Modifier(BattleSkillAttribute.Critical) + skill.SourceHealingCriticalBonusPercent) * 10_000L);
                            var theory = Whole((actor.Attack * effect.Percent / 100m + effect.Flat) * (healingCritical ? 1.5m : 1m));
                            healing[target.Position] = (target.Hp, theory);
                            Heal(actor, target, skill.Id, effect.Kind, theory, healingCritical); break;
                        }
                        case BattleSkillEffectKind.ExtraHealing:
                        {
                            var primary = healing[target.Position];
                            if ((UInt128)primary.Before * 100 < (UInt128)target.Hero.Health * checked((uint)effect.HealthThresholdPercent))
                                Heal(actor, target, skill.Id, effect.Kind, Whole(primary.Theory * (decimal)effect.Percent / 100m + effect.Flat));
                            break;
                        }
                        case BattleSkillEffectKind.Lifesteal:
                            Heal(actor, target, skill.Id, effect.Kind, Whole(actualDamage * (decimal)effect.Percent / 100m + effect.Flat)); break;
                        case BattleSkillEffectKind.Anger:
                        {
                            var before = target.Anger;
                            var delta = checked((int)Math.Clamp((long)before + effect.AngerDelta,
                                0, target.Input.RageProfile.MaximumAnger)) - before;
                            Impact(actor, target, EffectType(effect), 0, false, false, false, false, delta);
                            Audit(actor, target, skill.Id, effect.Kind.ToString(), effect.AngerDelta, delta, target.Hp, before, 0); break;
                        }
                        case BattleSkillEffectKind.DispelBuffs:
                        case BattleSkillEffectKind.ClearDebuffs:
                        case BattleSkillEffectKind.ClearDamageOverTime:
                        {
                            var removed = target.Statuses.Where(status => !status.Effect.Undispellable && (effect.Kind switch
                            {
                                BattleSkillEffectKind.DispelBuffs => !Negative(status.Effect),
                                BattleSkillEffectKind.ClearDebuffs => Negative(status.Effect),
                                BattleSkillEffectKind.ClearDamageOverTime => IsDot(status.Effect.Kind),
                                _ => throw new InvalidOperationException("Unknown status removal.")
                            })).ToArray();
                            foreach (var status in removed) Remove(target, status);
                            Audit(actor, target, skill.Id, effect.Kind.ToString(), removed.Length, removed.Length, target.Hp, target.Anger, 0); break;
                        }
                        case BattleSkillEffectKind.Stun:
                        case BattleSkillEffectKind.Burn:
                        case BattleSkillEffectKind.Poison:
                        case BattleSkillEffectKind.Freeze:
                        case BattleSkillEffectKind.HealOverTime:
                        case BattleSkillEffectKind.Property:
                        case BattleSkillEffectKind.Invincible:
                        case BattleSkillEffectKind.Immunity:
                        case BattleSkillEffectKind.PhysicalReflect:
                        case BattleSkillEffectKind.MagicReflect:
                            ApplyStatus(actor, target, skill, effect); break;
                        default: throw new InvalidDataException($"Skill {skill.Id} has unimplemented effect {effect.Kind}.");
                    }
                }
            }
            CompleteRainbowAction(actor,ultimate,rainbowPrimary);
            if(soulWeaponAttack)SoulWeaponAttackAnger(actor);
            _script.Events.Add(new BattleEvent { ActionCompleted = new BattleActionCompleted { ActionId = _actionId } });
            _actionOpen = false;
            if (!ultimate && !actor.Weapon && actor.Hp > 0) TurnAnger(actor, actor.Input.RageProfile.NormalActionGain);
            FlushRainbowUltimates();
        }

        private Fighter[] Select(Fighter actor, BattleTargetSpec spec, Fighter[] main)
        {
            var enemies = _actors.Where(target => !target.Weapon && target.Friend != actor.Friend && target.Hp > 0).OrderBy(target => target.Position).ToArray();
            var allies = _actors.Where(target => !target.Weapon && target.Friend == actor.Friend && target.Hp > 0).OrderBy(target => target.Position).ToArray();
            Fighter[] Row(bool front)
            {
                var selected = enemies.Where(target => (target.LocalPosition <= 3) == front).ToArray();
                return selected.Length > 0 ? selected : enemies.Where(target => (target.LocalPosition <= 3) != front).ToArray();
            }
            Fighter[] Lowest(Fighter[] candidates) => candidates
                .OrderBy(target => target, Comparer<Fighter>.Create((left, right) =>
                    ((UInt128)left.Hp * right.Hero.Health).CompareTo((UInt128)right.Hp * left.Hero.Health)))
                .ThenBy(target => target.Position).Take(spec.Count).ToArray();
            return spec.Kind switch
            {
                BattleTargetKind.EnemiesSingle => enemies.Take(1).ToArray(),
                BattleTargetKind.EnemiesFront => Row(true),
                BattleTargetKind.EnemiesBack => Row(false),
                BattleTargetKind.EnemiesBackSingle => Row(false).Take(1).ToArray(),
                BattleTargetKind.EnemiesAll => enemies,
                BattleTargetKind.EnemiesLowest => Lowest(enemies),
                BattleTargetKind.AlliesLowest => Lowest(allies),
                BattleTargetKind.AlliesLowestCurrentHp => allies.OrderBy(target => target.Hp).ThenBy(target => target.Position).Take(spec.Count).ToArray(),
                BattleTargetKind.EnemiesHighestCurrentHp => enemies.OrderByDescending(target => target.Hp).ThenBy(target => target.Position).Take(spec.Count).ToArray(),
                BattleTargetKind.AlliesAll => allies,
                BattleTargetKind.Self => actor.Hp > 0 ? [actor] : [],
                BattleTargetKind.MainTargets => main,
                BattleTargetKind.MainTargetsOrNext => main.Any(target => target.Hp > 0)
                    ? main.Where(target => target.Hp > 0).ToArray() : enemies.Take(1).ToArray(),
                BattleTargetKind.EnemiesRandom => RandomTargets(actor, enemies, spec.Count),
                BattleTargetKind.AlliesRandom => RandomTargets(actor, allies, spec.Count),
                BattleTargetKind.EnemiesMainAndRandom => enemies.Length <= spec.Count ? enemies :
                    enemies.Take(1).Concat(RandomTargets(actor, enemies.Skip(1).ToArray(), spec.Count - 1)).OrderBy(target => target.Position).ToArray(),
                BattleTargetKind.EnemiesColumn => enemies.Length == 0 ? [] : enemies.Where(target =>
                    (target.LocalPosition - 1) % 3 == (enemies[0].LocalPosition - 1) % 3).ToArray(),
                BattleTargetKind.EnemiesAdjacent => enemies.Length == 0 ? [] : enemies.Where(target =>
                    target == enemies[0] || (target.LocalPosition - 1) % 3 == (enemies[0].LocalPosition - 1) % 3 ||
                    (target.LocalPosition - 1) / 3 == (enemies[0].LocalPosition - 1) / 3 &&
                    Math.Abs((int)target.LocalPosition - (int)enemies[0].LocalPosition) == 1).ToArray(),
                _ => throw new InvalidDataException("Unsupported battle target " + spec.Kind)
            };
        }

        private Fighter[] RandomTargets(Fighter source, Fighter[] candidates, int count)
        {
            if (count < 1) throw new InvalidDataException("Random target count must be positive.");
            if (candidates.Length <= count) return candidates;
            var remaining = candidates.ToList();
            var result = new List<Fighter>();
            for (var index = 0; index < count; index++)
            {
                var chosen = Sample(source, null, "target", remaining.Count);
                result.Add(remaining[chosen]); remaining.RemoveAt(chosen);
            }
            return result.OrderBy(target => target.Position).ToArray();
        }

        private void RecordTargets(Fighter source, BattleSkillDefinition skill, int group, Fighter[] targets) =>
            _targets.Add(new(_round, _actionId, source.Position, skill.Id, group, targets.Select(target => (ulong)target.Position).ToArray()) { Wave = AuditWave });

        private int Sample(Fighter source, Fighter? target, string kind, int upper)
        {
            var value = _draw(upper);
            if (value < 0 || value >= upper)
                throw new ArgumentOutOfRangeException(nameof(_draw), value, $"Battle sampler must supply an integer in [0, {upper - 1}].");
            _random.Add(new(_round, _actionId, source.Position, target?.Position ?? 0, kind, upper, value) { Wave = AuditWave });
            return value;
        }

        private bool AttributeRoll(Fighter source, Fighter target, string kind, long chance)
        {
            var threshold = checked((uint)Math.Clamp(chance, 0, 1_000_000));
            if (threshold == 0) return false;
            if (threshold == 1_000_000) return true;
            var value = Sample(source, target, kind, 1_000_000);
            var applied = value < threshold;
            _attributes.Add(new(_round, _actionId, source.Position, target.Position, kind, threshold, value, applied) { Wave = AuditWave });
            return applied;
        }

        private bool Hit(Fighter source, Fighter target, BattleSkillDefinition skill) => skill.GuaranteedHit ||
            AttributeRoll(source, target, "hit", checked(1_000_000L + source.Input.HitBonusPartsPerMillion - target.Hero.DodgePartsPerMillion +
                (source.Modifier(BattleSkillAttribute.Hit) + skill.HitBonusPercent - target.Modifier(BattleSkillAttribute.Dodge)) * 10_000L));

        private bool Chance(Fighter source, Fighter target, BattleSkillDefinition skill, BattleSkillEffect effect)
        {
            if (effect.ChancePercent is < 0 or > 100) throw new InvalidDataException($"Skill {skill.Id} has an invalid effect probability.");
            if (effect.ChancePercent == 0) return false;
            if (effect.ChancePercent == 100) return true;
            var value = Sample(source, target, effect.Kind.ToString(), 100);
            var applied = value < effect.ChancePercent;
            if (skill.Id == 4020 && effect.Kind == BattleSkillEffectKind.Stun)
                _stuns.Add(new(_round, _actionId, source.Position, target.Position, value, applied) { Wave = AuditWave });
            return applied;
        }

        private decimal DamageFactor(Fighter source, Fighter target)
        {
            long factionAdd = target.Input.Faction switch
            {
                0 => 0, 1 => source.Hero.GoodDamageAddPartsPerMillion, 2 => source.Hero.EvilDamageAddPartsPerMillion,
                3 => source.Hero.BeastDamageAddPartsPerMillion, 4 => source.Hero.NeutralDamageAddPartsPerMillion,
                _ => throw new InvalidDataException("Invalid defender faction.")
            };
            long factionReduce = source.Input.Faction switch
            {
                0 => 0, 1 => target.Hero.GoodDamageReducePartsPerMillion, 2 => target.Hero.EvilDamageReducePartsPerMillion,
                3 => target.Hero.BeastDamageReducePartsPerMillion, 4 => target.Hero.NeutralDamageReducePartsPerMillion,
                _ => throw new InvalidDataException("Invalid attacker faction.")
            };
            return Math.Max(0m, 1_000_000m + source.Hero.DamageAddPartsPerMillion + factionAdd -
                target.Hero.DamageReducePartsPerMillion - factionReduce +
                (source.Modifier(BattleSkillAttribute.DamageAdd) - target.Modifier(BattleSkillAttribute.DamageReduce)) * 10_000m) / 1_000_000m;
        }

        private ulong Damage(Fighter source, Fighter target, int percent, long flat, bool critical, decimal defense)
        {
            var amount = Math.Max(0m, source.Attack * percent / 100m + flat - defense) * DamageFactor(source, target) * SeaTrialChapter9CriticalMultiplier(critical);
            if (source.Input.HiddenWeapon is null && target.Input.HiddenWeapon is null)
            {
                var add = (source.Input.DragonLegendTitle?.DamageAddPpm ?? 0) + (source.Input.GroupDupTitle?.DamageAddPpm ?? 0);
                var reduce = (target.Input.DragonLegendTitle?.DamageReducePpm ?? 0) + (target.Input.GroupDupTitle?.DamageReducePpm ?? 0);
                if (add != 0) amount *= 1m + add / 1_000_000m;
                if (reduce != 0) amount *= 1m - reduce / 1_000_000m;
            }
            return Whole(amount);
        }

        private ulong Hurt(Fighter source, Fighter target, uint skillId, BattleSkillEffectKind kind, ulong theory,
            bool critical, bool dodged, bool reactive, decimal attack, int percent, decimal defense, bool doubled = false)
        {
            var before = target.Hp;
            var immune = kind != BattleSkillEffectKind.FixedDamage && target.Has(BattleSkillEffectKind.Invincible);
            var loss = immune ? 0 : Math.Min(before, SeaTrialChapter9ClampDamage(WorldBossDamage(source, target, theory)));
            loss=RainbowProtect(target,loss);
            var type = kind switch
            {
                BattleSkillEffectKind.Damage when doubled => (BattleEffectType)EquipmentPassiveKind.DoubleDamage,
                BattleSkillEffectKind.AdditionalDamage or BattleSkillEffectKind.RepeatDamage when doubled => (BattleEffectType)EquipmentPassiveKind.DoubleDamage,
                BattleSkillEffectKind.Damage => BattleEffectType.Damage,
                BattleSkillEffectKind.FixedDamage => BattleEffectType.FixedDamage,
                BattleSkillEffectKind.Lethal => BattleEffectType.Lethal,
                BattleSkillEffectKind.PhysicalReflect => BattleEffectType.PhysicalReflect,
                BattleSkillEffectKind.MagicReflect => BattleEffectType.MagicReflect,
                BattleSkillEffectKind.RepeatDamage or BattleSkillEffectKind.AdditionalDamage or BattleSkillEffectKind.HiddenWeaponDamage => BattleEffectType.AdditionalDamage,
                _ => throw new InvalidDataException("Unsupported direct damage kind " + kind)
            };
            Impact(source, target, type,
                -checked((long)loss), critical, dodged, immune, reactive);
            _impacts.Add(new(_round, _actionId, source.Position, target.Position, skillId, attack, percent, defense, theory, before, loss, target.Hp) { Wave = AuditWave });
            Audit(source, target, skillId, kind.ToString(), theory, -checked((long)loss), before, target.Anger, 0);
            if (target.Hp == 0) Died(target);
            RainbowRevive(target);
            return loss;
        }

        private ulong WorldBossDamage(Fighter source, Fighter target, ulong damage) =>
            _scenario.GuildBossDamageNumerator is { } guildBossNumerator && source.Friend && !target.Friend
                ? checked((ulong)((UInt128)damage*guildBossNumerator/5))
                : _scenario.GuildDungeonFaction is { } guildFaction && source.Friend && !target.Friend && source.Input.Faction==guildFaction
                ? checked((ulong)((UInt128)damage*3/2))
                : (_scenario.CrossQualifierPlayerCamp is { } pCamp && source.Friend && !target.Friend && source.Input.Faction == pCamp) ||
                  (_scenario.CrossQualifierEnemyCamp is { } eCamp && !source.Friend && target.Friend && source.Input.Faction == eCamp)
                ? checked((ulong)((UInt128)damage * 11u / 10u))
                : _scenario.WorldBossFaction is { } faction && source.Friend && !target.Friend
                ? checked((ulong)((UInt128)damage * (source.Input.Faction == faction ? 4u : 1u) / 100u))
                : damage;

        private bool PassiveRoll(Fighter owner, Fighter other, EquipmentBattlePassive passive) =>
            Sample(owner, other, $"equipment:{passive.SkillId}:{passive.Kind}", 100) < passive.ChancePercent;

        private bool SoulBoneRoll(Fighter owner, Fighter other, SoulBoneBattlePassive passive) =>
            Sample(owner, other, $"soulbone:{passive.DefinitionId}:{passive.SkillId}", 10000) < passive.ChanceBasisPoints;

        private void SoulBoneLifeSteal(Fighter attacker, Fighter defender, ulong actualDamage)
        {
            if (attacker.Hp == 0) return;
            foreach (var passive in attacker.Input.SoulBonePassives.Where(passive => passive.LifeStealBasisPoints != 0))
                if (SoulBoneRoll(attacker, defender, passive))
                    Heal(attacker, attacker, passive.SkillId, BattleSkillEffectKind.Lifesteal,
                        Whole(actualDamage * (decimal)passive.LifeStealBasisPoints / 10000m), auditKind: "SoulBoneLifeSteal");
        }

        private void EquipmentReactions(Fighter attacker, Fighter defender, ulong actualDamage)
        {
            // Approved personal-edition order: living defender heals from max HP, then reflects actual HP loss.
            // Called only for direct successful damage; DOT and reactive reflection do not enter this method.
            if (defender.Hp > 0)
                foreach (var passive in defender.EquipmentPassives.Where(passive => passive.Kind == EquipmentPassiveKind.OnHitHeal))
                    if (PassiveRoll(defender, attacker, passive))
                    {
                        var before = defender.Hp;
                        var theory = BeltHealing(defender,Whole(defender.Hero.Health * (decimal)passive.MagnitudePercent / 100m));
                        var amount = Math.Min(defender.Hero.Health - before, theory);
                        Impact(defender, defender, (BattleEffectType)EquipmentPassiveKind.OnHitHeal,
                            checked((long)amount), false, false, false, true);
                        Audit(defender, defender, passive.SkillId, "EquipmentOnHitHeal", theory, checked((long)amount), before, defender.Anger, 0);
                    }
            RainbowDefenderHeal(defender,actualDamage);
            SoulWeaponDefenderHeal(defender,attacker);
            var reflectKind = attacker.CurrentPhysicalDamage ? EquipmentPassiveKind.PhysicalReflect : EquipmentPassiveKind.MagicReflect;
            if (attacker.Weapon) return;
            foreach (var passive in defender.EquipmentPassives.Where(passive => passive.Kind == reflectKind))
            {
                if (attacker.Hp == 0) break;
                if (!PassiveRoll(defender, attacker, passive)) continue;
                var damage = Whole(actualDamage * (decimal)passive.MagnitudePercent / 100m);
                Hurt(defender, attacker, passive.SkillId,
                    reflectKind == EquipmentPassiveKind.PhysicalReflect ? BattleSkillEffectKind.PhysicalReflect : BattleSkillEffectKind.MagicReflect,
                    damage, false, false, true, 0, passive.MagnitudePercent, 0);
            }
            RainbowReflect(attacker,defender,actualDamage);
        }

        private void Heal(Fighter source, Fighter target, uint skillId, BattleSkillEffectKind kind, ulong theory, bool critical = false,
            string? auditKind = null,BattleEffectType? effectType=null,bool reactive=false)
        {
            var before = target.Hp;
            if(kind!=BattleSkillEffectKind.Lifesteal)theory=BeltHealing(target,theory);
            var amount = Math.Min(target.Hero.Health - before, theory);
            var type = effectType??(kind == BattleSkillEffectKind.Lifesteal ? BattleEffectType.LifeSteal :
                kind == BattleSkillEffectKind.ExtraHealing ? BattleEffectType.AdditionalHealing : BattleEffectType.RecoverHp);
            Impact(source, target, type, checked((long)amount), critical, false, false, reactive);
            Audit(source, target, skillId, auditKind ?? kind.ToString(), theory, checked((long)amount), before, target.Anger, 0);
        }

        private void Reflect(Fighter attacker, Fighter defender, BattleSkillDefinition skill, ulong actual)
        {
            var kind = attacker.CurrentPhysicalDamage ? BattleSkillEffectKind.PhysicalReflect : BattleSkillEffectKind.MagicReflect;
            foreach (var status in defender.Statuses.Where(status => status.Effect.Kind == kind).ToArray())
            {
                if (attacker.Hp == 0) break;
                var damage = Whole(actual * (decimal)status.Effect.Percent / 100m);
                Hurt(defender, attacker, skill.Id, kind, damage, false, false, true, 0, status.Effect.Percent, 0);
            }
        }

        private void Impact(Fighter source, Fighter target, BattleEffectType type, long delta, bool critical,
            bool dodged, bool immune, bool reactive, int angerDelta = 0)
        {
            var before = target.Hp;
            var angerBefore = target.Anger;
            target.Hp = checked((ulong)(checked((long)before) + delta)); target.Anger += angerDelta;
            if(target.Anger==target.Input.RageProfile.MaximumAnger)target.TitleAngerRemainderPartsPerMillion=0;
            // Original LegacyBattleProtocol requires immune anger effects to carry no anger cursor.
            var immuneAnger = immune && type is BattleEffectType.IncreaseAnger or BattleEffectType.DecreaseAnger;
            _script.Events.Add(new BattleEvent { ImpactApplied = new BattleImpactApplied
            {
                ActionId = _actionId, SourceActorId = source.Position, TargetActorId = target.Position,
                EffectType = type, HpBefore = checked((long)before), HpDelta = delta, HpAfter = checked((long)target.Hp),
                DisplayHpDelta = delta, AngerBefore = immuneAnger ? 0 : angerBefore, AngerDelta = angerDelta,
                AngerAfter = immuneAnger ? 0 : target.Anger,
                Critical = critical, Dodged = dodged, Immune = immune, Reactive = reactive
            } });
        }

        private void ApplyStatus(Fighter source, Fighter target, BattleSkillDefinition skill, BattleSkillEffect effect)
        {
            if (effect.Duration < 1 || effect.DurationSource == BattleDurationSource.None)
                throw new InvalidDataException($"Skill {skill.Id} has no explicit duration policy for {effect.Kind}.");
            var previous = effect.Kind == BattleSkillEffectKind.Stun
                ? target.Statuses.SingleOrDefault(status => status.Effect.Kind == BattleSkillEffectKind.Stun)
                : target.Statuses.SingleOrDefault(status => status.Source == source && status.SkillId == skill.Id &&
                    status.Effect.Kind == effect.Kind && status.Effect.Attribute == effect.Attribute);
            var magnitude = IsTick(effect.Kind) ? Whole((source.Attack * effect.Percent / 100m + effect.Flat) *
                (IsDot(effect.Kind) ? DamageFactor(source, target) : 1m)) : 0;
            var status = new Status(previous?.Id ?? ++_statusId, source, skill.Id, effect, magnitude);
            if (previous is not null)
            {
                if (effect.Kind == BattleSkillEffectKind.Stun) status.Remaining = Math.Max(status.Remaining, previous.Remaining);
                target.Statuses.Remove(previous);
            }
            target.Statuses.Add(status);
            _script.Events.Add(new BattleEvent { StatusUpserted = new BattleStatusUpserted
            {
                RequiresSuccessfulHit = effect.RequiresHit,
                Status = new BattleStatusState
                {
                    StatusInstanceId = status.Id, StatusDefinitionId = StatusDefinition(effect), EffectType = EffectType(effect),
                    SourceActorId = source.Position, TargetActorId = target.Position, StackCount = 1,
                    RemainingRounds = checked((uint)status.Remaining), Dispellable = !effect.Undispellable,
                    VisualEffectId = effect.Kind == BattleSkillEffectKind.Stun ? 901u : 0,
                    AttributeId = AttributeId(effect), ValueMilli = effect.Kind == BattleSkillEffectKind.Property
                        ? checked(effect.AttributePercent * 10L) : checked((long)magnitude * 1000)
                }
            } });
            Audit(source, target, skill.Id, effect.Kind.ToString(), magnitude, 0, target.Hp, target.Anger, status.Id);
        }

        private void Tick(Fighter target, Status status)
        {
            var before = target.Hp;
            var healing = status.Effect.Kind == BattleSkillEffectKind.HealOverTime;
            var tickMagnitude = healing ? status.Magnitude : SeaTrialChapter9DotMagnitude(status);
            var amount = healing ? Math.Min(target.Hero.Health - before, BeltHealing(target,tickMagnitude))
                : target.Has(BattleSkillEffectKind.Invincible) ? 0 : Math.Min(before, SeaTrialChapter9ClampDamage(WorldBossDamage(status.Source, target, tickMagnitude)));
            if(!healing)amount=RainbowProtect(target,amount);
            var delta = healing ? checked((long)amount) : -checked((long)amount);
            target.Hp = checked((ulong)(checked((long)before) + delta));
            _script.Events.Add(new BattleEvent { StatusTicked = new BattleStatusTicked
            {
                StatusInstanceId = status.Id, SourceActorId = status.Source.Position, TargetActorId = target.Position,
                EffectType = EffectType(status.Effect), HpBefore = checked((long)before), HpDelta = delta, HpAfter = checked((long)target.Hp)
            } });
            Audit(status.Source, target, status.SkillId, status.Effect.Kind + "Tick", status.Magnitude, delta, before, target.Anger, status.Id);
            if (!healing) _impacts.Add(new(_round, 0, status.Source.Position, target.Position, status.SkillId, 0,
                status.Effect.Percent, 0, status.Magnitude, before, amount, target.Hp) { Wave = AuditWave });
            if (target.Hp == 0) Died(target);
            RainbowRevive(target);
        }

        private void Died(Fighter target) => _script.Events.Add(new BattleEvent
        { ActorDied = new BattleActorDied { ActorId = target.Position, ActionId = _actionOpen ? _actionId : 0 } });

        private void Remove(Fighter target, Status status)
        {
            target.Statuses.Remove(status);
            _script.Events.Add(new BattleEvent { StatusRemoved = new BattleStatusRemoved
            { TargetActorId = target.Position, StatusInstanceId = status.Id, ActionId = _actionOpen ? _actionId : 0 } });
        }

        private void TurnAnger(Fighter actor, int requested)
        {
            var before = actor.Anger;
            actor.Anger = checked((int)Math.Clamp((long)before + requested, 0, actor.Input.RageProfile.MaximumAnger));
            if(actor.Anger==actor.Input.RageProfile.MaximumAnger)actor.TitleAngerRemainderPartsPerMillion=0;
            if (actor.Anger == before) return;
            _script.Events.Add(new BattleEvent { TurnAngerChanged = new BattleTurnAngerChanged
            {
                SourceActorId = actor.Position, TargetActorId = actor.Position, Round = _round,
                EffectType = requested > 0 ? BattleEffectType.IncreaseAnger : BattleEffectType.DecreaseAnger,
                AngerBefore = before, AngerDelta = actor.Anger - before, AngerAfter = actor.Anger
            } });
        }

        private void Audit(Fighter source, Fighter target, uint skillId, string kind, decimal theory, long actual,
            ulong before, int angerBefore, ulong statusId) => _effects.Add(new(_round, _actionOpen ? _actionId : 0,
                source.Position, target.Position, skillId, kind, theory, actual, before, target.Hp, angerBefore, target.Anger, statusId) { Wave = AuditWave });

        private DungeonBattleRun Finish(BattleCompletionReason completion)
        {
            if (_enemyWaves is not null)
            {
                _waves.Add(new(_wave, _round, _waveStart, WaveState(), []));
                _script.Events[0].Started.MaximumWaves = _wave;
            }
            _script.Completion = completion; _script.Rounds = _round;
            var deaths = _actors.Count(actor => actor.Friend && !actor.Weapon && actor.Hp == 0);
            _script.PassedStarMask = _scenario.BattleType is 8 or 10 or 11 or FoeInvasionBattleCatalog.BattleType or PeakRoadRules.BattleType or 19 or GroupDupBattleRules.BattleType or 23 or 24 || completion != BattleCompletionReason.Victory ? 0u : deaths == 0 ? 7u : deaths == 1 ? 3u : 1u;
            if (_scenario.BattleType == 7 && completion == BattleCompletionReason.Victory)
                _script.PassedStarMask = ComputeSeaTrialStarMask(deaths);
            _script.Events.Add(new BattleEvent { Completed = new BattleCompleted
            {
                Reason = completion, RoundsUsed = _round,
                TotalFriendDamage = _impacts.Where(impact => impact.SourceActorId <= 6 || impact.SourceActorId == 13).Aggregate(0uL, (sum, impact) => checked(sum + impact.HpLoss)),
                TotalEnemyDamage = _impacts.Where(impact => impact.SourceActorId is >= 7 and <= 12 or 14).Aggregate(0uL, (sum, impact) => checked(sum + impact.HpLoss))
            } });
            return new(_script, _stuns.AsReadOnly(), _impacts.AsReadOnly(), _attributes.AsReadOnly())
            {
                Actors = _initialActors,
                Scenario = _scenario,
                MultiwaveAudit = _enemyWaves is null ? null : new(MultiwaveRuleVersion,
                    _enemyWaves.Select(wave => (IReadOnlyList<DungeonBattleActorSnapshot>)wave.Select(Snapshot).ToArray()).ToArray(),
                    _waves.AsReadOnly(), _totalRounds, _wave),
                FinalHealthByPosition = _actors.ToDictionary(actor => actor.Position, actor => actor.Hp),
                EnemyStunnedRoundsByPosition = _enemyStunnedRounds.ToDictionary(pair => pair.Key, pair => pair.Value),
                RandomDraws = _random.AsReadOnly(), Targets = _targets.AsReadOnly(), Effects = _effects.AsReadOnly()
            };
        }
    }

    private static ulong Whole(decimal amount) => checked((ulong)decimal.Floor(amount));
    private static void ValidateSkill(BattleSkillDefinition skill)
    {
        if (skill.Id == 0 || skill.Effects.Count == 0) throw new InvalidDataException("Battle skill has no identity or effects.");
        foreach (var effect in skill.Effects)
        {
            var basis = effect.Kind switch
            {
                BattleSkillEffectKind.Damage or BattleSkillEffectKind.Heal or BattleSkillEffectKind.AdditionalDamage or
                    BattleSkillEffectKind.Burn or BattleSkillEffectKind.Poison or BattleSkillEffectKind.Freeze or
                    BattleSkillEffectKind.HealOverTime or BattleSkillEffectKind.HiddenWeaponDamage => BattleEffectBasis.SourceAttack,
                BattleSkillEffectKind.ExtraHealing => BattleEffectBasis.PrimaryHealing,
                BattleSkillEffectKind.RepeatDamage => BattleEffectBasis.PreviousTheoreticalDamage,
                BattleSkillEffectKind.Lifesteal => BattleEffectBasis.ActualHpLoss,
                BattleSkillEffectKind.Stun or BattleSkillEffectKind.Property or BattleSkillEffectKind.Invincible or
                    BattleSkillEffectKind.Immunity or BattleSkillEffectKind.DispelBuffs or BattleSkillEffectKind.ClearDebuffs or
                    BattleSkillEffectKind.ClearDamageOverTime or BattleSkillEffectKind.Anger or
                    BattleSkillEffectKind.PhysicalReflect or BattleSkillEffectKind.MagicReflect or BattleSkillEffectKind.FixedDamage or BattleSkillEffectKind.Lethal => BattleEffectBasis.None,
                _ => throw new InvalidDataException($"Skill {skill.Id} has unknown effect {effect.Kind}.")
            };
            if (effect.Basis != basis || effect.Percent < 0 || effect.Flat < 0 || effect.ChancePercent is < 0 or > 100)
                throw new InvalidDataException($"Skill {skill.Id}/{effect.Kind} has inconsistent magnitude, chance or explicit basis.");
            if (effect.Kind == BattleSkillEffectKind.FixedDamage && effect.Percent != 0 ||
                effect.Kind == BattleSkillEffectKind.Lethal && (effect.Percent != 0 || effect.Flat != 0))
                throw new InvalidDataException($"Skill {skill.Id}/{effect.Kind} contains unused damage parameters.");
            if (IsTick(effect.Kind) || effect.Kind is BattleSkillEffectKind.Stun or BattleSkillEffectKind.Property or
                BattleSkillEffectKind.Immunity or BattleSkillEffectKind.Invincible or BattleSkillEffectKind.PhysicalReflect or BattleSkillEffectKind.MagicReflect)
                if (effect.Duration < 1 || effect.DurationSource == BattleDurationSource.None)
                    throw new InvalidDataException($"Skill {skill.Id}/{effect.Kind} has no explicit duration policy.");
        }
    }
    private static bool IsDot(BattleSkillEffectKind kind) => kind is BattleSkillEffectKind.Burn or BattleSkillEffectKind.Poison or BattleSkillEffectKind.Freeze;
    private static bool IsTick(BattleSkillEffectKind kind) => IsDot(kind) || kind == BattleSkillEffectKind.HealOverTime;
    private static bool Negative(BattleSkillEffect effect) => IsDot(effect.Kind) || effect.Kind == BattleSkillEffectKind.Stun ||
        effect.Kind == BattleSkillEffectKind.Property && effect.AttributePercent < 0 ||
        effect.Kind == BattleSkillEffectKind.Anger && effect.AngerDelta < 0;
    private static uint StatusDefinition(BattleSkillEffect effect) => checked((uint)EffectType(effect) * 100 + AttributeId(effect));
    // Original LegacyBattleEffectCatalog.AttributeWordTexture maps these recovered presentation attributes.
    private static uint AttributeId(BattleSkillEffect effect) => effect.Attribute switch
    {
        BattleSkillAttribute.None => 0, BattleSkillAttribute.Attack => 5, BattleSkillAttribute.Defense or BattleSkillAttribute.PhysicalDefense => 6,
        BattleSkillAttribute.MagicDefense => 7,
        BattleSkillAttribute.Hit => 8, BattleSkillAttribute.Dodge => 9, BattleSkillAttribute.Critical => 10,
        BattleSkillAttribute.AntiCritical => 11, BattleSkillAttribute.DamageAdd => effect.AttributePercent >= 0 ? 12u : 13u,
        BattleSkillAttribute.DamageReduce => effect.AttributePercent >= 0 ? 15u : 14u,
        _ => throw new InvalidDataException("Unknown battle attribute.")
    };
    private static BattleEffectType EffectType(BattleSkillEffect effect) => effect.Kind switch
    {
        BattleSkillEffectKind.Stun => BattleEffectType.Stun, BattleSkillEffectKind.Burn => BattleEffectType.Burn,
        BattleSkillEffectKind.Poison => BattleEffectType.Poison, BattleSkillEffectKind.Freeze => BattleEffectType.Freeze,
        BattleSkillEffectKind.HealOverTime => BattleEffectType.HealOverTime, BattleSkillEffectKind.Property => BattleEffectType.Property,
        BattleSkillEffectKind.Invincible => BattleEffectType.Invincible, BattleSkillEffectKind.Immunity => BattleEffectType.Immunity,
        BattleSkillEffectKind.Anger => effect.AngerDelta >= 0 ? BattleEffectType.IncreaseAnger : BattleEffectType.DecreaseAnger,
        BattleSkillEffectKind.PhysicalReflect => BattleEffectType.PhysicalReflect, BattleSkillEffectKind.MagicReflect => BattleEffectType.MagicReflect,
        _ => throw new InvalidDataException("Effect has no status/anger protocol mapping: " + effect.Kind)
    };
}
