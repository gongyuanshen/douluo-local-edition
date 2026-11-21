using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;

namespace LocalEdition.Server;

public sealed class SoulBoneFragmentBoxCatalog
{
    public const string Version = "personal-soul-bone-fragment-boxes-v1";
    public const string ManifestSha256 = "C645B81D8E62D2B9E4BB5020E66576B4FEB78F48A56305F2D82C3A0088C9B6D4";
    public const string BaseCatalogSha256 = "BAB7BD3E7F8CE9E39A32D938ED50A4EEC0CB4AF7564F74DE349A5770B73B3A38";
    public ClientItemCatalog Items { get; }
    public IReadOnlyDictionary<uint, RandomBoxRule> RandomBoxes { get; }
    public IReadOnlyDictionary<uint, InventoryBoxRule> ChoiceBoxes { get; }

    public SoulBoneFragmentBoxCatalog(string catalogRoot)
    {
        var root = Path.Combine(catalogRoot, "soul-bone-fragment-boxes");
        using var manifest = JsonDocument.Parse(ReadVerified(root, "manifest.json", ManifestSha256));
        var outputs = manifest.RootElement.GetProperty("outputs");
        var itemBytes = ReadVerified(root, "ItemCatalog.bytes", outputs.GetProperty("ItemCatalog.bytes").GetString()!);
        if (Convert.ToHexString(SHA256.HashData(itemBytes)) != BaseCatalogSha256 ||
            !itemBytes.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(catalogRoot, "banxia-random-boxes/ItemCatalog.bytes"))))
            throw new InvalidDataException("Fragment-box catalog changed the preserved original client definitions.");
        Items = ClientItemCatalog.Parser.ParseFrom(itemBytes);
        using var rules = JsonDocument.Parse(ReadVerified(root, "FragmentBoxRules.json", outputs.GetProperty("FragmentBoxRules.json").GetString()!));
        using var audit = JsonDocument.Parse(ReadVerified(root, "identity-audit.json", outputs.GetProperty("identity-audit.json").GetString()!));
        if (rules.RootElement.GetProperty("ruleVersion").GetString() != Version || audit.RootElement.GetProperty("ruleVersion").GetString() != Version)
            throw new InvalidDataException("Fragment-box policy and exact-identity source disagree.");
        var rows = rules.RootElement.GetProperty("boxes").EnumerateArray().ToArray();
        RandomBoxes = rows.Where(row => row.GetProperty("mode").GetString() == "WeightedOne").Select(row => new RandomBoxRule(
            row.GetProperty("itemId").GetUInt32(), row.GetProperty("rewards").EnumerateArray().Select(reward => new RandomBoxReward(
                reward.GetProperty("rewardType").GetUInt32(), reward.GetProperty("definitionId").GetUInt32(), reward.GetProperty("quantity").GetUInt64(),
                reward.GetProperty("weight").GetInt32(), reward.GetProperty("sourceOptionId").GetUInt32())).ToArray())).ToDictionary(row => row.ItemId);
        ChoiceBoxes = rows.Where(row => row.GetProperty("mode").GetString() == "ChoiceOne").Select(row => new InventoryBoxRule(
            row.GetProperty("itemId").GetUInt32(), ItemUseMode.ChoiceOne, row.GetProperty("rewards").EnumerateArray().Select(reward => new ItemReward
            {
                RewardType = reward.GetProperty("rewardType").GetUInt32(), DefinitionId = reward.GetProperty("definitionId").GetUInt32(),
                Quantity = reward.GetProperty("quantity").GetUInt64(), OptionId = reward.GetProperty("optionId").GetUInt32()
            }).ToArray())).ToDictionary(row => row.ItemId);
        if (rows.Length != 2 || !RandomBoxes.Keys.SequenceEqual(new uint[] {40019}) || !ChoiceBoxes.Keys.SequenceEqual(new uint[] {40236}) ||
            RandomBoxes[40019].Rewards.Count != 55 || RandomBoxes[40019].TotalWeight != 10000 || ChoiceBoxes[40236].Rewards.Count != 4 ||
            !RandomBoxes[40019].Rewards.Select(reward => reward.SourceOptionId).SequenceEqual(Enumerable.Range(1, 55).Select(id => (uint)id)) ||
            RandomBoxes[40019].Rewards.Any(reward => reward.RewardType != 4 || reward.Quantity != 1 || reward.Weight <= 0) ||
            !ChoiceBoxes[40236].Rewards.Select(reward => (reward.OptionId, reward.DefinitionId, reward.Quantity, reward.RewardType))
                .SequenceEqual(new (uint,uint,ulong,uint)[] {(1,48055,1,4),(2,48049,1,4),(3,48076,1,4),(4,48082,1,4)}))
            throw new InvalidDataException("Fragment boxes must retain all55 random and all4 choice source branches.");
        var aliases = audit.RootElement.GetProperty("explicitAliases").EnumerateArray().ToArray();
        if (!aliases.Select(row => row.GetProperty("itemId").GetUInt32()).SequenceEqual(Enumerable.Range(48017,32).Select(id => (uint)id).Append(48055u)))
            throw new InvalidDataException("Fragment-box alias identities differ from the33 exact source IDs.");
        var bones = new SoulBoneCatalog(catalogRoot);
        foreach (var identity in audit.RootElement.GetProperty("allRewardIdentities").EnumerateArray())
        {
            var id = identity.GetProperty("itemId").GetUInt32(); var target = identity.GetProperty("composeTargetId").GetUInt32();
            var part = identity.GetProperty("part").GetInt32(); var item = Items.Definitions.Single(value => value.DefinitionId == id);
            if (!bones.ComposeRules.TryGetValue(target, out var compose) || part <= 0 || part > compose.FragmentItemIds.Count ||
                compose.FragmentItemIds[part-1] != id || item.Name != identity.GetProperty("displayName").GetString() ||
                item.Category != ItemCategory.TreasureShard || item.Quality != identity.GetProperty("sameQuality").GetUInt32() ||
                item.SellPrice != identity.GetProperty("sameSellPrice").GetUInt64())
                throw new InvalidDataException("A fragment's exact display identity or source target/part no longer matches the real bone composition domain.");
        }
        var randomItem = Items.Definitions.Single(item => item.DefinitionId == 40019);
        var choiceItem = Items.Definitions.Single(item => item.DefinitionId == 40236);
        if (randomItem.UseMode != ItemUseMode.WeightedOne || randomItem.QuickUseType != 2 || randomItem.ChoiceOptions.Count != 0 ||
            choiceItem.UseMode != ItemUseMode.ChoiceOne || choiceItem.QuickUseType != 3 || choiceItem.PresentationUiId != 2029 ||
            !choiceItem.ChoiceOptions.SequenceEqual(ChoiceBoxes[40236].Rewards))
            throw new InvalidDataException("The original native56/55 fragment-box entry points no longer match the complete frozen rules.");
    }

    private static byte[] ReadVerified(string root, string name, string sha)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root,name));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(sha,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Fragment-box source {name} differs from its exact reviewed policy.");
        return bytes;
    }
}
