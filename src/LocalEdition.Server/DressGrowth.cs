using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public static class DressGrowth
{
    private static readonly uint[] TalentLevels = [40, 80, 120, 160, 200, 240, 300, 360];
    private static readonly DLHH.Protocol.Catalog.V1.DressCatalog Source = DressSourceCatalog.Shared.Data;

    public static IReadOnlyDictionary<string, decimal> Attributes(EnterWorldResponse world, ulong heroId, bool pvp = false)
    {
        var result = new Dictionary<string, decimal>();
        var lineup = world.Formation.Baseline.Formations.Single().MainHeroInstanceIds;
        var position = lineup.IndexOf(heroId) + 1;
        if (position == 0 || world.Dress.Baseline.Dresses.Count == 0) return result;
        void Add(string name, decimal value) => result[name] = result.GetValueOrDefault(name) + value;
        var worn = world.Dress.Baseline.Dresses.SingleOrDefault(row => row.DressId == world.Dress.Baseline.ActiveDressId);
        if (worn is not null)
        {
            var definition = Source.Definitions.Single(row => row.DefinitionId == worn.DressId);
            if (position == 1)
            {
                foreach (var attribute in definition.Attributes) Add(attribute.Name, (decimal)attribute.Value);
                var strengthen = Source.StrengthenLevels.Single(row => row.Level == worn.StrengthenLevel).Rows.Single(row => row.Quality == definition.Quality);
                Add("atk", strengthen.Attack); Add("maxhp", strengthen.Health);
                Add("def", strengthen.PhysicalDefense); Add("mdef", strengthen.MagicDefense);
            }
            if (worn.BreakthroughLevel != 0)
                foreach (var attribute in Source.BreakthroughLevels.Single(row => row.Level == worn.BreakthroughLevel)
                    .Qualities.Single(row => row.Quality == definition.Quality).Attributes)
                    Add(attribute.Name, (decimal)attribute.Value);
            for (var index = 0; index < definition.SkillStageIds.Count && worn.StrengthenLevel >= TalentLevels[index]; index++)
            {
                var talent = Source.Skills.Single(row => row.DefinitionId == definition.SkillStageIds[index]);
                if (talent.AddType == 100 || talent.AddType == 0 && position == 1)
                    foreach (var attribute in talent.Attributes) Add(attribute.Name, (decimal)attribute.Value);
            }
        }
        foreach (var set in Source.Sets)
        {
            var required = Source.Definitions.Count(row => row.SetId == set.DefinitionId);
            if (required == 0) continue;
            var pieces = world.Dress.Baseline.Dresses.Where(item => Source.Definitions.Single(row => row.DefinitionId == item.DressId).SetId == set.DefinitionId).ToArray();
            if (pieces.Length != required) continue;
            foreach (var attribute in pvp ? set.PvpAttributes : set.PveAttributes) Add(attribute.Name, (decimal)attribute.Value);
            var level = pieces.Min(row => row.BreakthroughLevel);
            foreach (var stage in set.BreakthroughStages.Where(row => row.Level <= level))
                foreach (var attribute in stage.Attributes) Add(attribute.Name, (decimal)attribute.Value);
        }
        return result;
    }
}
