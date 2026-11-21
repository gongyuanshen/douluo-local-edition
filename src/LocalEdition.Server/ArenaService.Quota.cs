using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Shop.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    private sealed record LegacyPurchase(long AtMs, uint Quantity);

    private static LegacyPurchase[] LegacyPurchases(SaveData data, ulong accountId)
    {
        var result = new List<LegacyPurchase>();
        foreach (var pair in data.Operations.Where(p => p.Key.StartsWith($"{accountId}/68/", StringComparison.Ordinal)))
        {
            var old = pair.Value;
            var mutation = PurchaseShopItemResponse.Parser.ParseFrom(old.Response).Mutation;
            if (mutation is null || mutation.Rewards.Count != 1) continue;
            var reward = mutation.Rewards[0];
            if (reward.RewardType != 4 || reward.DefinitionId != 40677 || reward.Quantity == 0 || reward.Quantity % 10 != 0 || reward.Quantity / 10 > uint.MaxValue) continue;
            var quantity = checked((uint)(reward.Quantity / 10));
            var request = new PurchaseShopItemRequest { OpId = ByteString.CopyFrom(Convert.FromHexString(pair.Key.Split('/')[2])), OfferId = 1001039, Quantity = quantity };
            if (old.RequestSha256 != Hash(request.ToByteArray())) continue;
            ResourceMigration.ValidateOperationResources(old);
            NormalShopCatalog.ValidateOperationSource(old.NormalShopRuleVersion, old.NormalShopSourceSha256);
            if (old.NormalShopRuleVersion is null)
                throw new InvalidDataException("The historical1001039 quota has no published normal-shop source receipt.");
            result.Add(new(old.CommittedAtMs, quantity));
        }
        return result.ToArray();
    }

    private static void ValidatePurchaseHistory(SaveData data, long observedAt)
    {
        var purchases = data.Operations.Values.Where(o => o.ArenaReceipt?.Command == 71).Select(o => o.ArenaReceipt!).OrderBy(r => r.PurchaseSequence).ToArray();
        ulong next = 1;
        var at = data.Arena!.ActivatedAtMs;
        foreach (var receipt in purchases)
        {
            if (receipt.PurchaseSequence != next++ || receipt.AtMs < at || receipt.AtMs > data.Arena.ObservedAtMs)
                throw new InvalidDataException("Arena purchase source sequence is missing, duplicated, rolled back or chronologically invalid.");
            at = receipt.AtMs;
        }
        if (next != data.Arena.NextPurchaseSequence)
            throw new InvalidDataException("Arena purchase consumption cursor has a missing or deleted canonical71 receipt.");
        foreach (var account in data.Accounts.Where(a => a.World is not null))
        {
            var legacy = LegacyPurchases(data, account.AccountId);
            var rows = purchases.Where(r => r.AccountId == account.AccountId).ToArray();
            var current = World(account).Shop.Baseline;
            if (account.Arena is null)
            {
                if (rows.Length != 0) throw new InvalidDataException("An arena purchase is owned by an unenrolled account.");
                ValidateQuotaState(current, legacy, [], 0, observedAt, null);
                continue;
            }
            var initial = ShopBaseline.Parser.ParseFrom(account.Arena.InitialShop);
            if (legacy.Any(p => p.AtMs > account.Arena.EnrolledAtMs))
                throw new InvalidDataException("A historical68 arena purchase was inserted after full-source enrollment.");
            ValidateQuotaState(initial, legacy, [], 0, account.Arena.EnrolledAtMs, null);
            ulong last = 0;
            foreach (var r in rows)
            {
                if (r.BeforeAccount.Arena!.LastPurchaseSequence != last || r.AfterAccount.Arena!.LastPurchaseSequence != r.PurchaseSequence ||
                    !r.BeforeAccount.Arena.InitialShop.SequenceEqual(account.Arena.InitialShop) || !r.AfterAccount.Arena.InitialShop.SequenceEqual(account.Arena.InitialShop))
                    throw new InvalidDataException("Arena canonical purchase before/after consumption markers do not form one actual account history.");
                ValidateQuotaState(World(r.BeforeAccount).Shop.Baseline, legacy, rows, last, r.AtMs, BusinessDay(r.AtMs));
                ValidateQuotaState(World(r.AfterAccount).Shop.Baseline, legacy, rows, r.PurchaseSequence, r.AtMs, BusinessDay(r.AtMs));
                last = r.PurchaseSequence;
            }
            if (account.Arena.LastPurchaseSequence != last || current.BusinessDay < initial.BusinessDay)
                throw new InvalidDataException("Arena current purchase marker or business day was rolled back from its actual history.");
            ValidateQuotaState(current, legacy, rows, last, observedAt, null);
            foreach (var r in data.Operations.Values.Where(o => o.ArenaReceipt is { Command: 61 or 62 }).Select(o => o.ArenaReceipt!))
            {
                foreach (var frozen in new[] { r.BeforeAccount, r.AfterAccount, r.BeforeTarget }.Where(a => a?.AccountId == account.AccountId).Select(a => a!))
                {
                    var marker = frozen.Arena!.LastPurchaseSequence;
                    if (marker != 0 && !rows.Any(p => p.PurchaseSequence == marker && p.AtMs <= r.AtMs) || !frozen.Arena.InitialShop.SequenceEqual(account.Arena.InitialShop))
                        throw new InvalidDataException("A frozen actual arena battle references deleted purchase history or a changed initial source quota.");
                    ValidateQuotaState(World(frozen).Shop.Baseline, legacy, rows, marker, r.AtMs, null);
                }
            }
        }
    }

    private static void ValidateQuotaState(ShopBaseline shop, LegacyPurchase[] legacy, ArenaReceipt[] purchases, ulong through, long observedAt, uint? requiredDay)
    {
        if (shop.BusinessDay > BusinessDay(observedAt) || legacy.Any(p => BusinessDay(p.AtMs) > shop.BusinessDay) || requiredDay is not null && shop.BusinessDay != requiredDay)
            throw new InvalidDataException("Arena daily quote reset has no actual accepted business-day transition.");
        var source = shop.Purchases.Where(p => IsArenaOffer(p.OfferId)).ToArray();
        if (source.Select(p => p.OfferId).Distinct().Count() != source.Length)
            throw new InvalidDataException("Arena source quota has duplicate product identities.");
        foreach (var product in Enumerable.Range(1, 39))
        {
            ulong total = product == 39 ? legacy.Aggregate(0uL, (sum, p) => checked(sum + p.Quantity)) : 0;
            ulong daily = product == 39 ? legacy.Where(p => BusinessDay(p.AtMs) == shop.BusinessDay).Aggregate(0uL, (sum, p) => checked(sum + p.Quantity)) : 0;
            foreach (var r in purchases.Where(p => p.PurchaseSequence <= through))
            {
                var request = PurchaseArenaPrestigeItemRequest.Parser.ParseFrom(r.Request);
                if (request.ProductId != product) continue;
                if (BusinessDay(r.AtMs) > shop.BusinessDay)
                    throw new InvalidDataException("Arena source quota business day precedes a consumed real purchase.");
                total = checked(total + request.Quantity);
                if (BusinessDay(r.AtMs) == shop.BusinessDay) daily = checked(daily + request.Quantity);
            }
            var counter = source.SingleOrDefault(p => p.OfferId == 1001000 + product);
            if ((counter?.Purchased ?? 0) != daily || (counter?.TotalPurchased ?? 0) != total || total != 0 && counter is null)
                throw new InvalidDataException("Arena current or frozen daily/lifetime quota differs from its complete real68/71 purchase history.");
        }
    }

    private static uint BusinessDay(long atMs)
    {
        var local = DateTimeOffset.FromUnixTimeMilliseconds(atMs).ToOffset(TimeSpan.FromHours(8));
        return checked((uint)(local.Year * 10000 + local.Month * 100 + local.Day));
    }
}
