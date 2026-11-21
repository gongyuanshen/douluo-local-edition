using System.Text.Json;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ShopService
{
    public void ValidateLuckyDrawSupplySourceReceipts(SaveData data)
    {
        LuckyDrawSupplyCatalog.ValidateHistory(data);
        foreach (var (key, record) in data.Operations)
        {
            if (record.LuckyDrawSupplyPurchase is not { } fact) continue;
            var account = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!;
            var world = WorldService.ReadSavedWorld(account);
            var at = DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs);
            var (response, _) = ApplySourcePurchase(
                account,
                world,
                LuckyDrawSupplyCatalog.Request(key, fact.OfferId, fact.Quantity),
                _offers[fact.OfferId],
                at);
            if (LuckyDrawMigration.IsActivated(data) && record.CommittedAtMs >= data.FormationReceiptAudit!.LuckyDraw!.AtMs)
                LuckyDrawService.RefreshHome(data, world, at);
            account.World = world.ToByteArray();
            if (!response.ToByteArray().AsSpan().SequenceEqual(record.Response) ||
                FormationReceiptPolicy.Hash(account.World) != fact.AfterWorldSha256 ||
                FormationReceiptPolicy.Hash(account.PartnerState!) != fact.AfterPartnersSha256)
                throw new InvalidDataException("LuckyDraw shop supply purchase failed exact source replay.");
        }
    }
}
