using System.Collections.Frozen;
using System.Security.Cryptography;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.HiddenWeapon.V1;

namespace LocalEdition.Server;

public sealed class HiddenWeaponSourceCatalog
{
    public const string Version = "personal-hidden-weapon-v1";
    public const string SourceSha256 = "EEB308FB2599E62C1E8AFDD20FA4486489989271F9597C010637A8B35137CF26";
    private static readonly Lazy<HiddenWeaponClientCatalog> Frozen = new(Read);
    private static readonly Lazy<FrozenDictionary<uint, ulong>> AncientShopPrices = new(() => Frozen.Value.AncientShop.ToFrozenDictionary(
        row => row.ProductId, row => row.Costs.Where(cost => cost.RewardType == 95).Aggregate(0UL, (sum, cost) => checked(sum + cost.Quantity))));

    internal static ulong AncientShopDiamondCost(uint productId) => AncientShopPrices.Value[productId];
    public HiddenWeaponClientCatalog Source => Frozen.Value.Clone();
    public HiddenWeaponDefinition Definition(uint id) => Frozen.Value.Definitions.Single(row => row.DefinitionId == id).Clone();
    public HiddenWeaponLevelRule Level(uint path, uint level) => Frozen.Value.LevelRules.Single(row => row.UpgradePath == path && row.Level == level).Clone();
    public HiddenWeaponStageRule Stage(uint path, uint stage) => Frozen.Value.StageRules.Single(row => row.UpgradePath == path && row.Stage == stage).Clone();
    public uint MaximumStage(uint path) => Frozen.Value.StageRules.Where(row => row.UpgradePath == path).Max(row => row.Stage);
    public static uint BaseId(uint id) => id switch { 70009 or 70011 => 70007, 70010 or 70012 => 70008, _ => id };
    public static uint EffectiveId(uint id, uint stage)
    {
        var basis = BaseId(id);
        return basis is 70007 or 70008 ? basis + (stage >= 10 ? 4u : stage >= 7 ? 2u : 0u) : basis;
    }

    public HiddenWeaponInstance Create(uint id, ulong instanceId)
    {
        if (id is < 70001 or > 70008 || instanceId == 0) throw new InvalidDataException("Hidden-weapon composition requires an original base definition and allocated identity.");
        var item = new HiddenWeaponInstance { HiddenWeaponInstanceId = instanceId, HiddenWeaponDefinitionId = id };
        Apply(item); return item;
    }

    public void Apply(HiddenWeaponInstance item)
    {
        var definition = Definition(EffectiveId(item.HiddenWeaponDefinitionId, item.Stage));
        var values = Values(item);
        item.Attributes = new HiddenWeaponAttributes
        {
            Attack = Whole(values["atk"]), Health = Whole(values["maxhp"]),
            PhysicalDefense = Whole(values["def"]), MagicDefense = Whole(values["mdef"]),
            DamageAddBasisPoints = checked((uint)(values["damadd"] * 10000)),
            GuardBonusBasisPoints = definition.BaseGuardBonusBasisPoints + (item.Stage == 0 ? 0 : Stage(definition.UpgradePath, item.Stage).TotalGuardBonusBasisPoints)
        };
        item.HasRecoverableInvestment = item.Level != 0 || item.Stage != 0;
    }

    public IReadOnlyDictionary<string, decimal> Values(HiddenWeaponInstance item)
    {
        var definition = Definition(EffectiveId(item.HiddenWeaponDefinitionId, item.Stage));
        var result = new[] { "atk", "maxhp", "def", "mdef", "damadd", "atkpercent", "maxhppercent", "defpercent", "mdefpercent" }.ToDictionary(key => key, _ => 0m);
        Add(result, definition.BaseAttributes);
        if (item.Level != 0) Add(result, Level(definition.UpgradePath, item.Level).TotalAttributes);
        if (item.Stage != 0) Add(result, Stage(definition.UpgradePath, item.Stage).TotalAttributes);
        return result;
    }

    public static void Add(IDictionary<string, decimal> target, IEnumerable<HiddenWeaponAttributeDefinition> attributes)
    {
        foreach (var attribute in attributes)
        {
            var key = (int)attribute.Type switch { 1 => "atk", 2 => "maxhp", 3 => "def", 4 => "mdef", 5 => "damadd", 6 => "atkpercent", 7 => "maxhppercent", 8 => "defpercent", 9 => "mdefpercent", _ => throw new InvalidDataException("Unknown hidden-weapon attribute type.") };
            target[key] = target.TryGetValue(key, out var current) ? current + (decimal)attribute.Numerator / attribute.Denominator : (decimal)attribute.Numerator / attribute.Denominator;
        }
    }

    public IReadOnlyDictionary<string, decimal> DiscoveryAttributes(IEnumerable<uint> discovered)
    {
        var ids = discovered.ToHashSet(); var result = new Dictionary<string, decimal>();
        // All six exact source sets have AddType3=pvx in anqi_taozhuang.lua; they apply in every battle scope.
        foreach (var set in Frozen.Value.Sets)
            if (Frozen.Value.Definitions.Where(row => row.SetId == set.SetId).All(row => ids.Contains(row.DefinitionId))) Add(result, set.Attributes);
        return result;
    }

    public IReadOnlyDictionary<string, decimal> GuardAttributes(HiddenWeaponInstance item, decimal promotionBonus)
    {
        var definition = Definition(EffectiveId(item.HiddenWeaponDefinitionId, item.Stage));
        var ratio = definition.BaseGuardBonusBasisPoints / 10000m + promotionBonus +
            (item.Stage == 0 ? 0 : Stage(definition.UpgradePath, item.Stage).TotalGuardBonusBasisPoints / 10000m);
        var values = Values(item);
        return new[] { "atk", "maxhp", "def", "mdef" }.ToDictionary(key => key, key => values[key] * ratio);
    }

    public void Validate(HiddenWeaponInstance item)
    {
        if (item.HiddenWeaponInstanceId == 0 || item.HiddenWeaponDefinitionId is < 70001 or > 70008 || item.Level > 401 ||
            item.Stage > MaximumStage(Definition(item.HiddenWeaponDefinitionId).UpgradePath))
            throw new InvalidDataException("Saved hidden-weapon identity or source growth cursor is invalid.");
        var expected = item.Clone(); Apply(expected);
        if (!expected.Equals(item)) throw new InvalidDataException("Saved hidden-weapon attributes disagree with the complete source growth state.");
    }

    private static ulong Whole(decimal value) => checked((ulong)Math.Round(value, MidpointRounding.ToEven));
    private static HiddenWeaponClientCatalog Read()
    {
        using var stream = typeof(HiddenWeaponSourceCatalog).Assembly.GetManifestResourceStream("HiddenWeapon.original.bytes") ?? throw new InvalidDataException("Original hidden-weapon source is missing.");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer); var bytes = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != SourceSha256) throw new InvalidDataException("Original hidden-weapon source checksum changed.");
        var source = HiddenWeaponClientCatalog.Parser.ParseFrom(bytes);
        if (source.SchemaVersion != 1 || source.SourceSha256.Length != 32 || source.Definitions.Count != 12 || source.LevelRules.Count != 1604 ||
            source.StageRules.Count != 25 || source.Sets.Count != 6 || source.AncientShop.Count != 9 || source.FeatureGates.FeatureLevel != 20 || source.FeatureGates.GuardLevel != 40)
            throw new InvalidDataException("Original hidden-weapon catalog closure changed.");
        foreach (var attribute in source.Definitions.SelectMany(row => row.BaseAttributes).Concat(source.LevelRules.SelectMany(row => row.TotalAttributes)).Concat(source.StageRules.SelectMany(row => row.TotalAttributes)).Concat(source.Sets.SelectMany(row => row.Attributes)))
            if ((int)attribute.Type is < 1 or > 9 || attribute.Numerator < 0 || attribute.Denominator == 0) throw new InvalidDataException("Original hidden-weapon rational attribute is invalid.");
        return source;
    }
}
