using System.Text.Json;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed record TrainingMethod(uint Id, uint ItemId, ulong ItemCost, ulong CoinCost, ulong DiamondCost);
public sealed record TrainingTier(uint MinimumLevel, decimal[] Factors, int[] MinimumMillis, int[] MaximumMillis, int[] Weights);
public sealed record TrainingDefinition(uint Id, uint Color, decimal[] BaseAttributes);

public sealed class TrainingCatalog
{
    public const string SourceSha256 = "07AA8F8EFD7B94337315EDA93D4C2EC16356ADBADC35BA88913C19D199EAB430";
    private readonly Dictionary<uint, TrainingDefinition> definitions;
    private readonly Dictionary<uint, TrainingMethod> methods;
    private readonly Dictionary<uint, uint> counts;
    private readonly TrainingTier[] tiers;
    public IReadOnlyCollection<TrainingDefinition> Definitions => definitions.Values;
    public IReadOnlyCollection<TrainingMethod> Methods => methods.Values;
    public IReadOnlyList<TrainingTier> Tiers => tiers;

    // Both documents have already passed HeroGrowth's pinned source hashes.
    internal TrainingCatalog(JsonElement development, JsonElement formation)
    {
        var ordinary = formation.GetProperty("partners").EnumerateArray()
            .Where(row => !row.GetProperty("isStarter").GetBoolean() && row.GetProperty("experienceType").GetUInt32() == 0 &&
                row.GetProperty("color").GetUInt32() is >= 2 and <= 6)
            .Select(row => row.GetProperty("definitionId").GetUInt32()).ToHashSet();
        ordinary.UnionWith(DivinitySourceCatalog.ProtagonistDefinitions);
        definitions = development.GetProperty("partners").EnumerateArray()
            .Where(row => ordinary.Contains(row.GetProperty("definitionId").GetUInt32()))
            .Select(row => new TrainingDefinition(row.GetProperty("definitionId").GetUInt32(), row.GetProperty("color").GetUInt32(),
                new[] { "attack", "maxHp", "defense", "magicDefense" }
                    .Select(key => row.GetProperty("baseAttributes").GetProperty(key).GetDecimal()).ToArray()))
            .ToDictionary(row => row.Id);
        foreach (var rainbowId in new[] { DivinitySourceCatalog.MaleRainbowDefinitionId, DivinitySourceCatalog.FemaleRainbowDefinitionId })
        {
            var fallback = definitions[DivinitySourceCatalog.GrowthFallbackDefinition(rainbowId)];
            definitions.Add(rainbowId, new TrainingDefinition(rainbowId, DivinitySourceCatalog.RainbowProtagonistQuality, fallback.BaseAttributes));
        }
        methods = development.GetProperty("trainingMethods").EnumerateArray()
            .Select(row => new TrainingMethod(row.GetProperty("method").GetUInt32(), row.GetProperty("potionItemId").GetUInt32(),
                row.GetProperty("potionCost").GetUInt64(), row.GetProperty("boundCoinCost").GetUInt64(), row.GetProperty("diamondCost").GetUInt64()))
            .ToDictionary(row => row.Id);
        counts = development.GetProperty("trainingCounts").EnumerateArray()
            .ToDictionary(row => row.GetProperty("times").GetUInt32(), row => row.GetProperty("minimumVipLevel").GetUInt32());
        tiers = development.GetProperty("trainingLevels").EnumerateArray()
            .Select(row => new TrainingTier(row.GetProperty("minPartnerLevel").GetUInt32(),
                row.GetProperty("factors").EnumerateArray().Select(value => value.GetDecimal()).ToArray(),
                row.GetProperty("minValues").EnumerateArray().Select(Millis).ToArray(),
                row.GetProperty("maxValues").EnumerateArray().Select(Millis).ToArray(),
                row.GetProperty("randomWeights").EnumerateArray().Select(value => value.GetInt32()).ToArray()))
            .OrderBy(row => row.MinimumLevel).ToArray();
        if (definitions.Count != 225 || definitions.Values.Any(row => row.BaseAttributes.Any(value => value <= 0)) ||
            methods.Count != 3 || counts.Count != 3 || tiers.Length != 13 || tiers[0].MinimumLevel != 1 ||
            tiers.Any(row => row.Factors.Length != 7 || row.Factors.Any(value => value <= 0) || row.MinimumMillis.Length != 5 ||
                row.MaximumMillis.Length != 5 || row.Weights.Length != 5 || row.Weights.Any(weight => weight <= 0) ||
                row.MinimumMillis.Where((value, index) => value > row.MaximumMillis[index]).Any()))
            throw new InvalidDataException("Training source coverage, base attributes, bands or weights are inconsistent.");
    }

    private static int Millis(JsonElement value)
    {
        var scaled = value.GetDecimal() * 1000m;
        if (scaled != decimal.Truncate(scaled)) throw new InvalidDataException("Training source band is not an exact thousandth.");
        return checked((int)scaled);
    }

    public bool IsAvailable(uint definitionId) => definitions.ContainsKey(definitionId);
    public TrainingDefinition Definition(uint definitionId) => definitions[definitionId];
    public TrainingMethod Method(uint method) => methods[method];
    public uint MinimumVip(uint times) => counts[times];
    public TrainingTier Tier(uint level) => tiers.Last(row => row.MinimumLevel <= level);
    public int[] Caps(HeroSummary hero)
    {
        var definition = Definition(hero.HeroDefinitionId);
        var colorIndex = DivinitySourceCatalog.IsRainbowProtagonistDefinition(hero.HeroDefinitionId) ? 7 : checked((int)definition.Color);
        var factor = Tier(hero.Level).Factors[colorIndex - 1];
        return definition.BaseAttributes.Select(value => checked((int)decimal.Floor(value * factor))).ToArray();
    }

    public static int[] Totals(PartnerDevelopmentState state) =>
        [state.TrainingAttack, state.TrainingMaxHp, state.TrainingDefense, state.TrainingMagicDefense];
    public static int[] Deltas(PartnerTrainingPending proposal) =>
        [proposal.Attack, proposal.MaxHp, proposal.Defense, proposal.MagicDefense];

    public void Validate(HeroSummary hero, PartnerDevelopmentState state)
    {
        ValidateShape(state);
        var values = Totals(state);
        if (!IsAvailable(hero.HeroDefinitionId))
        {
            if (values.Any(value => value != 0) || state.TrainingPending is not null)
                throw new InvalidDataException($"Hero {hero.HeroInstanceId} is not an eligible training definition.");
            return;
        }
        var caps = Caps(hero);
        for (var index = 0; index < 4; index++)
            if (values[index] > caps[index])
                throw new InvalidDataException($"Hero {hero.HeroInstanceId} training attribute {index} exceeds its source cap.");
        if (state.TrainingPending is not null)
        {
            var changes = Deltas(state.TrainingPending);
            for (var index = 0; index < 4; index++)
                if ((long)values[index] + changes[index] < 0 || (long)values[index] + changes[index] > caps[index])
                    throw new InvalidDataException($"Hero {hero.HeroInstanceId} pending training attribute {index} is outside its source cap.");
        }
    }

    internal static void ValidateShape(PartnerDevelopmentState state)
    {
        if (Totals(state).Any(value => value < 0)) throw new InvalidDataException("Saved accepted training totals must be nonnegative.");
        if (state.TrainingPending is { } pending && (pending.Method is < 1 or > 3 ||
            pending.Times is not (1 or 5 or 10) || pending.CreatedAtMs == 0))
            throw new InvalidDataException("Saved training proposal has an invalid method, count or creation time.");
    }
}
