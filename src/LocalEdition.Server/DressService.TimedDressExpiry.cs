using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Dress.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class DressService
{
    public const string TimedEventFormat = "TD-event-v1";
    internal static void ValidateTimedTime(SaveData data, DateTimeOffset at)
    {
        if (data.Accounts.Any(x => x.DressState?.Timed is { } timed && at.ToUnixTimeMilliseconds() < timed.AcceptedAtMs))
            throw new InvalidDataException("Timed dress business clock moved backwards.");
    }
    internal static bool HasTimedDue(SaveData data, DateTimeOffset at) => data.Accounts.Where(x => x.DressState?.Timed is not null)
        .Any(x => WorldService.ReadSavedWorld(x).Dress.Baseline.Dresses.Any(d => d.OwnershipMode == 2 && d.ExpiresAtUnixSeconds <= at.ToUnixTimeSeconds()));

    private static OperateDressResponse ApplyExpiry(AccountRecord account, EnterWorldResponse world, OperateDressRequest request, DateTimeOffset at)
    {
        if ((uint)request.Operation != 8 || !request.PreviewToken.IsEmpty) throw new InvalidDataException("Invalid internal timed expiry event.");
        var item = Owned(world, request.DressId); var timed = account.DressState?.Timed ?? throw new InvalidDataException("Expiry lacks timed source state.");
        var expected = ExpiryId(account.AccountId, item, timed.Sequence);
        if (item.OwnershipMode != 2 || item.ExpiresAtUnixSeconds > at.ToUnixTimeSeconds() || !request.OperationId.Equals(expected))
            throw new InvalidDataException("Expiry event owner, deadline, generation or accepted time differs.");
        timed.Dormant.Add(item.DressId, item.ToByteArray()); Domain(world).Dresses.Remove(item);
        if (Domain(world).ActiveDressId == item.DressId) Domain(world).ActiveDressId = 0;
        timed.Sequence = checked(timed.Sequence + 1); timed.AcceptedAtMs = at.ToUnixTimeMilliseconds();
        return new() { Mutation = new() };
    }
    private static ByteString ExpiryId(ulong owner, PlayerDressState item, ulong sequence) =>
        ByteString.CopyFrom(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{TimedEventFormat}/{owner}/{item.DressId}/{item.ExpiresAtUnixSeconds}/{sequence}")))[..16]);

    private static void SettleTimedDue(SaveData data, DateTimeOffset at, HeroDevelopmentService heroes, HeroGrowth growth)
    {
        ValidateTimedTime(data, at);
        foreach (var account in data.Accounts.Where(x => x.DressState?.Timed is not null).OrderBy(x => x.AccountId))
        {
            var (_, world, _, partners, _) = heroes.ReadRole(data, account.AccountId, projectionTime: at);
            foreach (var item in Domain(world).Dresses.Where(x => x.OwnershipMode == 2 && x.ExpiresAtUnixSeconds <= at.ToUnixTimeSeconds()).OrderBy(x => x.DressId).ToArray())
            {
                var request = new OperateDressRequest { OperationId = ExpiryId(account.AccountId, item, account.DressState!.Timed!.Sequence), Operation = (DressOperation)8, DressId = item.DressId };
                var before = world.ToByteArray(); var stateBefore = StateBytes(account.DressState);
                var response = ApplyExpiry(account, world, request, at);
                growth.ApplyFormation(world, partners, HeartMethodService.Context(account, at));
                Reconcile(response.Mutation, world, request.DressId, false, EnterWorldResponse.Parser.ParseFrom(before).Inventory.Baseline.Items.Select(x => x.ItemId));
                account.World = world.ToByteArray();
                var receipt = new DressReceipt(TimedEventFormat, DressTimedWireSchema.SourceSha256, DressSourceCatalog.PolicySha256, account.AccountId, Command,
                    request.ToByteArray(), response.ToByteArray(), before, account.World, stateBefore, StateBytes(account.DressState), at.ToUnixTimeMilliseconds());
                var record = new OperationRecord { ReceiptFormat = TimedEventFormat, RequestSha256 = Hash(request.ToByteArray()), Response = JsonSerializer.SerializeToUtf8Bytes(receipt), CommittedAtMs = at.ToUnixTimeMilliseconds() };
                var key = OperationKey(account.AccountId, request.OperationId); data.Operations.Add(key, record); FormationReceiptPolicy.AddCurrent(data, key, record);
            }
        }
    }
}
