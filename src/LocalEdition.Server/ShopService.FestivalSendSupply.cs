using System.Text.Json;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ShopService
{
    public void ValidateFestivalSendSupplySourceReceipts(SaveData data)
    {
        FestivalSendSupplyCatalog.ValidateHistory(data);
        foreach (var entry in data.FormationReceiptAudit?.CurrentReceipts ?? [])
        {
            var record = data.Operations[entry.OperationKey];
            if (record.FestivalSendSupplyPurchase is not { } fact) continue;
            var account = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!;
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.Settle(world, DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs));
            ResetBusinessDay(world.Shop.Baseline, DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs));
            var (response, _) = ApplySourcePurchase(
                account,
                world,
                FestivalSendSupplyCatalog.Request(entry.OperationKey, fact.OfferId, fact.Quantity),
                FestivalSendSupplyCatalog.Offer(fact.OfferId).Runtime,
                DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs));
            account.World = world.ToByteArray();
            if (!record.Response.AsSpan().SequenceEqual(response.ToByteArray()) ||
                FormationReceiptPolicy.Hash(account.World) != fact.AfterWorldSha256 ||
                FormationReceiptPolicy.Hash(account.PartnerState!) != fact.AfterPartnerSha256)
                throw new InvalidDataException("Festival-send shop supply receipt differs from deterministic source replay.");
        }
    }
}
