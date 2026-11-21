using System.Text.Json;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ShopService
{
    public void ValidatePermanentDressSupplySourceReceipts(SaveData data)
    {
        PermanentDressSupplyCatalog.ValidateHistory(data, requirePublishedCounts: true);
        foreach (var (key, operation) in data.Operations)
        {
            if (operation.PermanentDressSupplyPurchase is not { } fact) continue;
            var account = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!; var world = WorldService.ReadSavedWorld(account);
            var request = PermanentDressSupplyCatalog.Request(key, fact.OfferId);
            var offer = _offers[fact.OfferId];
            var (response, _) = ApplySourcePurchase(account, world, request, offer, DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs));
            account.World = world.ToByteArray();
            if (!response.ToByteArray().AsSpan().SequenceEqual(operation.Response) || FormationReceiptPolicy.Hash(account.World) != fact.AfterWorldSha256 ||
                FormationReceiptPolicy.Hash(account.PartnerState!) != fact.AfterPartnersSha256)
                throw new InvalidDataException("Permanent dress supply cannot be replayed from its exact ordinary-store price, before-account and card grant.");
        }
    }
}
