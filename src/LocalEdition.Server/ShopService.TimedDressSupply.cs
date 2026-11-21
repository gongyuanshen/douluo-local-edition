using System.Text.Json;
using Google.Protobuf;
namespace LocalEdition.Server;
public sealed partial class ShopService
{
    public void ValidateTimedDressSupplySourceReceipts(SaveData data)
    {
        TimedDressSupplyCatalog.ValidateHistory(data);
        foreach (var (key, record) in data.Operations)
        {
            if (record.TimedDressSupplyPurchase is not { } fact) continue;
            var account = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!; var world = WorldService.ReadSavedWorld(account);
            var (response, _) = ApplySourcePurchase(account, world, TimedDressSupplyCatalog.Request(key, fact.OfferId), _offers[fact.OfferId], DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs));
            account.World = world.ToByteArray();
            if (!response.ToByteArray().AsSpan().SequenceEqual(record.Response) || FormationReceiptPolicy.Hash(account.World) != fact.AfterWorldSha256 || FormationReceiptPolicy.Hash(account.PartnerState!) != fact.AfterPartnersSha256)
                throw new InvalidDataException("Timed dress purchase failed exact source replay.");
        }
    }
}
