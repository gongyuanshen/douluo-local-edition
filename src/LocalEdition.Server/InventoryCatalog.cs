using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.ItemUse.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record InventoryBoxRule(uint ItemId, ItemUseMode Mode, IReadOnlyList<ItemReward> Rewards)
{
    private readonly IReadOnlyList<ItemReward> _rewards = RequireValidRewards(ItemId, Rewards);
    public IReadOnlyList<ItemReward> Rewards
    {
        get => _rewards;
        init => _rewards = RequireValidRewards(ItemId, value);
    }

    private static IReadOnlyList<ItemReward> RequireValidRewards(uint itemId, IReadOnlyList<ItemReward> rewards) =>
        rewards.Any(reward => (reward.RewardType is 5 or 8) && reward.Quantity == 0)
            ? throw new InvalidDataException($"Inventory box {itemId} must grant a positive quantity for each recovery reward.")
            : rewards;
}

public sealed class InventoryCatalog
{
    public const string Version = "banxia-inventory-v1";
    public const string ManifestSha256 = "FA455A2EAA2A3340B72C791277D28A15EBD4DD048FDEC597ACBFE3A651DA126F";
    public ClientItemCatalog Items { get; }
    public IReadOnlyList<uint> LegacyProjectionItemIds { get; }
    public IReadOnlyDictionary<uint, InventoryBoxRule> Boxes { get; }
    public IReadOnlyDictionary<uint, ItemComposeRecipe> Recipes { get; }
    public GetFragmentSaleRulesResponse SaleRules { get; }

    public InventoryCatalog(string catalogRoot)
    {
        var root = Path.Combine(Path.GetFullPath(catalogRoot), "banxia-inventory");
        using var manifest = JsonDocument.Parse(ReadVerified(root, "manifest.json", ManifestSha256));
        var outputs = manifest.RootElement.GetProperty("outputs");
        Items = ClientItemCatalog.Parser.ParseFrom(ReadVerified(root, "ItemCatalog.bytes", outputs.GetProperty("ItemCatalog.bytes").GetString()!));
        new SixBoxDependencyCatalog(catalogRoot).AppendItems(Items);
        new TitleSourceGiftCatalog(catalogRoot).AppendItems(Items);
        new Hh6SelectedItemCatalog(catalogRoot).AppendItems(Items);
        LegacyProjectionItemIds=Array.AsReadOnly(Items.Definitions.Select(row=>row.DefinitionId).ToArray());
        WonderlandMediumResourcePackCatalog.AppendItems(Items);
        WonderlandProtectionItemCatalog.AppendItems(Items);
        using var rules = JsonDocument.Parse(ReadVerified(root, "InventoryRules.json", outputs.GetProperty("InventoryRules.json").GetString()!));
        Boxes = rules.RootElement.GetProperty("boxes").EnumerateArray().Select(row => new InventoryBoxRule(
            row.GetProperty("itemId").GetUInt32(), Enum.Parse<ItemUseMode>(row.GetProperty("mode").GetString()!),
            row.GetProperty("rewards").EnumerateArray().Select(reward => new ItemReward
            {
                RewardType = reward.GetProperty("rewardType").GetUInt32(),
                DefinitionId = reward.GetProperty("definitionId").GetUInt32(),
                Quantity = reward.GetProperty("quantity").GetUInt64(),
                OptionId = reward.GetProperty("optionId").GetUInt32()
            }).ToArray())).ToDictionary(row => row.ItemId);
        Recipes = Items.ComposeRecipes.ToDictionary(row => row.DefinitionId);
        SaleRules = JsonParser.Default.Parse<GetFragmentSaleRulesResponse>(rules.RootElement.GetProperty("saleRules").GetRawText());
    }

    private static byte[] ReadVerified(string root, string name, string expectedSha256)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root, name));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Inventory catalog {name} does not match the frozen {Version} source.");
        return bytes;
    }
}
