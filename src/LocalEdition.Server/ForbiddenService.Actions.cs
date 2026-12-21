using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
using LocalEdition.PlayerActions;

namespace LocalEdition.Server;

public sealed partial class ForbiddenService
{
    public ExecuteForbiddenLandActionResponse Execute(ulong accountId, ExecuteForbiddenLandActionRequest request)
    {
        if (request.ActionCase == ExecuteForbiddenLandActionRequest.ActionOneofCase.Sweep) return ExecuteSweep(accountId, request);
        if (request.OpId.Length != 16 || request.ActionCase switch
            {
                ExecuteForbiddenLandActionRequest.ActionOneofCase.OperatePatrol => (int)request.OperatePatrol.Operation == 2 ? request.OperatePatrol.LandId != 0 || request.OperatePatrol.TargetPlayerId != 0 :
                    request.OperatePatrol.LandId is < 1 or > 6 || (request.OperatePatrol.Operation == OperateForbiddenLandPatrol.Types.Operation.AssistFriend ? request.OperatePatrol.TargetPlayerId == 0 : request.OperatePatrol.TargetPlayerId != 0) || (int)request.OperatePatrol.Operation is not (1 or 3 or 4 or 5 or 6),
                ExecuteForbiddenLandActionRequest.ActionOneofCase.ActivatePrivilege => request.ActivatePrivilege.DefinitionId is not (4001 or 4002 or 5001 or 6001) || !request.ActivatePrivilege.EntitlementReceipt.IsEmpty,
                ExecuteForbiddenLandActionRequest.ActionOneofCase.StartPatrol => request.StartPatrol.Plan.Count is < 1 or > 6 ||
                    request.StartPatrol.Plan.Any(row => row.LandId is < 1 or > 6 || row.PatrolType is < 1 or > 3 || row.TimeType is < 1 or > 3 || row.PartnerInstanceId == 0) ||
                    request.StartPatrol.Plan.Select(row => row.LandId).Distinct().Count() != request.StartPatrol.Plan.Count ||
                    request.StartPatrol.Plan.Select(row => row.PartnerInstanceId).Distinct().Count() != request.StartPatrol.Plan.Count,
                ExecuteForbiddenLandActionRequest.ActionOneofCase.EnterLayer => request.EnterLayer.LayerId is < 1 or > 10,
                ExecuteForbiddenLandActionRequest.ActionOneofCase.BuySecret => !catalog.Table("sjzdsecret").ContainsKey(request.BuySecret.SecretId),
                ExecuteForbiddenLandActionRequest.ActionOneofCase.SelectAttribute => !catalog.Table("sjzdprop").ContainsKey(request.SelectAttribute.DefinitionId),
                ExecuteForbiddenLandActionRequest.ActionOneofCase.BuyAttempt or ExecuteForbiddenLandActionRequest.ActionOneofCase.BuyExtremeAttempt or ExecuteForbiddenLandActionRequest.ActionOneofCase.GiveUp => false,
                ExecuteForbiddenLandActionRequest.ActionOneofCase.ResolveBox => request.ResolveBox.Decision is not (ResolveForbiddenLandBox.Types.Decision.Open or ResolveForbiddenLandBox.Types.Decision.Cancel or ResolveForbiddenLandBox.Types.Decision.AbandonOld),
                _ => true
            })
            throw new CommandRejectedException(ResultCode.BadPayload, "Forbidden action requires its exact published source parameters and16-byte operation ID.");
        if (!IsCollectAll(request)) ForbiddenProtocol.RejectCollectAllCarrier(request);
        var expected = request.ActionCase is ExecuteForbiddenLandActionRequest.ActionOneofCase.EnterLayer or ExecuteForbiddenLandActionRequest.ActionOneofCase.StartPatrol || IsCollectAll(request) ? null : ForbiddenProtocol.ExpectedBinding(request);
        var key = $"{accountId}/138/{Convert.ToHexString(request.OpId.Span)}"; var hash = Hash(request.ToByteArray());
        return store.Commit(data =>
        {
            var (account, world, progress) = Read(data, accountId);
            if (data.Operations.TryGetValue(key, out var old))
            {
                ValidateOperationSource(old, 138);
                if (old.RequestSha256 != hash) throw new CommandRejectedException(ResultCode.RequestConflict, "Forbidden operation ID was committed with different parameters.");
                var replay = ExecuteForbiddenLandActionResponse.Parser.ParseFrom(old.Response);
                replay.Replayed = true; replay.State = world.ForbiddenLand.Baseline.Clone();
                rewards.Reconcile(replay.Grant, world);
                var replayed = ForbiddenProtocol.WithWallet(replay, accountId, world);
                return AttachAssistedFriendIfPresent(data, accountId, request, replayed);
            }
            var accepted = clock.GetUtcNow(); ResourceRecovery.Settle(world, accepted);
            var reducer = new ForbiddenService(this, new ReceiptTime(accepted.ToUnixTimeMilliseconds()), draw);
            var identity = IsPaidBoxOpen(request) ? ForbiddenCatalog.BoxRewardIdentity : null;
            var (response, receipt) = reducer.ReduceForbiddenAction(data, account, world, request, expected, DailyTaskService.CurrentCounterVersion(account), identity);
            data.Operations.Add(key, new OperationRecord { RequestSha256 = hash, Response = receipt.Response,
                CommittedAtMs = receipt.AtMs, TaskRuleVersion = TaskCatalog.Version, TaskSourceSha256 = TaskCatalog.ManifestSha256, ReceiptFormat = ForbiddenCatalog.Version, ForbiddenRuleVersion = ForbiddenCatalog.Version,
                ForbiddenSourceSha256 = ForbiddenCatalog.ManifestSha256, ForbiddenReceipt = receipt,
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256 });
            FormationReceiptPolicy.AddCurrent(data, key, data.Operations[key]);
            return AttachAssistedFriendIfPresent(data, accountId, request, response);
        });
    }

    private ExecuteForbiddenLandActionResponse AttachAssistedFriendIfPresent(
        SaveData data, ulong helperAccountId, ExecuteForbiddenLandActionRequest request, ExecuteForbiddenLandActionResponse response)
    {
        if (request.ActionCase != ExecuteForbiddenLandActionRequest.ActionOneofCase.OperatePatrol ||
            request.OperatePatrol.Operation != OperateForbiddenLandPatrol.Types.Operation.AssistFriend)
            return response;
        var target = data.Accounts.SingleOrDefault(row => row.AccountId == request.OperatePatrol.TargetPlayerId);
        if (target?.World is null || target.Forbidden is not { Opened: true } ||
            !ForbiddenFriendService.AreFriends(data, helperAccountId, target.AccountId))
            return response;
        return ForbiddenAssistWire.WithAssistedFriend(response, BuildPatrolFriendSnapshot(data, helperAccountId, target));
    }

    private (ExecuteForbiddenLandActionResponse Response, ForbiddenReceipt Receipt) ReduceForbiddenAction(SaveData data, AccountRecord account, EnterWorldResponse world,
        ExecuteForbiddenLandActionRequest request, ForbiddenBusinessBinding? expected, string taskCounterVersion, string? boxRewardIdentity)
    {
        var accountId = account.AccountId; var progress = account.Forbidden!;
        if (!progress.Opened) Open(progress, world);
        SettleDay(progress, world);
        DailyTaskService.EnsureDayForVersion(account, world, clock.GetUtcNow(), taskCounterVersion);
        Bind(account, world);
        var before = Copy(account); before.World = world.ToByteArray();
        var beforeFriends = System.Text.Json.JsonSerializer.Deserialize<ForbiddenFriendGraph>(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(data.Forbidden!.Friends))!;
        var state = world.ForbiddenLand.Baseline; var acquired = new List<ResourceRewardSummary>(); var random = new List<ForbiddenRandomDraw>(); var affected = new List<ForbiddenAffectedAccount>();
        ForbiddenAssistReceiptRule? assistRule = null;
        switch (request.ActionCase)
        {
            case ExecuteForbiddenLandActionRequest.ActionOneofCase.OperatePatrol when IsCollectAll(request):
                CollectAllPatrol(account, world, ForbiddenProtocol.CollectAllBindings(request), acquired); break;
            case ExecuteForbiddenLandActionRequest.ActionOneofCase.OperatePatrol when request.OperatePatrol.Operation == OperateForbiddenLandPatrol.Types.Operation.AssistFriend:
                assistRule = AssistPatrol(data, account, world, request.OperatePatrol, expected!, acquired, affected); break;
            case ExecuteForbiddenLandActionRequest.ActionOneofCase.OperatePatrol: OperatePatrol(account, world, request.OperatePatrol, expected!, acquired); break;
            case ExecuteForbiddenLandActionRequest.ActionOneofCase.ActivatePrivilege: ActivatePrivilege(account, world, request.ActivatePrivilege, expected!); break;
            case ExecuteForbiddenLandActionRequest.ActionOneofCase.StartPatrol: StartPatrol(account, world, request.StartPatrol); break;
            case ExecuteForbiddenLandActionRequest.ActionOneofCase.EnterLayer: EnterLayer(progress, state, request.EnterLayer.LayerId); break;
            case ExecuteForbiddenLandActionRequest.ActionOneofCase.BuySecret: BuySecret(account, world, request.BuySecret.SecretId, expected!, acquired); break;
            case ExecuteForbiddenLandActionRequest.ActionOneofCase.SelectAttribute: SelectAttribute(account, world, request.SelectAttribute.DefinitionId, expected!); break;
            case ExecuteForbiddenLandActionRequest.ActionOneofCase.BuyAttempt: BuyAttempt(account, world, expected!); break;
            case ExecuteForbiddenLandActionRequest.ActionOneofCase.BuyExtremeAttempt: BuyExtremeAttempt(account, world, expected!); break;
            case ExecuteForbiddenLandActionRequest.ActionOneofCase.GiveUp:
                RequireRun(account, expected!); EndRun(progress, state); break;
            case ExecuteForbiddenLandActionRequest.ActionOneofCase.ResolveBox: ResolveBox(account, world, request.ResolveBox.Decision, expected!, acquired, random, boxRewardIdentity); break;
            default: throw new InvalidDataException("Validated forbidden action lost its execution dispatch.");
        }
        progress.StateVersion = checked(progress.StateVersion + 1);
        var sequence = progress.NextOperationSequence; progress.NextOperationSequence = checked(sequence + 1);
        var grant = rewards.Grant(account, world, clock.GetUtcNow(), acquired);
        Bind(account, world); state = world.ForbiddenLand.Baseline;
        var response = ForbiddenProtocol.WithWallet(new ExecuteForbiddenLandActionResponse { OpId = request.OpId, State = state.Clone(), Grant = grant }, accountId, world);
        account.World = world.ToByteArray();
        var receipt = new ForbiddenReceipt { Command = 138, AccountId = accountId, Sequence = sequence,
            AtMs = clock.GetUtcNow().ToUnixTimeMilliseconds(), Request = request.ToByteArray(), Response = response.ToByteArray(),
            BeforeAccount = before, AfterAccount = Copy(account), FriendsBefore = beforeFriends, RandomDraws = random.ToArray(), AffectedAccounts = affected.ToArray(),
            BoxRewardIdentity = boxRewardIdentity, AssistRule = assistRule };
        return (response, receipt);
    }

    private static bool IsCollectAll(ExecuteForbiddenLandActionRequest request) => request.ActionCase == ExecuteForbiddenLandActionRequest.ActionOneofCase.OperatePatrol && (int)request.OperatePatrol.Operation == 2;
    private static bool IsPaidBoxOpen(ExecuteForbiddenLandActionRequest request) =>
        request.ActionCase == ExecuteForbiddenLandActionRequest.ActionOneofCase.ResolveBox && request.ResolveBox.Decision == ResolveForbiddenLandBox.Types.Decision.Open;

    private void EnterLayer(ForbiddenAccountState progress, ForbiddenLandState state, uint layer)
    {
            if (progress.ActiveRun is not null || state.ActiveLayer != 0)
                throw new CommandRejectedException(ResultCode.RequestConflict, "An actual forbidden layer run is already active.");
            if (layer != 1 && !state.ClaimedLayerRewards.Contains(layer - 1))
                throw new CommandRejectedException(ResultCode.ActivityUnavailable, "The previous source layer has never actually been completed.");
            if (state.FreeAttemptsRemaining == 0)
                throw new CommandRejectedException(ResultCode.ActivityUnavailable, "No actual source layer-entry attempt remains.");
            state.FreeAttemptsRemaining--; progress.RunsConsumedToday = checked(progress.RunsConsumedToday + 1);
            progress.ActiveRun = new ForbiddenRunState { RunId = progress.NextRunId, LayerId = layer,
                StartedAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds(), ClaimedMilestoneIds = [], IssuedBoxIds = [] };
            progress.NextRunId = checked(progress.NextRunId + 1);
            state.ActiveLayer = layer; state.CurrentFloor = catalog.Table("sjzdmonster").Values
                .Where(row => ForbiddenCatalog.U(row, "layerid") == layer).Select(row => ForbiddenCatalog.U(row, "defineid")).Min();
            state.AvailableStars = 0; state.SelectedAttributes.Clear(); state.AttributeChoices.Clear(); state.ActiveSecretId = 0;
    }

    private void BuySecret(AccountRecord account, EnterWorldResponse world, uint definitionId, ForbiddenBusinessBinding expected, List<ResourceRewardSummary> acquired)
    {
        var progress = account.Forbidden!; var shelf = progress.SecretShelf;
        if (shelf is null || shelf.Purchased || progress.ActiveRun?.RunId != shelf.RunId || definitionId != shelf.DefinitionId || world.ForbiddenLand.Baseline.ActiveSecretId != definitionId)
            throw new CommandRejectedException(ResultCode.RequestConflict, "The actual forbidden secret shelf is absent, replaced or already purchased.");
        catalog.ValidateSecretShelf(shelf);
        var row = catalog.Table("sjzdsecret")[definitionId];
        var price = SecretPrice(row, world.Profile.Baseline.VipLevel);
        if (expected != new ForbiddenBusinessBinding(ForbiddenCatalog.ManifestSha256, account.AccountId, shelf.RunId, 0, shelf.ShelfId, 0, 0, 0, 0, price, 0))
            throw new CommandRejectedException(ResultCode.RequestConflict, "The forbidden secret request differs from its actually issued source/run/shelf/price identity.");
        if (world.Profile.Baseline.Role.Level < ForbiddenCatalog.U(row, "level"))
            throw new CommandRejectedException(ResultCode.ActivityUnavailable, "The source secret level requirement is not met.");
        DebitDiamonds(world, price);
        acquired.Add(shelf.Reward.Clone()); progress.SecretShelf = shelf with { Purchased = true }; world.ForbiddenLand.Baseline.ActiveSecretId = 0;
    }

    private void BuyAttempt(AccountRecord account, EnterWorldResponse world, ForbiddenBusinessBinding expected)
    {
        var state = world.ForbiddenLand.Baseline;
        if (expected != new ForbiddenBusinessBinding(ForbiddenCatalog.ManifestSha256, account.AccountId, 0, 0, 0, 0, 0, 0, 0, state.NextAttemptCost, state.BusinessDay))
            throw new CommandRejectedException(ResultCode.RequestConflict, "The layer-entry purchase quote has another source, day, price or account.");
        if (state.PurchasedAttempts >= state.MaximumPurchasedAttempts)
            throw new CommandRejectedException(ResultCode.ShopPurchaseLimit, "The actual source VIP layer-entry purchase limit is reached.");
        DebitDiamonds(world, state.NextAttemptCost);
        state.PurchasedAttempts = checked(state.PurchasedAttempts + 1); state.FreeAttemptsRemaining = checked(state.FreeAttemptsRemaining + 1);
        state.NextAttemptCost = checked(100u * (state.PurchasedAttempts + 1));
    }

    private static void BuyExtremeAttempt(AccountRecord account, EnterWorldResponse world, ForbiddenBusinessBinding expected)
    {
        var state = world.ForbiddenLand.Baseline.Extreme;
        if (expected != ExtremeBinding(account.AccountId, state))
            throw new CommandRejectedException(ResultCode.RequestConflict, "The extreme attempt quote has another account/source/day/actual price.");
        if (state.ChallengesBought >= state.MaximumPurchases)
            throw new CommandRejectedException(ResultCode.ShopPurchaseLimit, "The actual source VIP extreme purchase quota is exhausted.");
        DebitDiamonds(world, checked(30uL + 10uL * state.ChallengesBought));
        state.ChallengesBought = checked(state.ChallengesBought + 1); state.MaximumChallenges = checked(3u + state.ChallengesBought);
    }

    private void ResolveBox(AccountRecord account, EnterWorldResponse world, ResolveForbiddenLandBox.Types.Decision decision,
        ForbiddenBusinessBinding expected, List<ResourceRewardSummary> acquired, List<ForbiddenRandomDraw> random, string? boxRewardIdentity)
    {
        var progress = account.Forbidden!; var state = world.ForbiddenLand.Baseline; var box = progress.PendingBoxes.FirstOrDefault();
        var opening = decision == ResolveForbiddenLandBox.Types.Decision.Open;
        if (box is null || expected != new ForbiddenBusinessBinding(ForbiddenCatalog.ManifestSha256, account.AccountId,
                box.RunId, 0, 0, 0, box.BoxId, 0, 0, opening ? BoxPrices[box.OpenCount] : 0, box.OpenCount))
            throw new CommandRejectedException(ResultCode.RequestConflict, "The FIFO forbidden box quote has another source/run/box/open-count/price identity.");
        if (opening)
        {
            DebitDiamonds(world, BoxPrices[box.OpenCount]);
            var rows = ForbiddenCatalog.Ordered(catalog.Table("sjzdBoxAward")[box.BoxId].GetProperty("awardlist").GetProperty((box.OpenCount + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))).ToArray();
            acquired.AddRange(rows.Where(row => !row.TryGetProperty("weigth", out _)).Select(row => ForbiddenCatalog.PaidBoxReward(row, boxRewardIdentity)));
            var weighted = rows.Where(row => row.TryGetProperty("weigth", out _)).ToArray();
            var sum = checked(weighted.Sum(row => (int)ForbiddenCatalog.U(row, "weigth")));
            if (weighted.Length == 0 || weighted.Any(row => ForbiddenCatalog.U(row, "weigth") == 0))
                throw new InvalidDataException("Forbidden source box contains an empty or non-positive complete weight pool.");
            var value = Sample(random, "box-tier:" + (box.OpenCount + 1), box.BoxId, sum); var cursor = 0;
            var selected = weighted.Single(row => { var start = cursor; cursor = checked(cursor + (int)ForbiddenCatalog.U(row, "weigth")); return value >= start && value < cursor; });
            acquired.Add(ForbiddenCatalog.PaidBoxReward(selected, boxRewardIdentity));
            box = box with { OpenCount = checked(box.OpenCount + 1) };
            if (box.OpenCount < 5) progress.PendingBoxes[0] = box;
        }
        if (!opening || box.OpenCount == 5)
        {
            progress.PendingBoxes.RemoveAt(0);
            if (!state.ClaimedBoxIds.Contains(box.BoxId)) state.ClaimedBoxIds.Add(box.BoxId);
        }
        ProjectPendingBox(account, state);
    }

    private void SelectAttribute(AccountRecord account, EnterWorldResponse world, uint definitionId, ForbiddenBusinessBinding expected)
    {
        var progress = account.Forbidden!; var state = world.ForbiddenLand.Baseline;
        if (progress.ActiveRun is not { } run || progress.AttributeBundleId == 0 || progress.AttributeBundleFloor == 0 ||
            !state.AttributeChoices.Contains(definitionId) || expected != new ForbiddenBusinessBinding(ForbiddenCatalog.ManifestSha256,
                account.AccountId, run.RunId, progress.AttributeBundleId, 0, 0, 0, 0, 0, 0, 0))
            throw new CommandRejectedException(ResultCode.RequestConflict, "The source attribute card/bundle was consumed, replaced or belongs to another actual run.");
        var cost = ForbiddenCatalog.U(catalog.Table("sjzdprop")[definitionId], "id");
        if (state.AvailableStars < cost) throw new CommandRejectedException(ResultCode.ShopCurrencyNotEnough, "The actual run lacks the source1/2/3 temporary stars.");
        state.AvailableStars -= cost;
        state.SelectedAttributes.Add(new ForbiddenLandAttributePick { LayerId = run.LayerId, FloorId = progress.AttributeBundleFloor, DefinitionId = definitionId });
        state.AttributeChoices.Remove(definitionId);
        if (state.AttributeChoices.Count == 0) { progress.AttributeBundleId = 0; progress.AttributeBundleFloor = 0; }
    }

    private static void RequireRun(AccountRecord account, ForbiddenBusinessBinding expected)
    {
        var run = account.Forbidden!.ActiveRun;
        if (run is null || expected != new ForbiddenBusinessBinding(ForbiddenCatalog.ManifestSha256, account.AccountId, run.RunId, 0, 0, 0, 0, 0, 0, 0, 0))
            throw new CommandRejectedException(ResultCode.RequestConflict, "The request no longer identifies the actual active forbidden run.");
    }

    private static ulong SecretPrice(JsonElement row, uint vip) => vip switch
    { >= 12 => row.GetProperty("priceofflist").GetProperty("3").GetUInt64(), >= 8 => row.GetProperty("priceofflist").GetProperty("2").GetUInt64(),
        >= 5 => row.GetProperty("priceofflist").GetProperty("1").GetUInt64(), _ => row.GetProperty("price").GetUInt64() };
    private static void DebitDiamonds(EnterWorldResponse world, ulong amount)
    {
        var balance = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3);
        if (balance.Balance < amount) throw new CommandRejectedException(ResultCode.ShopCurrencyNotEnough, "The actual quoted forbidden diamond balance is insufficient.");
        balance.Balance -= amount;
    }

    private static AccountRecord Copy(AccountRecord value) => JsonSerializer.Deserialize<AccountRecord>(JsonSerializer.SerializeToUtf8Bytes(value))!;
    private static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value));
}
