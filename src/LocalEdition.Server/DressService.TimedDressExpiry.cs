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
        var now = at.ToUnixTimeMilliseconds();
        foreach (var account in data.Accounts)
            if (account.DressState?.Timed is { } timed && now < timed.AcceptedAtMs)
                throw new DurableClockBehindException($"Timed dress role {account.AccountId}", now, timed.AcceptedAtMs);
    }
    internal static bool HasTimedDue(SaveData data, DateTimeOffset at)
    {
        var seconds = at.ToUnixTimeSeconds();
        return FindTimedExpiryBoundary(data, seconds) is { } boundary && boundary <= seconds;
    }

    internal static long? FindTimedExpiryBoundary(SaveData data, long observedSeconds)
    {
        long? next = null;
        foreach (var account in data.Accounts.Where(x => x.DressState?.Timed is not null))
            foreach (var dress in ReadExpiryWorld(account).Dress.Baseline.Dresses)
            {
                if (dress.OwnershipMode != 2) continue;
                var expiry = dress.ExpiresAtUnixSeconds;
                // Once due, the full settlement owns discovery of all remaining expiries.
                if (expiry <= observedSeconds) return expiry;
                if (next is null || expiry < next.Value) next = expiry;
            }
        return next;
    }

    private static EnterWorldResponse ReadExpiryWorld(AccountRecord account)
    {
        if (account.World is null)
            throw new InvalidDataException($"Account {account.AccountId} has a timed dress without a saved role.");
        var world = WorldService.ReadSavedWorldDomains(account.World,
            [EnterWorldResponse.ProfileFieldNumber, EnterWorldResponse.ReadyFieldNumber, EnterWorldResponse.DressFieldNumber]);
        if (world.Profile?.Baseline?.Role?.PlayerId != account.AccountId || world.Ready is null)
            throw new InvalidDataException($"Saved world for account {account.AccountId} has invalid role identity or lacks its Ready barrier.");
        return world;
    }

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
            var seconds = at.ToUnixTimeSeconds();
            if (!ReadExpiryWorld(account).Dress.Baseline.Dresses.Any(item => item.OwnershipMode == 2 && item.ExpiresAtUnixSeconds <= seconds))
                continue;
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
