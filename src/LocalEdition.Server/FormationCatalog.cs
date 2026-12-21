using System.Text.Json;
using DLHH.Protocol.Formation.V1;

namespace LocalEdition.Server;

public sealed class FormationCatalog
{
    private readonly Dictionary<uint, uint> _factions;
    private readonly Dictionary<uint, Affinity[]> _affinities;

    // HeroGrowth has verified this exact formation source.
    internal FormationCatalog(JsonElement formation)
    {
        var definitions = formation.GetProperty("partners").EnumerateArray().ToArray();
        _factions = definitions.ToDictionary(row => row.GetProperty("definitionId").GetUInt32(),
            row => row.GetProperty("faction").GetUInt32());
        _affinities = definitions.ToDictionary(row => row.GetProperty("definitionId").GetUInt32(),
            row => row.GetProperty("affinities").EnumerateArray()
                .Select(affinity => new Affinity(
                    affinity.GetProperty("combination").GetString()!,
                    affinity.GetProperty("requiredDefinitionIds").EnumerateArray().Select(id => id.GetUInt32()).ToArray(),
                    affinity.GetProperty("attributes").EnumerateObject().ToDictionary(value => value.Name, value => value.Value.GetDecimal())))
                .ToArray());
        foreach (var rainbowId in new[] { DivinitySourceCatalog.MaleRainbowDefinitionId, DivinitySourceCatalog.FemaleRainbowDefinitionId })
        {
            var fallbackId = DivinitySourceCatalog.GrowthFallbackDefinition(rainbowId);
            _factions.Add(rainbowId, _factions[fallbackId]);
            _affinities.Add(rainbowId, _affinities[fallbackId]);
        }
    }

    public uint Faction(uint definitionId) => _factions[definitionId];

    internal IReadOnlyDictionary<string, decimal> Attributes(HeroSummary receiver, IReadOnlyList<HeroSummary> primary,
        IReadOnlySet<uint> affinityDefinitions, IReadOnlySet<uint> equipmentDefinitions, PartnerCatalog partners)
    {
        var attributes = new Dictionary<string, decimal>();
        void Add(string attribute, decimal value)
        {
            attributes.TryGetValue(attribute, out var current);
            attributes[attribute] = current + value;
        }
        foreach (var affinity in _affinities[receiver.HeroDefinitionId])
            if (affinity.Combination switch
                {
                    "partner" => affinity.RequiredDefinitions.All(affinityDefinitions.Contains),
                    "equip" => affinity.RequiredDefinitions.All(equipmentDefinitions.Contains),
                    _ => throw new InvalidDataException($"Unsupported affinity combination {affinity.Combination}.")
                })
                foreach (var attribute in affinity.Attributes) Add(attribute.Key, attribute.Value);
        // The receiver's growth path includes its own self-applicable talents, including its own aura, once.
        foreach (var effect in ApplicableTalents(receiver, primary.Where(hero => hero.HeroInstanceId != receiver.HeroInstanceId), partners))
            if (effect.Attribute is not ("initialrage" or "rageperturn")) Add(effect.Attribute, effect.Value);
        return attributes;
    }

    public IReadOnlyList<PartnerTalentEffect> BattleTalents(HeroSummary receiver, IReadOnlyList<HeroSummary> active,
        PartnerCatalog partners) => ApplicableTalents(receiver, active, partners)
        .Where(effect => effect.Attribute is "initialrage" or "rageperturn")
        .Concat(receiver.GoldAdvanced ? new[]{new PartnerTalentEffect(0, PartnerTalentTarget.Self, "initialrage", SoulSpiritCatalog.Shared.InitialRage(receiver))} : []).ToArray();

    private IEnumerable<PartnerTalentEffect> ApplicableTalents(HeroSummary receiver, IEnumerable<HeroSummary> casters, PartnerCatalog partners)
    {
        var faction = Faction(receiver.HeroDefinitionId);
        foreach (var caster in casters)
            foreach (var effect in partners.Talents.Effects(partners.ActiveTalentIds(caster)))
                if (PartnerTalentCatalog.AppliesTo(effect, faction, caster.HeroInstanceId == receiver.HeroInstanceId))
                    yield return effect;
    }

    private sealed record Affinity(string Combination, uint[] RequiredDefinitions, IReadOnlyDictionary<string, decimal> Attributes);
}
