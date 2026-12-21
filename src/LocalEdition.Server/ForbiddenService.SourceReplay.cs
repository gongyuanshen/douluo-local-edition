using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ForbiddenService
{
    private ForbiddenService(ForbiddenService actual, TimeProvider clock, Func<int, int> draw,
        ForbiddenAssistConfig? assistConfigOverride = null, bool? recordAssistRuleOverride = null)
    {
        store = actual.store; this.clock = clock; this.draw = draw; catalog = actual.catalog; rewards = actual.rewards;
        dungeon = actual.dungeon; growth = actual.growth; catalogRoot = actual.catalogRoot;
        forbiddenShop = actual.forbiddenShop;
        assistConfig = assistConfigOverride ?? actual.assistConfig;
        recordAssistRule = recordAssistRuleOverride ?? actual.recordAssistRule;
    }
    private sealed class ReceiptTime(long milliseconds) : TimeProvider
    { public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(milliseconds); }

    // Re-executes the actual source event reducer with the exact frozen before
    // account and RNG. It never opens a reconstructed save or fabricates an
    // authority from receipt/header metadata, and it never calls Commit.
    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        FormationReceiptPolicy.Validate(data, startupAudit);
        ReplaySources(data, usePreviousProofs: startupAudit is null, startupAudit);
    }

    internal void ValidateCurrentSourceReceipts(SaveData data)
    {
        FormationReceiptPolicy.RequireCurrent(data);
        ReplaySources(data, usePreviousProofs: true);
    }

    // The exact loaded source/cascade belongs to this service instance, never to its path.
    private readonly ConditionalWeakTable<FormationReceiptAuthority, ConcurrentDictionary<string, FrozenProof>> frozenProofs = new();
    private readonly record struct FrozenInputs(string? SignedPrefix = null, string? PhysicalPrefix = null, string? Context = null);
    private readonly record struct FrozenProof(int Schema, ulong NextAccount, string TicketSha,
        string Key, string ReceiptHash, FrozenInputs Inputs);

    // The business draft already passed Formation validation before this scope is opened. Only its exact
    // signed bytes can reuse a proof; raw/unregistered history and different scope inputs still replay.
    private sealed class FrozenSourceScope
    {
        private readonly SaveData data;
        private readonly string ticketSha;
        private readonly Dictionary<string, LegacyFormationReceipt> signed;
        private readonly ConcurrentDictionary<string, FrozenProof> accepted;
        private readonly bool usePreviousProofs;
        private readonly Lazy<Dictionary<string, string>> signedBoundaries;
        private readonly Lazy<Dictionary<string, string>> physicalBattleBoundaries;
        private readonly Lazy<string> privilegeContext;
        private readonly Lazy<ILookup<ulong, AccountRecord>> currentOwners;
        private readonly string patrolContext;

        internal FrozenSourceScope(SaveData data, ConcurrentDictionary<string, FrozenProof> accepted, bool usePreviousProofs)
        {
            this.data = data;
            this.accepted = accepted;
            this.usePreviousProofs = usePreviousProofs;
            ticketSha = Hash(data.TicketSigningKey);
            var audit = data.FormationReceiptAudit!;
            signed = audit.CurrentReceipts.ToDictionary(row => row.OperationKey, StringComparer.Ordinal);
            currentOwners = new(() => data.Accounts.ToLookup(row => row.AccountId));
            signedBoundaries = new(() => SignedBoundaries(audit.CurrentReceipts));
            physicalBattleBoundaries = new(BuildPhysicalBattleBoundaries);
            privilegeContext = new(() => Hash(JsonSerializer.SerializeToUtf8Bytes(new { audit.FestivalExchange, audit.LuckyDraw })));
            patrolContext = Hash(JsonSerializer.SerializeToUtf8Bytes(new { data.ResourceRulesVersion, data.RecoveryRulesVersion }));
        }

        internal FrozenProof? Key(string operationKey, FrozenInputs inputs = default) => signed.TryGetValue(operationKey, out var row)
            ? new(data.SchemaVersion, data.NextAccountId, ticketSha, operationKey, row.RecordSha256, inputs) : null;

        internal FrozenProof? Privilege(string key) => signedBoundaries.Value.TryGetValue(key, out var prefix)
            ? Key(key, new(SignedPrefix: prefix, Context: privilegeContext.Value)) : null;

        internal FrozenProof? Battle(string key) => signed.TryGetValue(key, out var row) && currentOwners.Value[row.AccountId].Count() == 1 &&
            signedBoundaries.Value.TryGetValue(key, out var signedPrefix) &&
            physicalBattleBoundaries.Value.TryGetValue(key, out var physicalPrefix)
            ? Key(key, new(SignedPrefix: signedPrefix, PhysicalPrefix: physicalPrefix, Context: data.FormationReceiptRulesVersion)) : null;

        internal FrozenProof? Patrol(string key) => Key(key, new(Context: patrolContext));
        internal bool Verified(FrozenProof? proof) => usePreviousProofs && proof is { } key && accepted.TryGetValue(key.Key, out var saved) && saved == key;
        internal void Record(FrozenProof? proof) { if (proof is { } key) accepted[key.Key] = key; }

        private Dictionary<string, string> SignedBoundaries(LegacyFormationReceipt[] receipts)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            using var prefix = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var row in receipts)
            {
                if (data.Operations[row.OperationKey] is { PrivilegeSweepAudit: not null } or { ForbiddenReceipt.Command: 139 })
                    result.Add(row.OperationKey, Convert.ToHexString(prefix.GetCurrentHash()));
                Append(prefix, row.OperationKey, row.RecordSha256);
            }
            return result;
        }

        private Dictionary<string, string> BuildPhysicalBattleBoundaries()
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var legacy = data.FormationReceiptAudit!.LegacyReceipts.ToDictionary(row => row.OperationKey, StringComparer.Ordinal);
            using var prefix = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var (key, op) in data.Operations)
            {
                if (op.ForbiddenReceipt?.Command == 139)
                    result.Add(key, Convert.ToHexString(prefix.GetCurrentHash()));
                if (signed.TryGetValue(key, out var row) || legacy.TryGetValue(key, out row))
                    Append(prefix, key, row.RecordSha256);
                else if (op.ReceiptFormat == EquipmentService.PaidHistoryFormat || SoulToolService.IsReceiptFormat(op.ReceiptFormat))
                    Append(prefix, key, FormationReceiptPolicy.RecordHash(op));
            }
            return result;
        }

        private static void Append(IncrementalHash prefix, string key, string recordSha)
        {
            var encodedKey = Encoding.UTF8.GetBytes(key);
            prefix.AppendData(BitConverter.GetBytes(encodedKey.Length));
            prefix.AppendData(encodedKey);
            prefix.AppendData(Convert.FromHexString(recordSha));
        }
    }

    private void ReplaySources(SaveData data, bool usePreviousProofs, FormationReceiptPolicy.StartupAudit? startupAudit = null)
    {
        ValidateShape(data);
        // A checked startup still replays every reducer but seeds its exact proofs for the live instance.
        var frozen = data.FormationReceiptAuthority is { } authority && data.FormationReceiptAudit is not null
            ? new FrozenSourceScope(data, frozenProofs.GetValue(authority, _ => new()), usePreviousProofs) : null;
        foreach (var (key, operation) in data.Operations.Where(pair => pair.Value.ForbiddenReceipt?.Command == 68))
        {
            var proof = frozen?.Key(key);
            if (frozen?.Verified(proof) == true) continue;
            ValidateShopSourceReceipt(operation);
            frozen?.Record(proof);
        }
        foreach (var (key, operation) in data.Operations.Where(pair => pair.Value.PrivilegeSweepAudit is not null))
        {
            var proof = frozen?.Privilege(key);
            if (frozen?.Verified(proof) == true) continue;
            dungeon.Value.ValidatePrivilegeSweepSource(data, operation);
            frozen?.Record(proof);
        }
        if (data.Accounts.Any(row => row.Forbidden?.SavedNormalPrivilegeSweepPlan is not null))
            dungeon.Value.ValidateSavedPrivilegePlans(data);
        var equipmentHistory = new EquipmentService.PaidHistoryScope(data, growth.Equipment);
        foreach (var (key, operation) in data.Operations.Where(pair => pair.Value.ForbiddenReceipt?.Command == 139))
        {
            var proof = frozen?.Battle(key);
            if (frozen?.Verified(proof) == true) continue;
            ValidateBattleSource(data, operation, equipmentHistory, startupAudit);
            frozen?.Record(proof);
        }
        foreach (var (key, operation) in data.Operations.Where(pair => pair.Value.ForbiddenReceipt?.Command == 138 && pair.Value.ForbiddenSweepPlan is null))
        {
            var proof = frozen?.Key(key);
            if (frozen?.Verified(proof) == true) continue;
            ValidateActionSource(data, operation);
            frozen?.Record(proof);
        }
        ValidateSweepSourceReceipts(data, frozen);
        (long At, uint Land, ulong Account)? previous = null;
        foreach (var (operationKey, operation) in data.Operations.Where(pair => pair.Value.ForbiddenPatrolEvent is not null))
        {
            var r = operation.ForbiddenPatrolEvent!; ValidatePatrolEventSource(operation, 0);
            var id = r.Identity; var key = (id.ScheduledAtMs, id.LandId, id.AccountId);
            if (previous is { } old && key.CompareTo(old) < 0)
                throw new InvalidDataException("Patrol automatic events are out of their actual timestamp/land/account source order.");
            previous = key;
            var proof = frozen?.Patrol(operationKey);
            ValidatePatrolEventReplay(data, operation, frozen?.Verified(proof) == true);
            frozen?.Record(proof);
        }
    }

    private void ValidatePatrolEventReplay(SaveData data, OperationRecord operation, bool verifiedMaterialization)
    {
        var r = operation.ForbiddenPatrolEvent!; var id = r.Identity;
        var position = 0;
        var replay = new ForbiddenService(this, new ReceiptTime(r.CommittedAtMs), maximum =>
        {
            if (position >= r.RandomDraws.Length || r.RandomDraws[position].UpperBound != maximum)
                throw new InvalidDataException("Patrol source replay has missing or altered RNG bounds.");
            return r.RandomDraws[position++].Value;
        });
        var detached = new SaveData { SchemaVersion = data.SchemaVersion, NextAccountId = data.NextAccountId,
            TicketSigningKey = data.TicketSigningKey, Accounts = [r.BeforeAccount], Operations = [],
            Forbidden = data.Forbidden, ResourceRulesVersion = data.ResourceRulesVersion, RecoveryRulesVersion = data.RecoveryRulesVersion,
            FormationReceiptAuthority = data.FormationReceiptAuthority };
        var due = new DuePatrolEvent(id.AccountId, id.LandId, id.JobId, id.EventSequence, id.Kind, id.ScheduledAtMs);
        if (replay.NextPatrolEvent(detached, id.ScheduledAtMs) != due)
            throw new InvalidDataException("Patrol frozen event identity differs from its real source interval/completion schedule.");
        if (verifiedMaterialization) return;
        detached.Accounts[0] = Copy(r.BeforeAccount);
        replay.MaterializePatrolEvent(detached, due, DailyTaskService.ReplayCounterVersion(r.AfterAccount.DailyTasks));
        var reproduced = detached.Operations[PatrolEventOperationKey(id)].ForbiddenPatrolEvent!;
        if (position != r.RandomDraws.Length || !r.RandomDraws.SequenceEqual(reproduced.RandomDraws) ||
            !JsonSerializer.SerializeToUtf8Bytes(r.AfterAccount).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(reproduced.AfterAccount)) ||
            !r.Response.AsSpan().SequenceEqual(reproduced.Response))
            throw new InvalidDataException("Patrol source re-execution differs in real rewards, actual time, token, occupation, counters or authoritative after-account.");
    }

    private void ValidateBattleSource(SaveData data, OperationRecord operation, EquipmentService.PaidHistoryScope equipmentHistory,
        FormationReceiptPolicy.StartupAudit? startupAudit)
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
        var result = replay.ReduceForbiddenBattle(detached, account, world, request, ForbiddenProtocol.ExpectedBinding(request), data, historyKeys,
            startupAudit: startupAudit);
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
        var request = DLHH.Protocol.ForbiddenLand.V1.ExecuteForbiddenLandActionRequest.Parser.ParseFrom(receipt.Request);
        var isAssist = request.ActionCase == DLHH.Protocol.ForbiddenLand.V1.ExecuteForbiddenLandActionRequest.ActionOneofCase.OperatePatrol &&
            request.OperatePatrol.Operation == DLHH.Protocol.ForbiddenLand.V1.OperateForbiddenLandPatrol.Types.Operation.AssistFriend;
        var replayAssistConfig = isAssist
            ? (receipt.AssistRule is { } savedRule ? ForbiddenAssistConfig.FromReceiptRule(savedRule) : ForbiddenAssistConfig.LegacyDefault)
            : assistConfig;
        var replayRecordAssist = !isAssist || receipt.AssistRule is not null;
        var replay = new ForbiddenService(this, new ReceiptTime(receipt.AtMs), maximum =>
        { if (!draws.TryDequeue(out var next) || next.UpperBound != maximum) throw new InvalidDataException("Forbidden action source replay RNG intervals differ."); return next.Value; },
            replayAssistConfig, replayRecordAssist);
        var account = Copy(receipt.BeforeAccount); var world = DLHH.Protocol.World.V1.EnterWorldResponse.Parser.ParseFrom(account.World);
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
