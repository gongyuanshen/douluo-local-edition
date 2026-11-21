using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed record LevelGiftReward(uint RewardType, uint DefinitionId, ulong Quantity, uint CurrencyId);
public sealed record LevelGiftRule(uint TierId, uint Level, IReadOnlyList<LevelGiftReward> Rewards);

public sealed class LevelGiftCatalog
{
    public const string Version = "banxia-free-level-gifts-v1";
    public const string ManifestSha256 = "9B625BF11A45E3AD954F296B550A982606B8784068363A80066AAB1094C3C2A9";
    public IReadOnlyList<LevelGiftRule> Tiers { get; }

    public LevelGiftCatalog(string catalogRoot)
    {
        var root = Path.Combine(Path.GetFullPath(catalogRoot), "banxia-level-gifts");
        using var manifest = JsonDocument.Parse(ReadVerified(root, "manifest.json", ManifestSha256));
        var outputs = manifest.RootElement.GetProperty("outputs");
        using var rules = JsonDocument.Parse(ReadVerified(root, "LevelGiftRules.json", outputs.GetProperty("LevelGiftRules.json").GetString()!));
        ReadVerified(root, "source-audit.json", outputs.GetProperty("source-audit.json").GetString()!);
        Tiers = rules.RootElement.GetProperty("tiers").EnumerateArray().Select(row => new LevelGiftRule(
            row.GetProperty("tierId").GetUInt32(), row.GetProperty("level").GetUInt32(),
            row.GetProperty("rewards").EnumerateArray().Select(reward => new LevelGiftReward(
                reward.GetProperty("rewardType").GetUInt32(), reward.GetProperty("definitionId").GetUInt32(),
                reward.GetProperty("quantity").GetUInt64(), reward.GetProperty("currencyId").GetUInt32())).ToArray())).ToArray();
    }

    public static void ValidateOperationSource(OperationRecord operation)
    {
        if (operation.LevelGiftRuleVersion is null && operation.LevelGiftSourceSha256 is null) return;
        if (operation.LevelGiftRuleVersion != Version || operation.LevelGiftSourceSha256 != ManifestSha256)
            throw new InvalidDataException("Level gift operation has an unknown or incomplete source receipt.");
    }

    private static byte[] ReadVerified(string root, string name, string expectedSha256)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root, name));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Level gift catalog {name} does not match the frozen {Version} source.");
        return bytes;
    }
}
