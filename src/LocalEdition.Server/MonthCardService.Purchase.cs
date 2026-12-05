using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Voucher.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class MonthCardService
{
    public const string PurchaseVersion = "local-voucher-month-card-v1";
    public const ushort PurchaseCommand = 151;
    public const ulong VoucherPrice = 50;
    private const ulong InitialDiamonds = 1_000;

    public PurchaseWithVouchersResponse Purchase(ulong owner, PurchaseWithVouchersRequest request, ReadOnlySpan<byte> wire)
    {
        ValidatePurchaseWire(request, wire);
        var key = Key(owner, PurchaseCommand, request.OpId);
        var hash = FormationReceiptPolicy.Hash(request.ToByteArray());
        return store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var saved)) return null;
            CheckReplay(saved, hash, key, PurchaseCommand);
            var now = clock.GetUtcNow();
            Require(data, owner, now);
            var account = WorldService.RequireAccount(data, owner);
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.Settle(world, now);
            var result = PurchaseWithVouchersResponse.Parser.ParseFrom(saved.Response);
            Reconcile(result.Mutation, world);
            result.Mutation.Card = Card(account.MonthCard!, now);
            result.Mutation.VoucherBalance = account.VoucherBalance;
            result.Mutation.Replayed = true;
            return result;
        }, data =>
        {
            var now = store.TemporaryVipMutationTime();
            Require(data, owner, now);
            var account = WorldService.RequireAccount(data, owner);
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.Settle(world, now);
            var fact = Fact(data, account, world, request);
            ApplyPurchase(account, now);
            _rewards.Value.Grant(account, world, now, [new ResourceRewardSummary { RewardType = 95, Quantity = InitialDiamonds }]);
            var result = PurchaseResponse(account, world, now);
            Commit(data, account, world, key, hash, result.ToByteArray(), fact, now, PurchaseCommand);
            TemporaryVipService.CreditVoucherPurchase(store, data, account, world, key, now, result.Mutation);
            return result;
        });
    }

    private static void ApplyPurchase(AccountRecord account, DateTimeOffset now)
    {
        if (account.MonthCard is { } card && now.ToUnixTimeMilliseconds() < card.ExpiresAtMs)
            throw Reject(ResultCode.RechargeCardActive, "普通月卡有效期内不能重新购买。");
        if (account.VoucherBalance < VoucherPrice)
            throw Reject(ResultCode.VoucherBalanceNotEnough, $"代金券还差 {VoucherPrice - account.VoucherBalance}。");
        account.MonthCard = ActivateState(account.MonthCard, now);
        account.VoucherBalance -= VoucherPrice;
    }

    private static RechargeReward PurchaseReward() => new() { RewardType = 95, Quantity = InitialDiamonds };

    private static PurchaseWithVouchersResponse PurchaseResponse(AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        var mutation = new VoucherMutation { ProductId = ProductId, VoucherBalance = account.VoucherBalance, Card = Card(account.MonthCard!, now) };
        mutation.Rewards.Add(PurchaseReward());
        Reconcile(mutation, world);
        return new() { Mutation = mutation };
    }

    private static void ValidatePurchaseWire(PurchaseWithVouchersRequest request, ReadOnlySpan<byte> wire)
    {
        if (request.OpId.Length != 16 || request.ActivityId != 0 || request.WindowId != 0 ||
            !wire.SequenceEqual(new PurchaseWithVouchersRequest { ProductId = request.ProductId, OpId = request.OpId }.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "普通月卡购买请求参数无效。");
        if (request.ProductId != ProductId) throw Reject(ResultCode.VoucherProductInvalid, "商品未发布。");
    }

    internal static ulong PreviousPurchaseBalance(OperationRecord op, string key)
    {
        ValidateOperation(op, key, PurchaseCommand);
        return Before(op.MonthCardTransaction!).VoucherBalance;
    }
}
