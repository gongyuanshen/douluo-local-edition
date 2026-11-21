using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record PermanentDressSupplyPurchase(uint OfferId, byte[] BeforeAccount, string AfterWorldSha256, string AfterPartnersSha256);

public sealed class PermanentDressSupplyCatalog
{
    public const string Version = "permanent-dress-supply-local-v1";
    public const string SourceSha256 = "CCE4B0BAFA68ED440F81C37F361E6E8C4AB6CDBCD85EA8F801E78A249A2241BA";
    public static PermanentDressSupplyCatalog Shared { get; } = new();
    public IReadOnlyList<NormalShopOffer> Offers { get; }
    private PermanentDressSupplyCatalog()
    {
        using var source = typeof(PermanentDressSupplyCatalog).Assembly.GetManifestResourceStream("PermanentDressSupply.source.json")
            ?? throw new InvalidDataException("Permanent dress supply source was not embedded.");
        using var buffer = new MemoryStream(); source.CopyTo(buffer); var bytes = buffer.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != SourceSha256) throw new InvalidDataException("Permanent dress supply source digest differs.");
        using var document = JsonDocument.Parse(bytes); var rules = document.RootElement;
        if (rules.GetProperty("version").GetString() != Version || rules.GetProperty("minimumPlayerLevel").GetUInt32() != 38 ||
            rules.GetProperty("minimumVipLevel").GetUInt32() != 0 || rules.GetProperty("lifetimeLimit").GetUInt32() != 1 ||
            rules.GetProperty("autoUse").GetBoolean() || rules.GetProperty("countsAsRecharge").GetBoolean())
            throw new InvalidDataException("Permanent dress supply differs from its approved independent purchase contract.");
        var items = new uint[] { 40188,40189,40184,40185,40186,40187,40689,40690,40691,40692,41007,41008,41009,41010 };
        var prices = new ulong[] { 2000,4000,2500,2500,2500,2500,12888,12888,12888,12888,12888,12888,12888,12888 };
        Offers = rules.GetProperty("offers").EnumerateArray().Select((row, index) =>
        {
            if (index >= prices.Length || row.GetProperty("itemId").GetUInt32() != items[index] ||
                row.GetProperty("offerId").GetUInt32() != 63000000u + items[index] || row.GetProperty("diamondPrice").GetUInt64() != prices[index] ||
                row.GetProperty("quantity").GetUInt64() != 1 || row.GetProperty("shopKey").GetString() != "" ||
                row.GetProperty("originalShopType").GetUInt32() != 0 || row.GetProperty("tab").GetUInt32() != 0 || row.GetProperty("sortWeight").GetUInt32() != items[index])
                throw new InvalidDataException("Permanent dress supply lost its exact offer identity, price or visible ordinary shop placement.");
            var item = items[index]; var offer = new ShopRuntimeOffer
            {
                OfferId = 63000000u + items[index], Enabled = true, Reward = new() { RewardType = 4, DefinitionId = item, Quantity = 1 },
                ShopKey = "", OriginalShopType = 0, Tab = 0, SortWeight = item, MinimumPlayerLevel = 38, TotalLimit = 1
            };
            offer.Costs.Add(new ShopCostDefinition { RewardType = 95, Quantity = prices[index] });
            // The native store needs one visible price; lifetime quota remains independent of daily reset.
            return new NormalShopOffer(offer, [prices[index]], Enumerable.Repeat(1u, 21).ToArray(), Version, SourceSha256);
        }).ToArray();
        if (Offers.Count != 14) throw new InvalidDataException("Permanent dress supply must contain exactly fourteen dresses.");
    }
    public static bool IsOffer(uint id) => Shared.Offers.Any(row => row.Runtime.OfferId == id);
    public static bool IsReceipt(OperationRecord operation) => operation.ReceiptFormat == Version || operation.NormalShopRuleVersion == Version || operation.PermanentDressSupplyPurchase is not null;
    public NormalShopOffer Offer(uint id) => Offers.Single(row => row.Runtime.OfferId == id);
    internal static PurchaseShopItemRequest Request(string key, uint offer) => new()
    { OpId = ByteString.CopyFrom(Convert.FromHexString(key.Split('/')[2])), OfferId = offer, Quantity = 1 };

    internal static void ValidateOperation(OperationRecord operation, string key, ushort command)
    {
        if (!IsReceipt(operation)) return;
        if (operation.ReceiptFormat != Version || command != 68 || operation.PermanentDressSupplyPurchase is not { BeforeAccount.Length: > 0 } fact ||
            !IsOffer(fact.OfferId) || operation.NormalShopRuleVersion != Version || operation.NormalShopSourceSha256 != SourceSha256 ||
            operation.ResourceRuleVersion != BanxiaResourceCatalog.Version || operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256 ||
            operation.ShopRuleVersion is not null || operation.ShopSourceSha256 is not null || operation.ForbiddenReceipt is not null || operation.TaskRuleVersion is not null)
            throw new InvalidDataException("Permanent dress supply purchase lacks its complete independent source receipt.");
        var account = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!; var before = WorldService.ReadSavedWorld(account);
        var offer = Shared.Offer(fact.OfferId); var request = Request(key, fact.OfferId);
        var parts = key.Split('/'); var response = PurchaseShopItemResponse.Parser.ParseFrom(operation.Response);
        var bought = response.Mutation?.Shop?.Baseline?.Purchases.SingleOrDefault(row => row.OfferId == fact.OfferId);
        var beforeBought = before.Shop.Baseline.Purchases.SingleOrDefault(row => row.OfferId == fact.OfferId);
        var diamonds = before.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3).Balance;
        var item = offer.Runtime.Reward.DefinitionId; var oldItem = before.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == item)?.Quantity ?? 0;
        if (parts.Length != 3 || parts[0] != account.AccountId.ToString(System.Globalization.CultureInfo.InvariantCulture) || parts[1] != "68" || request.OpId.Length != 16 ||
            operation.RequestSha256 != FormationReceiptPolicy.Hash(request.ToByteArray()) || before.Profile.Baseline.Role.Level < 38 ||
            before.Ready.ServerTimeMs > (ulong)operation.CommittedAtMs || account.ObservedWorldInteractionAtMs > (ulong)operation.CommittedAtMs ||
            (beforeBought?.TotalPurchased ?? 0) != 0 || diamonds < offer.Runtime.Costs[0].Quantity || response.Mutation is not { Replayed: false, Rewards.Count: 1, HeroUpserts.Count: 0 } ||
            !response.Mutation.Rewards.Single().Equals(new ShopRewardSummary { RewardType = 4, DefinitionId = item, Quantity = 1 }) ||
            bought is not { Purchased: 1, TotalPurchased: 1 } || response.Mutation.Currencies.Single(row => row.CurrencyId == 3).Balance != diamonds - offer.Runtime.Costs[0].Quantity ||
            response.Mutation.Items.Single(row => row.ItemId == item).Quantity != checked(oldItem + 1))
            throw new InvalidDataException("Permanent dress supply receipt differs from its actual role, lifetime count, full debit or dress grant.");
    }
    internal static void ValidateHistory(SaveData data, bool requirePublishedCounts = false)
    {
        var bought = new HashSet<(ulong Owner, uint Offer)>();
        foreach (var (key, operation) in data.Operations)
        {
            if (!IsReceipt(operation)) continue;
            ValidateOperation(operation, key, 68);
            var owner = ulong.Parse(key.Split('/')[0], System.Globalization.CultureInfo.InvariantCulture);
            if (!bought.Add((owner, operation.PermanentDressSupplyPurchase!.OfferId)))
                throw new InvalidDataException("Permanent dress supply has duplicate lifetime purchases for one role/dress.");
        }
        // Old saves without supply receipts need no extra full-world parse on every legacy transaction.
        var current = new HashSet<(ulong Owner, uint Offer)>();
        var owners = bought.Select(row => row.Owner).ToHashSet();
        foreach (var account in data.Accounts.Where(row => row.World is not null && (requirePublishedCounts || owners.Contains(row.AccountId))))
            foreach (var row in WorldService.ReadSavedWorld(account).Shop.Baseline.Purchases.Where(row => IsOffer(row.OfferId)))
            {
                if (row.TotalPurchased != 1 || !bought.Contains((account.AccountId, row.OfferId)))
                    throw new InvalidDataException("Permanent dress lifetime count has no exact signed supply purchase.");
                current.Add((account.AccountId, row.OfferId));
            }
        if (!bought.IsSubsetOf(current)) throw new InvalidDataException("Permanent dress lifetime purchase count was removed or reset.");
    }
}



