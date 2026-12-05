using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Voucher.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class VoucherCommerceService(LocalStore store, TimeProvider clock, string catalogRoot)
{
    public const uint SweepProductId = 4001;
    public const string Version = "F25-local-voucher-commerce-v1";
    public const ushort Command = 151;
    private const string SweepServiceKey = "privilege_sweep_30";
    internal const int SweepHours = 720;

    public sealed record DirectWindow(ulong ActivityId, uint WindowId, DateTimeOffset StartsAt, DateTimeOffset EndsAt, uint ProductId,
        RechargeResetPeriod ResetPeriod);

    private sealed record Product(uint Id, ulong Cost, string Name, RechargeProductType Type, RechargeResetPeriod Reset, ulong ActivityId,
        (uint Type, uint Id, ulong Quantity)[] Rewards);

    private static readonly Product[] Products =
    [
        new(1106, 6, "6券充值包", RechargeProductType.Normal, RechargeResetPeriod.Unspecified, 0, [(95, 0, 60)]),
        new(1130, 30, "30券充值包", RechargeProductType.Normal, RechargeResetPeriod.Unspecified, 0, [(95, 0, 300)]),
        new(1150, 50, "50券充值包", RechargeProductType.Normal, RechargeResetPeriod.Unspecified, 0, [(95, 0, 500)]),
        new(1228, 128, "128券充值包", RechargeProductType.Normal, RechargeResetPeriod.Unspecified, 0, [(95, 0, 1280)]),
        new(1808, 2, "每日精力补给", RechargeProductType.Direct, RechargeResetPeriod.Day, 8, [(4, 40002, 2)]),
        new(1809, 6, "每周体力补给", RechargeProductType.Direct, RechargeResetPeriod.Week, 9, [(4, 40003, 5)]),
        new(1810, 12, "每月养成补给", RechargeProductType.Direct, RechargeResetPeriod.Month, 10, [(4, 40011, 5)]),
        new(1835, 6, "周末补给", RechargeProductType.Direct, RechargeResetPeriod.Week, 35, [(4, 40002, 3), (4, 40003, 3)]),
        new(SweepProductId, 6, "扫荡特权（30天）", RechargeProductType.Privilege, RechargeResetPeriod.Unspecified, 0, [])
    ];

    private readonly Lazy<AcquisitionRewards> _rewards = new(() =>
    {
        var result = new AcquisitionRewards(catalogRoot);
        result.Validate(Products.SelectMany(RewardRows));
        return result;
    });
    private readonly Lazy<ForbiddenService> _forbidden = new(() => new(store, clock, catalogRoot));

    public static bool OwnsDirectActivity(ulong activityId) => activityId is 8 or 9 or 10 or 35;

    public static IEnumerable<DirectWindow> DirectWindows(DateTimeOffset now) =>
        Products.Where(product => product.Type == RechargeProductType.Direct).Select(product => Window(product, now))
            .OfType<DirectWindow>();

    public static bool IsPublished(SaveData data) => data.FormationReceiptAudit?.NightMarketVouchers is not null;

    public static void ProjectState(SaveData data, AccountRecord account, DateTimeOffset now, VoucherStateResponse state)
    {
        if (!IsPublished(data)) return;
        var world = WorldService.ReadSavedWorld(account);
        foreach (var product in Products)
        {
            var window = Window(product, now);
            if (product.Type == RechargeProductType.Direct && window is null ||
                product.Type == RechargeProductType.Privilege && (data.Forbidden is null || world.Profile.Baseline.Role.Level < 22))
                continue;
            var projected = new RechargeProduct
            {
                ProductId = product.Id, Name = product.Name, VoucherPrice = product.Cost, ProductType = product.Type,
                ResetPeriod = product.Reset, PeriodLimit = product.Type == RechargeProductType.Direct ? 1u : 0,
                DurationDays = product.Type == RechargeProductType.Privilege ? SweepHours / 24u : 0,
                Renewable = product.Type != RechargeProductType.Direct,
                ServiceKey = product.Type switch
                {
                    RechargeProductType.Normal => "normal", RechargeProductType.Privilege => SweepServiceKey,
                    _ => "direct_" + product.ActivityId.ToString(System.Globalization.CultureInfo.InvariantCulture)
                },
                SortOrder = checked((int)product.Id)
            };
            projected.ImmediateRewards.Add(product.Rewards.Select(Reward));
            state.Products.Add(projected);
            if (window is not null)
                state.PeriodStates.Add(Period(product, window, Purchased(data, account.AccountId, product.Id, window.WindowId)));
            if (product.Id == SweepProductId && Entitlement(account, now) is { } active)
                state.Entitlements.Add(active);
        }
    }

    public PurchaseWithVouchersResponse Purchase(ulong owner, PurchaseWithVouchersRequest request, ReadOnlySpan<byte> wire)
    {
        var product = ValidateWire(request, wire);
        var bytes = request.ToByteArray();
        var key = OperationKey(owner, request.OpId);
        var hash = FormationReceiptPolicy.Hash(bytes);
        return store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var old)) return null;
            if (old.RequestSha256 != hash || !IsReceipt(old))
                throw Reject(ResultCode.RequestConflict, "此操作编号已用于其他代金券商品或参数。");
            ValidateOperation(old, key, Command);
            var account = WorldService.RequireAccount(data, owner);
            var now = clock.GetUtcNow();
            RequirePurchaseTime(data, now);
            var world = WorldService.ReadSavedWorld(account);
            var window = Window(product, now);
            var mutation = Mutation(product, account, world, now, window,
                window is null ? 0 : Purchased(data, owner, product.Id, window.WindowId));
            mutation.Replayed = true;
            return new PurchaseWithVouchersResponse { Mutation = mutation };
        }, data =>
        {
            var now = store.TemporaryVipMutationTime();
            RequirePurchaseTime(data, now);
            var account = WorldService.RequireAccount(data, owner);
            var world = WorldService.ReadSavedWorld(account);
            var window = RequireWindow(product, request, now);
            if (window is not null && Purchased(data, owner, product.Id, window.WindowId) != 0)
                throw Reject(ResultCode.VoucherPurchaseLimit, "本期已购买一次。");
            if (account.VoucherBalance < product.Cost)
                throw Reject(ResultCode.VoucherBalanceNotEnough, $"代金券还差 {product.Cost - account.VoucherBalance}。");
            if (product.Id == SweepProductId)
                (account, world) = _forbidden.Value.PrepareVoucherSweep(data, owner, now);
            else
                ResourceRecovery.Settle(world, now);
            account.World = world.ToByteArray();
            var before = Copy(account);
            account.VoucherBalance -= product.Cost;
            if (product.Id == SweepProductId) ForbiddenService.GrantVoucherSweep(account, world, now);
            else _rewards.Value.Grant(account, world, now, RewardRows(product));
            account.World = world.ToByteArray();

            var result = new PurchaseWithVouchersResponse { Mutation = Mutation(product, account, world, now, window, window is null ? 0u : 1u) };
            var record = new OperationRecord
            {
                ReceiptFormat = Version, RequestSha256 = hash, CommittedAtMs = now.ToUnixTimeMilliseconds(),
                Response = result.ToByteArray(), ResourceRuleVersion = BanxiaResourceCatalog.Version,
                ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256,
                VoucherCommerce = new(product.Id, product.Cost, window?.WindowId ?? 0, bytes, before,
                    product.Id == SweepProductId ? Copy(account) : null)
            };
            ValidateOperation(record, key, Command);
            data.Operations.Add(key, record);
            store.RegisterFinalReceipt(data, key, record);
            TemporaryVipService.CreditVoucherPurchase(store, data, account, world, key, now, result.Mutation);
            return result;
        });
    }

    private static uint Purchased(SaveData data, ulong owner, uint product, uint window) => checked((uint)data.Operations.Values
        .Count(row => row.VoucherCommerce is { } fact && fact.Before.AccountId == owner && fact.ProductId == product && fact.WindowId == window));

    private static DirectWindow? RequireWindow(Product product, PurchaseWithVouchersRequest request, DateTimeOffset now)
    {
        if (product.ActivityId != request.ActivityId || product.ActivityId == 0 && request.WindowId != 0)
            throw Reject(ResultCode.VoucherCatalogChanged, "代金券商品与活动入口不匹配。");
        if (product.ActivityId == 0) return null;
        var window = Window(product, now) ?? throw Reject(ResultCode.ActivityUnavailable, "直购活动已关闭。");
        if (request.WindowId != window.WindowId) throw Reject(ResultCode.VoucherCatalogChanged, "直购活动已换期，请刷新后购买。");
        return window;
    }

    private static DirectWindow? Window(Product product, DateTimeOffset now)
    {
        if (product.ActivityId == 0) return null;
        var day = NightMarketService.Day(now).Start;
        var monday = day.AddDays(-((int)day.DayOfWeek + 6) % 7);
        var (start, end) = product.ActivityId switch
        {
            8 => (day, day.AddDays(1)),
            9 => (monday, monday.AddDays(7)),
            10 => (day.AddDays(1 - day.Day), day.AddDays(1 - day.Day).AddMonths(1)),
            35 => (monday.AddDays(5), monday.AddDays(7)),
            _ => throw new InvalidDataException("No authorized voucher direct activity for product.")
        };
        return start <= now && now < end
            ? new(product.ActivityId, NightMarketService.Day(start).Id, start, end, product.Id, product.Reset)
            : null;
    }

    private static void RequirePurchaseTime(SaveData data, DateTimeOffset now)
    {
        var activation = VoucherChainMigration.RequireCurrent(data);
        if (now.ToUnixTimeMilliseconds() < activation.AtMs || data.Operations.Values.Any(row => IsReceipt(row) && row.CommittedAtMs > now.ToUnixTimeMilliseconds()))
            throw new InvalidDataException("Voucher commerce clock predates its activated signed history.");
    }

    private static VoucherMutation Mutation(Product product, AccountRecord account, EnterWorldResponse world, DateTimeOffset now,
        DirectWindow? window, uint purchased)
    {
        var result = new VoucherMutation
        {
            ProductId = product.Id, VoucherBalance = account.VoucherBalance,
            VipExperience = world.Profile.Baseline.VipExperience, VipLevel = world.Profile.Baseline.VipLevel
        };
        result.Rewards.Add(product.Rewards.Select(Reward));
        foreach (var row in product.Rewards)
            if (row.Type == 95)
                result.Currencies.Add(new VoucherCurrencyState { CurrencyId = 3, Balance = world.Wallet.Baseline.Currencies.Single(value => value.CurrencyId == 3).Balance });
            else
                result.Items.Add(new VoucherItemState { ItemId = row.Id, Quantity = world.Inventory.Baseline.Items.SingleOrDefault(value => value.ItemId == row.Id)?.Quantity ?? 0 });
        if (window is not null) result.PeriodState = Period(product, window, purchased);
        if (product.Id == SweepProductId) result.Entitlement = Entitlement(account, now);
        return result;
    }

    private static RechargePeriodState Period(Product product, DirectWindow window, uint purchased) =>
        new() { ProductId = product.Id, PeriodKey = window.WindowId, Purchased = purchased };

    private static RechargeEntitlementState? Entitlement(AccountRecord account, DateTimeOffset now)
    {
        var at = now.ToUnixTimeMilliseconds();
        var active = account.Forbidden?.PrivilegePeriods.LastOrDefault(row =>
            row.DefinitionId == SweepProductId && row.StartsAtMs <= at && at < row.EndsAtMs);
        return active is null ? null : new() { DefinitionId = SweepProductId, ExpiresAtMs = checked((ulong)active.EndsAtMs) };
    }

    private static RechargeReward Reward((uint Type, uint Id, ulong Quantity) row) =>
        new() { RewardType = row.Type, DefinitionId = row.Id, Quantity = row.Quantity };

    private static IEnumerable<ResourceRewardSummary> RewardRows(Product product) =>
        product.Rewards.Select(row => new ResourceRewardSummary { RewardType = row.Type, DefinitionId = row.Id, Quantity = row.Quantity });

    private static Product ValidateWire(PurchaseWithVouchersRequest request, ReadOnlySpan<byte> wire)
    {
        if (request.OpId.Length != 16 || !wire.SequenceEqual(new PurchaseWithVouchersRequest
            { OpId = request.OpId, ProductId = request.ProductId, ActivityId = request.ActivityId, WindowId = request.WindowId }.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "代金券购买请求参数无效。");
        return Products.SingleOrDefault(product => product.Id == request.ProductId) ??
            throw Reject(ResultCode.VoucherProductInvalid, "代金券商品未发布。");
    }

    private static string OperationKey(ulong owner, ByteString id) =>
        FormattableString.Invariant($"{owner}/{Command}/{Convert.ToHexString(id.Span)}");

    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
