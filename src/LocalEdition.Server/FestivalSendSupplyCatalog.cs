using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Shop.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public static class FestivalSendSupplyCatalog
{
    public const string Version = FestivalPlayerSendCatalog.SupplyVersion;
    public const string SourceSha256 = FestivalPlayerSendCatalog.SourceSha256;

    public static IReadOnlyList<NormalShopOffer> Offers { get; } = FestivalPlayerSendCatalog.Shared.ShopSupply.Select(row =>
    {
        var offer = new ShopRuntimeOffer
        {
            OfferId = row.OfferId,
            Enabled = true,
            Reward = new() { RewardType = 4, DefinitionId = row.ItemId, Quantity = 1 },
            ShopKey = "",
            OriginalShopType = 0,
            SortWeight = row.SortWeight,
            MinimumPlayerLevel = row.MinimumLevel,
            DailyLimit = row.DailyLimit,
            TotalLimit = 0
        };
        offer.Costs.Add(new DLHH.Protocol.Catalog.V1.ShopCostDefinition { RewardType = 95, Quantity = row.DiamondPrice });
        return new NormalShopOffer(
            offer,
            Enumerable.Repeat(row.DiamondPrice, checked((int)row.DailyLimit)).ToArray(),
            Enumerable.Repeat(row.DailyLimit, 21).ToArray(),
            Version,
            SourceSha256);
    }).ToArray();

    public static bool IsOffer(uint id) => Offers.Any(x => x.Runtime.OfferId == id);

    public static bool IsReceipt(OperationRecord record) =>
        record.ReceiptFormat == Version || record.NormalShopRuleVersion == Version || record.FestivalSendSupplyPurchase is not null;

    public static NormalShopOffer Offer(uint id) => Offers.Single(x => x.Runtime.OfferId == id);

    public static ulong UnitPrice(uint id) => Offer(id).Runtime.Costs[0].Quantity;

    internal static PurchaseShopItemRequest Request(string key, uint offerId, uint quantity) => new()
    {
        OpId = ByteString.CopyFrom(Convert.FromHexString(key.Split('/')[2])),
        OfferId = offerId,
        Quantity = quantity
    };

    internal static void ValidateOperation(OperationRecord record, string key, ushort command)
    {
        if (!IsReceipt(record)) return;
        if (record.ReceiptFormat != Version || command != 68 ||
            record.FestivalSendSupplyPurchase is not { BeforeAccount.Length: > 0, Quantity: > 0 } fact ||
            !IsOffer(fact.OfferId) ||
            record.NormalShopRuleVersion != Version ||
            record.NormalShopSourceSha256 != SourceSha256 ||
            record.ResourceRuleVersion != BanxiaResourceCatalog.Version ||
            record.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256 ||
            record.ShopRuleVersion is not null ||
            record.ShopSourceSha256 is not null ||
            record.ForbiddenReceipt is not null ||
            record.TaskRuleVersion is not null)
            throw new InvalidDataException("Festival-send shop supply receipt lacks complete source markers.");

        var account = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!;
        var before = WorldService.ReadSavedWorld(account);
        var request = Request(key, fact.OfferId, fact.Quantity);
        var parts = key.Split('/');
        var response = PurchaseShopItemResponse.Parser.ParseFrom(record.Response);
        var offer = Offer(fact.OfferId).Runtime;
        var day = uint.Parse(
            DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs).ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            CultureInfo.InvariantCulture);

        var priorDay = before.Shop.Baseline.BusinessDay;
        var priorRow = before.Shop.Baseline.Purchases.SingleOrDefault(x => x.OfferId == fact.OfferId);
        var priorDaily = priorDay == day ? (priorRow?.Purchased ?? 0u) : 0u;
        var priorTotal = priorRow?.TotalPurchased ?? 0u;
        var expectedDaily = checked(priorDaily + fact.Quantity);
        var expectedTotal = checked(priorTotal + fact.Quantity);
        var totalDiamondCost = checked(offer.Costs[0].Quantity * fact.Quantity);
        var diamondsBefore = before.Wallet.Baseline.Currencies.Single(x => x.CurrencyId == 3).Balance;
        var bought = response.Mutation?.Shop?.Baseline?.Purchases.SingleOrDefault(x => x.OfferId == fact.OfferId);

        if (parts.Length != 3 ||
            parts[0] != account.AccountId.ToString(CultureInfo.InvariantCulture) ||
            parts[1] != "68" ||
            request.OpId.Length != 16 ||
            record.RequestSha256 != FormationReceiptPolicy.Hash(request.ToByteArray()) ||
            before.Profile.Baseline.Role.Level < offer.MinimumPlayerLevel ||
            expectedDaily > offer.DailyLimit ||
            diamondsBefore < totalDiamondCost ||
            bought is null ||
            bought.Purchased != expectedDaily ||
            bought.TotalPurchased != expectedTotal ||
            response.Mutation!.Shop.Baseline.BusinessDay != day ||
            response.Mutation.Replayed ||
            response.Mutation.Rewards.Count != 1 ||
            !response.Mutation.Rewards.Single().Equals(new ShopRewardSummary
            {
                RewardType = 4,
                DefinitionId = offer.Reward.DefinitionId,
                Quantity = fact.Quantity
            }) ||
            response.Mutation.Currencies.Single(x => x.CurrencyId == 3).Balance != diamondsBefore - totalDiamondCost)
            throw new InvalidDataException("Festival-send shop supply daily quota, diamond debit or reward grant differs.");
    }

    internal static void ValidateHistory(SaveData data)
    {
        var totals = new Dictionary<(ulong Owner, uint Offer), uint>();
        var daily = new Dictionary<(ulong Owner, uint Offer, uint Day), uint>();

        foreach (var entry in data.FormationReceiptAudit?.CurrentReceipts ?? [])
        {
            var record = data.Operations[entry.OperationKey];
            if (!IsReceipt(record)) continue;
            ValidateOperation(record, entry.OperationKey, entry.Command);
            var fact = record.FestivalSendSupplyPurchase!;
            var response = PurchaseShopItemResponse.Parser.ParseFrom(record.Response);
            var baseline = response.Mutation.Shop.Baseline;
            var dayKey = (entry.AccountId, fact.OfferId, baseline.BusinessDay);
            var nextDayCount = checked(daily.GetValueOrDefault(dayKey) + fact.Quantity);
            if (nextDayCount > Offer(fact.OfferId).Runtime.DailyLimit)
                throw new InvalidDataException("Festival-send shop supply exceeded daily limit in signed history.");
            daily[dayKey] = nextDayCount;

            var totalKey = (entry.AccountId, fact.OfferId);
            totals[totalKey] = checked(totals.GetValueOrDefault(totalKey) + fact.Quantity);
            var row = baseline.Purchases.Single(x => x.OfferId == fact.OfferId);
            if (row.Purchased != nextDayCount || row.TotalPurchased != totals[totalKey])
                throw new InvalidDataException("Festival-send shop supply daily or cumulative counter has a missing predecessor.");
        }

        foreach (var account in data.Accounts.Where(x => x.World is not null))
        {
            var shop = WorldService.ReadSavedWorld(account).Shop.Baseline;
            foreach (var row in shop.Purchases.Where(x => IsOffer(x.OfferId)))
            {
                var expectedTotal = totals.GetValueOrDefault((account.AccountId, row.OfferId));
                var expectedDaily = daily.GetValueOrDefault((account.AccountId, row.OfferId, shop.BusinessDay));
                if (row.TotalPurchased != expectedTotal || row.Purchased != expectedDaily)
                    throw new InvalidDataException("Festival-send shop supply live counters differ from signed ordered history.");
            }
        }

        foreach (var pair in totals.Keys)
        {
            if (!WorldService.ReadSavedWorld(data.Accounts.Single(x => x.AccountId == pair.Owner)).Shop.Baseline.Purchases.Any(x => x.OfferId == pair.Offer))
                throw new InvalidDataException("Festival-send shop supply cumulative counter was removed.");
        }
    }
}
