using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed record AwakeningExtensionItem(uint DefinitionId, string Name, string Description, uint Color,
    string IconPath, IReadOnlyDictionary<string, decimal> Attributes, ulong RecipeCoinCost,
    IReadOnlyList<CultivationCost> Materials, ulong DecomposeReturn);

public sealed class AwakeningExtensionCatalog
{
    public const string Version = "awakening-extension-71-140-v1";
    public const string ResourceName = "AwakeningExtension.source.json";
    public const string BaseCatalogSha256 = "07AA8F8EFD7B94337315EDA93D4C2EC16356ADBADC35BA88913C19D199EAB430";
    public const string SourceSha256 = "5E3588AFEC988E36E9C387062EF05511B1770B71BDADE1426533BB76A2AA8547";
    public const uint MinimumExtensionLevel = 71;
    public const uint MaximumLevel = 140;
    public const uint ExtensionItemId = 49810;

    private static readonly Lazy<AwakeningExtensionCatalog> Embedded = new(() => Parse(ReadEmbedded()));

    public AwakeningExtensionItem ExtensionItem { get; }
    public IReadOnlyDictionary<(uint Profile, uint Level), AwakeningLevelRow> Levels { get; }
    public IReadOnlyDictionary<(uint Profile, uint Level), IReadOnlyDictionary<string, decimal>> Growth { get; }
    public IReadOnlyDictionary<uint, IReadOnlyDictionary<uint, IReadOnlyDictionary<string, decimal>>> Milestones { get; }

    private AwakeningExtensionCatalog(
        AwakeningExtensionItem extensionItem,
        IReadOnlyDictionary<(uint Profile, uint Level), AwakeningLevelRow> levels,
        IReadOnlyDictionary<(uint Profile, uint Level), IReadOnlyDictionary<string, decimal>> growth,
        IReadOnlyDictionary<uint, IReadOnlyDictionary<uint, IReadOnlyDictionary<string, decimal>>> milestones)
    {
        ExtensionItem = extensionItem;
        Levels = levels;
        Growth = growth;
        Milestones = milestones;
    }

    public static AwakeningExtensionCatalog Load(string? catalogRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(catalogRoot))
        {
            var diskPath = Path.Combine(Path.GetFullPath(catalogRoot), Version, "SourceRules.json");
            if (File.Exists(diskPath))
            {
                var diskBytes = File.ReadAllBytes(diskPath);
                VerifyBytes(diskBytes, diskPath);
            }
        }
        return Embedded.Value;
    }

    private static byte[] ReadEmbedded()
    {
        using var stream = typeof(AwakeningExtensionCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException($"Embedded awakening extension catalog '{ResourceName}' is missing.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        var bytes = ms.ToArray();
        VerifyBytes(bytes, ResourceName);
        return bytes;
    }

    private static void VerifyBytes(byte[] bytes, string sourceLabel)
    {
        var actual = Convert.ToHexString(SHA256.HashData(bytes));
        if (!actual.Equals(SourceSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Awakening extension catalog '{sourceLabel}' SHA-256 mismatch: expected {SourceSha256}, got {actual}.");
    }

    private static AwakeningExtensionCatalog Parse(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32() != 1 ||
            root.GetProperty("version").GetString() != Version ||
            root.GetProperty("baseCatalogSha256").GetString() != BaseCatalogSha256 ||
            root.GetProperty("maximumLevel").GetUInt32() != MaximumLevel)
            throw new InvalidDataException("Awakening extension catalog header is invalid.");

        var itemEl = root.GetProperty("extensionCommodity");
        var itemId = itemEl.GetProperty("definitionId").GetUInt32();
        if (itemId != ExtensionItemId)
            throw new InvalidDataException($"Expected extension awakening item {ExtensionItemId}, got {itemId}.");
        var attrArr = itemEl.GetProperty("attributes").EnumerateArray().Select(v => v.GetDecimal()).ToArray();
        if (attrArr.Length != 4)
            throw new InvalidDataException("Extension awakening item attributes must have 4 entries.");
        var recipeEl = itemEl.GetProperty("recipe");
        var materials = recipeEl.GetProperty("materials").EnumerateArray().Select(m =>
        {
            var defId = m.GetProperty("definitionId").GetUInt32();
            if (defId is 40727 or 40728)
                throw new InvalidDataException("Single-version awakening random boxes are forbidden.");
            return new CultivationCost(defId, m.GetProperty("quantity").GetUInt64());
        }).ToArray();
        if (materials.Length != 9 || !materials.Select(m => m.ItemId).SequenceEqual(Enumerable.Range(49801, 9).Select(x => (uint)x)) ||
            materials.Any(m => m.Quantity != 1))
            throw new InvalidDataException("Extension item 49810 recipe must require 49801..49809 each x1.");

        var item = new AwakeningExtensionItem(
            itemId,
            itemEl.GetProperty("name").GetString()!,
            itemEl.GetProperty("description").GetString()!,
            itemEl.GetProperty("color").GetUInt32(),
            itemEl.GetProperty("iconPath").GetString()!,
            new Dictionary<string, decimal>
            {
                ["maxhp"] = attrArr[0],
                ["atk"] = attrArr[1],
                ["def"] = attrArr[2],
                ["mdef"] = attrArr[3]
            },
            recipeEl.GetProperty("boundCoinCost").GetUInt64(),
            materials,
            itemEl.GetProperty("decomposeReturn").GetUInt64());

        var levels = new Dictionary<(uint Profile, uint Level), AwakeningLevelRow>();
        foreach (var profile in root.GetProperty("awakeningProfiles").EnumerateArray())
        {
            var profileId = profile.GetProperty("profileId").GetUInt32();
            foreach (var row in profile.GetProperty("levels").EnumerateArray())
            {
                var level = row.GetProperty("level").GetUInt32();
                if (level is < MinimumExtensionLevel or > MaximumLevel)
                    throw new InvalidDataException($"Extension awakening level {level} is outside {MinimumExtensionLevel}..{MaximumLevel}.");
                var slotIds = row.GetProperty("itemIds").EnumerateArray().Select(v => v.GetUInt32()).ToArray();
                if (slotIds.Length != 4 || slotIds.Any(id => id is 40727 or 40728))
                    throw new InvalidDataException($"Extension awakening level {profileId}/{level} has invalid item slots.");
                // LegacyPartnerAwakeningLevelGate: levels 51..140 all share the 120 level gate.
                levels.Add((profileId, level), new AwakeningLevelRow(
                    level,
                    120u,
                    row.GetProperty("boundCoinCost").GetUInt64(),
                    row.GetProperty("pillItemId").GetUInt32(),
                    row.GetProperty("pillCost").GetUInt64(),
                    row.GetProperty("samePartnerCost").GetUInt32(),
                    slotIds));
            }
        }
        if (levels.Count != 5 * 70)
            throw new InvalidDataException($"Expected 350 extension awakening levels (5 profiles x 70), got {levels.Count}.");

        var growth = new Dictionary<(uint Profile, uint Level), IReadOnlyDictionary<string, decimal>>();
        foreach (var profile in root.GetProperty("awakeningGrowthProfiles").EnumerateArray())
        {
            var profileId = profile.GetProperty("profileId").GetUInt32();
            foreach (var row in profile.GetProperty("levels").EnumerateArray())
            {
                var level = row.GetProperty("level").GetUInt32();
                if (level is < MinimumExtensionLevel or > MaximumLevel)
                    throw new InvalidDataException($"Extension awakening growth level {level} is outside {MinimumExtensionLevel}..{MaximumLevel}.");
                growth.Add((profileId, level), new Dictionary<string, decimal>
                {
                    ["atk"] = row.GetProperty("attack").GetDecimal(),
                    ["maxhp"] = row.GetProperty("maxHp").GetDecimal(),
                    ["def"] = row.GetProperty("defense").GetDecimal(),
                    ["mdef"] = row.GetProperty("magicDefense").GetDecimal()
                });
            }
        }
        if (growth.Count != 5 * 70)
            throw new InvalidDataException($"Expected 350 extension awakening growth rows, got {growth.Count}.");

        var milestones = new Dictionary<uint, IReadOnlyDictionary<uint, IReadOnlyDictionary<string, decimal>>>();
        foreach (var profile in root.GetProperty("awakeningMilestoneProfiles").EnumerateArray())
        {
            var profileId = profile.GetProperty("profileId").GetUInt32();
            var map = new Dictionary<uint, IReadOnlyDictionary<string, decimal>>();
            foreach (var row in profile.GetProperty("milestones").EnumerateArray())
            {
                var level = row.GetProperty("level").GetUInt32();
                if (level is < MinimumExtensionLevel or > MaximumLevel)
                    throw new InvalidDataException($"Extension awakening milestone level {level} is outside {MinimumExtensionLevel}..{MaximumLevel}.");
                map.Add(level, row.GetProperty("attributes").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetDecimal()));
            }
            if (map.Count != 70)
                throw new InvalidDataException($"Expected 70 extension milestones for profile {profileId}, got {map.Count}.");
            milestones.Add(profileId, map);
        }
        if (milestones.Count != 5)
            throw new InvalidDataException($"Expected 5 extension milestone profiles, got {milestones.Count}.");

        return new AwakeningExtensionCatalog(item, levels, growth, milestones);
    }
}
