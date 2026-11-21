using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;

namespace LocalEdition.Server;

public sealed record RandomBoxReward(uint RewardType, uint DefinitionId, ulong Quantity, int Weight, uint SourceOptionId);
public sealed record RandomBoxRule(uint ItemId, IReadOnlyList<RandomBoxReward> Rewards)
{
    public int TotalWeight => checked((int)Rewards.Sum(row => (long)row.Weight));
    public RandomBoxReward Select(int sample)
    {
        if (sample < 0 || sample >= TotalWeight)
            throw new InvalidDataException("Random-box sample is outside the requested source-weight interval.");
        var boundary = 0L;
        return Rewards.First(row => (boundary += row.Weight) > sample);
    }
}

public sealed class RandomBoxCatalog
{
    public const string Version = "banxia-random-boxes-v1";
    public const string ManifestSha256 = "9C6B163D7BA464D7061E7175BBEC1977878A3A5ED6A3C92E802203EC729EAEEC";
    private const string RulesSha256 = "4CFC0E1C273B1592B18EDD8EA738FB44F713242BB2E741D22C487E6D833F4B84";
    private static readonly Lazy<IReadOnlyDictionary<uint, RandomBoxRule>> FrozenRules = new(ReadFrozenRules);
    public ClientItemCatalog Items { get; }
    public IReadOnlyDictionary<uint, RandomBoxRule> Boxes { get; }

    public RandomBoxCatalog(string catalogRoot)
    {
        var root = Path.Combine(Path.GetFullPath(catalogRoot), "banxia-random-boxes");
        using var manifest = JsonDocument.Parse(ReadVerified(root, "manifest.json", ManifestSha256));
        var outputs = manifest.RootElement.GetProperty("outputs");
        Items = ClientItemCatalog.Parser.ParseFrom(ReadVerified(root, "ItemCatalog.bytes", outputs.GetProperty("ItemCatalog.bytes").GetString()!));
        ReadVerified(root, "source-audit.json", outputs.GetProperty("source-audit.json").GetString()!);
        Boxes = ParseRules(ReadVerified(root, "RandomBoxRules.json", outputs.GetProperty("RandomBoxRules.json").GetString()!));
        var items = Items.Definitions.ToDictionary(row => row.DefinitionId);
        foreach (var rule in Boxes.Values)
            if (!items.TryGetValue(rule.ItemId, out var item) || item.UseMode != ItemUseMode.WeightedOne || item.QuickUseType == 1 ||
                rule.Rewards.Count == 0 || rule.Rewards.Any(row => row.Weight <= 0 || row.Quantity == 0 || row.SourceOptionId == 0 ||
                    row.RewardType is not (2 or 4 or 52 or 61 or 62 or 95) ||
                    (row.RewardType is 2 or 4 ? row.DefinitionId == 0 : row.DefinitionId != 0)) ||
                rule.Rewards.Select(row => row.SourceOptionId).Distinct().Count() != rule.Rewards.Count || rule.TotalWeight <= 0)
                throw new InvalidDataException($"Random-box rule {rule.ItemId} has an invalid published item, complete reward set or weight interval.");
    }

    public static void ValidateDraw(RandomBoxDrawAudit draw)
    {
        if (!FrozenRules.Value.TryGetValue(draw.ItemId, out var rule))
            throw new InvalidDataException($"Random-box item {draw.ItemId} does not belong to frozen source {Version}.");
        var selected = rule.Select(draw.Sample);
        if (draw.UpperBound != rule.TotalWeight || draw.SourceOptionId != selected.SourceOptionId ||
            draw.RewardType != selected.RewardType || draw.DefinitionId != selected.DefinitionId || draw.Quantity != selected.Quantity)
            throw new InvalidDataException("Random-box draw differs from its complete immutable weighted source.");
    }

    private static IReadOnlyDictionary<uint, RandomBoxRule> ReadFrozenRules()
    {
        using var stream = typeof(RandomBoxCatalog).Assembly.GetManifestResourceStream("RandomBox.original.json")
            ?? throw new InvalidDataException("The original complete random-box source was not embedded.");
        using var output = new MemoryStream();
        stream.CopyTo(output);
        var bytes = output.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != RulesSha256)
            throw new InvalidDataException("The embedded random-box rules differ from the original frozen source.");
        return ParseRules(bytes);
    }

    private static IReadOnlyDictionary<uint, RandomBoxRule> ParseRules(byte[] bytes)
    {
        using var rules = JsonDocument.Parse(bytes);
        return rules.RootElement.GetProperty("boxes").EnumerateArray().Select(row => new RandomBoxRule(
            row.GetProperty("itemId").GetUInt32(), row.GetProperty("rewards").EnumerateArray().Select(reward =>
                new RandomBoxReward(reward.GetProperty("rewardType").GetUInt32(), reward.GetProperty("definitionId").GetUInt32(),
                    reward.GetProperty("quantity").GetUInt64(), reward.GetProperty("weight").GetInt32(),
                    reward.GetProperty("sourceOptionId").GetUInt32())).ToArray())).ToDictionary(row => row.ItemId);
    }

    private static byte[] ReadVerified(string root, string name, string expected)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root, name));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Random-box catalog {name} does not match {Version}.");
        return bytes;
    }
}
