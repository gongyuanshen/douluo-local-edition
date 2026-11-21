using DLHH.Protocol.Formation.V1;

namespace LocalEdition.Server;

public static class FormationRules
{
    // Original GatewayFormationViewStore: six main slots followed by six reinforcement slots.
    private static readonly uint[] UnlockLevels = [0, 2, 3, 9, 16, 25, 30, 35, 40, 45, 50, 55];

    public static string? Error(FormationSnapshot? formation, IReadOnlyList<HeroSummary> heroes, uint playerLevel)
    {
        if (formation is null || formation.FormationId != 1 || formation.MainHeroInstanceIds.Count != 6 ||
            formation.ReinforcementHeroInstanceIds.Count != 6 || formation.BattlePositions.Count != 6)
            return "Formation must have ID 1 and exactly six main, reinforcement and battle-position entries.";
        if (formation.MainHeroInstanceIds[0] != 1)
            return "The protagonist must remain in main formation slot 1.";
        if (formation.BattlePositions.Any(position => position is < 1 or > 6) ||
            formation.BattlePositions.Distinct().Count() != 6)
            return "Battle positions must be a permutation of formation slots 1 through 6.";

        var owned = heroes.ToDictionary(hero => hero.HeroInstanceId);
        var instances = new HashSet<ulong>();
        var definitions = new HashSet<uint>();
        var slots = formation.MainHeroInstanceIds.Concat(formation.ReinforcementHeroInstanceIds).ToArray();
        for (var index = 0; index < slots.Length; index++)
        {
            var id = slots[index];
            if (id == 0) continue;
            if (playerLevel < UnlockLevels[index])
                return $"Formation slot {index + 1} requires player level {UnlockLevels[index]}.";
            if (!owned.TryGetValue(id, out var hero))
                return $"Formation references hero instance {id}, which is not owned.";
            // Original FormationServerStore excludes ExperienceType == 1 from formation candidates.
            if (PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId) || PartnerCatalog.IsWhiteMaterialDefinition(hero.HeroDefinitionId))
                return $"Experience-material instance {id} cannot occupy a formation slot.";
            if (!instances.Add(id))
                return $"Hero instance {id} occupies more than one formation slot.";
            if (!definitions.Add(hero.HeroDefinitionId))
                return $"Hero definition {hero.HeroDefinitionId} occupies more than one formation slot.";
        }
        return null;
    }
}
