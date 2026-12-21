using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.ItemUse.V1;

namespace LocalEdition.Server;

// U-03 (User Decision 2.1): compliance drop-pool replacements & newly published non-cash boxes.
// Embedded and SHA-256 verified against vendor/banxia-inventory/drop-compliance-replacements.json
// so all legacy frozen vendor manifests keep their original SHA-256 pins for historical save receipts.
public static class DropComplianceInventoryCatalog
{
    public const string PackageName = "drop-compliance-v1";
    public const string Version = "inventory-drop-compliance-v1";
    public const string RelativePath = "banxia-inventory/drop-compliance-replacements.json";
    public const string ResourceName = "DropCompliance.rules.json";
    public const string SourceSha256 = "52CA96986B80B68AC783BE8AD9FE7E126BB3D82020719662D6034BCE9D6EBFAB";

    private static readonly byte[] FrozenBytes = ReadEmbeddedVerified();
    private static readonly ParsedCatalog Parsed = Parse(FrozenBytes);

    public static IReadOnlyDictionary<uint, InventoryBoxRule> NewBoxes => Parsed.NewBoxes;
    public static IReadOnlyDictionary<uint, InventoryBoxRule> OverrideBoxes => Parsed.OverrideBoxes;
    public static IReadOnlyDictionary<uint, RandomBoxRule> OverrideRandomBoxes => Parsed.OverrideRandomBoxes;
    public static IReadOnlySet<uint> BlockedClientBagItemIds => Parsed.BlockedClientBagItemIds;

    public static bool IsOverriddenBox(uint itemId) => Parsed.OverrideBoxes.ContainsKey(itemId);
    public static bool IsOverriddenRandomBox(uint itemId) => Parsed.OverrideRandomBoxes.ContainsKey(itemId);
    public static InventoryBoxRule ResolveBox(InventoryBoxRule legacy) =>
        Parsed.OverrideBoxes.TryGetValue(legacy.ItemId, out var replacement) ? replacement : legacy;
    public static RandomBoxRule ResolveRandomBox(RandomBoxRule legacy) =>
        Parsed.OverrideRandomBoxes.TryGetValue(legacy.ItemId, out var replacement) ? replacement : legacy;

    internal static byte[] ReadSource() => FrozenBytes.ToArray();

    internal static void VerifySource(string catalogRoot)
    {
        var path = Path.Combine(Path.GetFullPath(catalogRoot), "banxia-inventory", "drop-compliance-replacements.json");
        var disk = File.ReadAllBytes(path);
        if (!Convert.ToHexString(SHA256.HashData(disk)).Equals(SourceSha256, StringComparison.OrdinalIgnoreCase) ||
            !disk.AsSpan().SequenceEqual(FrozenBytes))
            throw new InvalidDataException("Drop-compliance inventory rules on disk differ from the frozen compiled source.");
    }

    private static byte[] ReadEmbeddedVerified()
    {
        using var stream = typeof(DropComplianceInventoryCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException("Drop-compliance inventory rules resource was not embedded.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(SourceSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Embedded drop-compliance inventory rules SHA-256 verification failed.");
        return bytes;
    }

    private static ParsedCatalog Parse(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        if (root.GetProperty("ruleVersion").GetString() != Version)
            throw new InvalidDataException("Drop-compliance inventory ruleVersion mismatch.");

        static Dictionary<uint, InventoryBoxRule> ReadBoxes(JsonElement array)
        {
            var result = new Dictionary<uint, InventoryBoxRule>();
            foreach (var row in array.EnumerateArray())
            {
                var id = row.GetProperty("itemId").GetUInt32();
                var mode = Enum.Parse<ItemUseMode>(row.GetProperty("mode").GetString()!);
                var rewards = row.GetProperty("rewards").EnumerateArray().Select(value => new ItemReward
                {
                    RewardType = value.GetProperty("rewardType").GetUInt32(),
                    DefinitionId = value.GetProperty("definitionId").GetUInt32(),
                    Quantity = value.GetProperty("quantity").GetUInt64(),
                    OptionId = value.GetProperty("optionId").GetUInt32()
                }).ToArray();
                result.Add(id, new InventoryBoxRule(id, mode, rewards));
            }
            return result;
        }

        static Dictionary<uint, RandomBoxRule> ReadRandomBoxes(JsonElement array)
        {
            var result = new Dictionary<uint, RandomBoxRule>();
            foreach (var row in array.EnumerateArray())
            {
                var id = row.GetProperty("itemId").GetUInt32();
                var rewards = row.GetProperty("rewards").EnumerateArray().Select(value => new RandomBoxReward(
                    value.GetProperty("rewardType").GetUInt32(),
                    value.GetProperty("definitionId").GetUInt32(),
                    value.GetProperty("quantity").GetUInt64(),
                    value.GetProperty("weight").GetInt32(),
                    value.GetProperty("sourceOptionId").GetUInt32())).ToArray();
                result.Add(id, new RandomBoxRule(id, rewards));
            }
            return result;
        }

        var newBoxes = ReadBoxes(root.GetProperty("boxes"));
        var overrideBoxes = ReadBoxes(root.GetProperty("overrideBoxes"));
        var overrideRandomBoxes = ReadRandomBoxes(root.GetProperty("overrideRandomBoxes"));
        var blocked = root.GetProperty("blockedClientBagItemIds").EnumerateArray().Select(v => v.GetUInt32()).ToHashSet();

        if (newBoxes.Count != 14 || overrideBoxes.Count != 6 || overrideRandomBoxes.Count != 10 || blocked.Count != 52)
            throw new InvalidDataException("Drop-compliance inventory catalog counts differ from the audited U-03 contract.");
        if (blocked.Contains(40492u))
            throw new InvalidDataException("Gender conversion item 40492 must never be blocked by drop-compliance.");

        foreach (var box in newBoxes.Values.Concat(overrideBoxes.Values))
            foreach (var reward in box.Rewards)
                ValidateCompliantReward(box.ItemId, reward.RewardType, reward.DefinitionId, reward.Quantity, blocked);

        foreach (var box in overrideRandomBoxes.Values)
        {
            if (box.Rewards.Count == 0 || box.TotalWeight <= 0)
                throw new InvalidDataException($"Drop-compliance random box {box.ItemId} has an empty pool.");
            foreach (var reward in box.Rewards)
                ValidateCompliantReward(box.ItemId, reward.RewardType, reward.DefinitionId, reward.Quantity, blocked);
        }

        return new ParsedCatalog(newBoxes, overrideBoxes, overrideRandomBoxes, blocked);
    }

    private static void ValidateCompliantReward(uint parentId, uint rewardType, uint definitionId, ulong quantity, HashSet<uint> blocked)
    {
        if (quantity == 0)
            throw new InvalidDataException($"Drop-compliance box {parentId} has a zero-quantity reward.");
        if (rewardType is 66 or 67)
            throw new InvalidDataException($"Drop-compliance box {parentId} must never grant cash/VIP-exp reward type {rewardType}.");
        if (rewardType == 4 && (blocked.Contains(definitionId) || definitionId is 40664u or 40685u or 40687u or 50042u))
            throw new InvalidDataException($"Drop-compliance box {parentId} must never drop blocked or colliding item {definitionId}.");
    }

    private sealed record ParsedCatalog(
        IReadOnlyDictionary<uint, InventoryBoxRule> NewBoxes,
        IReadOnlyDictionary<uint, InventoryBoxRule> OverrideBoxes,
        IReadOnlyDictionary<uint, RandomBoxRule> OverrideRandomBoxes,
        IReadOnlySet<uint> BlockedClientBagItemIds);
}
