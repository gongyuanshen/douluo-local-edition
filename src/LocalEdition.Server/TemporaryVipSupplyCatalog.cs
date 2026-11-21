using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record TemporaryVipSupplyPurchase(uint OfferId, byte[] BeforeAccount, string AfterWorldSha256, string AfterPartnersSha256);

public sealed class TemporaryVipSupplyCatalog
{
    public const string Version = "TV-supply-once-v1";
    public const string SourceSha256 = "0728E3F4B369B7D40587FC5B708700D991D4ACA586592B73FBDDAE22F9FABBC7";
    public static TemporaryVipSupplyCatalog Shared { get; } = new();
    public IReadOnlyList<NormalShopOffer> Offers { get; }
    private TemporaryVipSupplyCatalog()
    {
        using var source = typeof(TemporaryVipSupplyCatalog).Assembly.GetManifestResourceStream("TemporaryVipSupply.source.json")
            ?? throw new InvalidDataException("Temporary VIP supply source was not embedded.");
        using var buffer = new MemoryStream(); source.CopyTo(buffer); var bytes = buffer.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != SourceSha256) throw new InvalidDataException("Temporary VIP supply source digest differs.");
        using var document = JsonDocument.Parse(bytes); var rules = document.RootElement;
        if (rules.GetProperty("version").GetString() != Version || rules.GetProperty("minimumPlayerLevel").GetUInt32() != 10 ||
            rules.GetProperty("minimumVipLevel").GetUInt32() != 0 || rules.GetProperty("lifetimeLimit").GetUInt32() != 1 ||
            rules.GetProperty("autoUse").GetBoolean() || rules.GetProperty("countsAsRecharge").GetBoolean())
            throw new InvalidDataException("Temporary VIP supply differs from its approved independent purchase contract.");
        var prices = new ulong[] { 8000, 30000, 120000, 300, 400, 500, 600, 700, 800, 900 };
        Offers = rules.GetProperty("offers").EnumerateArray().Select((row, index) =>
        {
            if (index >= prices.Length || row.GetProperty("itemId").GetUInt32() != 40111u + index ||
                row.GetProperty("offerId").GetUInt32() != 63040111u + index || row.GetProperty("diamondPrice").GetUInt64() != prices[index] ||
                row.GetProperty("quantity").GetUInt64() != 1 || row.GetProperty("shopKey").GetString() != "" ||
                row.GetProperty("originalShopType").GetUInt32() != 0 || row.GetProperty("tab").GetUInt32() != 0 || row.GetProperty("sortWeight").GetUInt32() != 40111u + index)
                throw new InvalidDataException("Temporary VIP supply lost its exact offer identity, price or visible ordinary shop placement.");
            var item = 40111u + (uint)index; var offer = new ShopRuntimeOffer
            {
                OfferId = 63040111u + (uint)index, Enabled = true, Reward = new() { RewardType = 4, DefinitionId = item, Quantity = 1 },
                ShopKey = "", OriginalShopType = 0, Tab = 0, SortWeight = item, MinimumPlayerLevel = 10, TotalLimit = 1
            };
            offer.Costs.Add(new ShopCostDefinition { RewardType = 95, Quantity = prices[index] });
            // The existing native ordinary-store publisher requires one visible schedule entry.
            return new NormalShopOffer(offer, [prices[index]], Enumerable.Repeat(1u, 21).ToArray(), Version, SourceSha256);
        }).ToArray();
        if (Offers.Count != 10) throw new InvalidDataException("Temporary VIP supply must contain exactly ten cards.");
    }
    public static bool IsOffer(uint id) => id is >= 63040111 and <= 63040120;
    public static bool IsReceipt(OperationRecord operation) => operation.ReceiptFormat == Version || operation.NormalShopRuleVersion == Version || operation.TemporaryVipSupplyPurchase is not null;
    public NormalShopOffer Offer(uint id) => Offers.Single(row => row.Runtime.OfferId == id);
    internal static PurchaseShopItemRequest Request(string key, uint offer) => new()
    { OpId = ByteString.CopyFrom(Convert.FromHexString(key.Split('/')[2])), OfferId = offer, Quantity = 1 };

    internal static void ValidateOperation(OperationRecord operation, string key, ushort command)
    {
        if (!IsReceipt(operation)) return;
        if (operation.ReceiptFormat != Version || command != 68 || operation.TemporaryVipSupplyPurchase is not { BeforeAccount.Length: > 0 } fact ||
            !IsOffer(fact.OfferId) || operation.NormalShopRuleVersion != Version || operation.NormalShopSourceSha256 != SourceSha256 ||
            operation.ResourceRuleVersion != BanxiaResourceCatalog.Version || operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256 ||
            operation.ShopRuleVersion is not null || operation.ShopSourceSha256 is not null || operation.ForbiddenReceipt is not null || operation.TaskRuleVersion is not null)
            throw new InvalidDataException("Temporary VIP supply purchase lacks its complete independent source receipt.");
        var account = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!; var before = WorldService.ReadSavedWorld(account);
        var offer = Shared.Offer(fact.OfferId); var request = Request(key, fact.OfferId);
        var parts = key.Split('/'); var response = PurchaseShopItemResponse.Parser.ParseFrom(operation.Response);
        var bought = response.Mutation?.Shop?.Baseline?.Purchases.SingleOrDefault(row => row.OfferId == fact.OfferId);
        var beforeBought = before.Shop.Baseline.Purchases.SingleOrDefault(row => row.OfferId == fact.OfferId);
        var diamonds = before.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3).Balance;
        var item = offer.Runtime.Reward.DefinitionId; var oldItem = before.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == item)?.Quantity ?? 0;
        if (parts.Length != 3 || parts[0] != account.AccountId.ToString(System.Globalization.CultureInfo.InvariantCulture) || parts[1] != "68" || request.OpId.Length != 16 ||
            operation.RequestSha256 != FormationReceiptPolicy.Hash(request.ToByteArray()) || before.Profile.Baseline.Role.Level < 10 ||
            before.Ready.ServerTimeMs > (ulong)operation.CommittedAtMs || account.ObservedWorldInteractionAtMs > (ulong)operation.CommittedAtMs ||
            (beforeBought?.TotalPurchased ?? 0) != 0 || diamonds < offer.Prices[0] || response.Mutation is not { Replayed: false, Rewards.Count: 1, HeroUpserts.Count: 0 } ||
            !response.Mutation.Rewards.Single().Equals(new ShopRewardSummary { RewardType = 4, DefinitionId = item, Quantity = 1 }) ||
            bought is not { Purchased: 1, TotalPurchased: 1 } || response.Mutation.Currencies.Single(row => row.CurrencyId == 3).Balance != diamonds - offer.Prices[0] ||
            response.Mutation.Items.Single(row => row.ItemId == item).Quantity != checked(oldItem + 1))
            throw new InvalidDataException("Temporary VIP supply receipt differs from its actual role, lifetime count, full debit or card grant.");
    }
    internal static void ValidateHistory(SaveData data, bool requirePublishedCounts = false)
    {
        var bought = new HashSet<(ulong Owner, uint Offer)>();
        foreach (var (key, operation) in data.Operations)
        {
            if (!IsReceipt(operation)) continue;
            ValidateOperation(operation, key, 68);
            var owner = ulong.Parse(key.Split('/')[0], System.Globalization.CultureInfo.InvariantCulture);
            if (!bought.Add((owner, operation.TemporaryVipSupplyPurchase!.OfferId)))
                throw new InvalidDataException("Temporary VIP supply has duplicate lifetime purchases for one role/card.");
        }
        // Old saves without supply receipts need no extra full-world parse on every legacy transaction.
        var current = new HashSet<(ulong Owner, uint Offer)>();
        var owners = bought.Select(row => row.Owner).ToHashSet();
        foreach (var account in data.Accounts.Where(row => row.World is not null && (requirePublishedCounts || owners.Contains(row.AccountId))))
            foreach (var row in WorldService.ReadSavedWorld(account).Shop.Baseline.Purchases.Where(row => IsOffer(row.OfferId)))
            {
                if (row.TotalPurchased != 1 || !bought.Contains((account.AccountId, row.OfferId)))
                    throw new InvalidDataException("Temporary VIP lifetime count has no exact signed supply purchase.");
                current.Add((account.AccountId, row.OfferId));
            }
        if (!bought.IsSubsetOf(current)) throw new InvalidDataException("Temporary VIP lifetime purchase count was removed or reset.");
    }
}

