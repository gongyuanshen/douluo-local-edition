using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.SoulBone.V1;

namespace LocalEdition.Server;

public sealed class SoulBoneCatalog
{
    public const string Version = "personal-soul-bone-v1";
    public const string CatalogSha256 = "34B5104BCEE18775B3F63D0F43939CCAB4EC6A985E5E06584E3C08EF7934EDD8";
    public const string ManifestSha256 = "5FADAEA7C949AAED918C147693EA366C4AEB4D4C1E57E1BC8CB6214AA57F7316";
    public const string GameCatalogSha256 = "292646EA24DF080EF5B8F281A6A10DB8A7D33EE7FF2A4A1B2A9C9947244CF8F1";
    public string SourceSha256 => CatalogSha256;
    public SoulBoneClientCatalog Source { get; }
    public IReadOnlyDictionary<uint, SoulBoneDefinition> Definitions { get; }
    public IReadOnlyDictionary<uint, SoulBoneComposeRule> ComposeRules { get; }
    public IReadOnlyDictionary<uint, InventoryBoxRule> Boxes { get; }
    private readonly Dictionary<uint, SoulBoneStrengthenLevel> _strengthen;
    private readonly Dictionary<uint, SoulBoneRefineLevel> _refine;
    private readonly Dictionary<uint, SoulBoneRefineSkillDefinition> _skills;
    private readonly Dictionary<uint, SoulBoneSpiritLevel> _spirit;
    private readonly Dictionary<uint, SoulBoneForgeLevel> _forge;
    private readonly StrengthenMasterDefinition[] _masters;

    public uint MaximumStrengthenLevel => 80;
    public uint MaximumRefineLevel => 40;
    public uint MaximumSpiritLevel => 18;
    public uint MaximumForgeLevel => 25;
    public ulong RecoveryDiamondCost => Source.Recovery.UnboundDiamondCost;
    public ulong ExperiencePackUnit => checked(Definitions[Source.Recovery.ExperienceDefinitionId].BaseExperience * Source.Recovery.ExperiencePerPack);

    public SoulBoneCatalog(string catalogRoot)
    {
        var root = Path.Combine(catalogRoot, "soul-bone");
        using var manifest = JsonDocument.Parse(ReadVerified(Path.Combine(root, "manifest.json"), ManifestSha256));
        var outputs = manifest.RootElement.GetProperty("outputs");
        ReadVerified(Path.Combine(root, "source-audit.json"), outputs.GetProperty("source-audit.json").GetString()!);
        using var boxes = JsonDocument.Parse(ReadVerified(Path.Combine(root, "SoulBoneBoxRules.json"), outputs.GetProperty("SoulBoneBoxRules.json").GetString()!));
        Boxes = boxes.RootElement.GetProperty("boxes").EnumerateArray().Select(row => new InventoryBoxRule(
            row.GetProperty("itemId").GetUInt32(), Enum.Parse<ItemUseMode>(row.GetProperty("mode").GetString()!),
            row.GetProperty("rewards").EnumerateArray().Select(reward => new ItemReward
            {
                RewardType = reward.GetProperty("rewardType").GetUInt32(), DefinitionId = reward.GetProperty("definitionId").GetUInt32(),
                Quantity = reward.GetProperty("quantity").GetUInt64(), OptionId = reward.GetProperty("optionId").GetUInt32()
            }).ToArray())).ToDictionary(row => row.ItemId);
        Source = SoulBoneClientCatalog.Parser.ParseFrom(ReadVerified(Path.Combine(root, "SoulBoneCatalog.bytes"), CatalogSha256));
        var game = ClientGameCatalog.Parser.ParseFrom(ReadVerified(Path.Combine(catalogRoot, "GameCatalog.bytes"), GameCatalogSha256));
        Definitions = Source.Definitions.ToDictionary(row => row.DefinitionId);
        ComposeRules = Source.ComposeRules.ToDictionary(row => row.SoulBoneDefinitionId);
        _strengthen = Source.StrengthenLevels.ToDictionary(row => row.Level);
        _refine = Source.RefineLevels.ToDictionary(row => row.Level);
        _skills = Source.RefineSkills.ToDictionary(row => row.DefinitionId);
        _spirit = Source.SpiritLevels.ToDictionary(row => row.Level);
        _forge = Source.ForgeLevels.ToDictionary(row => row.Level);
        _masters = game.StrengthenMasters.Where(row => row.Position is "fabaoQH" or "fabaoJL").ToArray();
        if (Source.SchemaVersion != 1 || Source.SourceSha256.Length != 32 || Definitions.Count != 33 || ComposeRules.Count != 21 ||
            _skills.Count != 54 || _masters.Length != 54 || Source.FeatureGates is null || Source.Recovery is null ||
            Source.RefineStoneItemId != 40017 || Source.Recovery.ExperiencePackItemId != 40050 ||
            Source.Recovery.PreviewTtlSeconds != 300 || RecoveryDiamondCost != 20 || ExperiencePackUnit != 50000 ||
            !_strengthen.Keys.Order().SequenceEqual(Enumerable.Range(1, 80).Select(value => (uint)value)) ||
            !_refine.Keys.Order().SequenceEqual(Enumerable.Range(1, 40).Select(value => (uint)value)) ||
            !_spirit.Keys.Order().SequenceEqual(Enumerable.Range(1, 18).Select(value => (uint)value)) ||
            !_forge.Keys.Order().SequenceEqual(Enumerable.Range(1, 25).Select(value => (uint)value)))
            throw new InvalidDataException("Pinned soul-bone catalog closure differs from the audited source.");
        foreach (var definition in Definitions.Values)
        {
            foreach (var attribute in definition.BaseAttributes.Concat(definition.StrengthenPerLevel)
                         .Concat(definition.RefinePerLevel).Concat(definition.ForgePerLevel).Concat(definition.SpiritStageAttributes))
                ValidateAttribute(attribute);
            foreach (var stage in definition.RefineSkills)
                if (!_skills.ContainsKey(stage.SkillDefinitionId) || stage.Level == 0 || stage.Level > MaximumRefineLevel)
                    throw new InvalidDataException($"Soul-bone {definition.DefinitionId} has an unknown refine stage.");
        }
    }

    public SoulBoneInstance Create(uint definitionId, ulong instanceId)
    {
        if (!Definitions.TryGetValue(definitionId, out var definition) || instanceId == 0)
            throw new InvalidDataException("Soul-bone creation requires a source definition and a nonzero allocated instance.");
        var result = new SoulBoneInstance
        {
            SoulBoneInstanceId = instanceId, SoulBoneDefinitionId = definitionId,
            Slot = (SoulBoneSlot)definition.Slot, Kind = (SoulBoneKind)definition.Kind,
            Quality = definition.Quality, Level = 1, TotalExperience = definition.BaseExperience
        };
        Apply(result);
        return result;
    }

    public void Validate(SoulBoneInstance item)
    {
        if (!Definitions.TryGetValue(item.SoulBoneDefinitionId, out var definition) || item.SoulBoneInstanceId == 0 ||
            item.Slot != (SoulBoneSlot)definition.Slot || item.Kind != (SoulBoneKind)definition.Kind || item.Quality != definition.Quality ||
            item.Level is < 1 or > 80 || item.RefineLevel > 40 || item.SpiritLevel > 18 || item.ForgeColorLevel > 25 || item.Attributes is null ||
            item.TotalExperience < definition.BaseExperience ||
            item.Level < 80 && StrengthenRequiredExperience(item.Quality, item.Level + 1) is > 0 and var required && item.Experience >= required ||
            item.Kind != SoulBoneKind.Equippable && (item.OwnerHeroInstanceId != 0 || item.RefineLevel != 0 || item.SpiritLevel != 0 || item.ForgeColorLevel != 0) ||
            item.SpiritLevel != 0 && item.Quality < 6 || item.ForgeColorLevel != 0 && (item.Quality < 7 || definition.ForgeProfileId == 0))
            throw new InvalidDataException($"Saved soul-bone {item.SoulBoneInstanceId} has invalid source fields or growth state.");
    }

    public ulong StrengthenRequiredExperience(uint quality, uint nextLevel)
    {
        if (quality is < 2 or > 8 || nextLevel is < 1 or > 80)
            throw new InvalidDataException("Soul-bone strengthen cost requires a source quality and level.");
        var row = _strengthen[nextLevel];
        // Actual Huanghun LegacyTreasureData.RequiredStrengthenExperience; explicitly approved q8 rule.
        return quality == 8 ? checked((row.RequiredExperienceByQuality[6] * 3 + 1) / 2) : row.RequiredExperienceByQuality[(int)quality - 1];
    }

    public SoulBoneRefineLevel Refine(uint nextLevel) => _refine[nextLevel];
    public SoulBoneSpiritLevel Spirit(uint nextLevel) => _spirit[nextLevel];
    public SoulBoneForgeLevel Forge(uint nextLevel) => _forge[nextLevel];
    public uint RefineMaterialDefinition(SoulBoneInstance item) => item.Quality >= 7
        ? Definitions[item.SoulBoneDefinitionId].RedDefinitionId : item.SoulBoneDefinitionId;

    public ulong CompletedStrengthenExperience(uint quality, uint level)
    {
        ulong total = 0;
        for (uint current = 2; current <= level; current++) total = checked(total + StrengthenRequiredExperience(quality, current));
        return total;
    }

    public ulong TransformDiamondCost(SoulBoneInstance item, ulong baseCost)
    {
        ulong copies = 1;
        for (uint level = 1; level <= item.RefineLevel; level++) copies = checked(copies + _refine[level].SelfCountByQuality[(int)item.Quality - 1]);
        return checked(copies * baseCost);
    }

    public uint SoulUpgradeLevel(SoulBoneInstance item, uint targetDefinitionId)
    {
        var completed = CompletedStrengthenExperience(item.Quality, item.Level);
        ulong consumed = 0;
        uint result = 1;
        // Mirrors the strict completed-level threshold in the original client preview, including equality.
        for (uint level = 1; level <= MaximumStrengthenLevel; level++)
        {
            var cost = StrengthenRequiredExperience(Definitions[targetDefinitionId].Quality, level);
            if (completed <= checked(consumed + cost)) break;
            consumed = checked(consumed + cost);
            result = level;
        }
        return result;
    }

    public IReadOnlyDictionary<string, decimal> Attributes(SoulBoneInstance item)
    {
        var definition = Definitions[item.SoulBoneDefinitionId];
        var result = new Dictionary<string, decimal>();
        void Add(IEnumerable<SoulBoneAttributeDefinition> rows, uint multiplier = 1)
        {
            foreach (var row in rows)
            {
                var name = AttributeName((int)row.Type);
                result[name] = result.GetValueOrDefault(name) + (decimal)row.Numerator / row.Denominator * multiplier;
            }
        }
        Add(definition.BaseAttributes);
        Add(definition.StrengthenPerLevel, item.Level - 1);
        Add(definition.RefinePerLevel, item.RefineLevel);
        foreach (var stage in definition.RefineSkills.Where(stage => stage.Level <= item.RefineLevel)) Add(_skills[stage.SkillDefinitionId].Attributes);
        Add(definition.ForgePerLevel, item.SpiritLevel / 6 * 5 + item.SpiritLevel % 6);
        Add(definition.SpiritStageAttributes, item.SpiritLevel / 6);
        for (uint level = 1; level <= item.ForgeColorLevel; level++)
            Add(_forge[level].Profiles.Single(profile => profile.ProfileId == definition.ForgeProfileId).Attributes);
        return result;
    }

    public IReadOnlyList<SoulBoneRefineSkillDefinition> ActiveRefineSkills(SoulBoneInstance item) =>
        Definitions[item.SoulBoneDefinitionId].RefineSkills
            .Where(stage => stage.Level <= item.RefineLevel && _skills[stage.SkillDefinitionId].PassiveSkillId != 0)
            .GroupBy(stage => stage.Group).Select(group => _skills[group.MaxBy(stage => stage.Level)!.SkillDefinitionId]).ToArray();

    public IReadOnlyDictionary<string, decimal> MasterAttributes(IReadOnlyList<SoulBoneInstance> equipped)
    {
        var result = new Dictionary<string, decimal>();
        if (equipped.Count != 2) return result;
        foreach (var (position, minimum) in new[] { ("fabaoQH", equipped.Min(item => item.Level)), ("fabaoJL", equipped.Min(item => item.RefineLevel)) })
        {
            var row = _masters.Where(row => row.Position == position && row.RequiredMinimumLevel <= minimum).MaxBy(row => row.Level);
            if (row is null) continue;
            foreach (var value in row.Attributes)
            {
                var name = AttributeName((int)value.Type);
                result[name] = result.GetValueOrDefault(name) + (decimal)value.Numerator / value.Denominator;
            }
        }
        return result;
    }

    public void Apply(SoulBoneInstance item)
    {
        var values = Attributes(item);
        // Every published raw flat value and basis-point value is integral; hero percentages are applied later.
        ulong Whole(string name) => checked((ulong)values.GetValueOrDefault(name));
        uint BasisPoints(string name) => checked((uint)(values.GetValueOrDefault(name) * 10000));
        item.Attributes = new SoulBoneAttributes
        {
            Attack = Whole("atk"), Health = Whole("maxhp"), PhysicalDefense = Whole("def"), MagicDefense = Whole("mdef"),
            HitBasisPoints = BasisPoints("hit"), DodgeBasisPoints = BasisPoints("dodge"), CriticalBasisPoints = BasisPoints("crichance"),
            AntiCriticalBasisPoints = BasisPoints("anticrichance"), DamageAddBasisPoints = BasisPoints("damadd"), DamageReduceBasisPoints = BasisPoints("hurtsub")
        };
        item.ActivePassiveSkillIds.Clear();
        item.ActivePassiveSkillIds.Add(ActiveRefineSkills(item).Select(skill => skill.PassiveSkillId));
    }

    private static string AttributeName(int type) => type switch
    {
        1 => "atk", 2 => "maxhp", 3 => "def", 4 => "mdef", 5 => "atkpercent", 6 => "maxhppercent",
        7 => "defpercent", 8 => "mdefpercent", 9 => "hit", 10 => "dodge", 11 => "crichance",
        12 => "anticrichance", 13 => "damadd", 14 => "hurtsub",
        _ => throw new InvalidDataException($"Unknown soul-bone attribute type {type}.")
    };

    private static void ValidateAttribute(SoulBoneAttributeDefinition row)
    {
        _ = AttributeName((int)row.Type);
        if (row.Denominator == 0) throw new InvalidDataException("Soul-bone attribute denominator is zero.");
    }

    private static byte[] ReadVerified(string path, string expected)
    {
        var bytes = File.ReadAllBytes(path);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Soul-bone source {path} differs from its pinned audit.");
        return bytes;
    }
}
