using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record ResourceItemSet(uint ItemId, string Quantity);
public sealed record ResourceCurrencySet(uint CurrencyId, string Balance);
public sealed record ResourceSetRequest(string OpId, IReadOnlyList<ResourceItemSet> Items, IReadOnlyList<ResourceCurrencySet> Currencies);
public sealed record ResourceItemState(uint ItemId, string Name, string Quantity);
public sealed record ResourceCurrencyState(uint CurrencyId, string Balance);
public sealed record ResourceChange(string Kind, uint Id, string Before, string After);
public sealed record ResourceState(string AccountId, IReadOnlyList<ResourceItemState> Items,
    IReadOnlyList<ResourceCurrencyState> Currencies, string? OpId, bool Replayed, IReadOnlyList<ResourceChange> Changes);

public sealed partial class ShopService
{
    public ResourceState ReadResources(ulong accountId) => _store.Commit(data =>
    {
        var account = RequireRole(data, accountId);
        var world = EnterWorldResponse.Parser.ParseFrom(account.World);
        ResourceRecovery.Settle(world, _clock.GetUtcNow());
        account.World = world.ToByteArray();
        return Resources(accountId, world, null, false, []);
    });

    public ResourceState SetResources(ulong accountId, ResourceSetRequest request)
    {
        if (!Guid.TryParseExact(request.OpId, "D", out var operationId) || request.Items is null || request.Currencies is null ||
            request.Items.Count + request.Currencies.Count == 0 || request.Items.Any(item => item is null) || request.Currencies.Any(currency => currency is null))
            throw new CommandRejectedException(ResultCode.BadPayload, "Absolute resource changes require a UUID and nonempty item/currency lists.");
        if (request.Items.Select(item => item.ItemId).Distinct().Count() != request.Items.Count ||
            request.Currencies.Select(currency => currency.CurrencyId).Distinct().Count() != request.Currencies.Count)
            throw new CommandRejectedException(ResultCode.BadPayload, "Each resource ID may appear only once in an absolute set request.");
        foreach (var item in request.Items)
            if (!_itemIds.Contains(item.ItemId))
                throw new CommandRejectedException(ResultCode.ItemNotFound, $"Item {item.ItemId} does not exist in the APK item catalog.");
        var items = request.Items.OrderBy(item => item.ItemId).Select(item => (item.ItemId, Quantity: ParseAmount(item.Quantity))).ToArray();
        var currencies = request.Currencies.OrderBy(currency => currency.CurrencyId).Select(currency => (currency.CurrencyId, Balance: ParseAmount(currency.Balance))).ToArray();
        var canonical = new ResourceSetRequest(operationId.ToString("D"),
            items.Select(item => new ResourceItemSet(item.ItemId, Number(item.Quantity))).ToArray(),
            currencies.Select(currency => new ResourceCurrencySet(currency.CurrencyId, Number(currency.Balance))).ToArray());
        var requestHash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(canonical)));
        var key = $"{accountId}/admin.resources.set/{Convert.ToHexString(operationId.ToByteArray())}";
        return _store.Commit(data =>
        {
            var account = RequireRole(data, accountId);
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            ResourceRecovery.Settle(world, _clock.GetUtcNow());
            var wallet = world.Wallet.Baseline.Currencies.ToDictionary(currency => currency.CurrencyId);
            if (currencies.Any(currency => !wallet.ContainsKey(currency.CurrencyId)))
                throw new CommandRejectedException(ResultCode.BadPayload, "Currency ID must already exist in this role's canonical wallet.");
            if (data.Operations.TryGetValue(key, out var committed))
            {
                if (committed.RequestSha256 != requestHash)
                    throw new CommandRejectedException(ResultCode.RequestConflict, "Resource operation ID was committed with different parameters.");
                var original = JsonSerializer.Deserialize<ResourceState>(committed.Response)
                    ?? throw new InvalidDataException("Committed resource audit is null.");
                account.World = world.ToByteArray();
                return Resources(accountId, world, original.OpId, true, original.Changes);
            }
            if (data.FormationReceiptAudit?.BanxiaRetirement is not null && items.Any(item => item.ItemId == BanxiaRetirement.BoxId && item.Quantity != 0))
                throw new CommandRejectedException(ResultCode.ItemNotFound, "半夏大陆礼盒已退役。");

            var changes = new List<ResourceChange>();
            foreach (var desired in currencies)
            {
                var currency = wallet[desired.CurrencyId];
                changes.Add(new ResourceChange("currency", desired.CurrencyId, Number(currency.Balance), Number(desired.Balance)));
                currency.Balance = desired.Balance;
            }
            ResourceRecovery.AfterMutation(world);
            foreach (var desired in items)
            {
                var item = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == desired.ItemId);
                changes.Add(new ResourceChange("item", desired.ItemId, Number(item?.Quantity ?? 0), Number(desired.Quantity)));
                if (desired.Quantity == 0)
                {
                    if (item is not null) world.Inventory.Baseline.Items.Remove(item);
                }
                else if (item is not null) item.Quantity = desired.Quantity;
                else world.Inventory.Baseline.Items.Add(new ItemStack { ItemId = desired.ItemId, Quantity = desired.Quantity });
            }
            account.World = world.ToByteArray();
            var result = Resources(accountId, world, canonical.OpId, false, changes);
            data.Operations.Add(key, new OperationRecord
            {
                RequestSha256 = requestHash, Response = JsonSerializer.SerializeToUtf8Bytes(result),
                CommittedAtMs = _clock.GetUtcNow().ToUnixTimeMilliseconds()
            });
            return result;
        });
    }

    private ResourceState Resources(ulong accountId, EnterWorldResponse world, string? operationId, bool replayed, IReadOnlyList<ResourceChange> changes)
    {
        var quantities = world.Inventory.Baseline.Items.ToDictionary(item => item.ItemId, item => item.Quantity);
        return new ResourceState(Number(accountId),
            _items.Select(item => new ResourceItemState(item.DefinitionId, item.Name, Number(quantities.GetValueOrDefault(item.DefinitionId)))).ToArray(),
            world.Wallet.Baseline.Currencies.OrderBy(currency => currency.CurrencyId).Select(currency =>
                new ResourceCurrencyState(currency.CurrencyId, Number(currency.Balance))).ToArray(), operationId, replayed, changes);
    }

    private static ulong ParseAmount(string value)
    {
        if (!ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var amount))
            throw new CommandRejectedException(ResultCode.BadPayload, "Resource amounts must be decimal strings in the uint64 range.");
        return amount;
    }

    private static string Number(ulong value) => value.ToString(CultureInfo.InvariantCulture);
}
