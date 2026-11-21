using System.Text.Json;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.SoulBone.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SoulBoneRobService
{
    private static BattleCombatant RestoreBattleActor(DungeonBattleActorSnapshot actor)
    {
        HiddenWeaponBattleCatalog.ValidateFrozen(actor);
        DivineWingBattleProfile.ValidateFrozen(actor);
        SoulWeaponBattleProfile.ValidateFrozen(actor);
        DressBattleProfile.ValidateFrozen(actor);
        DungeonBattleSimulation.ValidateLateSnapshot(actor);
        if (actor.RageProfile is null || actor.HitBonusPartsPerMillion is null || actor.FusionIdentityId is null ||
            actor.SuperCombinedActivation is null || actor.EquipmentPassiveSkillIds is null || actor.SoulBonePassives is null ||
            actor.EffectImmunities is null || actor.EquipmentPassiveRuleVersion != EquipmentBattlePassives.RuleVersion ||
            actor.SoulBonePassiveRuleVersion != SoulBoneBattlePassives.RuleVersion || actor.SoulBonePassiveSourceSha256 != SoulBoneCatalog.ManifestSha256)
            throw new InvalidDataException("New soul-bone robbery actor lacks its complete source simulation inputs or passive provenance.");
        return new(HeroSummary.Parser.ParseFrom(actor.HeroSnapshot), actor.Position, actor.Faction, actor.ModelId, actor.DisplayQuality,
            actor.PhysicalDamage, actor.Skills, actor.InitialRage, actor.RoundRage, actor.RageProfile,
            actor.HitBonusPartsPerMillion.Value, actor.FusionIdentityId.Value, actor.Boss)
        {
            SuperCombinedActivation = actor.SuperCombinedActivation.Value, EquipmentPassiveSkillIds = actor.EquipmentPassiveSkillIds,
            EquipmentResonance=actor.EquipmentResonance,
            SoulBonePassives = actor.SoulBonePassives, InitialCurrentHp = actor.InitialCurrentHp, EffectImmunities = actor.EffectImmunities,
            // Engine.Finish explicitly encodes an empty normal-action cycle as null.
            NormalActionCycle = actor.NormalActionCycle ?? [], HiddenWeapon = actor.HiddenWeapon,SoulCoreBase=actor.SoulCoreBase,Title=actor.Title,NightMarketBuffs=actor.NightMarketBuffs,DivineWing=actor.DivineWing,SoulWeapon=actor.SoulWeapon,Dress=actor.Dress
        };
    }

    private static void ValidateFrozenBattle(SoulBoneRobBattleEvidence battle, RobSoulBoneRequest request)
    {
        var actors = battle.Actors.Select(RestoreBattleActor).ToArray();
        foreach (var actor in actors.Where(row => row.Position is >= 7 and <= 12))
        {
            var middle = actor.Position == 8;
            if (!actor.PhysicalDamage || actor.HitBonusPartsPerMillion != -20000 || actor.FusionIdentityId != (middle ? 22101u : 0u) ||
                actor.RoundRage != 0 || actor.InitialRage != 1 || actor.Boss || actor.InitialCurrentHp is not null ||
                actor.Faction != 0 || actor.ModelId != (middle ? 22101u : 21451u) || actor.DisplayQuality != (middle ? 4u : 2u) ||
                actor.RageProfile != new BattleRageProfile(1000, 4, 2) || actor.SuperCombinedActivation != BattleSuperCombinedActivation.NotApplicable ||
                actor.EquipmentPassiveSkillIds.Count != 0 || actor.SoulBonePassives.Count != 0 || actor.EffectImmunities.Count != 0 || actor.NormalActionCycle.Count != 0)
                throw new InvalidDataException("Frozen robbery NPC actor differs from the complete approved source template, scaling or passive contract.");
        }
        var cursor = 0;
        var replay = DungeonBattleSimulation.Simulate(BattleId(request.ActionId, battle.Sequence),
            new BattleScenario(101, SoulBoneRobCatalog.Version) { BattleType = 6 }, actors, upper =>
            {
                if (cursor >= battle.RandomDraws.Count || battle.RandomDraws[cursor].UpperBound != upper)
                    throw new InvalidDataException("Frozen robbery RNG tape is missing or reordered at the actual engine draw.");
                return battle.RandomDraws[cursor++].Value;
            });
        if (cursor != battle.RandomDraws.Count || !replay.Script.ToByteArray().SequenceEqual(battle.FrozenScript) ||
            !Same(replay.Actors, battle.Actors) || !Same(replay.Draws, battle.Draws) || !Same(replay.Impacts, battle.Impacts) ||
            !Same(replay.AttributeDraws, battle.AttributeDraws) || !Same(replay.RandomDraws, battle.RandomDraws) ||
            !Same(replay.Targets, battle.Targets) || !Same(replay.Effects, battle.Effects) ||
            !Same(replay.FinalHealthByPosition.OrderBy(row => row.Key).ToArray(), battle.FinalHealthByPosition.OrderBy(row => row.Key).ToArray()))
            throw new InvalidDataException("Frozen robbery script or complete ordered execution evidence differs from a real engine replay of its exact actor inputs and RNG tape.");
    }

    private static bool Same<T>(T left, T right) => JsonSerializer.SerializeToUtf8Bytes(left).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right));
}
