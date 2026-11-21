using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Profile.V1;
using DLHH.Protocol.World.V1;
using NativeCatalog = DLHH.Protocol.Catalog.V1.DivinityCatalog;

namespace LocalEdition.Server;

public sealed class DivinitySourceCatalog
{
    public const string Version = "personal-divinity-v1";
    public const string ManifestSha256 = "AD9EA77464695891F3B6C6188F33ECD54F34C186199CEAB803441A4C23306D1C";
    public const string CatalogSha256 = "5BAF88D6DB66769F58CC4C0441A155AD8B9FD39A77024F97E7243C50F7004E8F";
    public const string ProtagonistsSha256 = "099F553D74394EB1FA1E76CBD98049AAEDD93CB0DB51D6AF0A3B81472897B1B2";
    private static readonly Lazy<NativeCatalog> Frozen = new(ReadEmbedded);
    public NativeCatalog Source => Frozen.Value.Clone();
    public uint MinimumPlayerLevel => Frozen.Value.UnlockPlayerLevel;
    public uint FragmentItemId => Frozen.Value.FragmentItemId;
    public static IReadOnlyList<uint> ProtagonistDefinitions { get; } =
        Enumerable.Range(20001, 7).Concat(Enumerable.Range(20101, 7)).Select(value => (uint)value).ToArray();
    public static bool IsProtagonistDefinition(uint id) => id is >= 20001 and <= 20007 or >= 20101 and <= 20107;
    public static bool IsMaleDefinition(uint id) => id is >= 20001 and <= 20007;
    public static bool HistoricalDefinitionMatches(HeroSummary historical, HeroSummary current) =>
        historical.HeroInstanceId == current.HeroInstanceId &&
        (historical.HeroDefinitionId == current.HeroDefinitionId || historical.HeroInstanceId == 1 &&
            IsProtagonistDefinition(historical.HeroDefinitionId) && IsProtagonistDefinition(current.HeroDefinitionId) &&
            IsMaleDefinition(historical.HeroDefinitionId) == IsMaleDefinition(current.HeroDefinitionId) &&
            historical.HeroDefinitionId < current.HeroDefinitionId);

    public DivinitySourceCatalog(string catalogRoot)
    {
        var root = Path.Combine(catalogRoot, "divinity-source-v1");
        using var manifest = JsonDocument.Parse(ReadVerified(Path.Combine(root, "manifest.json"), ManifestSha256));
        if (manifest.RootElement.GetProperty("version").GetString() != Version || manifest.RootElement.GetProperty("files").GetArrayLength() != 2)
            throw new InvalidDataException("Divinity source manifest identity or file closure changed.");
        _ = ReadVerified(Path.Combine(root, "DivinityCatalog.bytes"), CatalogSha256);
        using var protagonists = JsonDocument.Parse(ReadVerified(Path.Combine(root, "ProtagonistDefinitions.json"), ProtagonistsSha256));
        foreach (var name in new[] { "formation", "development" })
        {
            var rows = protagonists.RootElement.GetProperty(name).EnumerateArray().ToArray();
            if (!rows.Select(row => row.GetProperty("definitionId").GetUInt32()).SequenceEqual(ProtagonistDefinitions) ||
                rows.Any(row => !row.GetProperty("isStarter").GetBoolean()))
                throw new InvalidDataException("Divinity protagonist source must retain all fourteen exact original identities.");
        }
        _ = Frozen.Value;
    }

    public static DivinityNodeDefinition Node(uint level)
    {
        if (level is < 1 or > 80) throw new InvalidDataException("Divinity source node is outside1..80.");
        return Frozen.Value.Nodes[checked((int)level - 1)].Clone();
    }

    public static uint DefinitionFor(RoleSex sex, uint level)
    {
        if (sex is not (RoleSex.Male or RoleSex.Female) || level > 80)
            throw new InvalidDataException("Divinity protagonist sex or node cursor is invalid.");
        uint suffix = 1;
        for (uint i = 1; i <= level; i++) if (Node(i).ProtagonistQuality != 0) suffix = Node(i).ProtagonistQuality;
        return (sex == RoleSex.Male ? 20000u : 20100u) + suffix;
    }

    public static IReadOnlyDictionary<string, decimal> Attributes(uint level)
    {
        if (level > 80) throw new InvalidDataException("Saved divinity cursor is outside the complete eighty-node source.");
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
        if (world.Divinity?.Baseline is null || world.Divinity.Baseline.LitNodeCount > 80)
            throw new InvalidDataException("Saved divinity baseline is missing or outside its exact source range.");
        var hero = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).SingleOrDefault(row => row.HeroInstanceId == 1);
        if (hero is null || hero.HeroDefinitionId != DefinitionFor(world.Profile.Baseline.Role.Sex, world.Divinity.Baseline.LitNodeCount) ||
            world.Divinity.Baseline.LitNodeCount != 0 && world.Profile.Baseline.Role.Level < Frozen.Value.UnlockPlayerLevel)
            throw new InvalidDataException("Saved protagonist definition or player gate disagrees with its actual divinity progress and sex.");
    }

    private static NativeCatalog ReadEmbedded()
    {
        using var stream = typeof(DivinitySourceCatalog).Assembly.GetManifestResourceStream("Divinity.original.bytes")
            ?? throw new InvalidDataException("The exact frozen original divinity resource is absent from this server.");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (Hash(bytes) != CatalogSha256) throw new InvalidDataException("Embedded divinity source bytes changed.");
        var source = NativeCatalog.Parser.ParseFrom(bytes);
        if (source.SchemaVersion != 1 || source.SourceSha256.Length != 32 || source.UnlockPlayerLevel != 13 ||
            source.FragmentItemId != 40001 || source.Constellations.Count != 16 || source.Nodes.Count != 80 ||
            source.Nodes.Sum(row => checked((long)row.FragmentCost)) != 252)
            throw new InvalidDataException("Divinity original source header or exact complete costs changed.");
        for (var i = 0; i < source.Nodes.Count; i++)
        {
            var row = source.Nodes[i]; var level = (uint)i + 1;
            if (row.Level != level || row.NodeId != 10000 + level || row.ConstellationId != (level - 1) / 5 + 1 ||
                row.Position != (level - 1) % 5 + 1 || row.FragmentCost == 0 || row.Rewards.Count > 4 ||
                row.Rewards.Any(reward => reward.ItemId == 0 || reward.Quantity == 0))
                throw new InvalidDataException($"Divinity original node{level} is incomplete.");
        }
        return source;
    }

    private static byte[] ReadVerified(string path, string expected)
    {
        var bytes = File.ReadAllBytes(path);
        if (Hash(bytes) != expected) throw new InvalidDataException($"Divinity source hash changed: {path}.");
        return bytes;
    }
    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
