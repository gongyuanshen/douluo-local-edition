using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ForbiddenService
{
    internal (AccountRecord Account, EnterWorldResponse World) PrepareVoucherSweep(SaveData data, ulong owner, DateTimeOffset now)
    {
        var reducer = new ForbiddenService(this, new ReceiptTime(now.ToUnixTimeMilliseconds()), draw);
        var (account, world, progress) = reducer.Read(data, owner);
        if (!progress.Opened) reducer.Open(progress, world);
        reducer.SettleDay(progress, world);
        reducer.Bind(account, world);
        var row = Rule("C01").GetProperty("purchaseRows").EnumerateArray()
            .Single(value => ForbiddenCatalog.U(value, "id") == VoucherCommerceService.SweepProductId);
        if (ForbiddenCatalog.U(row, "hours") != VoucherCommerceService.SweepHours)
            throw new InvalidDataException("The existing authoritative 4001 duration does not match the approved voucher SKU.");
        return (account, world);
    }

    internal static void GrantVoucherSweep(AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        var progress = account.Forbidden!;
        var at = now.ToUnixTimeMilliseconds();
        var previous = world.ForbiddenLand.Baseline.Privileges.SingleOrDefault(value => value.DefinitionId == VoucherCommerceService.SweepProductId);
        var end = checked(Math.Max(at, checked((long)(previous?.EndsAtMs ?? 0))) + VoucherCommerceService.SweepHours * 3_600_000L);
        RecordPrivilegePeriod(account, world, VoucherCommerceService.SweepProductId, at, end);
        progress.StateVersion = checked(progress.StateVersion + 1);
        progress.NextOperationSequence = checked(progress.NextOperationSequence + 1);
        account.World = world.ToByteArray();
    }
}
