using System.Text.Json;
using DLHH.Protocol.Shop.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record TimedDressSupplyPurchase(uint OfferId, byte[] BeforeAccount, string AfterWorldSha256, string AfterPartnersSha256);
public static class TimedDressSupplyCatalog
{
    public const string Version = "timed-dress-supply-local-v1";
    public const string SourceSha256 = DressTimedWireSchema.SourceSha256;
    public static IReadOnlyList<NormalShopOffer> Offers { get; } = TimedDressCatalog.Cards.Select(card =>
    {
        var offer = new ShopRuntimeOffer { OfferId = card.OfferId, Enabled = true, Reward = new() { RewardType = 4, DefinitionId = card.CommodityId, Quantity = 1 },
            ShopKey = "", SortWeight = card.CommodityId, MinimumPlayerLevel = 38, DailyLimit = 1 };
        offer.Costs.Add(new DLHH.Protocol.Catalog.V1.ShopCostDefinition() { RewardType = 95, Quantity = card.DiamondPrice });
        return new NormalShopOffer(offer, [card.DiamondPrice], Enumerable.Repeat(1u,21).ToArray(), Version, SourceSha256);
    }).ToArray();
    public static bool IsOffer(uint id) => Offers.Any(x => x.Runtime.OfferId == id);
    public static bool IsReceipt(OperationRecord record) => record.ReceiptFormat == Version || record.NormalShopRuleVersion == Version || record.TimedDressSupplyPurchase is not null;
    public static NormalShopOffer Offer(uint id) => Offers.Single(x => x.Runtime.OfferId == id);
    internal static PurchaseShopItemRequest Request(string key, uint offer) => new() { OpId = ByteString.CopyFrom(Convert.FromHexString(key.Split('/')[2])), OfferId = offer, Quantity = 1 };
    internal static void ValidateOperation(OperationRecord record, string key, ushort command)
    {
        if (!IsReceipt(record)) return;
        if (record.ReceiptFormat != Version || command != 68 || record.TimedDressSupplyPurchase is not { BeforeAccount.Length: > 0 } fact ||
            !IsOffer(fact.OfferId) || record.NormalShopRuleVersion != Version || record.NormalShopSourceSha256 != SourceSha256 ||
            record.ResourceRuleVersion != BanxiaResourceCatalog.Version || record.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256 ||
            record.ShopRuleVersion is not null || record.ShopSourceSha256 is not null || record.ForbiddenReceipt is not null || record.TaskRuleVersion is not null)
            throw new InvalidDataException("Timed dress supply lacks complete source markers.");
        var account = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!; var before = WorldService.ReadSavedWorld(account); var request = Request(key, fact.OfferId);
        var parts = key.Split('/'); var response = PurchaseShopItemResponse.Parser.ParseFrom(record.Response); var offer = Offer(fact.OfferId).Runtime;
        var bought = response.Mutation?.Shop?.Baseline?.Purchases.SingleOrDefault(x => x.OfferId == fact.OfferId);
        var prior = before.Shop.Baseline.Purchases.SingleOrDefault(x => x.OfferId == fact.OfferId);
        var diamonds = before.Wallet.Baseline.Currencies.Single(x => x.CurrencyId == 3).Balance;
        var day = uint.Parse(DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs).ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture), System.Globalization.CultureInfo.InvariantCulture);
        if (parts.Length != 3 || parts[0] != account.AccountId.ToString(System.Globalization.CultureInfo.InvariantCulture) || parts[1] != "68" || request.OpId.Length != 16 ||
            record.RequestSha256 != FormationReceiptPolicy.Hash(request.ToByteArray()) || before.Profile.Baseline.Role.Level < 38 ||
            diamonds < offer.Costs[0].Quantity || bought is null || bought.Purchased != 1 || bought.TotalPurchased != checked((prior?.TotalPurchased ?? 0) + 1) ||
            response.Mutation!.Shop.Baseline.BusinessDay != day || response.Mutation.Replayed || response.Mutation.Rewards.Count != 1 ||
            !response.Mutation.Rewards.Single().Equals(new ShopRewardSummary { RewardType = 4, DefinitionId = offer.Reward.DefinitionId, Quantity = 1 }) ||
            response.Mutation.Currencies.Single(x => x.CurrencyId == 3).Balance != diamonds - offer.Costs[0].Quantity)
            throw new InvalidDataException("Timed dress source daily count, debit or grant differs.");
    }
    internal static void ValidateHistory(SaveData data)
    {
        var counts = new Dictionary<(ulong Owner, uint Offer), uint>(); var days = new HashSet<(ulong Owner, uint Offer, uint Day)>();
        foreach (var entry in data.FormationReceiptAudit?.CurrentReceipts ?? [])
        {
            var record = data.Operations[entry.OperationKey]; if (!IsReceipt(record)) continue; ValidateOperation(record, entry.OperationKey, entry.Command);
            var fact = record.TimedDressSupplyPurchase!; var response = PurchaseShopItemResponse.Parser.ParseFrom(record.Response); var baseline = response.Mutation.Shop.Baseline;
            if (!days.Add((entry.AccountId, fact.OfferId, baseline.BusinessDay))) throw new InvalidDataException("Timed dress duplicate purchase on business day.");
            var pair = (entry.AccountId, fact.OfferId); counts[pair] = checked(counts.GetValueOrDefault(pair) + 1);
            if (baseline.Purchases.Single(x => x.OfferId == fact.OfferId).TotalPurchased != counts[pair]) throw new InvalidDataException("Timed supply cumulative count has a missing predecessor.");
        }
        foreach (var account in data.Accounts.Where(x => x.World is not null))
        {
            var shop = WorldService.ReadSavedWorld(account).Shop.Baseline;
            foreach (var row in shop.Purchases.Where(x => IsOffer(x.OfferId)))
                if (row.TotalPurchased != counts.GetValueOrDefault((account.AccountId,row.OfferId)) || row.Purchased != (days.Contains((account.AccountId,row.OfferId,shop.BusinessDay)) ? 1u : 0u))
                    throw new InvalidDataException("Timed supply current daily or cumulative count differs from signed ordered history.");
        }
        foreach (var pair in counts.Keys)
            if (!WorldService.ReadSavedWorld(data.Accounts.Single(x => x.AccountId == pair.Owner)).Shop.Baseline.Purchases.Any(x => x.OfferId == pair.Offer)) throw new InvalidDataException("Timed supply cumulative count removed.");
    }
}

