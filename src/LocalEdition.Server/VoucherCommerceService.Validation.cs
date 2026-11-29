using System.Text.Json;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Voucher.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record VoucherCommerceTransaction(uint ProductId, ulong ChargedVouchers, uint WindowId, byte[] Request,
    AccountRecord Before, AccountRecord? AfterPrivilege);

public sealed partial class VoucherCommerceService
{
    internal static bool IsReceipt(OperationRecord op) => op.ReceiptFormat == Version || op.VoucherCommerce is not null;

    public static IEnumerable<(string Key, ulong Owner, ulong Vouchers, long AtMs)> SignedRechargeDebits(SaveData data)
    {
        foreach (var (entry, operation, fact) in CommerceHistory(data))
            if (Products.Single(product => product.Id == fact.ProductId).Type == RechargeProductType.Normal)
                yield return (entry.OperationKey, entry.AccountId, fact.ChargedVouchers, operation.CommittedAtMs);
    }

    internal static void ValidateHistory(SaveData data)
    {
        if (!data.Operations.Values.Any(IsReceipt)) return;
        var activation = data.FormationReceiptAudit?.NightMarketVouchers ??
            throw new InvalidDataException("Voucher commerce receipts require their existing signed voucher-chain activation.");
        var last = activation.AtMs;
        var count = 0;
        var direct = new HashSet<(ulong Owner, uint Product, uint Window)>();
        foreach (var (entry, operation, fact) in CommerceHistory(data))
        {
            if (operation.CommittedAtMs < last ||
                fact.WindowId != 0 && !direct.Add((entry.AccountId, fact.ProductId, fact.WindowId)))
                throw new InvalidDataException("Voucher commerce chronology or one-per-window receipt identity diverges.");
            last = operation.CommittedAtMs;
            count++;
        }
        if (count != data.Operations.Values.Count(IsReceipt))
            throw new InvalidDataException("Voucher commerce operation has no unique signed history.");
    }

    internal static void ValidateOperation(OperationRecord operation, string key, ushort command)
    {
        if (!IsReceipt(operation))
        {
            if (command == Command && operation.ReceiptFormat != MonthCardService.PurchaseVersion)
                throw new InvalidDataException("Command 151 lost its exact signed voucher commerce scope.");
            return;
        }
        var fact = operation.VoucherCommerce;
        if (operation.ReceiptFormat != Version || command != Command || fact is null ||
            fact.Request is not { Length: > 0 } || fact.Before?.World is null ||
            FormationReceiptPolicy.Hash(fact.Request) != operation.RequestSha256 || operation.CommittedAtMs <= 0 ||
            operation.ResourceRuleVersion != BanxiaResourceCatalog.Version ||
            operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
            throw new InvalidDataException("Voucher commerce receipt lacks its genuine immutable input and resource identity.");

        var request = PurchaseWithVouchersRequest.Parser.ParseFrom(fact.Request);
        var now = DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs);
        try
        {
            var product = ValidateWire(request, fact.Request);
            var window = RequireWindow(product, request, now);
            var after = Copy(fact.Before);
            var world = WorldService.ReadSavedWorld(after);
            if (after.AccountId == 0 || world.Profile.Baseline.Role.PlayerId != after.AccountId ||
                key != OperationKey(after.AccountId, request.OpId) || fact.ProductId != product.Id ||
                fact.ChargedVouchers != product.Cost || fact.WindowId != (window?.WindowId ?? 0) ||
                after.VoucherBalance < product.Cost || (fact.AfterPrivilege is not null) != (product.Id == SweepProductId))
                throw new InvalidDataException("Voucher commerce receipt owner, quote, wallet or period differs from its exact frozen input.");
            after.VoucherBalance -= product.Cost;
            if (product.Id == SweepProductId)
            {
                if (world.Profile.Baseline.Role.Level < 22 || after.Forbidden is not { Opened: true })
                    throw new InvalidDataException("Voucher sweep purchase did not have an opened eligible Forbidden Land account.");
                ForbiddenService.GrantVoucherSweep(after, world, now);
                after.World = world.ToByteArray();
                if (!JsonSerializer.SerializeToUtf8Bytes(after).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(fact.AfterPrivilege)))
                    throw new InvalidDataException("Voucher sweep full after-account differs from the exact privilege grant and debit.");
            }
            else
            {
                foreach (var row in product.Rewards)
                    if (row.Type == 95)
                    {
                        var currency = world.Wallet.Baseline.Currencies.Single(value => value.CurrencyId == 3);
                        currency.Balance = checked(currency.Balance + row.Quantity);
                    }
                    else
                    {
                        var item = world.Inventory.Baseline.Items.SingleOrDefault(value => value.ItemId == row.Id);
                        if (item is null)
                        {
                            item = new ItemStack { ItemId = row.Id };
                            world.Inventory.Baseline.Items.Add(item);
                        }
                        item.Quantity = checked(item.Quantity + row.Quantity);
                    }
            }
            var expected = new PurchaseWithVouchersResponse { Mutation = Mutation(product, after, world, now, window, window is null ? 0u : 1u) };
            if (!operation.Response.AsSpan().SequenceEqual(expected.ToByteArray()))
                throw new InvalidDataException("Voucher commerce receipt does not match its actual original debit, benefit and state projection.");
        }
        catch (CommandRejectedException error)
        {
            throw new InvalidDataException("Voucher commerce receipt contains a rejected original input.", error);
        }
    }

    private static IEnumerable<(LegacyFormationReceipt Entry, OperationRecord Operation, VoucherCommerceTransaction Fact)> CommerceHistory(SaveData data)
    {
        foreach (var entry in data.FormationReceiptAudit?.CurrentReceipts ?? [])
        {
            if (entry.Command != Command || !data.Operations.TryGetValue(entry.OperationKey, out var operation) || !IsReceipt(operation)) continue;
            if (entry.RecordSha256 != FormationReceiptPolicy.RecordHash(operation) ||
                operation.VoucherCommerce is not { } fact || fact.Before.AccountId != entry.AccountId)
                throw new InvalidDataException("Voucher commerce signed registry owner or fact digest differs.");
            yield return (entry, operation, fact);
        }
    }

    private static AccountRecord Copy(AccountRecord account) =>
        JsonSerializer.Deserialize<AccountRecord>(JsonSerializer.SerializeToUtf8Bytes(account))
        ?? throw new InvalidDataException("Voucher commerce could not freeze the complete before account.");
}
