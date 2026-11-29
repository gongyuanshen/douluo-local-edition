using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

internal sealed class F25HomeVoucherOffers(LocalStore store, TimeProvider clock)
{
    internal GetHomeActivityDetailResponse GetDetail(ulong owner, GetHomeActivityDetailRequest request) =>
        store.ReadActivityProjection(data =>
        {
            _ = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, owner));
            if (!VoucherCommerceService.IsPublished(data))
                throw new CommandRejectedException(ResultCode.ActivityUnavailable, "券直购尚未发布。");
            var window = VoucherCommerceService.DirectWindows(clock.GetUtcNow()).SingleOrDefault(row => row.ActivityId == request.ActivityId);
            if (window is null)
                throw new CommandRejectedException(ResultCode.ActivityUnavailable, "券直购窗口尚未开放。");
            if (window.WindowId != request.WindowId)
                throw new CommandRejectedException(ResultCode.VoucherStateChanged, "券直购窗口已更新。");
            return new GetHomeActivityDetailResponse
            {
                DirectPurchase = new DirectPurchaseDetail { ActivityId = window.ActivityId, WindowId = window.WindowId,
                    ResetPeriod = (uint)window.ResetPeriod, StartsAtMs = checked((ulong)window.StartsAt.ToUnixTimeMilliseconds()),
                    EndsAtMs = checked((ulong)window.EndsAt.ToUnixTimeMilliseconds()), ProductIds = { window.ProductId } }
            };
        });

    internal static void RefreshHome(SaveData data, EnterWorldResponse world, DateTimeOffset now)
    {
        if (!VoucherCommerceService.IsPublished(data)) return;
        var windows = VoucherCommerceService.DirectWindows(now).ToDictionary(row => row.ActivityId);
        var list = world.Home.Baseline.Activities;
        foreach (var id in new uint[] { 8, 9, 10, 35 })
        {
            var existing = list.SingleOrDefault(row => row.DefinitionId == id);
            if (existing is not null && existing.ActivityId != id)
                throw new InvalidDataException("F25 direct offer collides with an existing Home definition.");
            if (!windows.TryGetValue(id, out var window))
            {
                if (existing is not null) list.Remove(existing);
                continue;
            }
            if (existing is null)
            {
                existing = new ActivityEntry { ActivityId = id, DefinitionId = id };
                list.Add(existing);
            }
            existing.WindowId = window.WindowId;
        }
    }
}
