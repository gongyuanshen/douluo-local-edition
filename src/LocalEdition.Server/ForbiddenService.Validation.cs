using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ForbiddenService
{
    public static void ValidateOperationSource(OperationRecord operation, ushort command)
    {
        if (operation.ForbiddenSweepPlan is not null || operation.ForbiddenSweepStep is not null || operation.ReceiptFormat is SweepRequestFormat or SweepStepFormat)
        { ValidateSweepOperation(operation, command); return; }
        if (operation.ForbiddenReceipt?.Command == 68)
        {
            ValidateBoxRewardIdentity(operation.ForbiddenReceipt, false);
            ValidateShopReceipt(operation, command);
            return;
        }
        if (operation.ForbiddenPatrolEvent is not null)
        { ValidatePatrolEventSource(operation, command); return; }
        if (operation.ForbiddenFriendReceipt is not null)
        { ForbiddenFriendService.ValidateOperationSource(operation, command); return; }
        if (command is not (138 or 139))
        {
            if (operation.ForbiddenReceipt is not null || operation.ForbiddenRuleVersion is not null || operation.ForbiddenSourceSha256 is not null)
                throw new InvalidDataException("Forbidden provenance is attached to another command.");
            return;
        }
        var r = operation.ForbiddenReceipt;
        if (r is null || operation.ReceiptFormat != ForbiddenCatalog.Version || operation.ForbiddenRuleVersion != ForbiddenCatalog.Version ||
            operation.ForbiddenSourceSha256 != ForbiddenCatalog.ManifestSha256 || r.Command != command || r.Sequence == 0 || r.AccountId == 0 ||
            r.AtMs != operation.CommittedAtMs || r.BeforeAccount.AccountId != r.AccountId || r.AfterAccount.AccountId != r.AccountId ||
            r.BeforeAccount.Forbidden is null || r.AfterAccount.Forbidden is null || r.RandomDraws is null ||
            r.BeforeAccount.Forbidden.NextOperationSequence != r.Sequence || r.AfterAccount.Forbidden.NextOperationSequence != checked(r.Sequence + 1) ||
            Hash(r.Request) != operation.RequestSha256 || !r.Response.AsSpan().SequenceEqual(operation.Response) ||
            operation.ResourceRuleVersion != BanxiaResourceCatalog.Version || operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
            throw new InvalidDataException("Forbidden receipt lacks exact source/account/request/response and continuous before/after sequence closure.");
        if (command == 138)
        {
            var request = ExecuteForbiddenLandActionRequest.Parser.ParseFrom(r.Request);
            ValidateBoxRewardIdentity(r, IsPaidBoxOpen(request));
            var response = ExecuteForbiddenLandActionResponse.Parser.ParseFrom(r.Response);
            if (request.OpId.Length != 16 || response.OpId != request.OpId || response.Replayed || response.State is null || response.Grant is null ||
                !response.State.Equals(DLHH.Protocol.World.V1.EnterWorldResponse.Parser.ParseFrom(r.AfterAccount.World).ForbiddenLand.Baseline))
                throw new InvalidDataException("Forbidden action receipt has malformed echo, original response or authoritative after-state.");
            ValidateWallet(response, r);
            var assist = request.ActionCase == ExecuteForbiddenLandActionRequest.ActionOneofCase.OperatePatrol &&
                request.OperatePatrol.Operation == OperateForbiddenLandPatrol.Types.Operation.AssistFriend;
            if (assist)
            {
                if (r.AffectedAccounts is not { Length: 1 } || r.AffectedAccounts[0] is not { } affected ||
                    affected.Before.AccountId != request.OperatePatrol.TargetPlayerId || affected.After.AccountId != affected.Before.AccountId || affected.Before.AccountId == r.AccountId ||
                    affected.Sequence == 0 || affected.Before.Forbidden?.NextOperationSequence != affected.Sequence ||
                    affected.After.Forbidden?.NextOperationSequence != checked(affected.Sequence + 1))
                    throw new InvalidDataException("Actual patrol assist lost its single atomic foreign account before/after sequence.");
                var expectedConfig = r.AssistRule is { } savedRule
                    ? ForbiddenAssistConfig.FromReceiptRule(savedRule)
                    : ForbiddenAssistConfig.LegacyDefault;
                var expectedWorld = DLHH.Protocol.World.V1.EnterWorldResponse.Parser.ParseFrom(affected.Before.World);
                var afterWorld = DLHH.Protocol.World.V1.EnterWorldResponse.Parser.ParseFrom(affected.After.World);
                ResourceRecovery.Settle(expectedWorld, DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs));
                ApplyExpectedAssistOwnerReward(expectedWorld, expectedConfig.OwnerReward);
                ResourceRecovery.AfterMutation(expectedWorld);
                expectedWorld.ForbiddenLand = afterWorld.ForbiddenLand.Clone();
                if (!expectedWorld.Equals(afterWorld) || !affected.Before.PartnerState!.AsSpan().SequenceEqual(affected.After.PartnerState))
                    throw new InvalidDataException("Patrol assistance changed foreign domains or did not grant the configured owner reward with full authoritative anchors.");
                var beforeJob = PatrolLand(affected.Before.Forbidden!, request.OperatePatrol.LandId).Job;
                var afterJob = PatrolLand(affected.After.Forbidden!, request.OperatePatrol.LandId).Job;
                if (beforeJob is not { Phase: ForbiddenPatrolPhase.Running, Treasure.Consumed: false } || afterJob is null || beforeJob.JobId != afterJob.JobId ||
                    afterJob.Treasure != beforeJob.Treasure with { Consumed = true } || !beforeJob.PendingRewards.SequenceEqual(afterJob.PendingRewards) ||
                    afterJob.Events.Count != beforeJob.Events.Count + 1 ||
                    afterJob.Events[^1].EventId != expectedConfig.AssistEventId ||
                    afterJob.Events[^1].RewardType != expectedConfig.OwnerReward.RewardType ||
                    afterJob.Events[^1].Quantity != expectedConfig.OwnerReward.Quantity)
                    throw new InvalidDataException("Patrol assist token/event/pending-reward transition is not the exact single first helper result.");
                if (response.Grant.Rewards.Count != 1 ||
                    response.Grant.Rewards[0].RewardType != expectedConfig.HelperReward.RewardType ||
                    response.Grant.Rewards[0].DefinitionId != expectedConfig.HelperReward.DefinitionId ||
                    response.Grant.Rewards[0].Quantity != expectedConfig.HelperReward.Quantity)
                    throw new InvalidDataException("Patrol assist helper reward does not match the configured assist rule.");
            }
            else if (r.AffectedAccounts is { Length: > 0 } || r.AssistRule is not null) throw new InvalidDataException("A non-assist forbidden request contains foreign-account or assist-rule changes.");
        }
        else
        {
            ValidateBoxRewardIdentity(r, false);
            var request = StartForbiddenLandBattleRequest.Parser.ParseFrom(r.Request); var response = BattleResult.Parser.ParseFrom(r.Response);
            var commit = ForbiddenLandBattleCommit.Parser.ParseFrom(response.StateOps); var battle = r.Battle;
            if (request.OpId.Length != 16 || battle is null || battle.Actors is null || battle.RandomDraws is null || battle.RewardDraws is null ||
                battle.BattleId != response.BattleId || response.Compression != BattleScriptCompression.Gzip ||
                battle.FrozenScript.Length != response.FrozenScriptUncompressedSize ||
                !System.Security.Cryptography.SHA256.HashData(battle.FrozenScript).AsSpan().SequenceEqual(response.FrozenScriptSha256.Span) ||
                commit.State is null || commit.Grant is null || commit.Replayed || commit.Victory != battle.Condition.Qualified ||
                !commit.State.Equals(DLHH.Protocol.World.V1.EnterWorldResponse.Parser.ParseFrom(r.AfterAccount.World).ForbiddenLand.Baseline))
                throw new InvalidDataException("Forbidden battle receipt has malformed actual actors/source/RNG/script/condition/after-state.");
            ValidateWallet(commit, r);
        }
    }

    private static void ValidateBoxRewardIdentity(ForbiddenReceipt receipt, bool paidBox)
    {
        if (receipt.BoxRewardIdentity is not null && (!paidBox || receipt.BoxRewardIdentity != ForbiddenCatalog.BoxRewardIdentity))
            throw new InvalidDataException("Forbidden box reward identity is unknown or belongs to a different action.");
    }

    private static void ValidateWallet(IMessage response, ForbiddenReceipt receipt)
    {
        var projection = ForbiddenProtocol.WalletProjection(response);
        var after = DLHH.Protocol.World.V1.EnterWorldResponse.Parser.ParseFrom(receipt.AfterAccount.World);
        var grant = response switch { ExecuteForbiddenLandActionResponse action => action.Grant, ForbiddenLandBattleCommit battle => battle.Grant,
            _ => throw new InvalidDataException("Unknown forbidden wallet-bearing source response.") };
        if (projection.AccountId != receipt.AccountId || projection.ServerTimeMs != after.Ready.ServerTimeMs || !projection.Wallet.Equals(after.Wallet.Baseline) ||
            grant.CurrencyBalances.Count != projection.Wallet.Currencies.Count || grant.CurrencyBalances.Select(row => row.CurrencyId).Distinct().Count() != grant.CurrencyBalances.Count ||
            grant.CurrencyBalances.Any(row => !projection.Wallet.Currencies.Any(value => value.CurrencyId == row.CurrencyId && value.Balance == row.Balance)))
            throw new InvalidDataException("Forbidden source grant/complete wallet/anchors/time differ from the authoritative actual after-world.");
    }

    private sealed record ReceiptSequenceRow(string Key, OperationRecord Operation, ulong Sequence, AccountRecord Before, AccountRecord After);

    private static void ValidateReceiptSequences(SaveData data)
    {
        var owners = data.Accounts.Where(row => row.Forbidden is { Opened: true }).ToArray();
        var index = IndexReceiptSequences(data, owners.Select(row => row.AccountId));
        foreach (var account in owners)
            ValidateReceiptSequence(account, index[account.AccountId]);
    }

    private static Dictionary<ulong, List<ReceiptSequenceRow>> IndexReceiptSequences(SaveData data, IEnumerable<ulong> owners)
    {
        var index = new Dictionary<ulong, List<ReceiptSequenceRow>>();
        foreach (var owner in owners)
            if (!index.ContainsKey(owner)) index.Add(owner, []);
        if (index.Count == 0) return index;
        foreach (var (key, operation) in data.Operations)
        {
            if (operation.ForbiddenReceipt is { } request)
            {
                if (index.TryGetValue(request.AccountId, out var owned))
                    owned.Add(new(key, operation, request.Sequence, request.BeforeAccount, request.AfterAccount));
                foreach (var affected in request.AffectedAccounts ?? [])
                    if (index.TryGetValue(affected.Before.AccountId, out var secondary))
                        secondary.Add(new(key, operation, affected.Sequence, affected.Before, affected.After));
            }
            if (operation.ForbiddenPatrolEvent is { } system && index.TryGetValue(system.Identity.AccountId, out var patrol))
                patrol.Add(new(key, operation, system.Sequence, system.BeforeAccount, system.AfterAccount));
            if (operation.VoucherCommerce is { ProductId: VoucherCommerceService.SweepProductId, AfterPrivilege: { } after } commerce &&
                index.TryGetValue(commerce.Before.AccountId, out var trade))
                trade.Add(new(key, operation, commerce.Before.Forbidden!.NextOperationSequence, commerce.Before, after));
        }
        return index;
    }

    internal static void ValidatePrivilegeChanges(SaveData prior, SaveData pending)
    {
        if (prior.Forbidden is null && pending.Forbidden is null) return;
        var originals = prior.Accounts.ToDictionary(account => account.AccountId);
        foreach (var account in pending.Accounts)
        {
            originals.TryGetValue(account.AccountId, out var previous);
            var previousPeriods = previous?.Forbidden?.PrivilegePeriods ?? [];
            if (account.Forbidden is not { Opened: true } progress)
            {
                if (previousPeriods.Count != 0)
                    throw new InvalidDataException("Forbidden privilege projection cannot discard a signed period.");
                continue;
            }
            var periodsChanged = !previousPeriods.SequenceEqual(progress.PrivilegePeriods ?? throw new InvalidDataException("Forbidden privilege projection lacks signed periods."));
            if (periodsChanged || !account.World.AsSpan().SequenceEqual(previous?.World))
                ValidatePrivilegeProjection(progress, EnterWorldResponse.Parser.ParseFrom(account.World).ForbiddenLand.Baseline);
            if (periodsChanged) ValidateReceiptSequence(account, IndexReceiptSequences(pending, [account.AccountId])[account.AccountId]);
        }
    }

    private static void ValidateReceiptSequence(AccountRecord account, IReadOnlyList<ReceiptSequenceRow> receipts)
    {
        ulong sequence = 1;
        AccountRecord? latest = null;
        ForbiddenLandState? latestState = null;
        foreach (var receipt in receipts.OrderBy(row => row.Sequence))
        {
            var operation = receipt.Operation;
            bool verifiedShopAfter = false;
            if (operation.ForbiddenPatrolEvent is { } system)
            {
                ValidateOperationSource(operation, 0);
                if (receipt.Key != PatrolEventOperationKey(system.Identity)) throw new InvalidDataException("Patrol automatic event was moved to another deterministic key.");
            }
            else if (operation.VoucherCommerce is not null)
                VoucherCommerceService.ValidateOperation(operation, receipt.Key, VoucherCommerceService.Command);
            else
            {
                var r = operation.ForbiddenReceipt!; ValidateOperationSource(operation, r.Command);
                verifiedShopAfter = r.Command == 68; // ValidateShopReceipt already parsed this exact after-world.
                if (operation.ForbiddenSweepStep is { } sweepStep)
                {
                    if (receipt.Key != SweepStepKey(r.AccountId, sweepStep)) throw new InvalidDataException("Canonical forbidden sweep child was relabeled or moved.");
                }
                else
                {
                    var op = r.Command switch { 138 => ExecuteForbiddenLandActionRequest.Parser.ParseFrom(r.Request).OpId,
                        139 => StartForbiddenLandBattleRequest.Parser.ParseFrom(r.Request).OpId,
                        68 => DLHH.Protocol.Shop.V1.PurchaseShopItemRequest.Parser.ParseFrom(r.Request).OpId,
                        _ => throw new InvalidDataException("Unknown canonical forbidden request command.") };
                    if (receipt.Key != $"{r.AccountId}/{r.Command}/{Convert.ToHexString(op.Span)}") throw new InvalidDataException("Forbidden request receipt was moved to another authenticated owner/key.");
                }
            }
            if (receipt.Sequence != sequence++ || receipt.Before.Forbidden?.NextOperationSequence != receipt.Sequence ||
                receipt.After.Forbidden?.NextOperationSequence != checked(receipt.Sequence + 1))
                throw new InvalidDataException("Forbidden canonical request/system/affected-account sequence is missing or discontinuous.");
            var beforeState = EnterWorldResponse.Parser.ParseFrom(receipt.Before.World).ForbiddenLand.Baseline;
            ValidatePrivilegeProjection(receipt.Before.Forbidden, beforeState);
            var afterState = (verifiedShopAfter
                ? WorldService.ReadSavedWorldDomains(receipt.After.World!, [EnterWorldResponse.ForbiddenLandFieldNumber])
                : EnterWorldResponse.Parser.ParseFrom(receipt.After.World)).ForbiddenLand.Baseline;
            ValidatePrivilegeProjection(receipt.After.Forbidden, afterState);
            if (latest is null && receipt.Before.Forbidden.PrivilegePeriods.Count != 0)
                throw new InvalidDataException("Forbidden privilege projection grants a benefit before its first signed operation.");
            if (latest is not null && (!SamePatrol(latest.Forbidden!, receipt.Before.Forbidden!) ||
                !SameProgress(latest.Forbidden!, latestState!, receipt.Before.Forbidden!, beforeState)))
                throw new InvalidDataException("Forbidden patrol/privilege state changed between real adjacent canonical receipts.");
            latest = receipt.After;
            latestState = afterState;
        }
        if (account.Forbidden!.NextOperationSequence != sequence || latest is not null &&
            (account.Forbidden.NextRunId != latest.Forbidden!.NextRunId || !SamePatrol(account.Forbidden, latest.Forbidden) ||
                !SameProgress(account.Forbidden, EnterWorldResponse.Parser.ParseFrom(account.World).ForbiddenLand.Baseline, latest.Forbidden, latestState!)))
            throw new InvalidDataException("Current forbidden cursors/occupation/actualtime/privileges differ from complete canonical history.");
        if (latest is null && account.Forbidden.PrivilegePeriods.Count != 0)
            throw new InvalidDataException("Current forbidden privilege projection has no signed operation.");
    }

    private static void ValidatePrivilegeProjection(ForbiddenAccountState progress, ForbiddenLandState state)
    {
        if (progress.PrivilegePeriods is null || progress.PrivilegePeriods.Any(period =>
            period.DefinitionId is not (4001 or 4002 or 5001 or 6001) || period.StartsAtMs <= 0 || period.EndsAtMs <= period.StartsAtMs))
            throw new InvalidDataException("Forbidden privilege projection has malformed signed period input.");
        // 138 and 144 keep the last expiry per privilege, including expired rows, in first purchase order.
        var expected = progress.PrivilegePeriods.GroupBy(period => period.DefinitionId).Select(group =>
            new ForbiddenLandPrivilegeActivation { DefinitionId = group.Key, EndsAtMs = checked((ulong)group.Last().EndsAtMs) });
        if (!state.Privileges.SequenceEqual(expected))
            throw new InvalidDataException("Forbidden privilege projection disagrees with its exact signed period history.");
    }
    private static bool SamePatrol(ForbiddenAccountState first, ForbiddenAccountState second) =>
        first.LastShopOperationSequence == second.LastShopOperationSequence && first.ShopOpenedAtMs == second.ShopOpenedAtMs && first.InitialShop.SequenceEqual(second.InitialShop) &&
        first.NextJobId == second.NextJobId && first.WorkedMilliseconds == second.WorkedMilliseconds &&
        System.Text.Json.JsonSerializer.Serialize(first.PatrolLands) == System.Text.Json.JsonSerializer.Serialize(second.PatrolLands) &&
        first.PatrolDayTimes.SequenceEqual(second.PatrolDayTimes) && first.PrivilegePeriods.SequenceEqual(second.PrivilegePeriods);
    private static bool SameProgress(ForbiddenAccountState first, ForbiddenLandState firstState, ForbiddenAccountState second, ForbiddenLandState secondState)
    {
        static byte[] State(ForbiddenAccountState progress, ForbiddenLandState state)
        {
            return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { progress.NextRunId, progress.NextAttributeBundleId, progress.NextSecretShelfId,
                progress.HighestAchievementSequence, progress.AttributeBundleId, progress.AttributeBundleFloor, progress.PendingBoxes, progress.SecretShelf, progress.ActiveRun,
                state.ActiveLayer, state.CurrentFloor, state.TotalStars, state.HighestFloor, state.AvailableStars, state.Progress,
                state.ClaimedLayerRewards, state.SelectedAttributes, state.AttributeChoices, state.ActiveSecretId, state.PendingBox,
                FirstWinBits = state.Extreme.FirstWinBits.ToByteArray() });
        }
        return State(first, firstState).AsSpan().SequenceEqual(State(second, secondState));
    }

    private static void ApplyExpectedAssistOwnerReward(EnterWorldResponse expectedWorld, ForbiddenAssistRewardRule ownerReward)
    {
        if (ownerReward.RewardType == 4)
        {
            var stack = expectedWorld.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == ownerReward.DefinitionId);
            if (stack is null)
            {
                stack = new DLHH.Protocol.Inventory.V1.ItemStack { ItemId = ownerReward.DefinitionId };
                expectedWorld.Inventory.Baseline.Items.Add(stack);
            }
            stack.Quantity = checked(stack.Quantity + ownerReward.Quantity);
            return;
        }
        var currencyId = ownerReward.RewardType switch
        {
            5 => 5u,
            8 => 8u,
            52 => 2u,
            95 => 3u,
            _ => throw new InvalidDataException($"Unsupported assist owner reward type {ownerReward.RewardType}.")
        };
        var currency = expectedWorld.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == currencyId);
        if (currency is null)
        {
            currency = new DLHH.Protocol.Wallet.V1.CurrencyBalance { CurrencyId = currencyId };
            expectedWorld.Wallet.Baseline.Currencies.Add(currency);
        }
        currency.Balance = checked(currency.Balance + ownerReward.Quantity);
    }
}
