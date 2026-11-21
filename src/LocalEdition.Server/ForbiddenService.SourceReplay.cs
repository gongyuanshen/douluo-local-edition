using System.Text.Json;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ForbiddenService
{
    private ForbiddenService(ForbiddenService actual, TimeProvider clock, Func<int, int> draw)
    {
        store = actual.store; this.clock = clock; this.draw = draw; catalog = actual.catalog; rewards = actual.rewards;
        dungeon = actual.dungeon; growth = actual.growth; catalogRoot = actual.catalogRoot;
        forbiddenShop = actual.forbiddenShop;
    }
    private sealed class ReceiptTime(long milliseconds) : TimeProvider
    { public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(milliseconds); }

    // Re-executes the actual source event reducer with the exact frozen before
    // account and RNG. It never opens a reconstructed save or fabricates an
    // authority from receipt/header metadata, and it never calls Commit.
    public void ValidateSourceReceipts(SaveData data)
    {
        FormationReceiptPolicy.Validate(data);
        ValidateShape(data);
        ValidateShopSourceReceipts(data);
        foreach (var operation in data.Operations.Values.Where(row => row.PrivilegeSweepAudit is not null))
            dungeon.Value.ValidatePrivilegeSweepSource(data, operation);
        if (data.Accounts.Any(row => row.Forbidden?.SavedNormalPrivilegeSweepPlan is not null))
            dungeon.Value.ValidateSavedPrivilegePlans(data);
        var equipmentHistory=new EquipmentService.PaidHistoryScope(data,growth.Equipment);
        foreach (var operation in data.Operations.Values.Where(row => row.ForbiddenReceipt?.Command == 139))
            ValidateBattleSource(data, operation,equipmentHistory);
        foreach (var operation in data.Operations.Values.Where(row => row.ForbiddenReceipt?.Command == 138 && row.ForbiddenSweepPlan is null))
            ValidateActionSource(data, operation);
        ValidateSweepSourceReceipts(data);
        (long At, uint Land, ulong Account)? previous = null;
        foreach (var operation in data.Operations.Values.Where(row => row.ForbiddenPatrolEvent is not null))
        {
            var r = operation.ForbiddenPatrolEvent!; ValidatePatrolEventSource(operation, 0);
            var id = r.Identity; var key = (id.ScheduledAtMs, id.LandId, id.AccountId);
            if (previous is { } old && key.CompareTo(old) < 0)
                throw new InvalidDataException("Patrol automatic events are out of their actual timestamp/land/account source order.");
            previous = key;
            ValidatePatrolEventReplay(data, operation);
        }
    }

    private void ValidatePatrolEventReplay(SaveData data, OperationRecord operation)
    {
        var r = operation.ForbiddenPatrolEvent!; ValidatePatrolEventSource(operation, 0); var id = r.Identity;
        var position = 0;
        var replay = new ForbiddenService(this, new ReceiptTime(r.CommittedAtMs), maximum =>
        {
            if (position >= r.RandomDraws.Length || r.RandomDraws[position].UpperBound != maximum)
                throw new InvalidDataException("Patrol source replay has missing or altered RNG bounds.");
            return r.RandomDraws[position++].Value;
        });
        var detached = new SaveData { SchemaVersion = data.SchemaVersion, NextAccountId = data.NextAccountId,
            TicketSigningKey = data.TicketSigningKey, Accounts = [Copy(r.BeforeAccount)], Operations = [],
            Forbidden = data.Forbidden, ResourceRulesVersion = data.ResourceRulesVersion, RecoveryRulesVersion = data.RecoveryRulesVersion,
            FormationReceiptAuthority = data.FormationReceiptAuthority };
        var due = new DuePatrolEvent(id.AccountId, id.LandId, id.JobId, id.EventSequence, id.Kind, id.ScheduledAtMs);
        if (replay.NextPatrolEvent(detached, id.ScheduledAtMs) != due)
            throw new InvalidDataException("Patrol frozen event identity differs from its real source interval/completion schedule.");
        replay.MaterializePatrolEvent(detached, due, DailyTaskService.ReplayCounterVersion(r.AfterAccount.DailyTasks));
        var reproduced = detached.Operations[PatrolEventOperationKey(id)].ForbiddenPatrolEvent!;
        if (position != r.RandomDraws.Length || !r.RandomDraws.SequenceEqual(reproduced.RandomDraws) ||
            !JsonSerializer.SerializeToUtf8Bytes(r.AfterAccount).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(reproduced.AfterAccount)) ||
            !r.Response.AsSpan().SequenceEqual(reproduced.Response))
            throw new InvalidDataException("Patrol source re-execution differs in real rewards, actual time, token, occupation, counters or authoritative after-account.");
    }

    private void ValidateBattleSource(SaveData data, OperationRecord operation,EquipmentService.PaidHistoryScope? equipmentHistory=null)
    {
        ValidateOperationSource(operation, 139); var receipt = operation.ForbiddenReceipt!; var evidence = receipt.Battle!;
        if (receipt.RankSequenceBefore is null or 0 || receipt.RankSequenceAfter is null or 0)
            throw new InvalidDataException("Forbidden battle lacks its actual global ranking sequence boundary; unpublished earlier candidates are not silently upgraded.");
        var draws = new Queue<(int Bound, int Value)>(evidence.RandomDraws.Select(row => (row.UpperBound, row.Value)).Concat(evidence.RewardDraws.Select(row => (row.UpperBound, row.Value))));
        var replay = new ForbiddenService(this, new ReceiptTime(receipt.AtMs), maximum =>
        { if (!draws.TryDequeue(out var next) || next.Bound != maximum) throw new InvalidDataException("Forbidden battle source replay RNG interval or complete sequence differs."); return next.Value; });
        var account = Copy(receipt.BeforeAccount); var world = DLHH.Protocol.World.V1.EnterWorldResponse.Parser.ParseFrom(account.World);
        var request = DLHH.Protocol.ForbiddenLand.V1.StartForbiddenLandBattleRequest.Parser.ParseFrom(receipt.Request);
        var key = $"{receipt.AccountId}/139/{Convert.ToHexString(request.OpId.Span)}";
        var historyKeys = SoulCoreBattleRoleInputs.HistorySelection.BeforeCompleteSnapshot(data, account, key, operation,equipmentHistory);
        var detached = new SaveData { SchemaVersion = data.SchemaVersion, NextAccountId = data.NextAccountId, TicketSigningKey = data.TicketSigningKey,
            Accounts = [account], Operations = [], Forbidden = NewWorld(), FormationReceiptAuthority = data.FormationReceiptAuthority };
        detached.Forbidden.NextRankSequence = receipt.RankSequenceBefore.Value;
        var result = replay.ReduceForbiddenBattle(detached, account, world, request, ForbiddenProtocol.ExpectedBinding(request), data, historyKeys);
        if (draws.Count != 0 || !result.Response.ToByteArray().AsSpan().SequenceEqual(receipt.Response) ||
            !JsonSerializer.SerializeToUtf8Bytes(result.Receipt).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(receipt)))
            throw new InvalidDataException("Forbidden battle source re-execution differs in full current/frozen player inputs, complete source enemies/skills, script, condition, rewards, ranking, counters or exact after-account.");
    }

    private void ValidateActionSource(SaveData data, OperationRecord operation)
    {
        ValidateOperationSource(operation, 138); var receipt = operation.ForbiddenReceipt!;
        if (receipt.FriendsBefore is null)
            throw new InvalidDataException("Forbidden action lacks its actual frozen friendship qualification graph; unpublished earlier candidates are not silently upgraded.");
        var draws = new Queue<ForbiddenRandomDraw>(receipt.RandomDraws);
        var replay = new ForbiddenService(this, new ReceiptTime(receipt.AtMs), maximum =>
        { if (!draws.TryDequeue(out var next) || next.UpperBound != maximum) throw new InvalidDataException("Forbidden action source replay RNG intervals differ."); return next.Value; });
        var account = Copy(receipt.BeforeAccount); var world = DLHH.Protocol.World.V1.EnterWorldResponse.Parser.ParseFrom(account.World);
        var request = DLHH.Protocol.ForbiddenLand.V1.ExecuteForbiddenLandActionRequest.Parser.ParseFrom(receipt.Request);
        var detached = new SaveData { SchemaVersion = data.SchemaVersion, NextAccountId = data.NextAccountId, TicketSigningKey = data.TicketSigningKey,
            Accounts = [account, ..(receipt.AffectedAccounts ?? []).Select(row => Copy(row.Before))], Operations = [], Forbidden = NewWorld(), FormationReceiptAuthority = data.FormationReceiptAuthority };
        detached.Forbidden.Friends = JsonSerializer.Deserialize<ForbiddenFriendGraph>(JsonSerializer.SerializeToUtf8Bytes(receipt.FriendsBefore))!;
        var expected = request.ActionCase is DLHH.Protocol.ForbiddenLand.V1.ExecuteForbiddenLandActionRequest.ActionOneofCase.EnterLayer or
            DLHH.Protocol.ForbiddenLand.V1.ExecuteForbiddenLandActionRequest.ActionOneofCase.StartPatrol || IsCollectAll(request) ? null : ForbiddenProtocol.ExpectedBinding(request);
        var result = replay.ReduceForbiddenAction(detached, account, world, request, expected,
            DailyTaskService.ReplayCounterVersion(receipt.AfterAccount.DailyTasks), receipt.BoxRewardIdentity);
        if (draws.Count != 0 || !result.Response.ToByteArray().AsSpan().SequenceEqual(receipt.Response) ||
            !JsonSerializer.SerializeToUtf8Bytes(result.Receipt).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(receipt)))
            throw new InvalidDataException("Forbidden action source re-execution differs in actual costs, source grants, instances, full wallet/time, real job/occupation, friendship qualification, counters or exact own/affected after-accounts.");
    }
}
