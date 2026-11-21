using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.Battle.V1;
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
                var expectedWorld = DLHH.Protocol.World.V1.EnterWorldResponse.Parser.ParseFrom(affected.Before.World);
                var afterWorld = DLHH.Protocol.World.V1.EnterWorldResponse.Parser.ParseFrom(affected.After.World);
                ResourceRecovery.Settle(expectedWorld, DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs));
                expectedWorld.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 8).Balance =
                    checked(expectedWorld.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 8).Balance + 2);
                ResourceRecovery.AfterMutation(expectedWorld);
                expectedWorld.ForbiddenLand = afterWorld.ForbiddenLand.Clone();
                if (!expectedWorld.Equals(afterWorld) || !affected.Before.PartnerState!.AsSpan().SequenceEqual(affected.After.PartnerState))
                    throw new InvalidDataException("Patrol assistance changed foreign domains or did not grant the actual owner exactly2energy with full authoritative anchors.");
                var beforeJob = PatrolLand(affected.Before.Forbidden!, request.OperatePatrol.LandId).Job;
                var afterJob = PatrolLand(affected.After.Forbidden!, request.OperatePatrol.LandId).Job;
                if (beforeJob is not { Phase: ForbiddenPatrolPhase.Running, Treasure.Consumed: false } || afterJob is null || beforeJob.JobId != afterJob.JobId ||
                    afterJob.Treasure != beforeJob.Treasure with { Consumed = true } || !beforeJob.PendingRewards.SequenceEqual(afterJob.PendingRewards) ||
                    afterJob.Events.Count != beforeJob.Events.Count + 1 || afterJob.Events[^1].EventId != 2 || afterJob.Events[^1].Quantity != 2)
                    throw new InvalidDataException("Patrol assist token/event/pending-reward transition is not the exact single first helper result.");
            }
            else if (r.AffectedAccounts is { Length: > 0 }) throw new InvalidDataException("A non-assist forbidden request contains foreign-account changes.");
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

    private static void ValidateReceiptSequences(SaveData data)
    {
        foreach (var account in data.Accounts.Where(row => row.Forbidden is { Opened: true }))
        {
            var receipts = new List<(string Key, OperationRecord Operation, ulong Sequence, AccountRecord Before, AccountRecord After)>();
            foreach (var (key, operation) in data.Operations)
            {
                if (operation.ForbiddenReceipt is { } request)
                {
                    if (request.AccountId == account.AccountId) receipts.Add((key, operation, request.Sequence, request.BeforeAccount, request.AfterAccount));
                    foreach (var affected in request.AffectedAccounts ?? [])
                        if (affected.Before.AccountId == account.AccountId) receipts.Add((key, operation, affected.Sequence, affected.Before, affected.After));
                }
                if (operation.ForbiddenPatrolEvent is { } system && system.Identity.AccountId == account.AccountId)
                    receipts.Add((key, operation, system.Sequence, system.BeforeAccount, system.AfterAccount));
            }
            ulong sequence = 1; AccountRecord? latest = null;
            foreach (var receipt in receipts.OrderBy(row => row.Sequence))
            {
                var operation = receipt.Operation;
                if (operation.ForbiddenPatrolEvent is { } system)
                {
                    ValidateOperationSource(operation, 0);
                    if (receipt.Key != PatrolEventOperationKey(system.Identity)) throw new InvalidDataException("Patrol automatic event was moved to another deterministic key.");
                }
                else
                {
                    var r = operation.ForbiddenReceipt!; ValidateOperationSource(operation, r.Command);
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
                if (latest is not null && (!SamePatrol(latest.Forbidden!, receipt.Before.Forbidden!) || !SameProgress(latest, receipt.Before)))
                    throw new InvalidDataException("Forbidden patrol/privilege state changed between real adjacent canonical receipts.");
                latest = receipt.After;
            }
            if (account.Forbidden!.NextOperationSequence != sequence || latest is not null &&
                (account.Forbidden.NextRunId != latest.Forbidden!.NextRunId || !SamePatrol(account.Forbidden, latest.Forbidden) || !SameProgress(account, latest)))
                throw new InvalidDataException("Current forbidden cursors/occupation/actualtime/privileges differ from complete canonical history.");
        }
    }
    private static bool SamePatrol(ForbiddenAccountState first, ForbiddenAccountState second) =>
        first.LastShopOperationSequence == second.LastShopOperationSequence && first.ShopOpenedAtMs == second.ShopOpenedAtMs && first.InitialShop.SequenceEqual(second.InitialShop) &&
        first.NextJobId == second.NextJobId && first.WorkedMilliseconds == second.WorkedMilliseconds &&
        System.Text.Json.JsonSerializer.Serialize(first.PatrolLands) == System.Text.Json.JsonSerializer.Serialize(second.PatrolLands) &&
        first.PatrolDayTimes.SequenceEqual(second.PatrolDayTimes) && first.PrivilegePeriods.SequenceEqual(second.PrivilegePeriods);
    private static bool SameProgress(AccountRecord first, AccountRecord second)
    {
        static byte[] State(AccountRecord account)
        {
            var progress = account.Forbidden!; var state = DLHH.Protocol.World.V1.EnterWorldResponse.Parser.ParseFrom(account.World).ForbiddenLand.Baseline;
            return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { progress.NextRunId, progress.NextAttributeBundleId, progress.NextSecretShelfId,
                progress.HighestAchievementSequence, progress.AttributeBundleId, progress.AttributeBundleFloor, progress.PendingBoxes, progress.SecretShelf, progress.ActiveRun,
                state.ActiveLayer, state.CurrentFloor, state.TotalStars, state.HighestFloor, state.AvailableStars, state.Progress,
                state.ClaimedLayerRewards, state.SelectedAttributes, state.AttributeChoices, state.ActiveSecretId, state.PendingBox,
                FirstWinBits = state.Extreme.FirstWinBits.ToByteArray() });
        }
        return State(first).AsSpan().SequenceEqual(State(second));
    }
}
