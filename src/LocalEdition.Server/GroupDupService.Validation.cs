using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.GroupDup.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GroupDupService
{
    public static bool IsReceipt(OperationRecord operation) =>
        operation.GroupDupReceipt is not null || operation.ReceiptFormat == GroupDupCatalog.Version;

    private static byte[] StatePayload(GroupDupWorldState state) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        state.Version, state.SourceSha256, state.BeforeActivationSha256, state.ActivatedAtMs,
        state.ObservedAtMs, state.Sequence, state.Rooms, state.Invites, state.Players
    });

    internal static string DomainHash(GroupDupWorldState state) => FormationReceiptPolicy.Hash(StatePayload(state));

    internal static string InitialDomainHash(GroupDupWorldState state) => DomainHash(new GroupDupWorldState
    {
        Version = state.Version, SourceSha256 = state.SourceSha256, BeforeActivationSha256 = state.BeforeActivationSha256,
        ActivatedAtMs = state.ActivatedAtMs, ObservedAtMs = state.ActivatedAtMs, Signature = ""
    });

    private static byte[] Signature(SaveData data, GroupDupWorldState state) =>
        HMACSHA256.HashData((data.FormationReceiptAuthority ??
            throw new InvalidDataException("GroupDup requires the independent save authority.")).SigningKey, StatePayload(state));

    internal static void Seal(SaveData data) => data.GroupDup!.Signature = Convert.ToHexString(Signature(data, data.GroupDup));

    internal static void ValidateState(SaveData data)
    {
        var operations = data.Operations.Where(row => IsReceipt(row.Value)).ToArray();
        var crossSettlements = data.Operations.Where(row => CrossGroupDupService.IsLeaderReceipt(row.Value) || row.Value.GroupDupCrossSettlement is not null).ToArray();
        if (crossSettlements.Any(row => row.Value.GroupDupCrossSettlement is null || IsReceipt(row.Value)))
            throw new InvalidDataException("CrossGroupDup settlement conflicts with its home receipt format.");
        var match = data.GroupDupMatch;
        if (data.Accounts.Any(account => account.GroupDupMatchRuleVersion !=
                (match is not null && account.World is not null ? MatchVersion : null)))
            throw new InvalidDataException("GroupDup match domain and account rule markers disagree.");
        if (data.GroupDup is not { } state)
        {
            ValidatePurchaseActivation(data, null);
            if (match is not null || operations.Length != 0 || crossSettlements.Length != 0 || data.Accounts.Any(account => account.GroupDupRuleVersion is not null))
                throw new InvalidDataException("GroupDup activation or receipts lost their signed domain.");
            return;
        }
        if (state.Version != GroupDupCatalog.Version || state.SourceSha256 != GroupDupCatalog.SourceSha256 ||
            state.ActivatedAtMs <= 0 || state.ObservedAtMs < state.ActivatedAtMs ||
            state.BeforeActivationSha256 is not { Length: 64 } || !state.BeforeActivationSha256.All(char.IsAsciiHexDigit) ||
            state.Signature is not { Length: 64 } || !state.Signature.All(char.IsAsciiHexDigit) ||
            !CryptographicOperations.FixedTimeEquals(Signature(data, state), Convert.FromHexString(state.Signature)) ||
            state.Sequence != (ulong)(operations.Length + crossSettlements.Length) || data.Accounts.Any(account =>
                account.GroupDupRuleVersion != (account.World is null ? null : GroupDupCatalog.Version)))
            throw new InvalidDataException("GroupDup signed state or receipt count is inconsistent.");
        var expected = InitialDomainHash(state);
        var last = state.ActivatedAtMs;
        var purchases = data.GroupDupPurchaseActivation;
        (long At, string Hash)? matchBoundary = match?.BeforeGroupDupSequence == 0 ? (last, expected) : null;
        (long At, string Hash)? purchaseBoundary = purchases?.BeforeGroupDupSequence == 0 ? (last, expected) : null;
        var expectedTickets = TicketsHash([]);
        ulong sequence = 0;
        var allGroupChain = operations
            .Select(r => (Key: r.Key, Op: r.Value, Seq: r.Value.GroupDupReceipt?.Sequence ?? 0UL, IsCross: false))
            .Concat(crossSettlements.Select(r => (Key: r.Key, Op: r.Value, Seq: r.Value.GroupDupCrossSettlement!.HomeSequence, IsCross: true)))
            .OrderBy(r => r.Seq);
        foreach (var (key, operation, _, isCross) in allGroupChain)
        {
            if (isCross)
            {
                var cr = operation.GroupDupCrossSettlement!;
                if (CrossGroupDupService.IsLeaderReceipt(operation))
                {
                    var leaderRequest = ExecuteGroupDupActionRequest.Parser.ParseFrom(cr.Request ??
                        throw new InvalidDataException($"CrossGroupDup leader {key} lacks its native request."));
                    if (operation.CrossMirrorReceipt is not null || !CrossP3bMigrationCommon.IsHex64(cr.CrossOperationSha256) ||
                        leaderRequest.Action != "battle-room" || key != Key(ulong.Parse(key.Split('/')[0], System.Globalization.CultureInfo.InvariantCulture), leaderRequest.OperationId) ||
                        operation.RequestSha256 != FormationReceiptPolicy.Hash(cr.Request) ||
                        !operation.Response.AsSpan().SequenceEqual(new ExecuteGroupDupActionResponse
                        { Action = leaderRequest.Action, Settlement = GroupDupSettlement.Parser.ParseFrom(cr.Personal.Settlement) }.ToByteArray()))
                        throw new InvalidDataException($"CrossGroupDup native leader receipt {key} is inconsistent.");
                }
                else if (operation.CrossMirrorReceipt is not { Feature: "groupdup" } mirror ||
                         mirror.CrossOperationKey != cr.CrossOperationKey || cr.Request is not null || cr.CrossOperationSha256 is not null)
                    throw new InvalidDataException($"CrossGroupDup member mirror {key} is inconsistent.");
                if (cr.HomeSequence != ++sequence || cr.AtMs < last || operation.CommittedAtMs != cr.AtMs ||
                    cr.BeforeDomainSha256 != expected)
                    throw new InvalidDataException($"CrossGroupDup settlement mirror {key} differs from the retained GroupDup sequence.");
                expected = cr.AfterDomainSha256;
                last = cr.AtMs;
                if (sequence == match?.BeforeGroupDupSequence) matchBoundary = (last, expected);
                if (sequence == purchases?.BeforeGroupDupSequence) purchaseBoundary = (last, expected);
                continue;
            }
            var receipt = operation.GroupDupReceipt ?? throw new InvalidDataException("GroupDup operation has no source receipt.");
            var request = ExecuteGroupDupActionRequest.Parser.ParseFrom(receipt.Request);
            if (operation.ReceiptFormat != GroupDupCatalog.Version || key != Key(receipt.AccountId, request.OperationId) ||
                receipt.Sequence != ++sequence || receipt.AtMs < last || operation.CommittedAtMs != receipt.AtMs ||
                operation.RequestSha256 != FormationReceiptPolicy.Hash(receipt.Request) || receipt.BeforeDomainSha256 != expected ||
                !operation.Response.AsSpan().SequenceEqual(ReceiptResponse(request.Action, receipt, receipt.AccountId)) ||
                request.Action is "sync" or "claim-room")
                throw new InvalidDataException($"GroupDup operation {key} differs from the retained receipt sequence.");
            var matchActive = match is not null && sequence > match.BeforeGroupDupSequence;
            if (matchActive != (receipt.Match is not null) || IsMatchAction(request.Action) && !matchActive)
                throw new InvalidDataException($"GroupDup operation {key} has a different match activation boundary.");
            if (receipt.Match is { } matching)
            {
                if (receipt.AtMs < match!.ActivatedAtMs || matching.BeforeTicketsSha256 != expectedTickets ||
                    !MatchHex(matching.AfterTicketsSha256) || (request.Action == "auto-match") != (matching.Seek is not null))
                    throw new InvalidDataException($"GroupDup operation {key} differs from its ticket chain or seek source.");
                expectedTickets = matching.AfterTicketsSha256;
            }
            var purchasesActive = purchases is not null && sequence > purchases.BeforeGroupDupSequence;
            if ((request.Action == "buy-times") != (receipt.Purchase is not null) ||
                receipt.Purchase is not null && (!purchasesActive || receipt.Battle is not null || receipt.Participants.Count != 0) ||
                purchasesActive && receipt.AtMs < purchases!.AtMs)
                throw new InvalidDataException($"GroupDup purchase operation {key} differs from its activation or action.");
            expected = receipt.AfterDomainSha256;
            last = receipt.AtMs;
            if (sequence == match?.BeforeGroupDupSequence) matchBoundary = (last, expected);
            if (sequence == purchases?.BeforeGroupDupSequence) purchaseBoundary = (last, expected);
        }
        if (state.ObservedAtMs != last || DomainHash(state) != expected)
            throw new InvalidDataException("GroupDup state does not match its final receipt.");
        if (match is not null)
            ValidateMatchState(data, state, match, matchBoundary, expectedTickets);
        ValidatePurchaseActivation(data, purchaseBoundary);
        if (state.Players.Values.Any(player => player.Purchases is { } purchase &&
                (purchases is null || purchase.Count is 0 or > 3 || !GroupDupPurchaseProtocol.IsDay(purchase.Day) ||
                 string.CompareOrdinal(purchase.Day, player.Day) > 0)))
            throw new InvalidDataException("GroupDup purchased quota is outside its activation or business date.");
        foreach (var (roomId, room) in state.Rooms)
        {
            if (room.Leader == 0 || room.Leader == room.Member || room.Chosen.Length != 7 ||
                room.Acknowledged.Any(id => !IsParticipant(room, id)) ||
                room.BattleOperation is { } battle && (!data.Operations.TryGetValue(battle, out var op) ||
                    op.GroupDupReceipt is not { Battle: not null } done || done.AccountId != room.Leader ||
                    done.Participants.Count != 2 || !done.Participants.ContainsKey(room.Member) ||
                    ExecuteGroupDupActionRequest.Parser.ParseFrom(done.Request).RoomId != roomId))
                throw new InvalidDataException($"GroupDup room {roomId} has an invalid source or participant binding.");
        }
    }

    private static byte[] ReceiptResponse(string action, GroupDupReceipt receipt, ulong owner) =>
        new ExecuteGroupDupActionResponse
        {
            Action = action,
            Settlement = receipt.Participants.TryGetValue(owner, out var personal)
                ? GroupDupSettlement.Parser.ParseFrom(personal.Settlement) : null
        }.ToByteArray();

    public void ValidateSourceReceipts(SaveData data)
    {
        ValidateState(data);
        if (data.GroupDup is not { } state) return;
        Dictionary<ulong, GroupDupPlayerRecord> rebuilt = [];
        Dictionary<ulong, GroupDupMatchTicket> tickets = [];
        FriendEnergyState? social = null;
        foreach (var entry in data.FormationReceiptAudit!.CurrentReceipts)
        {
            var operation = data.Operations[entry.OperationKey];
            if (operation.FriendEnergyReceipt is { } friendship) social = friendship.After;
            if (operation.GroupDupCrossSettlement is { } cs)
            {
                var pid = entry.AccountId;
                if (!rebuilt.TryGetValue(pid, out var cPlayer))
                {
                    cPlayer = new GroupDupPlayerRecord();
                    rebuilt.Add(pid, cPlayer);
                }
                var cAt = DateTimeOffset.FromUnixTimeMilliseconds(cs.AtMs);
                var cStage = catalog.Value.Stage(cs.StageId);
                var cDay = Day(cAt);
                var cBeforeTimes = Times(cPlayer, cDay);
                if (!IsUnlockedBefore(cPlayer, cStage) || cs.Personal.BeforeTimes != cBeforeTimes || cs.Personal.BeforeScore != WeeklyScore(cPlayer, cAt))
                    throw new InvalidDataException($"CrossGroupDup settlement for account {pid} has no exact progress or quota prefix.");
                var cRecorded = GroupDupSettlement.Parser.ParseFrom(cs.Personal.Settlement);
                var cExpected = GroupDupBattleRules.CalculateAward(pid, cStage.Id, group: true, cs.Won, firstClear: false,
                    cBeforeTimes > 0, cAt, cStage.Score, cStage.SoulCrystals, BaseRewards(cStage));
                if (!cExpected.Settlement.Equals(cRecorded) ||
                    cs.Personal.AfterTimes != cs.Personal.BeforeTimes - (cExpected.ConsumedAttempt ? 1u : 0u) ||
                    cs.Personal.AfterScore != checked(cs.Personal.BeforeScore + cRecorded.Score) ||
                    cs.Personal.AfterCurrency != checked(cs.Personal.BeforeCurrency + cRecorded.BaseCurrency + cRecorded.BonusCurrency) ||
                    cs.Personal.AfterBox != checked(cs.Personal.BeforeBox + (cExpected.ConsumedAttempt ? cStage.BoxQuantity : 0u)))
                    throw new InvalidDataException($"CrossGroupDup settlement for account {pid} does not reconcile with source reward.");
                cPlayer.Day = cDay;
                cPlayer.Remaining = cs.Personal.AfterTimes;
                cPlayer.Score = cs.Personal.AfterScore;
                continue;
            }
            if (operation.GroupDupReceipt is not { } receipt) continue;
            var request = ExecuteGroupDupActionRequest.Parser.ParseFrom(receipt.Request);
            ValidateRequest(request);
            if (receipt.Match is { } matching) ReplayMatch(state, tickets, rebuilt, receipt, request, matching, social);
            if (receipt.Purchase is { } purchase) ReplayPurchase(rebuilt, receipt, request, purchase);
            var isBattle = request.Action is "battle-single" or "battle-room";
            if (isBattle != (receipt.Battle is not null))
                throw new InvalidDataException("GroupDup receipt lacks its frozen battle.");
            if (!isBattle)
            {
                if (receipt.Participants.Count != 0) throw new InvalidDataException("GroupDup non-battle receipt contains rewards.");
                continue;
            }
            var battle = ParseBattle(receipt.Battle!);
            GroupDupBattleRules.ValidateReplay(battle);
            var group = request.Action == "battle-room";
            if (battle.BattleId != receipt.Sequence || battle.CreatedAtMs != receipt.AtMs ||
                (!group && battle.StageId != request.StageId) ||
                receipt.Participants.Count != (group ? 2 : 1) || !receipt.Participants.ContainsKey(receipt.AccountId) ||
                !battle.Owners.Select(owner => owner.AccountId).ToHashSet().SetEquals(receipt.Participants.Keys))
                throw new InvalidDataException("GroupDup battle source, ownership or settlement count differs.");
            var stage = catalog.Value.Stage(battle.StageId);
            var at = DateTimeOffset.FromUnixTimeMilliseconds(receipt.AtMs);
            if (stage.Day != Weekday(at)) throw new InvalidDataException("GroupDup battle belongs to another rotation day.");
            var sourceEnemies = DungeonBattleSimulation.CaptureActors(catalog.Value.CreateEnemies(stage.Id));
            if (!JsonSerializer.SerializeToUtf8Bytes(sourceEnemies).AsSpan().SequenceEqual(
                JsonSerializer.SerializeToUtf8Bytes(battle.Actors.Where(actor => actor.Position is >= 7 and <= 12).ToArray())) ||
                !battle.Owners.Select(owner => owner.Position).SequenceEqual(
                    battle.Actors.Where(actor => actor.Position <= 6 || actor.Position == 13).Select(actor => actor.Position)) ||
                battle.Owners.Any(owner => HeroSummary.Parser.ParseFrom(
                    battle.Actors.Single(actor => actor.Position == owner.Position).HeroSnapshot).HeroInstanceId != owner.HeroInstanceId))
                throw new InvalidDataException("GroupDup battle formation or owned source actors differ.");
            foreach (var (id, personal) in receipt.Participants)
            {
                if (!rebuilt.TryGetValue(id, out var player))
                {
                    player = new();
                    rebuilt.Add(id, player);
                }
                var day = Day(at);
                var beforeTimes = Times(player, day);
                if (!IsUnlockedBefore(player, stage) || personal.BeforeTimes != beforeTimes || personal.BeforeScore != WeeklyScore(player, at))
                    throw new InvalidDataException($"GroupDup settlement for account {id} has no exact progress or quota prefix.");
                var first = !group && stage.Difficulty > player.SoloProgress.GetValueOrDefault(stage.Day);
                var recorded = GroupDupSettlement.Parser.ParseFrom(personal.Settlement);
                var expected = GroupDupBattleRules.CalculateAward(id, stage.Id, group, battle.Won, first && stage.FirstClearRefundsAttempt,
                    beforeTimes > 0, at, stage.Score, stage.SoulCrystals, BaseRewards(stage));
                if (!expected.Settlement.Equals(recorded) ||
                    personal.AfterTimes != personal.BeforeTimes - (expected.ConsumedAttempt ? 1u : 0u) + (expected.RefundedAttempt ? 1u : 0u) ||
                    personal.AfterScore != checked(personal.BeforeScore + recorded.Score) ||
                    personal.AfterCurrency != checked(personal.BeforeCurrency + recorded.BaseCurrency + recorded.BonusCurrency) ||
                    personal.AfterBox != checked(personal.BeforeBox + (expected.ConsumedAttempt ? stage.BoxQuantity : 0u)))
                    throw new InvalidDataException($"GroupDup settlement for account {id} does not reconcile with the exact source reward.");
                if (first && battle.Won) player.SoloProgress[stage.Day] = stage.Difficulty;
                player.Day = day;
                player.Remaining = personal.AfterTimes;
                player.Score = personal.AfterScore;
            }
        }
        if (state.Players.Count != rebuilt.Count || state.Players.Any(row =>
            !rebuilt.TryGetValue(row.Key, out var reconstructed) || !JsonSerializer.SerializeToUtf8Bytes(row.Value).AsSpan()
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(reconstructed))))
            throw new InvalidDataException("GroupDup player state differs from actual battle receipts.");
        if (data.GroupDupMatch is { } match && TicketsHash(match.Tickets) != TicketsHash(tickets))
            throw new InvalidDataException("GroupDup matching tickets differ from their chronological source receipts.");
    }

    private static bool IsUnlockedBefore(GroupDupPlayerRecord player, GroupDupStageRule stage) =>
        stage.Difficulty <= 1 + player.SoloProgress.GetValueOrDefault(stage.Day);
}
