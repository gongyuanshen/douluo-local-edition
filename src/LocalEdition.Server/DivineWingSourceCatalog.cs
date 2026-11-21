using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.DivineWing.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record DivineWingRefineSkill(uint SkillId, uint PassiveId, IReadOnlyDictionary<string, decimal> Attributes);

public sealed class DivineWingSourceCatalog
{
    public const string Folder = "divine-wing-source-v1";
    public const string Version = Folder;
    public const string PolicyVersion = "personal-divine-wing-execution-v1";
    public const string CatalogSha256 = "48BEC08F8E7A36FC898EC7549734175E3E3DD661E8B67FB83084443402DAAC9B";
    public const string SourceSha256 = "4C474AA00CEEAA529A7B4923E08C5584F643316ECA4FF6922B7990324FAE3DA5";
    public const string PolicySha256 = "60A45BD9A9EAF3F8761314420606C56D2087D5B0CEFB94439C10FE80C1DAA7CE";
    public const string ManifestSha256 = "791D27737C0DD265DF876D732B2C298B396B7C10EE2C3FCC696E49D99BE5ABEB";
    public const string ItemDefinitionsSha256 = "A319F2F6566CFDC6871F4067E2C64A4F1231846ECF66FD3F3C8F93BD9BA4B2B5";
    public const string VisualDefinitionsSha256 = "009E20ACEC5F025123FADF0CD46DDD7F4EE0746804C9073F2697C2946B6E2ACD";
    private readonly DivineWingClientCatalog _source;
    private readonly Dictionary<uint, DivineWingDefinition> _definitions;
    private readonly Dictionary<(uint Level, bool Breakthrough), DivineWingStrengthenLevel> _strengthen;
    private readonly Dictionary<uint, DivineWingRefineLevel> _refine;
    private readonly Dictionary<(uint Series, uint Star), DivineWingEclosionPresentationLevel> _eclosion;
    private readonly Dictionary<(uint Series, uint Star), uint[]> _weights = [];
    private readonly Dictionary<uint, DivineWingRefineSkill> _skills = [];
    private readonly Dictionary<uint, uint[]> _skillIds = [];
    private readonly uint[] _multipliers;
    private readonly ClientItemDefinition[] _extraDefinitions;
    public static DivineWingSourceCatalog Shared { get; } = new();
    public DivineWingClientCatalog Source => _source.Clone();
    public IReadOnlyList<ClientItemDefinition> ExtraDefinitions => _extraDefinitions.Select(row => row.Clone()).ToArray();

    private DivineWingSourceCatalog()
    {
        _source = DivineWingClientCatalog.Parser.ParseFrom(Read("DivineWing.original.bytes", CatalogSha256));
        _definitions = _source.Definitions.ToDictionary(row => row.DefinitionId);
        _strengthen = _source.StrengthenLevels.ToDictionary(row => (row.Level, row.Breakthrough));
        _refine = _source.RefineLevels.ToDictionary(row => row.Level);
        _eclosion = _source.EclosionLevels.ToDictionary(row => (row.Series, row.Star));
        using var source = JsonDocument.Parse(Read("DivineWing.source.json", SourceSha256));
        using var policy = JsonDocument.Parse(Read("DivineWing.policy.json", PolicySha256));
        using var items = JsonDocument.Parse(Read("DivineWing.items.json", ItemDefinitionsSha256));
        _extraDefinitions = items.RootElement.EnumerateArray().Select(row => JsonParser.Default.Parse<ClientItemDefinition>(row.GetRawText())).ToArray();
        if (!_extraDefinitions.Select(row => row.DefinitionId).SequenceEqual(new uint[] { 60478, 60479, 60480 }) ||
            !_extraDefinitions.Select(row => row.SellPrice).SequenceEqual(new ulong[] { 100, 900, 900 }) ||
            !_extraDefinitions.Select(row => row.Quality).SequenceEqual(new uint[] { 4, 5, 6 }) ||
            _extraDefinitions.Any(row => row.Category != ItemCategory.General || row.UseMode != ItemUseMode.ChoiceOne ||
                row.QuickUseType != 3 || row.PresentationUiId != 2029 || row.ChoiceOptions.Count != 2))
            throw new InvalidDataException("Divine-wing nested-box definitions differ from their three exact source identities and complete choice consumers.");
        if (_source.SchemaVersion != 1 || _source.FeatureOpenLevel != 85 || _definitions.Count != 14 ||
            _strengthen.Count != 396 || _refine.Count != 51 || _eclosion.Count != 14 || _source.Gems.Count != 280 ||
            source.RootElement.GetProperty("ruleVersion").GetString() != Version ||
            policy.RootElement.GetProperty("policyVersion").GetString() != PolicyVersion)
            throw new InvalidDataException("Divine-wing original source closure or approved policy identity differs.");
        foreach (var row in source.RootElement.GetProperty("eclosion").EnumerateArray())
        {
            var key = (row.GetProperty("series").GetUInt32(), row.GetProperty("star").GetUInt32());
            var weights = row.GetProperty("weights").EnumerateArray().Select(value => value.GetUInt32()).ToArray();
            if (!_eclosion.ContainsKey(key) || weights.Length != 3 || weights.Any(value => value == 0) || weights.Sum(value => value) != 100 ||
                row.GetProperty("baseExperience").GetUInt32() != 5)
                throw new InvalidDataException("Divine-wing eclosion literal weights/experience differ.");
            _weights.Add(key, weights);
        }
        foreach (var row in source.RootElement.GetProperty("refineSkills").EnumerateArray())
        {
            var id = row.GetProperty("skillId").GetUInt32();
            _skills.Add(id, new(id, row.GetProperty("passiveId").GetUInt32(),
                row.GetProperty("attributes").EnumerateObject().ToDictionary(value => value.Name, value => value.Value.GetDecimal())));
        }
        foreach (var row in source.RootElement.GetProperty("definitions").EnumerateArray())
        {
            var id = row.GetProperty("definitionId").GetUInt32();
            var activations = row.GetProperty("skills").EnumerateArray().ToArray();
            var ids = activations.Select(value => value.GetProperty("skillId").GetUInt32()).ToArray();
            if (!activations.Select(value => value.GetProperty("level").GetUInt32()).SequenceEqual(new uint[] { 10, 20, 30, 40, 50 }) ||
                !_definitions[id].RefineSkillIds.SequenceEqual(ids) || ids.Any(value => !_skills.ContainsKey(value)) ||
                _definitions[id].Series != row.GetProperty("series").GetUInt32())
                throw new InvalidDataException("Divine-wing refine skills differ from the exact original definition/series/activation sequence.");
            _skillIds.Add(id, ids);
        }
        _multipliers = policy.RootElement.GetProperty("eclosion").GetProperty("multiplierBasisPoints").EnumerateArray()
            .Select(value => value.GetUInt32()).ToArray();
        if (_weights.Count != 14 || _skills.Count != 10 || _skillIds.Count != 14 ||
            !_multipliers.SequenceEqual(new uint[] { 10000, 15000, 20000 }))
            throw new InvalidDataException("Divine-wing execution source closure or approved multiplier values differ.");
    }

    public DivineWingDefinition Definition(uint id) => _definitions[id].Clone();
    public bool ContainsDefinition(uint id) => _definitions.ContainsKey(id);
    public DivineWingDefinition InitialDefinition(uint fragmentId) => _source.Definitions.Single(row => row.FragmentItemId == fragmentId && row.FragmentComposeCount != 0).Clone();
    public DivineWingStrengthenLevel StrengthenRule(uint level, bool breakthrough) => _strengthen[(level, breakthrough)].Clone();
    public DivineWingRefineLevel RefineRule(uint level) => _refine[level].Clone();
    public uint RefineMaterialExperience(uint itemId) => _source.RefineMaterialExperience[_source.RefineMaterialIds.IndexOf(itemId)];
    public DivineWingEclosionPresentationLevel EclosionRule(uint series, uint star) => _eclosion[(series, star)].Clone();
    public IReadOnlyList<uint> EclosionWeights(uint series, uint star) => Array.AsReadOnly(_weights[(series, star)]);
    public DivineWingAdvanceLevel AdvanceRule(uint definitionId) => _source.AdvanceLevels.Single(row => row.DefinitionId == definitionId).Clone();
    public DivineWingGemDefinition Gem(uint definitionId) => _source.Gems.Single(row => row.DefinitionId == definitionId).Clone();
    public DivineWingInlayRule InlayRule(uint definitionId) => _source.InlayRules.Single(row => row.DefinitionId == definitionId).Clone();
    public DivineWingGemRemoveCost RemoveCost(uint gemLevel) => _source.RemoveCosts.Single(row => row.GemLevel == gemLevel).Clone();
    public uint Capacity(uint vipLevel) => _source.InventoryCapacities.Single(row => row.VipLevel == vipLevel).InstanceCapacity;

    public void AppendItems(ClientItemCatalog catalog)
    {
        foreach (var definition in _extraDefinitions)
        {
            var templateId = definition.DefinitionId switch { 60478 => 40499u, 60479 => 40504u, 60480 => 40509u,
                _ => throw new InvalidDataException("Unknown divine-wing nested-box source identity.") };
            if (definition.IconAssetId != catalog.Definitions.Single(row => row.DefinitionId == templateId).IconAssetId ||
                catalog.Definitions.Any(row => row.DefinitionId == definition.DefinitionId))
                throw new InvalidDataException("Divine-wing nested box collides with a retained item or differs from its exact retained original icon.");
            catalog.Definitions.Add(definition.Clone());
        }
    }

    public (uint MultiplierBasisPoints, ulong Experience) EclosionOutcome(uint series, uint star, int sample)
    {
        var weights = _weights[(series, star)];
        if (sample < 0 || sample >= weights.Sum(value => value)) throw new ArgumentOutOfRangeException(nameof(sample));
        uint end = 0;
        for (var i = 0; i < weights.Length; i++)
        {
            end = checked(end + weights[i]);
            if (sample < end) return (_multipliers[i], 5UL * _multipliers[i] / 10000);
        }
        throw new InvalidDataException("Divine-wing weighted source does not cover its validated sample.");
    }

    public IReadOnlyDictionary<string, decimal> Attributes(DivineWingInstance item)
    {
        var definition = _definitions[item.DivineWingDefinitionId];
        var values = new Dictionary<string, decimal>();
        Add(values, definition.BaseAttributes);
        foreach (var row in _source.StrengthenLevels.Where(row => row.Level < item.StrengthenLevel ||
            row.Level == item.StrengthenLevel && (!row.Breakthrough || item.StrengthenLevel <= item.BreakthroughLevel * 10)))
            Add(values, row.QualityAttributes.Single(value => value.Quality == definition.Quality).Attributes);
        Add(values, definition.RefineAttributesPerLevel, item.RefineLevel);
        foreach (var skill in ActiveSkills(item)) Add(values, skill.Attributes);
        foreach (var row in _source.EclosionLevels.Where(row => row.Series == definition.Series && row.Star <= item.EclosionLevel))
        {
            Add(values, row.ProgressAttributes);
            Add(values, row.CompletedAttributes);
        }
        if (item.EclosionExperience != 0 && item.EclosionLevel < definition.Quality)
        {
            // Huanghun's published projector uses the current quality row for partial progress.
            var current = _eclosion[(definition.Series, definition.Quality)];
            Add(values, current.ProgressAttributes, item.EclosionExperience / (decimal)current.MaximumExperience);
        }
        uint gemLevel = 0;
        foreach (var id in item.GemDefinitionIds.Where(id => id != 0))
        {
            var gem = _source.Gems.Single(row => row.DefinitionId == id);
            Add(values, gem.Attributes);
            gemLevel = checked(gemLevel + gem.Level);
        }
        foreach (var row in _source.ResonanceLevels.Where(row => row.RequiredTotalGemLevel <= gemLevel)) Add(values, row.Attributes);
        return values;
    }

    public void Apply(DivineWingInstance item)
    {
        var values = Attributes(item);
        ulong Flat(string key) => checked((ulong)decimal.Floor(values.GetValueOrDefault(key)));
        uint Basis(string key) => checked((uint)decimal.Floor(values.GetValueOrDefault(key) * 10000m));
        item.Attributes = new()
        {
            Attack = Flat("atk"), Health = Flat("maxhp"), PhysicalDefense = Flat("def"), MagicDefense = Flat("mdef"),
            AttackBasisPoints = Basis("atkpercent"), HealthBasisPoints = Basis("maxhppercent"),
            PhysicalDefenseBasisPoints = Basis("defpercent"), MagicDefenseBasisPoints = Basis("mdefpercent"),
            HitBasisPoints = Basis("hit"), DodgeBasisPoints = Basis("dodge"), CriticalBasisPoints = Basis("crichance"),
            AntiCriticalBasisPoints = Basis("anticrichance"), EvilDamageAddBasisPoints = Basis("damadde"),
            EvilDamageReduceBasisPoints = Basis("hurtsube"), GoodDamageAddBasisPoints = Basis("damaddshan"),
            BeastDamageAddBasisPoints = Basis("damaddshou"), NeutralDamageAddBasisPoints = Basis("damaddzhongli"),
            GoodDamageReduceBasisPoints = Basis("hurtsubshan"), BeastDamageReduceBasisPoints = Basis("hurtsubshou"),
            NeutralDamageReduceBasisPoints = Basis("hurtsubzhongli")
        };
    }

    public IReadOnlyDictionary<string, decimal> HeroAttributes(EnterWorldResponse world, ulong heroInstanceId)
    {
        var values = new Dictionary<string, decimal>();
        foreach (var item in Equipped(world, heroInstanceId)) Add(values, Attributes(item));
        return values;
    }

    public IReadOnlyList<uint> BattlePassiveIds(DivineWingInstance item) => ActiveSkills(item)
        .Where(skill => skill.PassiveId != 0).Select(skill => skill.PassiveId).ToArray();
    public IReadOnlyList<uint> BattlePassiveIds(EnterWorldResponse world, ulong heroInstanceId) => Equipped(world, heroInstanceId)
        .SelectMany(BattlePassiveIds).ToArray();

    private static IEnumerable<DivineWingInstance> Equipped(EnterWorldResponse world, ulong heroId) => world.DivineWings
        .SelectMany(block => block.BaselineChunk.DivineWings).Where(item => item.OwnerHeroInstanceId == heroId);

    private IEnumerable<DivineWingRefineSkill> ActiveSkills(DivineWingInstance item) => _skillIds[item.DivineWingDefinitionId]
        .Take(checked((int)item.RefineLevel / 10)).Select(id => _skills[id]);

    private static void Add(Dictionary<string, decimal> target, IReadOnlyDictionary<string, decimal> values, decimal factor = 1)
    {
        foreach (var (key, value) in values) target[key] = target.GetValueOrDefault(key) + value * factor;
    }

    private static void Add(Dictionary<string, decimal> target, DivineWingAttributeSet value, decimal factor = 1)
    {
        Add(target, new Dictionary<string, decimal>
        {
            ["atk"] = value.Attack, ["maxhp"] = value.Health, ["def"] = value.PhysicalDefense, ["mdef"] = value.MagicDefense,
            ["atkpercent"] = value.AttackBasisPoints / 10000m, ["maxhppercent"] = value.HealthBasisPoints / 10000m,
            ["defpercent"] = value.PhysicalDefenseBasisPoints / 10000m, ["mdefpercent"] = value.MagicDefenseBasisPoints / 10000m,
            ["hit"] = value.HitBasisPoints / 10000m, ["dodge"] = value.DodgeBasisPoints / 10000m,
            ["crichance"] = value.CriticalBasisPoints / 10000m, ["anticrichance"] = value.AntiCriticalBasisPoints / 10000m,
            ["damadde"] = value.EvilDamageAddBasisPoints / 10000m, ["hurtsube"] = value.EvilDamageReduceBasisPoints / 10000m,
            ["damaddshan"] = value.GoodDamageAddBasisPoints / 10000m, ["damaddshou"] = value.BeastDamageAddBasisPoints / 10000m,
            ["damaddzhongli"] = value.NeutralDamageAddBasisPoints / 10000m, ["hurtsubshan"] = value.GoodDamageReduceBasisPoints / 10000m,
            ["hurtsubshou"] = value.BeastDamageReduceBasisPoints / 10000m, ["hurtsubzhongli"] = value.NeutralDamageReduceBasisPoints / 10000m
        }, factor);
    }

    private static byte[] Read(string name, string expected)
    {
        using var stream = typeof(DivineWingSourceCatalog).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException($"Missing embedded divine-wing source: {name}.");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != expected) throw new InvalidDataException($"Divine-wing source hash differs: {name}.");
        return bytes;
    }
}
