using System.Text.Json;
using DLHH.Protocol.Formation.V1;

namespace LocalEdition.Server;

public sealed record AwakeningLevelRow(uint Level, uint MinimumLevel, ulong BoundCoinCost, uint PillItemId,
    ulong PillCost, uint SamePartnerCost, IReadOnlyList<uint> ItemIds);
public sealed record AwakeningItemRow(uint DefinitionId, string Name, uint Color,
    IReadOnlyDictionary<string, decimal> Attributes, ulong RecipeCoinCost,
    IReadOnlyList<CultivationCost> Materials, ulong DecomposeReturn);
public sealed record AwakeningAttributes(IReadOnlyDictionary<string, decimal> Total,
    IReadOnlyDictionary<string, decimal> Equipped);

public sealed class AwakeningCatalog
{
    public const uint MaximumLevel = AwakeningExtensionCatalog.MaximumLevel;
    public const uint ExtensionItemId = AwakeningExtensionCatalog.ExtensionItemId;

    private readonly Dictionary<(uint Profile, uint Level), AwakeningLevelRow> _levels;
    private readonly Dictionary<uint, AwakeningItemRow> _items;
    private readonly Dictionary<(uint Profile, uint Level), IReadOnlyDictionary<string, decimal>> _growth;
    private readonly Dictionary<uint, IReadOnlyDictionary<uint, IReadOnlyDictionary<string, decimal>>> _milestones;
    private readonly Dictionary<uint, (uint Profile, uint Multiplier, bool IsStarter, bool Available)> _heroes;
    public IReadOnlyCollection<AwakeningItemRow> Items => _items.Values;

    // The development document has already passed HeroGrowth's exact source-hash verification.
    internal AwakeningCatalog(JsonElement development, string? catalogRoot = null)
    {
        uint[] qualityMultipliers = [8, 10, 13, 18, 20, 23, 28, DivinitySourceCatalog.RainbowAwakeningMultiplier];
        _heroes = development.GetProperty("partners").EnumerateArray()
            .Where(row => DivinitySourceCatalog.IsProtagonistDefinition(row.GetProperty("definitionId").GetUInt32()) ||
                PartnerCatalog.IsWhiteMaterialDefinition(row.GetProperty("definitionId").GetUInt32()) ||
                !row.GetProperty("isStarter").GetBoolean() && row.GetProperty("color").GetUInt32() == 2 && row.GetProperty("experienceType").GetUInt32() == 0 ||
                !row.GetProperty("isStarter").GetBoolean() && row.GetProperty("fragmentDefinitionId").GetUInt32() > 0)
            .ToDictionary(row => row.GetProperty("definitionId").GetUInt32(), row =>
            {
                var starter = row.GetProperty("isStarter").GetBoolean();
                var multiplier = qualityMultipliers[checked((int)row.GetProperty("color").GetUInt32() - 1)];
                return (row.GetProperty("juexingId").GetUInt32(), starter ? Math.Max(20u, multiplier) : multiplier,
                    starter, row.GetProperty("featureOpen")[5].GetUInt32() != 0);
            });
        foreach (var rainbowId in new[] { DivinitySourceCatalog.MaleRainbowDefinitionId, DivinitySourceCatalog.FemaleRainbowDefinitionId })
        {
            var fallback = _heroes[DivinitySourceCatalog.GrowthFallbackDefinition(rainbowId)];
            _heroes.Add(rainbowId, (fallback.Profile, DivinitySourceCatalog.RainbowAwakeningMultiplier, fallback.IsStarter, fallback.Available));
        }
        // LegacyPartnerAwakeningLevelGate: the sixth gate also covers levels 61 through 140.
        uint[] requiredLevels = [50, 60, 70, 80, 90, 120];
        _levels = development.GetProperty("awakeningProfiles").EnumerateArray().SelectMany(profile =>
            profile.GetProperty("levels").EnumerateArray().Select(row =>
            {
                var level = row.GetProperty("level").GetUInt32();
                var gateIndex = Math.Min(requiredLevels.Length - 1, checked((int)(level - 1) / 10));
                return (Profile: profile.GetProperty("profileId").GetUInt32(), Row: new AwakeningLevelRow(level,
                    requiredLevels[gateIndex], row.GetProperty("boundCoinCost").GetUInt64(),
                    row.GetProperty("pillItemId").GetUInt32(), row.GetProperty("pillCost").GetUInt64(),
                    row.GetProperty("samePartnerCost").GetUInt32(),
                    row.GetProperty("itemIds").EnumerateArray().Select(value => value.GetUInt32()).ToArray()));
            })).ToDictionary(value => (value.Profile, value.Row.Level), value => value.Row);
        var decomposeReturns = development.GetProperty("awakeningDecomposeReturns").EnumerateArray()
            .Select(value => value.GetUInt64()).ToArray();
        _items = development.GetProperty("awakeningCommodities").EnumerateArray().Select(row =>
        {
            var values = row.GetProperty("attributes").EnumerateArray().Select(value => value.GetDecimal()).ToArray();
            var recipe = row.GetProperty("recipe");
            var color = row.GetProperty("color").GetUInt32();
            return new AwakeningItemRow(row.GetProperty("definitionId").GetUInt32(), row.GetProperty("name").GetString()!,
                color, new Dictionary<string, decimal>
                {
                    ["maxhp"] = values[0], ["atk"] = values[1], ["def"] = values[2], ["mdef"] = values[3]
                }, recipe.GetProperty("boundCoinCost").GetUInt64(),
                recipe.GetProperty("materials").EnumerateArray().Select(material => new CultivationCost(
                    material.GetProperty("definitionId").GetUInt32(), material.GetProperty("quantity").GetUInt64())).ToArray(),
                decomposeReturns[checked((int)color - 1)]);
        }).ToDictionary(row => row.DefinitionId);
        _growth = development.GetProperty("awakeningGrowthProfiles").EnumerateArray().SelectMany(profile =>
            profile.GetProperty("levels").EnumerateArray().Select(row => (Profile: profile.GetProperty("profileId").GetUInt32(),
                Level: row.GetProperty("level").GetUInt32(), Attributes: (IReadOnlyDictionary<string, decimal>)new Dictionary<string, decimal>
                {
                    ["atk"] = row.GetProperty("attack").GetDecimal(), ["maxhp"] = row.GetProperty("maxHp").GetDecimal(),
                    ["def"] = row.GetProperty("defense").GetDecimal(), ["mdef"] = row.GetProperty("magicDefense").GetDecimal()
                }))).ToDictionary(row => (row.Profile, row.Level), row => row.Attributes);
        var milestoneMaps = development.GetProperty("awakeningMilestoneProfiles").EnumerateArray().ToDictionary(
            profile => profile.GetProperty("profileId").GetUInt32(), profile =>
                profile.GetProperty("milestones").EnumerateArray().ToDictionary(
                    row => row.GetProperty("level").GetUInt32(), row => (IReadOnlyDictionary<string, decimal>)row.GetProperty("attributes")
                        .EnumerateObject().ToDictionary(value => value.Name, value => value.Value.GetDecimal())));

        // Merge standalone verified 71-140 extension catalog without altering the base 0-70 catalog hash.
        var extension = AwakeningExtensionCatalog.Load(catalogRoot);
        var extItem = extension.ExtensionItem;
        _items.Add(extItem.DefinitionId, new AwakeningItemRow(
            extItem.DefinitionId, extItem.Name, extItem.Color, extItem.Attributes,
            extItem.RecipeCoinCost, extItem.Materials, extItem.DecomposeReturn));
        foreach (var (key, row) in extension.Levels) _levels.Add(key, row);
        foreach (var (key, row) in extension.Growth) _growth.Add(key, row);
        foreach (var (profileId, extMilestones) in extension.Milestones)
        {
            var map = milestoneMaps[profileId];
            foreach (var (level, attrs) in extMilestones) map.Add(level, attrs);
        }
        _milestones = milestoneMaps.ToDictionary(
            kv => kv.Key, kv => (IReadOnlyDictionary<uint, IReadOnlyDictionary<string, decimal>>)kv.Value);
    }

    public AwakeningLevelRow Level(uint nextLevel) => _levels[(5, nextLevel)];
    public AwakeningLevelRow Level(uint definitionId, uint nextLevel) => _levels[(_heroes[definitionId].Profile, nextLevel)];
    public bool IsAvailable(uint definitionId) => _heroes[definitionId].Available;
    public AwakeningItemRow Item(uint definitionId) => _items[definitionId];

    public void Validate(HeroSummary hero)
    {
        ValidateShape(hero);
        if (!_heroes.TryGetValue(hero.HeroDefinitionId, out var source) ||
            source.IsStarter != (hero.HeroInstanceId == 1) || hero.HeroInstanceId == 0)
            throw new InvalidDataException("Saved awakening hero identity has no supported source definition.");
        if (!source.Available)
        {
            if (hero.AwakeningLevel != 0 || hero.AwakeningItemIds.Any(id => id != 0) ||
                hero.AwakeningAttack != 0 || hero.AwakeningHealth != 0 || hero.AwakeningPhysicalDefense != 0 || hero.AwakeningMagicDefense != 0 ||
                hero.AwakeningAttackBasisPoints != 0 || hero.AwakeningHealthBasisPoints != 0 ||
                hero.AwakeningPhysicalDefenseBasisPoints != 0 || hero.AwakeningMagicDefenseBasisPoints != 0)
                throw new InvalidDataException("Saved awakening exists on a source-disabled ordinary partner.");
            return;
        }
        if (hero.AwakeningLevel == MaximumLevel) return;
        var next = Level(hero.HeroDefinitionId, hero.AwakeningLevel + 1);
        for (var index = 0; index < 4; index++)
            if (hero.AwakeningItemIds[index] != 0 && hero.AwakeningItemIds[index] != next.ItemIds[index])
                throw new InvalidDataException($"Saved awakening equipment differs from its next-level source slot at position {index + 1}.");
    }

    internal static void ValidateShape(HeroSummary hero)
    {
        if (hero.AwakeningLevel > MaximumLevel || hero.AwakeningItemIds.Count != 4)
            throw new InvalidDataException($"Saved awakening requires a level from 0 through {MaximumLevel} and exactly four equipment slots.");
        if (hero.AwakeningLevel == MaximumLevel && hero.AwakeningItemIds.Any(id => id != 0))
            throw new InvalidDataException("Saved maximum-level awakening must have four empty equipment slots.");
    }

    public AwakeningAttributes GetAttributes(HeroSummary hero)
    {
        var equipped = new[] { "atk", "maxhp", "def", "mdef" }.ToDictionary(key => key, _ => 0m);
        foreach (var itemId in hero.AwakeningItemIds.Where(id => id != 0))
            foreach (var value in Item(itemId).Attributes) equipped[value.Key] += value.Value;
        var total = new Dictionary<string, decimal>(equipped)
        {
            ["atkpercent"] = 0m, ["maxhppercent"] = 0m, ["defpercent"] = 0m, ["mdefpercent"] = 0m
        };
        if (hero.AwakeningLevel > 0)
        {
            // Use original quality, not the visual red quality gained through fengshen.
            var source = _heroes[hero.HeroDefinitionId];
            foreach (var value in _growth[(source.Profile, hero.AwakeningLevel)]) total[value.Key] += value.Value * source.Multiplier;
            foreach (var milestone in _milestones[source.Profile].Where(row => row.Key <= hero.AwakeningLevel))
                foreach (var value in milestone.Value) total[value.Key] += value.Value;
        }
        return new AwakeningAttributes(total, equipped);
    }
}
