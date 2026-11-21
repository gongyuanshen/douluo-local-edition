using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed record AncientRuinsWeightedReward(int Weight, uint RewardType, uint DefinitionId,
    ulong MinimumQuantity, ulong MaximumQuantity);
public sealed record AncientRuinsBoxRule(uint DefinitionId, ulong DiamondCost, AncientRuinsWeightedReward[] Rewards);

public sealed class AncientRuinsCatalog
{
    public const string Version = "ancient-ruins-local-v1";
    public const string ManifestSha256 = "E17B3677C5CE979B1FDFB22640E273E6F40276F4FC3E784D2B187EBA4C3EE03C";
    public const uint MinimumPlayerLevel = 70, BattleLimit = 15, FreeResetLimit = 1,
        PaidResetCost = 200, WinCurrency = 12, WinScore = 12;
    public IReadOnlyList<uint> InitiallyUnlocked { get; }
    public IReadOnlyDictionary<uint, uint[]> Unlocks { get; }
    public IReadOnlyList<AncientRuinsBoxRule> Boxes { get; }
    public AncientRuinsWeightedReward[] WinExtras { get; }
    private readonly Dictionary<uint, uint> paidResetLimits;

    public AncientRuinsCatalog(string catalogRoot)
    {
        var directory = Path.Combine(catalogRoot, "ancient-ruins-v1");
        using var manifest = JsonDocument.Parse(Read(directory, "manifest.json", ManifestSha256));
        if (U(manifest.RootElement, "schemaVersion") != 1 || manifest.RootElement.GetProperty("version").GetString() != Version ||
            manifest.RootElement.GetProperty("sourceFiles").GetArrayLength() != 4)
            throw new InvalidDataException("Ancient-ruins manifest requires its four pinned source tables and approved version.");
        var dataHash = manifest.RootElement.GetProperty("outputs").GetProperty("AncientRuinsRules.json").GetString()!;
        using var document = JsonDocument.Parse(Read(directory, "AncientRuinsRules.json", dataHash));
        var rules = document.RootElement;
        if (U(rules, "schemaVersion") != 1 || rules.GetProperty("version").GetString() != Version)
            throw new InvalidDataException("Unknown ancient-ruins execution source version.");
        var local = rules.GetProperty("localRules");
        if (U(local, "minimumPlayerLevel") != MinimumPlayerLevel || U(local, "battleLimit") != BattleLimit ||
            U(local, "freeResetLimit") != FreeResetLimit || U(local, "paidResetCost") != PaidResetCost ||
            U(local, "winCurrency") != WinCurrency || U(local, "winScore") != WinScore || U(local, "opponentCount") != 12 ||
            local.GetProperty("guardianName").GetString() != "遗迹守卫" ||
            local.GetProperty("opponentPolicy").GetString() != "existing-arena-npc-nearest-first-entry-power-no-scaling-v1" ||
            local.GetProperty("playerHealthPolicy").GetString() != "full-each-battle" ||
            local.GetProperty("enemyHealthPolicy").GetString() != "persist-until-reset" ||
            local.GetProperty("businessDayPolicy").GetString() != "refresh-reset-quotas-preserve-round" ||
            local.GetProperty("manualResetScorePolicy").GetString() != "clear-current-preserve-highest")
            throw new InvalidDataException("Ancient-ruins approved local eligibility, rewards or lifecycle policy changed.");
        InitiallyUnlocked = Array.AsReadOnly(rules.GetProperty("initiallyUnlocked").EnumerateArray().Select(row => row.GetUInt32()).ToArray());
        var unlocks = rules.GetProperty("unlocks").EnumerateArray().ToDictionary(row => U(row, "definitionId"),
            row => row.GetProperty("targets").EnumerateArray().Select(value => value.GetUInt32()).ToArray());
        if (!InitiallyUnlocked.SequenceEqual(new uint[] { 1, 2, 3 }) ||
            !unlocks.Keys.Order().SequenceEqual(Enumerable.Range(1, 12).Select(value => (uint)value)) ||
            unlocks.Any(row => row.Value.Length == 0 || row.Value.Distinct().Count() != row.Value.Length ||
                row.Value.Any(target => target == row.Key || !unlocks.ContainsKey(target))))
            throw new InvalidDataException("Ancient-ruins twelve-node source adjacency or initial entrances are invalid.");
        Unlocks = new ReadOnlyDictionary<uint, uint[]>(unlocks);
        Boxes = Array.AsReadOnly(rules.GetProperty("boxes").EnumerateArray().Select(row => new AncientRuinsBoxRule(
            U(row, "definitionId"), row.GetProperty("diamondCost").GetUInt64(),
            row.GetProperty("rewards").EnumerateArray().Select(Reward).ToArray())).ToArray());
        WinExtras = rules.GetProperty("winExtras").EnumerateArray().Select(Reward).ToArray();
        if (!Boxes.Select(row => row.DefinitionId).SequenceEqual(new uint[] { 1, 2, 3, 4, 5 }) ||
            !Boxes.Select(row => row.DiamondCost).SequenceEqual(new ulong[] { 0, 45, 85, 125, 165 }) ||
            Boxes.Any(row => row.Rewards.Length != 10 || row.Rewards.Sum(reward => reward.Weight) != 100 ||
                !row.Rewards.SequenceEqual(Boxes[0].Rewards)) || WinExtras.Length != 3 || WinExtras.Sum(row => row.Weight) != 100)
            throw new InvalidDataException("Ancient-ruins five source box prices or complete weighted reward pools changed.");
        var checkpointRewards = rules.GetProperty("sourceCheckpointRewards").EnumerateArray().ToArray();
        if (!checkpointRewards.Select(row => U(row, "definitionId")).SequenceEqual(Enumerable.Range(1, 12).Select(value => (uint)value)) ||
            checkpointRewards.Any(row => U(row, "rewardType") != 75 || U(row, "quantity") != WinCurrency))
            throw new InvalidDataException("Ancient-ruins twelve source victory currency rows are incomplete.");
        paidResetLimits = rules.GetProperty("paidResetLimits").EnumerateArray().ToDictionary(row => U(row, "vip"), row => U(row, "limit"));
        if (!paidResetLimits.Keys.Order().SequenceEqual(Enumerable.Range(0, 21).Select(value => (uint)value)) ||
            paidResetLimits.Any(row => row.Value != (row.Key < 8 ? 0u : row.Key < 16 ? 1u : 2u)))
            throw new InvalidDataException("Ancient-ruins complete VIP0..20 source paid-reset limits changed.");
        var rewards = new List<ResourceRewardSummary> { new() { RewardType = 75, Quantity = WinCurrency } };
        foreach (var reward in Boxes.SelectMany(row => row.Rewards).Concat(WinExtras))
        {
            if (reward.Weight <= 0 || reward.MinimumQuantity == 0 || reward.MaximumQuantity < reward.MinimumQuantity ||
                !(reward.RewardType == 4 && reward.DefinitionId != 0 || reward.RewardType == 75 && reward.DefinitionId == 0))
                throw new InvalidDataException("Ancient-ruins source reward has an invalid weight, range or type mapping.");
            rewards.Add(new() { RewardType = reward.RewardType, DefinitionId = reward.DefinitionId, Quantity = reward.MinimumQuantity });
            rewards.Add(new() { RewardType = reward.RewardType, DefinitionId = reward.DefinitionId, Quantity = reward.MaximumQuantity });
        }
        new AcquisitionRewards(catalogRoot).Validate(rewards);
    }

    public uint PaidResetLimit(uint vip) => paidResetLimits.TryGetValue(vip, out var limit)
        ? limit : throw new InvalidDataException($"Ancient-ruins VIP {vip} has no original paid-reset quota.");

    private static AncientRuinsWeightedReward Reward(JsonElement row) => new(row.GetProperty("weight").GetInt32(),
        U(row, "rewardType"), U(row, "definitionId"), row.GetProperty("minimumQuantity").GetUInt64(), row.GetProperty("maximumQuantity").GetUInt64());
    private static uint U(JsonElement row, string key) => row.GetProperty(key).GetUInt32();
    private static byte[] Read(string directory, string name, string expected)
    {
        var bytes = File.ReadAllBytes(Path.Combine(directory, name));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Ancient-ruins source SHA mismatch: " + name);
        return bytes;
    }
}
