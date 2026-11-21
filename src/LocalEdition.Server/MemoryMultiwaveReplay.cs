using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Formation.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public static class MemoryMultiwaveReplay
{
    public static void Validate(SavedDungeonBattle saved,
        IReadOnlyList<IReadOnlyList<BattleCombatant>> expectedEnemyWaves)
    {
        if (saved.AuditVersion != 5 || saved.StageId is null or 0 ||
            saved.MultiwaveAudit is not { EnemyWaves: not null, Waves: not null, ActualWaves: > 0, TotalRounds: > 0 } ||
            saved.Actors is null || saved.RandomDraws is null || saved.AttributeDraws is null ||
            saved.Targets is null || saved.Effects is null || saved.Draws is null || saved.Impacts is null ||
            saved.MultiwaveAudit.RuleVersion != DungeonBattleSimulation.MultiwaveRuleVersion ||
            expectedEnemyWaves.Count == 0 || saved.MultiwaveAudit.EnemyWaves.Count != expectedEnemyWaves.Count)
            throw new InvalidDataException("Committed memory battle is missing its complete multiwave replay contract.");

        var expectedPlan = expectedEnemyWaves.Select(wave =>
            (IReadOnlyList<DungeonBattleActorSnapshot>)wave.OrderBy(actor => actor.Position).Select(Snapshot).ToArray()).ToArray();
        RequireSame(saved.MultiwaveAudit.EnemyWaves, expectedPlan, "complete planned source teams");
        RequireSame(saved.Actors.Where(actor => actor.Position is >= 7 and <= 12).ToArray(), expectedPlan[0], "first source team");
        var players = saved.Actors.Where(actor => actor.Position <= 6 || actor.HiddenWeapon is not null).Select(Restore).ToArray();
        if (players.Length == 0 || players.Where(actor => actor.HiddenWeapon is null).Select(actor => actor.Hero.HeroInstanceId).Distinct().Count() != players.Count(actor => actor.HiddenWeapon is null))
            throw new InvalidDataException("Committed memory battle has no unique initial player identities.");
        ValidateInitialFormation(saved, players);

        BattleResult response;
        try { response = BattleResult.Parser.ParseFrom(saved.Response); }
        catch (InvalidProtocolBufferException error)
        { throw new InvalidDataException("Committed memory battle response is not a valid protocol payload.", error); }
        if (response.BattleId == 0 || response.Compression != BattleScriptCompression.Gzip)
            throw new InvalidDataException("Committed memory battle has no actual gzip frozen script identity.");
        using var compressed = new MemoryStream(response.FrozenScript.ToByteArray());
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using var uncompressed = new MemoryStream();
        gzip.CopyTo(uncompressed);
        var frozen = uncompressed.ToArray();
        if (frozen.Length != response.FrozenScriptUncompressedSize ||
            !SHA256.HashData(frozen).AsSpan().SequenceEqual(response.FrozenScriptSha256.Span))
            throw new InvalidDataException("Committed memory battle frozen script length or hash differs.");

        var cursor = 0;
        var replay = DungeonBattleSimulation.SimulateMultiwave(response.BattleId,
            new(saved.StageId.Value, saved.RuleVersion)
                { BattleType = 4, MultiwaveRuleVersion = DungeonBattleSimulation.MultiwaveRuleVersion },
            players, expectedEnemyWaves, maximum =>
            {
                if (cursor >= saved.RandomDraws.Count)
                    throw new InvalidDataException("Committed memory battle random trace ended before real execution.");
                var draw = saved.RandomDraws[cursor++];
                if (draw.UpperBound != maximum || draw.Value < 0 || draw.Value >= maximum)
                    throw new InvalidDataException("Committed memory battle random trace differs from the requested source range.");
                return draw.Value;
            });
        if (cursor != saved.RandomDraws.Count)
            throw new InvalidDataException("Committed memory battle contains unused random samples.");
        if (!replay.Script.ToByteArray().AsSpan().SequenceEqual(frozen))
            throw new InvalidDataException("Committed memory battle frozen stream differs from exact same-engine replay.");
        RequireSame(saved.Actors, replay.Actors, "initial actor snapshots");
        RequireSame(saved.MultiwaveAudit, replay.MultiwaveAudit!, "planned teams and all actual state boundaries");
        RequireSame(saved.RandomDraws, replay.RandomDraws, "contextual random trace");
        RequireSame(saved.Draws, replay.Draws, "stun trace");
        RequireSame(saved.AttributeDraws, replay.AttributeDraws, "attribute trace");
        RequireSame(saved.Impacts, replay.Impacts, "actual damage trace");
        RequireSame(saved.Targets, replay.Targets, "target trace");
        RequireSame(saved.Effects, replay.Effects, "effect trace");
    }

    private static void ValidateInitialFormation(SavedDungeonBattle saved, IReadOnlyList<BattleCombatant> players)
    {
        if (saved.Formation is null || saved.FormationHeroes is null)
            throw new InvalidDataException("Committed memory battle is missing its frozen initial formation and roster.");
        FormationSnapshot formation;
        HeroSummary[] heroes;
        try
        {
            formation = FormationSnapshot.Parser.ParseFrom(saved.Formation);
            heroes = saved.FormationHeroes.Select(bytes => HeroSummary.Parser.ParseFrom(bytes)).ToArray();
        }
        catch (InvalidProtocolBufferException error)
        { throw new InvalidDataException("Committed memory battle has an invalid frozen initial formation/hero snapshot.", error); }
        var protagonist = heroes.SingleOrDefault(hero => hero.HeroInstanceId == 1)
            ?? throw new InvalidDataException("Committed memory battle has no frozen protagonist.");
        if (heroes.Select(hero => hero.HeroInstanceId).Distinct().Count() != heroes.Length)
            throw new InvalidDataException("Committed memory battle repeats a frozen roster identity.");
        var invalid = FormationRules.Error(formation, heroes, protagonist.Level);
        if (invalid is not null) throw new InvalidDataException("Committed memory initial formation: " + invalid);
        if (!protagonist.ToByteArray().AsSpan().SequenceEqual(saved.Protagonist) ||
            saved.Position != DungeonBattleSimulation.PositionOf(formation, 1))
            throw new InvalidDataException("Committed memory protagonist reward-level snapshot or position differs from the frozen formation.");
        if (!formation.MainHeroInstanceIds.Where(id => id != 0).Order().SequenceEqual(players.Where(player => player.HiddenWeapon is null).Select(player => player.Hero.HeroInstanceId).Order()))
            throw new InvalidDataException("Committed memory initial actors differ from the frozen active formation identities.");
        foreach (var actor in saved.Actors!.Where(actor => actor.Position <= 6))
        {
            var hero = HeroSummary.Parser.ParseFrom(actor.HeroSnapshot);
            var source = heroes.SingleOrDefault(row => row.HeroInstanceId == hero.HeroInstanceId);
            if (source is null || !source.ToByteArray().AsSpan().SequenceEqual(actor.HeroSnapshot) ||
                actor.Position != DungeonBattleSimulation.PositionOf(formation, hero.HeroInstanceId))
                throw new InvalidDataException($"Committed memory actor {actor.Position} differs from its exact frozen roster snapshot or battle permutation.");
        }
    }

    private static BattleCombatant Restore(DungeonBattleActorSnapshot actor)
    {
        HiddenWeaponBattleCatalog.ValidateFrozen(actor);
        DivineWingBattleProfile.ValidateFrozen(actor);
        SoulWeaponBattleProfile.ValidateFrozen(actor);
        DressBattleProfile.ValidateFrozen(actor);
        if (actor.RageProfile is null || actor.HitBonusPartsPerMillion is null || actor.FusionIdentityId is null ||
            actor.SuperCombinedActivation is null || actor.EffectImmunities is null || actor.EquipmentPassiveSkillIds is null ||
            actor.EquipmentPassiveRuleVersion != EquipmentBattlePassives.RuleVersion || actor.SoulBonePassives is null ||
            actor.SoulBonePassiveRuleVersion != SoulBoneBattlePassives.RuleVersion ||
            actor.SoulBonePassiveSourceSha256 != SoulBoneCatalog.ManifestSha256)
            throw new InvalidDataException($"Committed memory actor {actor.Position} has incomplete explicit skills/passives/rage provenance.");
        HeroSummary hero;
        try { hero = HeroSummary.Parser.ParseFrom(actor.HeroSnapshot); }
        catch (InvalidProtocolBufferException error)
        { throw new InvalidDataException($"Committed memory actor {actor.Position} has an invalid initial hero snapshot.", error); }
        DungeonBattleSimulation.ValidateLateSnapshot(actor);
        return new(hero, actor.Position, actor.Faction, actor.ModelId, actor.DisplayQuality, actor.PhysicalDamage,
            actor.Skills, actor.InitialRage, actor.RoundRage, actor.RageProfile,
            actor.HitBonusPartsPerMillion.Value, actor.FusionIdentityId.Value, actor.Boss)
        {
            InitialCurrentHp = actor.InitialCurrentHp, SuperCombinedActivation = actor.SuperCombinedActivation.Value,
            EquipmentPassiveSkillIds = actor.EquipmentPassiveSkillIds, SoulBonePassives = actor.SoulBonePassives,
            EquipmentResonance=actor.EquipmentResonance,
            EffectImmunities = actor.EffectImmunities,
            // Snapshot format explicitly uses null for the absent optional normal cycle.
            NormalActionCycle = actor.NormalActionCycle is null ? [] : actor.NormalActionCycle, HiddenWeapon = actor.HiddenWeapon,SoulCoreBase=actor.SoulCoreBase,Title=actor.Title,NightMarketBuffs=actor.NightMarketBuffs,DivineWing=actor.DivineWing,SoulWeapon=actor.SoulWeapon,Dress=actor.Dress
        };
    }

    private static DungeonBattleActorSnapshot Snapshot(BattleCombatant actor) => new(actor.Hero.ToByteArray(), actor.Position,
        actor.Faction, actor.ModelId, actor.DisplayQuality, actor.PhysicalDamage, actor.Skills,
        actor.InitialRage, actor.RoundRage, actor.Boss)
    {
        RageProfile = actor.RageProfile, HitBonusPartsPerMillion = actor.EffectiveHitBonusPartsPerMillion,
        FusionIdentityId = actor.EffectiveFusionIdentityId, SuperCombinedActivation = actor.SuperCombinedActivation,
        EquipmentPassiveSkillIds = actor.EquipmentPassiveSkillIds.ToArray(), EquipmentPassiveRuleVersion = EquipmentBattlePassives.RuleVersion,
        EquipmentResonance=actor.EquipmentResonance,
        EquipmentLateRuleVersion=DungeonBattleSimulation.HasLateEquipment(actor)?EquipmentCatalog.LateVersion:null,
        EquipmentLateSourceSha256=DungeonBattleSimulation.HasLateEquipment(actor)?EquipmentCatalog.LateManifestSha256:null,
        SoulBonePassives = actor.SoulBonePassives.ToArray(), SoulBonePassiveRuleVersion = SoulBoneBattlePassives.RuleVersion,
        SoulBonePassiveSourceSha256 = SoulBoneCatalog.ManifestSha256, InitialCurrentHp = actor.InitialCurrentHp,
        NormalActionCycle = actor.NormalActionCycle.Count == 0 ? null : actor.NormalActionCycle.ToArray(),
        SoulCoreBase=actor.SoulCoreBase,Title=actor.Title,NightMarketBuffs=actor.NightMarketBuffs,DivineWing=actor.DivineWing,SoulWeapon=actor.SoulWeapon,Dress=actor.Dress,EffectImmunities = actor.EffectImmunities.ToArray()
    };

    private static void RequireSame<T>(T actual, T expected, string context)
    {
        if (!JsonSerializer.SerializeToUtf8Bytes(actual).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(expected)))
            throw new InvalidDataException("Committed memory battle differs from exact replay: " + context + ".");
    }
}
