using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed record HeartMethodAttributeRule(uint Id, uint Quality, string Stat, decimal Base, decimal PerLevel, bool AllFriends,
    uint DressAddType = 0, bool Percent = false);

public sealed class HeartMethodCatalog
{
    public const string Version = "heart-method-local-v1";
    public const string SourceSha256 = "AACAFAA81BC8DEAEF0ABC0C6024B184018EEA1D375D3CE35FBC18464C22267B6";
    public const string PolicySha256 = "146A2B8A6B22600E15E52C4488EC22083F304B525AF976EA7D4FAE0D9584EEDC";
    public const uint MaxLevel = 300;
    public const uint MaxBreakthroughLevel = 5;
    public const uint MaxAttributeRows = 3;
    public const uint UpgradePillItemId = 40677;
    public const uint BreakthroughMaterialItemId = 40678;
    public const uint WashStoneItemId = 40314;
    public const uint InsightItemId = 40732;
    public const uint AdvancedBreakthroughStoneItemId = 40733;
    public const uint AutoWashMaxAttempts = 50;
    // Lv1..150 frozen from 92e949e1 (200 / 1000 / 5000); Lv151..300 continues smoothly at 5000 pills/level.
    public static ulong UpgradePillCost(uint currentLevel) =>
        currentLevel < 50u ? 200uL : currentLevel < 100u ? 1000uL : 5000uL;
    // Lv201..250 adds 800 x 40732; Lv251..300 adds 1000 x 40732.
    public static ulong UpgradeInsightCost(uint currentLevel) =>
        currentLevel < 200u ? 0uL : currentLevel < 250u ? 800uL : 1000uL;
    public static (ulong Materials, ulong Diamonds, ulong AdvancedStones) BreakthroughCost(uint currentBreakthroughLevel) =>
        currentBreakthroughLevel switch
        {
            0 => (30_000uL, 5_000uL, 0uL),
            1 => (50_000uL, 8_000uL, 0uL),
            2 => (50_000uL, 0uL, 1uL),
            3 => (50_000uL, 0uL, 2uL),
            4 => (50_000uL, 0uL, 5uL),
            _ => throw new InvalidDataException($"Unsupported heart-method breakthrough level {currentBreakthroughLevel}.")
        };
    public static uint ExpectedAttributeCount(uint breakthroughLevel) =>
        Math.Min(breakthroughLevel + 1u, MaxAttributeRows);
    public static ulong WashStoneCost(int retainedRowCount) =>
        retainedRowCount switch
        {
            0 => 10uL,
            1 => 15uL,
            2 => 30uL,
            _ => throw new InvalidDataException("Validated retained-row count changed.")
        };
    public static bool MatchesAutoWashTarget(HeartMethodAttributeRule candidate, HeartMethodAttributeRule target) =>
        candidate.Quality >= target.Quality &&
        candidate.Stat == target.Stat &&
        candidate.DressAddType == target.DressAddType &&
        candidate.Percent == target.Percent;
    public IReadOnlyDictionary<uint, HeartMethodAttributeRule> Attributes { get; }
    internal static readonly HeartMethodCatalog Approved = Embedded();
    public static IReadOnlyList<int> QualityWeights { get; } = Array.AsReadOnly(new[] { 4600, 1458, 2292, 1000, 500, 100, 50 });
    public HeartMethodCatalog(string root)
    {
        root = Path.Combine(root, "heart-method");
        using var manifest = JsonDocument.Parse(Read(root, "manifest.json", SourceSha256));
        foreach (var output in manifest.RootElement.GetProperty("outputs").EnumerateObject())
            Read(root, output.Name, output.Value.GetString()!);
        using var catalog = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "HeartMethodCatalog.json")));
        Attributes = Parse(catalog.RootElement);
    }
    private HeartMethodCatalog(JsonElement catalog) => Attributes = Parse(catalog);
    private static IReadOnlyDictionary<uint, HeartMethodAttributeRule> Parse(JsonElement catalog)
    {
        var attributes = catalog.GetProperty("attributes").EnumerateArray().Select(row =>
        {
            var dressAddType = row.GetProperty("dress_add_type").GetUInt32();
            var percent = row.TryGetProperty("percent", out var percentElement) && percentElement.GetBoolean();
            return new HeartMethodAttributeRule(
                row.GetProperty("attribute_id").GetUInt32(), row.GetProperty("quality").GetUInt32(), row.GetProperty("stat_key").GetString()!,
                row.GetProperty("base_value").GetDecimal(), row.GetProperty("per_level_value").GetDecimal(), dressAddType == 100,
                dressAddType, percent);
        }).ToDictionary(row => row.Id);
        if (!attributes.Keys.Order().SequenceEqual(Enumerable.Range(1, 148).Select(value => (uint)value)))
            throw new InvalidDataException("Heart-method catalog is missing an original attribute identity.");
        return attributes;
    }
    private static HeartMethodCatalog Embedded()
    {
        using var stream = typeof(HeartMethodCatalog).Assembly.GetManifestResourceStream("HeartMethod.approved.json")
            ?? throw new InvalidDataException("Approved heart-method source is missing from the service assembly.");
        using var output = new MemoryStream(); stream.CopyTo(output); var bytes = output.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != "FDAEE4E77B79BDA4143EB35BF6B5076F0F650C80ECDEABFE030A7B9E33B54C4B")
            throw new InvalidDataException("Embedded approved heart-method attributes differ from the frozen source.");
        using var document = JsonDocument.Parse(bytes); return new(document.RootElement);
    }
    private static byte[] Read(string root, string file, string expected)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root, file));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Heart-method exact source/policy checksum changed: " + file);
        return bytes;
    }
}
