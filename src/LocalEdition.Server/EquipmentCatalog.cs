using System.Security.Cryptography;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Equipment.V1;

namespace LocalEdition.Server;

public sealed partial class EquipmentCatalog
{
    public const string Version = "huanghun-equipment-v1";
    public const string CatalogSha256 = "292646EA24DF080EF5B8F281A6A10DB8A7D33EE7FF2A4A1B2A9C9947244CF8F1";
    public const string RecoveryVersion = "personal-equipment-recovery-v2";
    public const string RecoveryManifestSha256 = "FE4BA9514172A2BC790A3BBEC54D85AFAE85AD3B302827623739F9DBF4B01432";
    public string SourceSha256 => CatalogSha256;
    private readonly Dictionary<uint, EquipmentDefinition> _definitions;
    private readonly Dictionary<uint, EquipmentStrengthenLevelDefinition> _strengthen;
    private readonly Dictionary<uint, EquipmentRefineLevelDefinition> _refine;
    private readonly Dictionary<uint, EquipmentRefineMaterialDefinition> _materials;
    private readonly Dictionary<uint, EquipmentRefineSkillDefinition> _skills;
    private readonly Dictionary<uint, EquipmentSetDefinition> _sets;
    private readonly Dictionary<uint, EquipmentRecycleDefinition> _recycle;
    private readonly Dictionary<uint, uint> _fragmentCounts;
    private readonly StrengthenMasterDefinition[] _masters;
    public IReadOnlyList<EquipmentDefinition> Definitions { get; }
    public IReadOnlyList<EquipmentRefineMaterialDefinition> RefineMaterials { get; }
    public uint MaximumStrengthenLevel { get; }
    public uint MaximumRefineLevel { get; }
    public ulong RebirthDiamondCost { get; }
    public ulong DecomposeDiamondCost { get; }

    public EquipmentCatalog(string vendorDirectory) : this(File.ReadAllBytes(Path.Combine(vendorDirectory,"GameCatalog.bytes")),
        new EquipmentRefinementSource(vendorDirectory).Material,
        File.ReadAllBytes(Path.Combine(vendorDirectory,"historical-equipment-recovery/manifest.json")),
        File.ReadAllBytes(Path.Combine(vendorDirectory,"equipment-late-v2/manifest.json")),
        File.ReadAllBytes(Path.Combine(vendorDirectory,"equipment-late-v2/Policy.json"))) { }

    private EquipmentCatalog(byte[] bytes,EquipmentRefineMaterialDefinition crystal,byte[] recoveryManifest,byte[] lateManifest,byte[] latePolicy)
    {
        if (Convert.ToHexString(SHA256.HashData(bytes)) != CatalogSha256)
            throw new InvalidDataException("Equipment cultivation requires the pinned Huanghun GameCatalog source.");
        var game = ClientGameCatalog.Parser.ParseFrom(bytes);
        Definitions = game.EquipmentDefinitions.ToArray();
        RefineMaterials = game.EquipmentRefineMaterials.Append(crystal).ToArray();
        _definitions = Definitions.ToDictionary(row => row.DefinitionId);
        _strengthen = game.EquipmentStrengthenLevels.ToDictionary(row => row.Level);
        _refine = game.EquipmentRefineLevels.ToDictionary(row => row.Level);
        _materials = RefineMaterials.ToDictionary(row => row.ItemId);
        _skills = game.EquipmentRefineSkills.ToDictionary(row => row.DefinitionId);
        _sets = game.EquipmentSets.ToDictionary(row => row.DefinitionId);
        _recycle = game.EquipmentRecycle.ToDictionary(row => row.Quality);
        if (Convert.ToHexString(SHA256.HashData(recoveryManifest)) != RecoveryManifestSha256)
            throw new InvalidDataException("Equipment recovery requires the approved historical-recovery policy manifest.");
        // Explicit user-approved mapping, independent of the immutable Huanghun source table.
        var rainbowRecovery = _recycle[7].Clone();
        rainbowRecovery.Quality = 8;
        _recycle.Add(8, rainbowRecovery);
        _fragmentCounts = game.EquipmentFragmentCompose.ToDictionary(row => row.Quality, row => row.RequiredCount);
        _masters = game.StrengthenMasters.Where(row => row.Position is "equipQH" or "equipJL" or "equipCL").ToArray();
        MaximumStrengthenLevel = _strengthen.Keys.Max();
        MaximumRefineLevel = _refine.Keys.Max();
        RebirthDiamondCost = game.EquipmentRecoveryPolicy.RebirthDiamondCost;
        DecomposeDiamondCost = game.EquipmentRecoveryPolicy.DecomposeDiamondCost;
        InitializeLate(game,lateManifest,latePolicy);
    }

    internal static readonly Lazy<EquipmentCatalog> HistorySource=new(()=>{
        byte[] Read(string name){using var stream=typeof(EquipmentCatalog).Assembly.GetManifestResourceStream("EquipmentHistory."+name)??throw new InvalidDataException("Missing frozen equipment history source: "+name);using var output=new MemoryStream();stream.CopyTo(output);return output.ToArray();}
        if(Convert.ToHexString(SHA256.HashData(Read("paid-policy-v3.json")))!=EquipmentService.PaidHistoryPolicySha256)throw new InvalidDataException("Embedded actual equipment payment policy changed.");
        var manifest=Read("crystal-manifest.json");
        if(Convert.ToHexString(SHA256.HashData(manifest))!=EquipmentRefinementSource.ManifestSha256)throw new InvalidDataException("Embedded equipment crystal source changed.");
        using var json=System.Text.Json.JsonDocument.Parse(manifest);var material=Read("RefineMaterial.json");
        if(!Convert.ToHexString(SHA256.HashData(material)).Equals(json.RootElement.GetProperty("outputs").GetProperty("RefineMaterial.json").GetString(),StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Embedded refinement material source changed.");
        return new(Read("GameCatalog.bytes"),Google.Protobuf.JsonParser.Default.Parse<EquipmentRefineMaterialDefinition>(System.Text.Encoding.UTF8.GetString(material)),Read("recovery-manifest.json"),Read("late-manifest.json"),Read("Policy.json"));
    });

    public EquipmentDefinition Definition(uint definitionId) => _definitions[definitionId];

    // Huanghun LegacyEquipmentData.QualityValue uses the highest published quality column for color eight.
    // Both original growth arrays contain columns 1..7; this preserves that explicit consumer rule.
    private static int QualityColumn(uint quality) => checked((int)(quality == 8 ? 7 : quality) - 1);
    public ulong StrengthenCost(uint nextLevel, uint quality) => _strengthen[nextLevel].SoulCoinCostByQuality[QualityColumn(quality)];
    public ulong RefineRequiredExperience(uint nextLevel, uint quality) => _refine[nextLevel].RequiredExperienceByQuality[QualityColumn(quality)];
    public ulong RefineMaterialExperience(uint itemId) => _materials[itemId].Experience;
    public EquipmentRecycleDefinition Recycle(uint quality) => _recycle[quality];
    public uint FragmentComposeCount(uint quality) => _fragmentCounts[quality];

    public void Validate(EquipmentInstance item)
    {
        if (!_definitions.TryGetValue(item.EquipmentDefinitionId, out var definition) ||
            item.EquipmentInstanceId == 0 || item.Slot != (EquipmentSlot)definition.Slot || item.Quality != definition.Quality)
            throw new InvalidDataException($"Saved equipment {item.EquipmentInstanceId} does not match its published definition, slot or quality.");
        if (item.Level is 0 || item.Level > MaximumStrengthenLevel || item.Experience != 0 ||
            item.RefineLevel > MaximumRefineLevel ||
            item.RefineLevel < MaximumRefineLevel && item.RefineExperience >= RefineRequiredExperience(item.RefineLevel + 1, item.Quality))
            throw new InvalidDataException($"Saved equipment {item.EquipmentInstanceId} has an invalid growth level or experience cursor.");
        // Approved personal-edition contract: the final accepted batch retains all overflow at level 80.
        // ValidateInvestments accounts for it; reaching the cap prevents further refinement requests.
        ValidateLate(item);
    }

    // Return raw additions. HeroGrowth applies all hero/equipment percentages together, exactly once.
    public IReadOnlyDictionary<string, decimal> Attributes(EquipmentInstance item)
    {
        var definition = _definitions[item.EquipmentDefinitionId];
        var result = new Dictionary<string, decimal>();
        Add(result, definition.BaseAttributes);
        Add(result, definition.StrengthenPerLevel, item.Level - 1);
        Add(result, definition.RefinePerLevel, item.RefineLevel);
        foreach (var activation in definition.RefineSkillActivations.Where(row => row.Level <= item.RefineLevel))
            Add(result, _skills[activation.SkillDefinitionId].Attributes);
        AddLateAttributes(result, item);
        return result;
    }

    public IReadOnlyList<uint> PassiveSkills(EquipmentInstance item) => _definitions[item.EquipmentDefinitionId]
        .RefineSkillActivations.Where(row => row.Level <= item.RefineLevel && _skills[row.SkillDefinitionId].PassiveSkillId != 0)
        .GroupBy(row => row.Group).Select(group => _skills[group.MaxBy(row => row.Level)!.SkillDefinitionId].PassiveSkillId)
        .Concat(DuanjinPassive(item)).ToArray();

    public IReadOnlyDictionary<string, decimal> MasterAttributes(IEnumerable<EquipmentInstance> equipped,
        decimal strengthBonus = 0m, decimal refineBonus = 0m)
    {
        var items = equipped.ToArray();
        var result = new Dictionary<string, decimal>();
        // Four worn slots are a gameplay activation requirement; incomplete sets grant no master bonus.
        if (items.Length < 4) return result;
        var strengthen = items.Min(item => item.Level);
        var refine = items.Min(item => item.RefineLevel);
        var jewel = items.Min(item => item.JewelLevel);
        foreach (var group in _masters.Where(row => row.RequiredMinimumLevel <= (row.Position == "equipQH" ? strengthen : row.Position == "equipJL" ? refine : jewel))
            .GroupBy(row => row.Position))
            Add(result, group.MaxBy(row => row.RequiredMinimumLevel)!.Attributes,
                1m + (group.Key == "equipQH" ? strengthBonus : group.Key == "equipJL" ? refineBonus : 0m), preserveAnger: true);
        var resonance = Resonance(items);
        if(resonance is not null)
            foreach(var item in items)
                foreach(var attribute in RainbowAttributes(item))
                    result[attribute.Key]=result.GetValueOrDefault(attribute.Key)+attribute.Value*resonance.AttributeBonusRatePpm/1_000_000m;
        return result;
    }

    public IReadOnlyDictionary<string, decimal> SetAttributes(IEnumerable<EquipmentInstance> equipped)
    {
        var result = new Dictionary<string, decimal>();
        foreach (var group in equipped.GroupBy(item => _definitions[item.EquipmentDefinitionId].SetId))
            foreach (var bonus in _sets[group.Key].Bonuses.Where(row => row.RequiredCount <= group.Count()))
                Add(result, bonus.Attributes);
        return result;
    }

    public void Apply(EquipmentInstance item)
    {
        var attributes = Attributes(item);
        // Supported base, strengthen and refine rows have integral four-dimensional values and exact basis points.
        // Anger has no EquipmentAttributes wire field: it stays in raw Attributes for the battle initial-rage path.
        ulong Flat(string key) => attributes.TryGetValue(key, out var value) ? checked((ulong)value) : 0;
        uint BasisPoints(string key) => attributes.TryGetValue(key, out var value) ? checked((uint)(value * 10000m)) : 0;
        item.Attributes = new EquipmentAttributes
        {
            Attack = Flat("atk"), Health = Flat("maxhp"), PhysicalDefense = Flat("def"), MagicDefense = Flat("mdef"),
            AttackBasisPoints = BasisPoints("atkpercent"), HealthBasisPoints = BasisPoints("maxhppercent"),
            PhysicalDefenseBasisPoints = BasisPoints("defpercent"), MagicDefenseBasisPoints = BasisPoints("mdefpercent"),
            HitBasisPoints = BasisPoints("hit"), DodgeBasisPoints = BasisPoints("dodge"),
            CriticalBasisPoints = BasisPoints("crichance"), AntiCriticalBasisPoints = BasisPoints("anticrichance"),
            DamageAddBasisPoints = BasisPoints("damadd"), DamageReduceBasisPoints = BasisPoints("hurtsub")
        };
    }

    private static void Add(Dictionary<string, decimal> attributes, IEnumerable<EquipmentAttributeDefinition> additions,
        decimal factor = 1m, bool preserveAnger = false)
    {
        foreach (var row in additions)
        {
            var key = row.Type switch
            {
                EquipmentAttributeType.Attack => "atk", EquipmentAttributeType.Health => "maxhp",
                EquipmentAttributeType.PhysicalDefense => "def", EquipmentAttributeType.MagicDefense => "mdef",
                EquipmentAttributeType.AttackPercent => "atkpercent", EquipmentAttributeType.HealthPercent => "maxhppercent",
                EquipmentAttributeType.PhysicalDefensePercent => "defpercent", EquipmentAttributeType.MagicDefensePercent => "mdefpercent",
                EquipmentAttributeType.Hit => "hit", EquipmentAttributeType.Dodge => "dodge",
                EquipmentAttributeType.Critical => "crichance", EquipmentAttributeType.AntiCritical => "anticrichance",
                EquipmentAttributeType.DamageAdd => "damadd", EquipmentAttributeType.DamageReduce => "hurtsub",
                EquipmentAttributeType.Anger => "initialrage",
                _ => throw new InvalidDataException($"Unsupported published equipment attribute {row.Type}.")
            };
            attributes.TryGetValue(key, out var existing);
            attributes[key] = checked(existing + (decimal)row.Numerator / row.Denominator *
                (preserveAnger && key == "initialrage" ? 1m : factor));
        }
    }
}
