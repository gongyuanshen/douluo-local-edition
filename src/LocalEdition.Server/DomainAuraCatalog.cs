using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Growth.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed class DomainAuraCatalog
{
    public const string SourceSha256 = EquipmentCatalog.CatalogSha256;
    private static readonly string[] AttributeNames = ["atk", "maxhp", "def", "mdef", "defpercent", "mdefpercent"];
    private readonly Dictionary<uint, uint> _colors;
    private readonly AuraRow[] _rows;
    public uint OpenLevel { get; }
    private readonly uint _requiredCount;
    private readonly uint _minimumColor;

    public DomainAuraCatalog(string catalogRoot)
    {
        var bytes = File.ReadAllBytes(Path.Combine(catalogRoot, "GameCatalog.bytes"));
        if (Convert.ToHexString(SHA256.HashData(bytes)) != SourceSha256)
            throw new InvalidDataException("Domain aura requires the pinned Huanghun GameCatalog source.");
        var game = ClientGameCatalog.Parser.ParseFrom(bytes);
        using var misc = JsonDocument.Parse(game.MiscGrowthSourceJson.ToByteArray());
        using var development = JsonDocument.Parse(game.PartnerDevelopmentSourceJson.ToByteArray());
        var policy = misc.RootElement.GetProperty("domainAuraPolicy");
        OpenLevel = policy.GetProperty("openLevel").GetUInt32();
        _requiredCount = policy.GetProperty("requiredReinforcementCount").GetUInt32();
        _minimumColor = policy.GetProperty("minimumPartnerColor").GetUInt32();
        _colors = development.RootElement.GetProperty("partners").EnumerateArray()
            .ToDictionary(row => row.GetProperty("definitionId").GetUInt32(), row => row.GetProperty("color").GetUInt32());
        _rows = misc.RootElement.GetProperty("domainAuraRules").EnumerateArray().Select(row => new AuraRow(
            row.GetProperty("level").GetUInt32(), row.GetProperty("requiredPartnerLevel").GetUInt32(),
            row.GetProperty("attributes").EnumerateArray().Select(value => value.GetDecimal()).ToArray())).OrderBy(row => row.Level).ToArray();
    }

    public DomainAura State(EnterWorldResponse world, ulong heroId)
    {
        // Ownership is checked by the service entrance. The source aura level is shared, without receiver-specific promotion.
        var state = new DomainAura { Unlocked = world.Profile.Baseline.Role.Level >= OpenLevel };
        var row = ActiveRow(world);
        state.Level = row?.Level ?? 0;
        state.Attributes.Add(row is null ? new double[AttributeNames.Length] : row.Attributes.Select(value => (double)value));
        return state;
    }

    public IReadOnlyDictionary<string, decimal> GetAttributes(EnterWorldResponse world, HeroSummary targetHero, decimal domainAuraBonus)
    {
        var result = new Dictionary<string, decimal>();
        if (!world.Formation.Baseline.Formations.Single().MainHeroInstanceIds.Contains(targetHero.HeroInstanceId)) return result;
        var row = ActiveRow(world);
        if (row is null) return result;
        for (var index = 0; index < AttributeNames.Length; index++) result.Add(AttributeNames[index], row.Attributes[index] * (1m + domainAuraBonus));
        return result;
    }

    private AuraRow? ActiveRow(EnterWorldResponse world)
    {
        if (world.Profile.Baseline.Role.Level < OpenLevel) return null;
        var ids = world.Formation.Baseline.Formations.Single().ReinforcementHeroInstanceIds;
        if (ids.Count != _requiredCount || ids.Any(id => id == 0)) return null;
        var owned = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToDictionary(hero => hero.HeroInstanceId);
        var reinforcements = ids.Select(id => owned[id]).ToArray();
        if (reinforcements.Any(hero => _colors[hero.HeroDefinitionId] < _minimumColor)) return null;
        var minimum = reinforcements.Min(hero => hero.Level);
        return _rows.LastOrDefault(row => row.RequiredLevel <= minimum);
    }

    private sealed record AuraRow(uint Level, uint RequiredLevel, decimal[] Attributes);
}
