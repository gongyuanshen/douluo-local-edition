using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed record ArenaRulerRewardBand(uint MinimumRank, uint MaximumRank,
    ResourceRewardSummary[] Defeated, ResourceRewardSummary[] Survived);

public sealed class ArenaRulerCatalog
{
    public const string Version = "local-arena-ruler-v1";
    public const string ManifestSha256 = "FA3C191E8B2D24F51D5F857D56847A314BAD333419B5903DB19444CB95F594EF";
    public IReadOnlyList<ArenaRulerRewardBand> RewardBands { get; }
    public ResourceRewardSummary[] LuckyRewards { get; }
    public ResourceRewardSummary DefenderReward { get; }
    private readonly Dictionary<uint, uint> _challengeLimits;

    public ArenaRulerCatalog(string catalogRoot)
    {
        var directory = Path.Combine(catalogRoot, "arena-ruler-v1");
        using var manifest = JsonDocument.Parse(Read(directory, "manifest.json", ManifestSha256));
        var identity = manifest.RootElement;
        using var document = JsonDocument.Parse(Read(directory, "SourceRules.json",
            identity.GetProperty("outputs").GetProperty("SourceRules.json").GetString()!));
        var rules = document.RootElement;
        if (U(identity, "schemaVersion") != 1 || identity.GetProperty("version").GetString() != Version ||
            identity.GetProperty("sourceFiles").GetArrayLength() != 2 || U(rules, "schemaVersion") != 1 ||
            rules.GetProperty("version").GetString() != Version || U(rules, "sourceDiamondRewardType") != 51 ||
            U(rules, "nativeDiamondRewardType") != 95 || U(rules, "nativeDiamondCurrencyId") != 3 ||
            U(rules, "defenderTitleId") != 155 || !identity.GetProperty("reusedRandomBoxManifestSha256").GetString()!
                .Equals(RandomBoxCatalog.ManifestSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Arena-ruler source identity, diamond mapping or reused box source changed.");
        _challengeLimits = rules.GetProperty("challengeLimits").EnumerateArray()
            .ToDictionary(row => U(row, "vip"), row => U(row, "limit"));
        if (!_challengeLimits.Keys.Order().SequenceEqual(Enumerable.Range(0, 21).Select(vip => (uint)vip)) ||
            _challengeLimits.Any(row => row.Value != (row.Key < 7 ? 1u : row.Key < 12 ? 2u : 3u)))
            throw new InvalidDataException("Arena-ruler requires the complete Banxia VIP0..20 challenge quotas.");
        RewardBands = Array.AsReadOnly(rules.GetProperty("rewardBands").EnumerateArray().Select(row =>
            new ArenaRulerRewardBand(U(row, "minimumRank"), U(row, "maximumRank"),
                Rewards(row.GetProperty("defeated")), Rewards(row.GetProperty("survived")))).ToArray());
        if (!RewardBands.Select(row => (row.MinimumRank, row.MaximumRank)).SequenceEqual(new[]
            { (1u, 1u), (2u, 2u), (3u, 3u), (4u, 19u), (20u, 49u), (50u, 0u) }) ||
            RewardBands.Any(row => row.Defeated.Length != 3 || row.Survived.Length != 2 ||
                !row.Defeated.Select(reward => reward.RewardType).SequenceEqual(new uint[] { 4, 62, 52 }) ||
                !row.Survived.Select(reward => reward.RewardType).SequenceEqual(new uint[] { 62, 52 })))
            throw new InvalidDataException("Arena-ruler six complete defeated/survived reward bands changed.");
        LuckyRewards = Rewards(rules.GetProperty("luckyRewards"));
        DefenderReward = Reward(rules.GetProperty("defenderReward"));
        if (LuckyRewards is not [{ RewardType: 95, DefinitionId: 0, Quantity: 50 }] ||
            DefenderReward is not { RewardType: 4, DefinitionId: 42055, Quantity: 1 })
            throw new InvalidDataException("Arena-ruler lucky diamonds or existing defender token42055 changed.");
        var boxes = new RandomBoxCatalog(catalogRoot);
        var boxIds = new uint[] { 40539, 40540, 40541, 40542 };
        var names = new[] { "紫金宝箱", "黄金宝箱", "银色宝箱", "参与宝箱" };
        var optionCounts = new[] { 18, 17, 16, 9 };
        for (var index = 0; index < boxIds.Length; index++)
            if (!boxes.Boxes.TryGetValue(boxIds[index], out var box) || box.Rewards.Count != optionCounts[index] ||
                boxes.Items.Definitions.Single(row => row.DefinitionId == boxIds[index]).Name != names[index])
                throw new InvalidDataException("Arena-ruler reward box identity or complete existing random pool changed.");
        if (!RewardBands.Select(row => row.Defeated[0].DefinitionId).SequenceEqual(new uint[]
            { 40539, 40540, 40541, 40542, 40542, 40542 }))
            throw new InvalidDataException("Arena-ruler rank awards no longer use their original four boxes.");
        var titles = new TitleRulesCatalog(); var title = titles.Get(155);
        if (!titles.CatalogSha256.Equals(identity.GetProperty("reusedTitleCatalogSha256").GetString(), StringComparison.OrdinalIgnoreCase) ||
            title.CommodityId != 42055 || title.EffectiveDays != 1 || title.Name != "神界之王" ||
            title.Bonus.Health != 50000 || title.Bonus.DamageAddBasisPoints != 6000 || titles.MinimumPlayerLevel != 40)
            throw new InvalidDataException("Arena-ruler defender reward lost the existing one-day title155 activation chain.");
        new AcquisitionRewards(catalogRoot).Validate(RewardBands.SelectMany(row => row.Defeated.Concat(row.Survived))
            .Concat(LuckyRewards).Append(DefenderReward));
    }

    public uint ChallengeLimit(uint vip) => _challengeLimits.TryGetValue(vip, out var limit)
        ? limit : throw new InvalidDataException($"Arena-ruler VIP {vip} has no approved source quota.");

    private static ResourceRewardSummary[] Rewards(JsonElement rows) => rows.EnumerateArray().Select(Reward).ToArray();
    private static ResourceRewardSummary Reward(JsonElement row) => new()
    { RewardType = U(row, "rewardType"), DefinitionId = U(row, "definitionId"), Quantity = row.GetProperty("quantity").GetUInt64() };
    private static uint U(JsonElement row, string key) => row.GetProperty(key).GetUInt32();
    private static byte[] Read(string directory, string name, string expected)
    {
        var bytes = File.ReadAllBytes(Path.Combine(directory, name));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Arena-ruler frozen source SHA mismatch: " + name);
        return bytes;
    }
}
