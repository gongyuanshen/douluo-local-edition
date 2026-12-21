using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Profile.V1;
using DLHH.Protocol.World.V1;
using NativeCatalog = DLHH.Protocol.Catalog.V1.DivinityCatalog;

namespace LocalEdition.Server;

public sealed record ProtagonistAuraRingRule(uint Ring, string Name, string Description);

public sealed record ProtagonistRainbowAuraConfig(
    IReadOnlyList<ProtagonistAuraRingRule> DefenseAuras,
    IReadOnlyList<ProtagonistAuraRingRule> AttackAuras);

public sealed class DivinitySourceCatalog
{
    public const string Version = "personal-divinity-v1";
    public const string ExtendedVersion = "personal-divinity-v2";

    public const string LegacyManifestSha256 = "AD9EA77464695891F3B6C6188F33ECD54F34C186199CEAB803441A4C23306D1C";
    public const string LegacyCatalogSha256 = "5BAF88D6DB66769F58CC4C0441A155AD8B9FD39A77024F97E7243C50F7004E8F";
    public const string LegacyProtagonistsSha256 = "099F553D74394EB1FA1E76CBD98049AAEDD93CB0DB51D6AF0A3B81472897B1B2";

    public const string ManifestSha256 = "CAD9E5E7D7769B63D78B0ABFAE95B5C0A94EBB6AB49CA9A07FEE61A2BBDD7219";
    public const string CatalogSha256 = "E70A0599227D76D7BEF2571C4A80D8AD01A2BBB73AD8034F3F0B19655DB0FF8B";
    public const string ProtagonistsSha256 = "3A1635054FCB14CAE87284AFA9C72DA14CC917601708591871B66C82A0446105";
    public const string ExtendedNodesSha256 = "46C39371683A1E2835D1F72BC365A0FDD565BF39AD504C9656E9C3AB8C0BAA53";
    public const string RainbowAurasSha256 = "20C8B26B6C5636D67E737BC714377A19063C6185DF378EC0D3ADB30256791F02";

    public const uint LegacyMaxNodeLevel = 80;
    public const uint MaxNodeLevel = 130;
    public const uint ExtendedMaterialItemId = 40734;
    public const ulong ExtendedExperienceCost = 5_000_000UL;
    public const uint RainbowProtagonistQuality = 8;
    public const uint RainbowAwakeningMultiplier = 33;
    public const uint RainbowTalentFlag = 0x40000000u;
    public const uint OffensiveAuraTalentFlag = 0x20000000u;
    public const uint MaleRainbowDefinitionId = 20008;
    public const uint FemaleRainbowDefinitionId = 20108;

    private static readonly Lazy<(NativeCatalog Catalog, DivinityExtendedNodeRule[] Rules)> Frozen = new(ReadEmbedded);
    private static readonly Lazy<ProtagonistRainbowAuraConfig> FrozenRainbowAuras = new(ReadEmbeddedRainbowAuras);

    public NativeCatalog Source => Frozen.Value.Catalog.Clone();
    public uint MinimumPlayerLevel => Frozen.Value.Catalog.UnlockPlayerLevel;
    public uint FragmentItemId => Frozen.Value.Catalog.FragmentItemId;
    public static ProtagonistRainbowAuraConfig RainbowAuras => FrozenRainbowAuras.Value;

    public static IReadOnlyList<uint> LegacyProtagonistDefinitions { get; } =
        Enumerable.Range(20001, 7).Concat(Enumerable.Range(20101, 7)).Select(value => (uint)value).ToArray();

    public static IReadOnlyList<uint> ProtagonistDefinitions { get; } =
        Enumerable.Range(20001, 8).Concat(Enumerable.Range(20101, 8)).Select(value => (uint)value).ToArray();

    public static bool IsSupportedVersion(string? value) => value is Version or ExtendedVersion;
    public static bool IsSupportedManifestSha256(string? value) => value is ManifestSha256 or LegacyManifestSha256;
    public static bool IsProtagonistDefinition(uint id) => id is >= 20001 and <= 20008 or >= 20101 and <= 20108;
    public static bool IsRainbowProtagonistDefinition(uint id) => id is MaleRainbowDefinitionId or FemaleRainbowDefinitionId;
    public static bool IsMaleDefinition(uint id) => id is >= 20001 and <= 20008;
    public static uint GrowthFallbackDefinition(uint id) => IsRainbowProtagonistDefinition(id) ? id - 1u : id;

    public static uint RainbowTalentId(uint baseTalentId, bool offensive)
    {
        if (baseTalentId == 0 || (baseTalentId & (RainbowTalentFlag | OffensiveAuraTalentFlag)) != 0)
            throw new ArgumentOutOfRangeException(nameof(baseTalentId), "Base protagonist talent ID cannot already carry aura flags.");
        var rainbow = baseTalentId | RainbowTalentFlag;
        return offensive ? (rainbow | OffensiveAuraTalentFlag) : rainbow;
    }

    public static bool HistoricalDefinitionMatches(HeroSummary historical, HeroSummary current) =>
        historical.HeroInstanceId == current.HeroInstanceId &&
        (historical.HeroDefinitionId == current.HeroDefinitionId || historical.HeroInstanceId == 1 &&
            IsProtagonistDefinition(historical.HeroDefinitionId) && IsProtagonistDefinition(current.HeroDefinitionId) &&
            (historical.HeroDefinitionId % 100) <= (current.HeroDefinitionId % 100));

    public DivinitySourceCatalog(string catalogRoot)
    {
        var root = Path.Combine(catalogRoot, "divinity-source-v1");
        var manifestBytes = File.ReadAllBytes(Path.Combine(root, "manifest.json"));
        var manifestHash = Hash(manifestBytes);
        if (manifestHash != ManifestSha256)
            throw new InvalidDataException($"Divinity source manifest hash changed: {Path.Combine(root, "manifest.json")}.");

        using var manifest = JsonDocument.Parse(manifestBytes);
        if (manifest.RootElement.GetProperty("version").GetString() != ExtendedVersion ||
            manifest.RootElement.GetProperty("legacyVersion").GetString() != Version ||
            manifest.RootElement.GetProperty("legacyManifestSha256").GetString() != LegacyManifestSha256 ||
            manifest.RootElement.GetProperty("files").GetArrayLength() != 4)
            throw new InvalidDataException("Divinity source manifest identity or file closure changed.");

        _ = ReadVerified(Path.Combine(root, "DivinityCatalog.bytes"), CatalogSha256);

        using var protagonists = JsonDocument.Parse(ReadVerified(Path.Combine(root, "ProtagonistDefinitions.json"), ProtagonistsSha256));
        foreach (var name in new[] { "formation", "development" })
        {
            var rows = protagonists.RootElement.GetProperty(name).EnumerateArray().ToArray();
            if (!rows.Select(row => row.GetProperty("definitionId").GetUInt32()).SequenceEqual(ProtagonistDefinitions) ||
                rows.Any(row => !row.GetProperty("isStarter").GetBoolean()))
                throw new InvalidDataException("Divinity protagonist source must retain all sixteen exact identities (20001..20008, 20101..20108).");
        }

        var extendedBytes = ReadVerified(Path.Combine(root, "ExtendedNodes81To130.json"), ExtendedNodesSha256);
        ValidateExtendedNodesSidecar(extendedBytes, Frozen.Value.Catalog, Frozen.Value.Rules);

        _ = ReadVerified(Path.Combine(root, "ProtagonistQuality8AndAuras.json"), RainbowAurasSha256);
        _ = FrozenRainbowAuras.Value;
    }

    public static DivinityNodeDefinition Node(uint level)
    {
        if (level is < 1 or > MaxNodeLevel)
            throw new InvalidDataException($"Divinity source node {level} is outside 1..{MaxNodeLevel}.");
        return Frozen.Value.Catalog.Nodes[checked((int)level - 1)].Clone();
    }

    public static DivinityExtendedNodeRule NodeRule(uint level)
    {
        if (level is < 1 or > MaxNodeLevel)
            throw new InvalidDataException($"Divinity source node {level} is outside 1..{MaxNodeLevel}.");
        return Frozen.Value.Rules[checked((int)level - 1)];
    }

    public static uint DefinitionFor(RoleSex sex, uint level)
    {
        if (sex is not (RoleSex.Male or RoleSex.Female) || level > MaxNodeLevel)
            throw new InvalidDataException("Divinity protagonist sex or node cursor is invalid.");
        uint suffix = 1;
        for (uint i = 1; i <= level; i++)
            if (Node(i).ProtagonistQuality != 0) suffix = Node(i).ProtagonistQuality;
        return (sex == RoleSex.Male ? 20000u : 20100u) + suffix;
    }

    public static IReadOnlyDictionary<string, decimal> Attributes(uint level)
    {
        if (level > MaxNodeLevel)
            throw new InvalidDataException($"Saved divinity cursor {level} is outside the complete {MaxNodeLevel}-node source.");
        var result = new Dictionary<string, decimal> { ["atk"] = 0, ["maxhp"] = 0, ["def"] = 0, ["mdef"] = 0 };
        for (uint i = 1; i <= level; i++)
        {
            var node = Node(i);
            result["atk"] += node.Attack; result["maxhp"] += node.Health;
            result["def"] += node.PhysicalDefense; result["mdef"] += node.MagicDefense;
        }
        return result;
    }

    public static void ValidateWorld(EnterWorldResponse world)
    {
        if (world.Divinity?.Baseline is null || world.Divinity.Baseline.LitNodeCount > MaxNodeLevel)
            throw new InvalidDataException("Saved divinity baseline is missing or outside its exact source range.");
        var hero = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).SingleOrDefault(row => row.HeroInstanceId == 1);
        if (hero is null || hero.HeroDefinitionId != DefinitionFor(world.Profile.Baseline.Role.Sex, world.Divinity.Baseline.LitNodeCount) ||
            world.Divinity.Baseline.LitNodeCount != 0 && world.Profile.Baseline.Role.Level < Frozen.Value.Catalog.UnlockPlayerLevel)
            throw new InvalidDataException("Saved protagonist definition or player gate disagrees with its actual divinity progress and sex.");
        if (!IsRainbowProtagonistDefinition(hero.HeroDefinitionId) && DivinityWireProtocol.ReadRawOffensiveAura(hero))
            throw new InvalidDataException("Non-rainbow protagonist hero cannot carry the offensive rainbow aura flag.");
    }

    private static (NativeCatalog Catalog, DivinityExtendedNodeRule[] Rules) ReadEmbedded()
    {
        using var stream = typeof(DivinitySourceCatalog).Assembly.GetManifestResourceStream("Divinity.original.bytes")
            ?? throw new InvalidDataException("The frozen divinity catalog resource is absent from this server.");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (Hash(bytes) != CatalogSha256)
            throw new InvalidDataException("Embedded divinity source bytes changed.");
        var source = NativeCatalog.Parser.ParseFrom(bytes);
        if (source.SchemaVersion != 1 || source.SourceSha256.Length != 32 || source.UnlockPlayerLevel != 13 ||
            source.FragmentItemId != 40001 || source.Constellations.Count != 26 || source.Nodes.Count != MaxNodeLevel ||
            source.Nodes.Take(checked((int)LegacyMaxNodeLevel)).Sum(row => checked((long)row.FragmentCost)) != 252)
            throw new InvalidDataException("Divinity source header, constellation closure or legacy 1..80 fragment costs changed.");

        var rules = new DivinityExtendedNodeRule[MaxNodeLevel];
        for (var i = 0; i < source.Nodes.Count; i++)
        {
            var row = source.Nodes[i];
            var level = (uint)i + 1;
            if (row.Level != level || row.NodeId != 10000 + level || row.ConstellationId != (level - 1) / 5 + 1 ||
                row.Position != (level - 1) % 5 + 1 || row.Rewards.Count > 4 ||
                row.Rewards.Any(reward => reward.ItemId == 0 || reward.Quantity == 0))
                throw new InvalidDataException($"Divinity node {level} is incomplete.");

            var rule = DivinityWireProtocol.ReadNodeExtension(row);
            if (level <= LegacyMaxNodeLevel)
            {
                if (row.FragmentCost == 0)
                    throw new InvalidDataException($"Legacy divinity node {level} lacks its fragment cost.");
            }
            else
            {
                var constellation = row.ConstellationId;
                var expectedPercent = constellation switch
                {
                    17 => 90u, 18 => 80u, 19 => 70u, 20 => 60u, 21 => 50u,
                    22 => 40u, 23 => 30u, 24 => 20u, 25 => 10u, 26 => 5u,
                    _ => 0u
                };
                var expectedGuarantee = constellation switch { 25 => 15u, 26 => 30u, _ => 0u };
                if (row.FragmentCost != 0 || rule.ExperienceCost != ExtendedExperienceCost ||
                    rule.MaterialItemId != ExtendedMaterialItemId || rule.MaterialQuantity != 1 ||
                    rule.SuccessPercent != expectedPercent || rule.GuaranteeAttempts != expectedGuarantee)
                    throw new InvalidDataException($"Extended divinity node {level} violates calibrated 5M XP / 40734 / probability / guarantee contract.");
                if (row.Position == 1 && row.PhysicalDefense != 160 ||
                    row.Position == 2 && row.MagicDefense != 160 ||
                    row.Position == 3 && row.Health != 3800 ||
                    row.Position == 4 && row.Attack != 270)
                    throw new InvalidDataException($"Extended divinity node {level} team stat differs from source.");
                if (row.Position == 5 && level < MaxNodeLevel &&
                    (row.Rewards.Count != 1 || row.Rewards[0].ItemId != 40049 || row.Rewards[0].Quantity != 10 || row.ProtagonistQuality != 0))
                    throw new InvalidDataException($"Extended divinity milestone node {level} reward differs from 40049x10.");
                if (level == MaxNodeLevel && (row.ProtagonistQuality != RainbowProtagonistQuality || row.Rewards.Count != 0))
                    throw new InvalidDataException("Divinity node 130 must promote protagonist to quality 8 without extra item rewards.");
            }
            rules[i] = rule;
        }
        return (source, rules);
    }

    private static void ValidateExtendedNodesSidecar(byte[] bytes, NativeCatalog catalog, DivinityExtendedNodeRule[] rules)
    {
        using var doc = JsonDocument.Parse(bytes);
        var arr = doc.RootElement.EnumerateArray().ToArray();
        if (arr.Length != 50)
            throw new InvalidDataException("ExtendedNodes81To130.json must contain exactly 50 nodes.");
        for (var i = 0; i < arr.Length; i++)
        {
            var level = LegacyMaxNodeLevel + 1 + (uint)i;
            var json = arr[i];
            var node = catalog.Nodes[checked((int)level - 1)];
            var rule = rules[checked((int)level - 1)];
            if (json.GetProperty("level").GetUInt32() != level ||
                json.GetProperty("nodeId").GetUInt32() != node.NodeId ||
                ulong.Parse(json.GetProperty("experienceCost").GetString()!) != rule.ExperienceCost ||
                json.GetProperty("materialItemId").GetUInt32() != rule.MaterialItemId ||
                ulong.Parse(json.GetProperty("materialQuantity").GetString()!) != rule.MaterialQuantity ||
                json.GetProperty("successPercent").GetUInt32() != rule.SuccessPercent ||
                (json.TryGetProperty("guaranteeAttempts", out var g) ? g.GetUInt32() : 0u) != rule.GuaranteeAttempts)
                throw new InvalidDataException($"ExtendedNodes81To130.json disagrees with DivinityCatalog.bytes at node {level}.");
        }
    }

    private static ProtagonistRainbowAuraConfig ReadEmbeddedRainbowAuras()
    {
        using var stream = typeof(DivinitySourceCatalog).Assembly.GetManifestResourceStream("Divinity.rainbow-auras.json")
            ?? throw new InvalidDataException("The frozen rainbow protagonist aura resource is absent from this server.");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (Hash(bytes) != RainbowAurasSha256)
            throw new InvalidDataException("Embedded rainbow protagonist aura bytes changed.");
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        if (root.GetProperty("protagonistQuality").GetUInt32() != RainbowProtagonistQuality ||
            root.GetProperty("awakeningFactorRainbow").GetUInt32() != RainbowAwakeningMultiplier ||
            root.GetProperty("partnerDevelopmentActionSelectAura").GetUInt32() != 26 ||
            root.GetProperty("talentBitFlags").GetProperty("RainbowFlag").GetUInt32() != RainbowTalentFlag ||
            root.GetProperty("talentBitFlags").GetProperty("OffensiveFlag").GetUInt32() != OffensiveAuraTalentFlag)
            throw new InvalidDataException("ProtagonistQuality8AndAuras.json invariants changed.");

        static ProtagonistAuraRingRule[] ReadRings(JsonElement array)
        {
            var list = array.EnumerateArray().Select(row => new ProtagonistAuraRingRule(
                row.GetProperty("ring").GetUInt32(),
                row.GetProperty("name").GetString() ?? throw new InvalidDataException("Aura ring name missing."),
                row.GetProperty("description").GetString() ?? throw new InvalidDataException("Aura ring description missing.")))
                .ToArray();
            if (list.Length != 18 || !list.Select(r => r.Ring).SequenceEqual(Enumerable.Range(1, 18).Select(v => (uint)v)))
                throw new InvalidDataException("Rainbow protagonist aura catalog must define rings 1..18.");
            return list;
        }

        return new ProtagonistRainbowAuraConfig(
            ReadRings(root.GetProperty("defenseAuras")),
            ReadRings(root.GetProperty("attackAuras")));
    }

    private static byte[] ReadVerified(string path, string expected)
    {
        var bytes = File.ReadAllBytes(path);
        if (Hash(bytes) != expected) throw new InvalidDataException($"Divinity source hash changed: {path}.");
        return bytes;
    }

    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
