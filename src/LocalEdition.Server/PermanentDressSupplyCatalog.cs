using System.Globalization;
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
    public const string Hh6SourceSha256 = "6FE79A2D1A8BC1C6E0F7A2D5D6147B9392C915C3DF7446008F17B1A832833213";
    public static bool IsAcceptedSourceSha256(string? hash) => hash is SourceSha256 or Hh6SourceSha256;
    public static PermanentDressSupplyCatalog Shared { get; } = new();
    public IReadOnlyList<NormalShopOffer> Offers { get; }
    public IReadOnlyList<NormalShopOffer> ExtendedOffers { get; }
    public IReadOnlyList<NormalShopOffer> AllOffers { get; }
    private readonly Dictionary<uint, NormalShopOffer> _byOfferId;
    private readonly HashSet<uint> _extendedIds;

    private PermanentDressSupplyCatalog()
    {
        using var source = typeof(PermanentDressSupplyCatalog).Assembly.GetManifestResourceStream("PermanentDressSupply.source.json")
            ?? throw new InvalidDataException("Permanent dress supply source was not embedded.");
        using var buffer = new MemoryStream(); source.CopyTo(buffer); var bytes = buffer.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != Hh6SourceSha256) throw new InvalidDataException("Permanent dress supply source digest differs.");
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

        var hh6Specs = new (uint ItemId, ulong Price, uint MinLevel, uint DailyLimit, uint LifetimeLimit)[]
        {
            (49037, 12888, 38, 0, 1), (49038, 12888, 38, 0, 1), (49039, 12888, 38, 0, 4),
            (49040, 12888, 38, 0, 1), (49041, 12888, 38, 0, 1), (49042, 8888, 38, 0, 1),
            (49043, 8888, 38, 0, 1), (49044, 8888, 38, 0, 4), (49045, 12888, 38, 0, 1),
            (49046, 12888, 38, 0, 1), (49047, 12888, 38, 0, 1), (49048, 8888, 38, 0, 1),
            (49049, 8888, 38, 0, 1), (40737, 100, 38, 20, 0), (40738, 200, 25, 20, 0)
        };
        ExtendedOffers = rules.GetProperty("hh6Extensions").EnumerateArray().Select((row, index) =>
        {
            if (index >= hh6Specs.Length)
                throw new InvalidDataException("Unexpected extra HH6 dress supply row.");
            var spec = hh6Specs[index];
            if (row.GetProperty("itemId").GetUInt32() != spec.ItemId ||
                row.GetProperty("offerId").GetUInt32() != 63000000u + spec.ItemId ||
                row.GetProperty("diamondPrice").GetUInt64() != spec.Price ||
                row.GetProperty("quantity").GetUInt64() != 1 ||
                row.GetProperty("minimumPlayerLevel").GetUInt32() != spec.MinLevel ||
                row.GetProperty("dailyLimit").GetUInt32() != spec.DailyLimit ||
                row.GetProperty("lifetimeLimit").GetUInt32() != spec.LifetimeLimit ||
                row.GetProperty("shopKey").GetString() != "" ||
                row.GetProperty("originalShopType").GetUInt32() != 0 ||
                row.GetProperty("tab").GetUInt32() != 0 ||
                row.GetProperty("sortWeight").GetUInt32() != spec.ItemId)
                throw new InvalidDataException($"HH6 dress supply row {spec.ItemId} differs from its approved local supply contract.");
            var offer = new ShopRuntimeOffer
            {
                OfferId = 63000000u + spec.ItemId, Enabled = true,
                Reward = new() { RewardType = 4, DefinitionId = spec.ItemId, Quantity = 1 },
                ShopKey = "", OriginalShopType = 0, Tab = 0, SortWeight = spec.ItemId,
                MinimumPlayerLevel = spec.MinLevel, DailyLimit = spec.DailyLimit, TotalLimit = spec.LifetimeLimit
            };
            offer.Costs.Add(new ShopCostDefinition { RewardType = 95, Quantity = spec.Price });
            var quota = spec.DailyLimit != 0 ? spec.DailyLimit : spec.LifetimeLimit;
            return new NormalShopOffer(
                offer,
                Enumerable.Repeat(spec.Price, checked((int)quota)).ToArray(),
                Enumerable.Repeat(quota, 21).ToArray(),
                Version,
                Hh6SourceSha256);
        }).ToArray();
        if (ExtendedOffers.Count != hh6Specs.Length)
            throw new InvalidDataException("HH6 dress supply must contain all fifteen approved offers.");
        AllOffers = Offers.Concat(ExtendedOffers).ToArray();
        _byOfferId = AllOffers.ToDictionary(row => row.Runtime.OfferId);
        _extendedIds = ExtendedOffers.Select(row => row.Runtime.OfferId).ToHashSet();
    }

    public static bool IsOffer(uint id) => Shared._byOfferId.ContainsKey(id);
    public static bool IsExtendedOffer(uint id) => Shared._extendedIds.Contains(id);
    public static bool IsReceipt(OperationRecord operation) => operation.ReceiptFormat == Version || operation.NormalShopRuleVersion == Version || operation.PermanentDressSupplyPurchase is not null;
    public NormalShopOffer Offer(uint id) => _byOfferId[id];
    internal static PurchaseShopItemRequest Request(string key, uint offer) => new()
    { OpId = ByteString.CopyFrom(Convert.FromHexString(key.Split('/')[2])), OfferId = offer, Quantity = 1 };

    internal static void ValidateOperation(OperationRecord operation, string key, ushort command)
    {
        if (!IsReceipt(operation)) return;
        if (operation.ReceiptFormat != Version || command != 68 || operation.PermanentDressSupplyPurchase is not { BeforeAccount.Length: > 0 } fact ||
            !IsOffer(fact.OfferId) || operation.NormalShopRuleVersion != Version ||
            operation.NormalShopSourceSha256 != (IsExtendedOffer(fact.OfferId) ? Hh6SourceSha256 : SourceSha256) ||
            operation.ResourceRuleVersion != BanxiaResourceCatalog.Version || operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256 ||
            operation.ShopRuleVersion is not null || operation.ShopSourceSha256 is not null || operation.ForbiddenReceipt is not null || operation.TaskRuleVersion is not null)
            throw new InvalidDataException("Permanent dress supply purchase lacks its complete independent source receipt.");
        var account = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!; var before = WorldService.ReadSavedWorld(account);
        var offer = Shared.Offer(fact.OfferId); var request = Request(key, fact.OfferId);
        var parts = key.Split('/'); var response = PurchaseShopItemResponse.Parser.ParseFrom(operation.Response);
        var bought = response.Mutation?.Shop?.Baseline?.Purchases.SingleOrDefault(row => row.OfferId == fact.OfferId);
        var beforeBought = before.Shop.Baseline.Purchases.SingleOrDefault(row => row.OfferId == fact.OfferId);
        var day = uint.Parse(
            DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs).ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            CultureInfo.InvariantCulture);
        var priorDaily = before.Shop.Baseline.BusinessDay == day ? (beforeBought?.Purchased ?? 0u) : 0u;
        var priorTotal = beforeBought?.TotalPurchased ?? 0u;
        var expectedDaily = checked(priorDaily + 1);
        var expectedTotal = checked(priorTotal + 1);
        var diamonds = before.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3).Balance;
        var item = offer.Runtime.Reward.DefinitionId; var oldItem = before.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == item)?.Quantity ?? 0;
        if (parts.Length != 3 || parts[0] != account.AccountId.ToString(CultureInfo.InvariantCulture) || parts[1] != "68" || request.OpId.Length != 16 ||
            operation.RequestSha256 != FormationReceiptPolicy.Hash(request.ToByteArray()) || before.Profile.Baseline.Role.Level < offer.Runtime.MinimumPlayerLevel ||
            before.Ready.ServerTimeMs > (ulong)operation.CommittedAtMs || account.ObservedWorldInteractionAtMs > (ulong)operation.CommittedAtMs ||
            (offer.Runtime.TotalLimit != 0 && expectedTotal > offer.Runtime.TotalLimit) ||
            (offer.Runtime.DailyLimit != 0 && expectedDaily > offer.Runtime.DailyLimit) ||
            diamonds < offer.Runtime.Costs[0].Quantity || response.Mutation is not { Replayed: false, Rewards.Count: 1, HeroUpserts.Count: 0 } ||
            !response.Mutation.Rewards.Single().Equals(new ShopRewardSummary { RewardType = 4, DefinitionId = item, Quantity = 1 }) ||
            bought is null || bought.Purchased != expectedDaily || bought.TotalPurchased != expectedTotal ||
            response.Mutation.Currencies.Single(row => row.CurrencyId == 3).Balance != diamonds - offer.Runtime.Costs[0].Quantity ||
            response.Mutation.Items.Single(row => row.ItemId == item).Quantity != checked(oldItem + 1))
            throw new InvalidDataException("Permanent dress supply receipt differs from its actual role, lifetime/daily count, full debit or item grant.");
    }

    internal static void ValidateHistory(SaveData data, bool requirePublishedCounts = false)
    {
        var totals = new Dictionary<(ulong Owner, uint Offer), uint>();
        var daily = new Dictionary<(ulong Owner, uint Offer, uint Day), uint>();
        IEnumerable<(string Key, OperationRecord Operation)> ordered = data.FormationReceiptAudit is { } audit
            ? audit.CurrentReceipts.Select(entry => (entry.OperationKey, data.Operations[entry.OperationKey]))
            : data.Operations.OrderBy(pair => pair.Value.CommittedAtMs).ThenBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => (pair.Key, pair.Value));
        var receiptCount = 0;
        foreach (var (key, operation) in ordered)
        {
            if (!IsReceipt(operation)) continue;
            receiptCount++;
            ValidateOperation(operation, key, 68);
            var owner = ulong.Parse(key.Split('/')[0], CultureInfo.InvariantCulture);
            var offerId = operation.PermanentDressSupplyPurchase!.OfferId;
            var offer = Shared.Offer(offerId).Runtime;
            var response = PurchaseShopItemResponse.Parser.ParseFrom(operation.Response);
            var baseline = response.Mutation.Shop.Baseline;
            var nextTotal = checked(totals.GetValueOrDefault((owner, offerId)) + 1);
            if (offer.TotalLimit != 0 && nextTotal > offer.TotalLimit)
                throw new InvalidDataException("Permanent dress supply exceeded its lifetime limit in signed history.");
            totals[(owner, offerId)] = nextTotal;
            var dayKey = (owner, offerId, baseline.BusinessDay);
            var nextDaily = checked(daily.GetValueOrDefault(dayKey) + 1);
            if (offer.DailyLimit != 0 && nextDaily > offer.DailyLimit)
                throw new InvalidDataException("Permanent dress supply exceeded its daily limit in signed history.");
            daily[dayKey] = nextDaily;
            var row = baseline.Purchases.Single(x => x.OfferId == offerId);
            if (row.TotalPurchased != nextTotal || row.Purchased != nextDaily)
                throw new InvalidDataException("Permanent dress supply receipt counter lacks its exact predecessor.");
        }
        if (receiptCount != data.Operations.Values.Count(IsReceipt))
            throw new InvalidDataException("Permanent dress supply receipt is missing from ordered formation audit history.");
        // Old saves without supply receipts need no extra full-world parse on every legacy transaction.
        var owners = totals.Keys.Select(pair => pair.Owner).ToHashSet();
        var present = new HashSet<(ulong Owner, uint Offer)>();
        foreach (var account in data.Accounts.Where(row => row.World is not null && (requirePublishedCounts || owners.Contains(row.AccountId))))
        {
            var shop = WorldService.ReadSavedWorld(account).Shop.Baseline;
            foreach (var row in shop.Purchases.Where(row => IsOffer(row.OfferId)))
            {
                var key = (account.AccountId, row.OfferId);
                var expectedTotal = totals.GetValueOrDefault(key);
                if (expectedTotal == 0 || row.TotalPurchased != expectedTotal)
                    throw new InvalidDataException("Permanent dress supply purchase count has no exact signed supply purchase.");
                var offer = Shared.Offer(row.OfferId).Runtime;
                if (offer.DailyLimit != 0 && row.Purchased != daily.GetValueOrDefault((account.AccountId, row.OfferId, shop.BusinessDay)))
                    throw new InvalidDataException("Permanent dress supply daily purchase count differs from signed history.");
                present.Add(key);
            }
        }
        if (!totals.Keys.ToHashSet().IsSubsetOf(present))
            throw new InvalidDataException("Permanent dress supply purchase count was removed or reset.");
    }
}



