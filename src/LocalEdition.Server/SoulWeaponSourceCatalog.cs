using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.SoulWeapon.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed class SoulWeaponSourceCatalog
{
    public const string Folder = "soul-weapon-source-v1";
    public const string Version = Folder;
    public const string PolicyVersion = "personal-soul-weapon-execution-v1";
    public const string CatalogSha256 = "B719C50C9E42F7ED15B22BBDD0985D98B18F71B2028BD9F217DAA71FE76E007C";
    public const string SourceSha256 = "4DC104D0A115D9D074A826369E67DE8276F581EC0FB671E6D755CEFF4433BF35";
    public const string PolicySha256 = "C89F4283556BDE925AE41C2073CF6EF23A55C86442BB1CAAD8950B0DCB8556EB";
    public const string ManifestSha256 = "CD9EE1E84081AB806B3EC1EE99FE53448B2F37C612E1D2B7FCC269C87F3C60AB";
    private readonly Dictionary<uint, JsonElement> _definitions;
    private readonly Dictionary<uint, JsonElement> _pools;
    private readonly Dictionary<(uint Definition, uint Level), SoulWeaponBattleSkill> _skills = [];
    public static SoulWeaponSourceCatalog Shared { get; } = new();
    public JsonElement Source { get; }
    public JsonElement Policy { get; }
    public IReadOnlyList<JsonElement> WashPool { get; }

    private SoulWeaponSourceCatalog()
    {
        Source = Parse("SoulWeapon.original.json", CatalogSha256);
        Policy = Parse("SoulWeapon.policy.json", PolicySha256);
        var rules = Parse("SoulWeapon.source.json", SourceSha256);
        var manifest = Parse("SoulWeapon.manifest.json", ManifestSha256);
        foreach (var (name, count) in new[] { ("definitions", 4), ("strengthen_levels", 360), ("advance_rules", 4),
            ("star_rules", 4), ("forge_rules", 5), ("wash_attribute_pool", 22), ("wash_resonance", 15), ("titles", 11), ("fragment_shop", 7) })
            if (Source.GetProperty(name).GetArrayLength() != count)
                throw new InvalidDataException("Soul-weapon original source closure differs: " + name);
        if (rules.GetProperty("ruleVersion").GetString() != Version || manifest.GetProperty("ruleVersion").GetString() != Version ||
            Policy.GetProperty("policyVersion").GetString() != PolicyVersion || Policy.GetProperty("initialStrengthenLevel").GetUInt32() != 1 ||
            Source.GetProperty("advance_rules").EnumerateArray().Sum(row => row.GetProperty("display_levels").GetArrayLength()) != 168 ||
            Source.GetProperty("star_rules").EnumerateArray().Sum(row => row.GetProperty("cost").GetArrayLength()) != 20)
            throw new InvalidDataException("Soul-weapon approved source/policy identity or complete growth rows differ.");
        _definitions = Source.GetProperty("definitions").EnumerateArray().ToDictionary(row => row.GetProperty("defineid").GetUInt32());
        _pools = Source.GetProperty("wash_attribute_pool").EnumerateArray().ToDictionary(row => row.GetProperty("defineid").GetUInt32());
        WashPool = Array.AsReadOnly(_pools.OrderBy(row => row.Key).Select(row => row.Value).ToArray());
        foreach (var row in rules.GetProperty("skills").EnumerateArray())
        {
            var definition = row.GetProperty("definitionId").GetUInt32();
            var level = row.GetProperty("advanceLevel").GetUInt32();
            var skill = new SoulWeaponBattleSkill(row.GetProperty("skillId").GetUInt32(), row.GetProperty("passiveId").GetUInt32(),
                row.GetProperty("wrapperEffectId").GetUInt32(), row.GetProperty("resultEffectId").GetUInt32(),
                (SoulWeaponPassiveKind)row.GetProperty("effectType").GetUInt32(), row.GetProperty("chanceBasisPoints").GetUInt32(),
                row.GetProperty("magnitudeBasisPoints").GetUInt32(), row.GetProperty("angerDelta").GetInt32());
            var result = row.GetProperty("result");
            var expectedKind = definition switch { 14001 => SoulWeaponPassiveKind.OnHitHeal, 14002 => SoulWeaponPassiveKind.DefenseIgnore,
                14003 => SoulWeaponPassiveKind.DoubleDamage, 14004 => SoulWeaponPassiveKind.OnAttackAnger,
                _ => throw new InvalidDataException("Unknown soul-weapon skill definition.") };
            var magnitude = expectedKind switch
            {
                SoulWeaponPassiveKind.OnHitHeal or SoulWeaponPassiveKind.DefenseIgnore => Number(result.GetProperty("param1")) * 10000m,
                SoulWeaponPassiveKind.DoubleDamage => 20000m,
                _ => 0m
            };
            if (level is < 1 or > 42 || Definition(definition).GetProperty("jlskills")[checked((int)level - 1)].GetUInt32() != skill.SkillId ||
                skill.Kind != expectedKind || result.GetProperty("effectype").GetUInt32() != (uint)skill.Kind ||
                skill.ChanceBasisPoints != Number(result.GetProperty("trigger")) * 100m || skill.MagnitudeBasisPoints != magnitude ||
                skill.AngerDelta != (expectedKind == SoulWeaponPassiveKind.OnAttackAnger ? 2 : 0) ||
                row.GetProperty("equipSkill").GetProperty("pskill").GetUInt32() != skill.PassiveId ||
                row.GetProperty("skill").GetProperty("SkillEffect").GetString() != skill.WrapperEffectId.ToString(CultureInfo.InvariantCulture))
                throw new InvalidDataException("Soul-weapon skill identity/result chain or exact numeric BPS differs.");
            _skills.Add((definition, level), skill);
        }
        if (_skills.Count != 168 || _skills[(14001, 42)] is not { SkillId: 12042, PassiveId: 9442, WrapperEffectId: 6042,
            ResultEffectId: 6092, ChanceBasisPoints: 1900, MagnitudeBasisPoints: 2050 })
            throw new InvalidDataException("Soul-weapon complete168 chains or approved19% healing conflict differs.");
    }

    public JsonElement Definition(uint id) => _definitions[id];
    public bool ContainsDefinition(uint id) => _definitions.ContainsKey(id);
    public JsonElement StrengthenRule(uint level) => Row("strengthen_levels", "defineid", level);
    public JsonElement AdvanceRule(uint definitionId) => Row("advance_rules", "swpid", definitionId);
    public JsonElement StarRule(uint definitionId) => Row("star_rules", "swpid", definitionId);
    public JsonElement ForgeRule(uint smith) => Row("forge_rules", "defineid", smith);
    public JsonElement ShopRule(uint offerId) => Row("fragment_shop", "defineid", offerId);
    public string AttributeName(uint type) => _pools[type].GetProperty("attr_name").GetString()!;
    public uint WashSlotCount(uint advanceLevel, uint starLevel) => checked((uint)new uint[] { 6, 12, 18, 24, 30, 36 }
        .Count(level => level <= advanceLevel) + starLevel);

    public SoulWeaponBattleSkill? ActiveSkill(SoulWeaponInstance item) => item.AdvanceLevel == 0 ? null :
        _skills[(item.SoulWeaponDefinitionId, item.AdvanceLevel)];

    public IReadOnlyDictionary<string, decimal> Attributes(SoulWeaponInstance item)
    {
        ValidateInstance(item);
        return Attributes(item, item.StrengthenLevel);
    }

    public void Apply(SoulWeaponInstance item)
    {
        var values = Attributes(item);
        item.Attributes = Project(values);
        item.NextStrengthenAttributes = item.StrengthenLevel < 360 ? Project(Attributes(item, item.StrengthenLevel + 1)) : null;
    }

    public IReadOnlyDictionary<string, decimal> HeroAttributes(EnterWorldResponse world, ulong heroInstanceId)
    {
        var values = new Dictionary<string, decimal>();
        foreach (var item in world.SoulWeapons.SelectMany(block => block.BaselineChunk.SoulWeapons)
            .Where(item => item.OwnerHeroInstanceId == heroInstanceId))
            Add(values, Attributes(item));
        return values;
    }

    private Dictionary<string, decimal> Attributes(SoulWeaponInstance item, uint level)
    {
        var definition = Definition(item.SoulWeaponDefinitionId);
        var values = _pools.Values.ToDictionary(row => row.GetProperty("attr_name").GetString()!, _ => 0m);
        Add(values, definition.GetProperty("basevalue"));
        Add(values, definition.GetProperty("qhlevelvalue"), level - 1);
        if (item.Washes.Count > 0)
            Add(values, Source.GetProperty("titles").EnumerateArray().Single(row => row.GetProperty("act_condition").GetInt32() == item.Washes.Count).GetProperty("attr"));
        foreach (var wash in item.Washes)
            values[AttributeName(wash.AttributeType)] += wash.Value / (wash.AttributeType <= 4 ? 1m : 10000m);
        var counts = item.Washes.GroupBy(row => row.Color).ToDictionary(group => group.Key, group => group.Count());
        foreach (var resonance in Source.GetProperty("wash_resonance").EnumerateArray())
            if (resonance.GetProperty("act_condition").EnumerateObject().Any(condition =>
                counts.GetValueOrDefault(uint.Parse(condition.Name, CultureInfo.InvariantCulture)) >= condition.Value.GetInt32()))
                Add(values, resonance.GetProperty("attr"));
        return values;
    }

    private void ValidateInstance(SoulWeaponInstance item)
    {
        if (!ContainsDefinition(item.SoulWeaponDefinitionId) || item.StrengthenLevel is < 1 or > 360 || item.AdvanceLevel > 42 || item.StarLevel > 5 ||
            item.Washes.Count > WashSlotCount(item.AdvanceLevel, item.StarLevel) || item.Washes.Select(wash => wash.Position).Distinct().Count() != item.Washes.Count)
            throw new InvalidDataException("Soul-weapon instance has an invalid original definition, growth cursor or unlocked wash slots.");
        foreach (var wash in item.Washes)
        {
            if (wash.Position == 0 || wash.Position > WashSlotCount(item.AdvanceLevel, item.StarLevel) || wash.Color is < 1 or > 5 || !_pools.ContainsKey(wash.AttributeType))
                throw new InvalidDataException("Soul-weapon wash position, color or source attribute type is invalid.");
            var range = _pools[wash.AttributeType].GetProperty("value_range")[checked((int)wash.Color - 1)];
            if (wash.Value < range.GetProperty("min").GetUInt64() || wash.Value > range.GetProperty("max").GetUInt64())
                throw new InvalidDataException("Soul-weapon wash value is outside its exact original color range.");
        }
    }

    private static SoulWeaponAttributes Project(IReadOnlyDictionary<string, decimal> values)
    {
        ulong Flat(string key) => checked((ulong)decimal.Floor(values[key]));
        uint Basis(string key) => checked((uint)decimal.Floor(values[key] * 10000m));
        return new()
        {
            Attack = Flat("atk"), Health = Flat("maxhp"), PhysicalDefense = Flat("def"), MagicDefense = Flat("mdef"),
            AttackBasisPoints = Basis("atkpercent"), HealthBasisPoints = Basis("maxhppercent"),
            PhysicalDefenseBasisPoints = Basis("defpercent"), MagicDefenseBasisPoints = Basis("mdefpercent"),
            HitBasisPoints = Basis("hit"), DodgeBasisPoints = Basis("dodge"), CriticalBasisPoints = Basis("crichance"),
            AntiCriticalBasisPoints = Basis("anticrichance"), DamageAddBasisPoints = Basis("damadd"), DamageReduceBasisPoints = Basis("hurtsub"),
            DamageAddGoodBasisPoints = Basis("damaddshan"), DamageReduceGoodBasisPoints = Basis("hurtsubshan"),
            DamageAddEvilBasisPoints = Basis("damadde"), DamageReduceEvilBasisPoints = Basis("hurtsube"),
            DamageAddNeutralBasisPoints = Basis("damaddzhongli"), DamageReduceNeutralBasisPoints = Basis("hurtsubzhongli"),
            DamageAddBeastBasisPoints = Basis("damaddshou"), DamageReduceBeastBasisPoints = Basis("hurtsubshou")
        };
    }

    private JsonElement Row(string table, string key, uint id) => Source.GetProperty(table).EnumerateArray().Single(row => row.GetProperty(key).GetUInt32() == id);
    private static decimal Number(JsonElement value) => value.ValueKind == JsonValueKind.String ?
        decimal.Parse(value.GetString()!, CultureInfo.InvariantCulture) : value.GetDecimal();
    private static void Add(Dictionary<string, decimal> target, JsonElement attributes, decimal factor = 1)
    {
        foreach (var row in attributes.EnumerateObject()) target[row.Name] = target.GetValueOrDefault(row.Name) + row.Value.GetDecimal() * factor;
    }
    private static void Add(Dictionary<string, decimal> target, IReadOnlyDictionary<string, decimal> attributes)
    {
        foreach (var (key, value) in attributes) target[key] = target.GetValueOrDefault(key) + value;
    }
    private static JsonElement Parse(string name, string expected)
    {
        using var stream = typeof(SoulWeaponSourceCatalog).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException("Missing embedded soul-weapon source: " + name);
        using var buffer = new MemoryStream(); stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != expected)
            throw new InvalidDataException("Soul-weapon source hash differs: " + name);
        using var document = JsonDocument.Parse(bytes);
        return document.RootElement.Clone();
    }
}
