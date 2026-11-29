using System.Globalization;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Social.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ForbiddenFriendService
{
    public const uint DailyEnergyLimit = 20; // Explicitly approved local policy, not an inferred original-server constant.
    public SendFriendEnergyResponse SendEnergy(ulong accountId, SendFriendEnergyRequest request) =>
        (SendFriendEnergyResponse)MutateEnergy(accountId, 129, request);
    public ClaimFriendEnergyResponse ClaimEnergy(ulong accountId, ClaimFriendEnergyRequest request) =>
        (ClaimFriendEnergyResponse)MutateEnergy(accountId, 130, request);

    private IMessage MutateEnergy(ulong accountId, ushort command, IMessage request)
    {
        ValidateEnergyRequest(request);
        var op = EnergyOperation(request); var raw = request.ToByteArray(); var hash = Hash(raw);
        var key = $"{accountId}/{command}/{Convert.ToHexString(op.Span)}";
        return PublishCaptured(accountId, command, data =>
        {
            ForbiddenService.RequireCurrent(data); ValidateShape(data); FriendEnergyMigration.Validate(data);
            var state = data.FriendEnergy ?? throw Reject(ResultCode.ActivityUnavailable, "Friend energy requires explicit paired-backup activation.");
            _ = Role(data, accountId);
            // Identity and replay precede current-day, relation and gift eligibility checks.
            if (data.Operations.TryGetValue(key, out var old))
            {
                if (old.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "Social operation ID belongs to different exact request bytes.");
                if (old.FriendEnergyReceipt is not null) ValidateEnergyOperation(old, command);
                else ValidateOperationSource(old, command);
                return EnergyReplay(old.Response, command);
            }
            var target = EnergyTarget(data, request);
            if (command != 130 && target == accountId) throw Reject(ResultCode.InvalidRoleSelection, "Social actions require another actual role.");
            var actors = command == 130 ? new[] { Role(data, accountId) } : new[] { Role(data, accountId), Role(data, target) };
            var at = clock.GetUtcNow().ToUnixTimeMilliseconds(); var graph = data.Forbidden!.Friends;
            if (at <= 0 || at < state.Activation.AtMs || actors.Any(row => (ulong)at < EnterWorldResponse.Parser.ParseFrom(row.World).Ready.ServerTimeMs) ||
                data.Operations.Values.Any(row => (row.ForbiddenFriendReceipt is not null || row.FriendEnergyReceipt is not null) && row.CommittedAtMs > at))
                throw new InvalidDataException("Friend-energy transition time precedes an actual role observation or prior social fact.");
            var beforeGraph = Clone(graph); var before = Clone(state); var beforeAccounts = actors.Select(Clone).ToArray();
            var sequence = graph.NextSequence;
            var claimed = ApplyEnergyTransition(graph, state, actors, accountId, target, command, request, at, DailyTaskService.CurrentCounterVersion(actors[0]));
            graph.NextSequence = checked(sequence + 1);
            foreach (var account in actors)
            {
                var world = EnterWorldResponse.Parser.ParseFrom(account.World);
                world.Social = Project(data, account.AccountId, DateTimeOffset.FromUnixTimeMilliseconds(at)); account.World = world.ToByteArray();
            }
            IMessage response = command == 130 ? new ClaimFriendEnergyResponse
            {
                OpId = op, ClaimedCount = checked((uint)claimed.Length), ClaimedSenderPlayerIds = { claimed },
                EnergyClaimRemaining = Remaining(state, accountId, Day(at)),
                Energy = EnterWorldResponse.Parser.ParseFrom(actors[0].World).Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 8).Clone()
            } : EnergyPeerResponse(command, op, Peer(data, accountId, target, DateTimeOffset.FromUnixTimeMilliseconds(at)));
            var receipt = new FriendEnergyReceipt { AccountId = accountId, TargetId = target, Command = command, Sequence = sequence, AtMs = at,
                Request = raw, Response = response.ToByteArray(), BeforeGraph = beforeGraph, AfterGraph = Clone(graph), Before = before, After = Clone(state),
                BeforeAccounts = beforeAccounts, AfterAccounts = actors.Select(Clone).ToArray() };
            var record = new OperationRecord { RequestSha256 = hash, Response = receipt.Response, CommittedAtMs = at,
                ReceiptFormat = FriendEnergyMigration.Version, FriendEnergyReceipt = receipt };
            ValidateEnergyOperation(record, command);
            data.Operations.Add(key, record); FormationReceiptPolicy.AddCurrent(data, key, record);
            return response;
        });
    }

    private static ulong[] ApplyEnergyTransition(ForbiddenFriendGraph graph, FriendEnergyState state, AccountRecord[] actors,
        ulong account, ulong target, ushort command, IMessage request, long at, string taskCounterVersion)
    {
        var day = Day(at); var now = DateTimeOffset.FromUnixTimeMilliseconds(at);
        foreach (var actor in actors)
        {
            var world = EnterWorldResponse.Parser.ParseFrom(actor.World);
            if (world.Social.BusinessDay > day) throw new InvalidDataException("Social business day moved backwards.");
            ResourceRecovery.Settle(world, now); DailyTaskService.EnsureDayForVersion(actor, world, now, taskCounterVersion);
            actor.World = world.ToByteArray();
        }
        var relation = EnergyRelation(graph, state, account, target);
        if (command == 125)
        {
            if (relation != SocialRelationKind.None) throw Reject(ResultCode.RequestConflict, "Peer is already related, pending or blocked by either direction.");
            if (graph.Pending.Count(row => row.RecipientAccountId == target) >= 70) throw Reject(ResultCode.RequestConflict, "Actual recipient has70 incoming requests.");
            Apply(graph, command, account, target, FriendRequestDecision.Unspecified, at); return [];
        }
        if (command == 126)
        {
            if (relation != SocialRelationKind.IncomingRequest) throw Reject(ResultCode.RequestConflict, "Only an unblocked actual incoming request may be resolved.");
            Apply(graph, command, account, target, ((ResolveFriendRequestRequest)request).Decision, at); return [];
        }
        if (command == 127)
        {
            var action = ((ChangeSocialRelationRequest)request).Action;
            var blocked = state.Blocks.SingleOrDefault(row => row.AccountId == account && row.TargetId == target);
            if (action == SocialRelationAction.Unblock)
            {
                if (blocked is null) throw Reject(ResultCode.RequestConflict, "Only your actual existing block can be removed.");
                state.Blocks.Remove(blocked); return [];
            }
            if (action == SocialRelationAction.Block)
            {
                if (blocked is not null || state.Blocks.Count(row => row.AccountId == account) >= 70)
                    throw Reject(ResultCode.RequestConflict, "Peer is already blocked by you or your70-entry blacklist is full.");
                state.Blocks.Add(new(account, target, at));
                graph.Accepted.RemoveAll(row => Pair(row.FirstAccountId, row.SecondAccountId, account, target));
                graph.Pending.RemoveAll(row => row.RequesterAccountId == account && row.RecipientAccountId == target || row.RequesterAccountId == target && row.RecipientAccountId == account);
            }
            else Apply(graph, command, account, target, FriendRequestDecision.Unspecified, at);
            for (var i = 0; i < state.Gifts.Count; i++)
            {
                var gift = state.Gifts[i];
                if (gift.BusinessDay == day && gift.ClaimedAtMs is null && gift.CancelledAtMs is null &&
                    (gift.SenderId == account && gift.RecipientId == target || gift.SenderId == target && gift.RecipientId == account))
                    state.Gifts[i] = gift with { CancelledAtMs = at };
            }
            return [];
        }
        if (command == 129)
        {
            if (relation != SocialRelationKind.Friend) throw Reject(ResultCode.RequestConflict, "Energy may be sent only to an actual accepted unblocked friend.");
            if (state.Gifts.Any(row => row.SenderId == account && row.RecipientId == target && row.BusinessDay == day))
                throw Reject(ResultCode.RequestConflict, "This actual recipient already received today's gift; deleting/readding cannot reset it.");
            state.Gifts.Add(new(account, target, day, at, null, null));
            DailyTaskService.Record(actors[0], DailyTaskService.FriendGiftCounter, 1); return [];
        }
        if (command != 130) throw new InvalidDataException("Unknown approved social transition.");
        var explicitIds = ((ClaimFriendEnergyRequest)request).SenderPlayerIds;
        var eligible = state.Gifts.Where(row => row.RecipientId == account && row.BusinessDay == day && row.ClaimedAtMs is null && row.CancelledAtMs is null &&
            EnergyRelation(graph, state, account, row.SenderId) == SocialRelationKind.Friend).OrderBy(row => row.SenderId).ToArray();
        if (explicitIds.Count > 0 && explicitIds.Any(id => !eligible.Any(row => row.SenderId == id)))
            throw Reject(ResultCode.RequestConflict, "Explicit sender list includes an absent, nonfriend, expired, cancelled or already claimed qualification.");
        var candidates = explicitIds.Count == 0 ? eligible : eligible.Where(row => explicitIds.Contains(row.SenderId)).ToArray();
        var current = EnterWorldResponse.Parser.ParseFrom(actors[0].World); var energy = current.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 8);
        var maximum = ResourceRecovery.Maximum(8);
        var room = energy.Balance >= maximum ? 0 : maximum - energy.Balance;
        var count = checked((int)Math.Min((ulong)candidates.Length, Math.Min(room, Remaining(state, account, day))));
        if (count == 0) throw Reject(ResultCode.ActivityUnavailable, "No friend energy is claimable within the actual energy capacity and today's remaining20 quota.");
        var claimed = candidates.Take(count).ToArray();
        foreach (var gift in claimed) state.Gifts[state.Gifts.IndexOf(gift)] = gift with { ClaimedAtMs = at };
        energy.Balance = checked(energy.Balance + (ulong)count); ResourceRecovery.AfterMutation(current); actors[0].World = current.ToByteArray();
        return claimed.Select(row => row.SenderId).ToArray();
    }
    private static void ValidateEnergyRequest(IMessage request)
    {
        if (EnergyOperation(request).Length != 16 || request switch
        {
            SendFriendRequestRequest row => (row.TargetPlayerId != 0) == !string.IsNullOrEmpty(row.TargetName),
            ResolveFriendRequestRequest row => row.RequesterPlayerId == 0 || row.Decision is not (FriendRequestDecision.Accept or FriendRequestDecision.Refuse),
            ChangeSocialRelationRequest row => row.TargetPlayerId == 0 || row.Action is not (SocialRelationAction.DeleteFriend or SocialRelationAction.Block or SocialRelationAction.Unblock),
            SendFriendEnergyRequest row => row.TargetPlayerId == 0,
            ClaimFriendEnergyRequest row => row.SenderPlayerIds.Any(id => id == 0) || row.SenderPlayerIds.Distinct().Count() != row.SenderPlayerIds.Count,
            _ => true
        }) throw Reject(ResultCode.BadPayload, "Social mutation requires a16-byte operation, exact original action and unique positive explicit sender IDs.");
    }
    private static ByteString EnergyOperation(IMessage request) => request switch
    { SendFriendEnergyRequest row => row.OpId, ClaimFriendEnergyRequest row => row.OpId, _ => Operation(request) };
    private static ulong EnergyTarget(SaveData data, IMessage request) => request switch
    {
        SendFriendRequestRequest row => row.TargetPlayerId == 0 ? ByName(data, row.TargetName) : row.TargetPlayerId,
        ResolveFriendRequestRequest row => row.RequesterPlayerId, ChangeSocialRelationRequest row => row.TargetPlayerId,
        SendFriendEnergyRequest row => row.TargetPlayerId, ClaimFriendEnergyRequest => 0,
        _ => throw new InvalidDataException("Unknown social target route.")
    };
    private static IMessage EnergyPeerResponse(ushort command, ByteString op, SocialPeerState peer) => command == 129 ?
        new SendFriendEnergyResponse { OpId = op, Peer = peer } : Response(command, op, peer, false);
    private static IMessage EnergyReplay(byte[] raw, ushort command)
    {
        IMessage result = ParseEnergyResponse(raw, command);
        switch (result)
        {
            case SendFriendRequestResponse row: row.Replayed = true; break;
            case ResolveFriendRequestResponse row: row.Replayed = true; break;
            case ChangeSocialRelationResponse row: row.Replayed = true; break;
            case SendFriendEnergyResponse row: row.Replayed = true; break;
            case ClaimFriendEnergyResponse row: row.Replayed = true; break;
        }
        return result;
    }
    private static IMessage ParseEnergyRequest(byte[] raw, ushort command) => command switch
    { 125 => SendFriendRequestRequest.Parser.ParseFrom(raw), 126 => ResolveFriendRequestRequest.Parser.ParseFrom(raw), 127 => ChangeSocialRelationRequest.Parser.ParseFrom(raw),
        129 => SendFriendEnergyRequest.Parser.ParseFrom(raw), 130 => ClaimFriendEnergyRequest.Parser.ParseFrom(raw), _ => throw new InvalidDataException("Unsupported social source command.") };
    private static IMessage ParseEnergyResponse(byte[] raw, ushort command) => command switch
    { 125 => SendFriendRequestResponse.Parser.ParseFrom(raw), 126 => ResolveFriendRequestResponse.Parser.ParseFrom(raw), 127 => ChangeSocialRelationResponse.Parser.ParseFrom(raw),
        129 => SendFriendEnergyResponse.Parser.ParseFrom(raw), 130 => ClaimFriendEnergyResponse.Parser.ParseFrom(raw), _ => throw new InvalidDataException("Unsupported social response command.") };
    internal static uint Day(long at) => uint.Parse(DateTimeOffset.FromUnixTimeMilliseconds(at).ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMdd", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
    private static uint Remaining(FriendEnergyState state, ulong account, uint day) => checked(DailyEnergyLimit - (uint)state.Gifts.Count(row => row.RecipientId == account && row.BusinessDay == day && row.ClaimedAtMs is not null));
    private static SocialRelationKind EnergyRelation(ForbiddenFriendGraph graph, FriendEnergyState state, ulong account, ulong peer)
    {
        var self = state.Blocks.Any(row => row.AccountId == account && row.TargetId == peer);
        var other = state.Blocks.Any(row => row.AccountId == peer && row.TargetId == account);
        return self ? other ? SocialRelationKind.BlockedBoth : SocialRelationKind.BlockedBySelf : other ? SocialRelationKind.BlockedByPeer : Relation(graph, account, peer);
    }
    internal static SocialRelationKind CurrentMailRelation(SaveData data, ulong account, ulong peer) =>
        EnergyRelation(data.Forbidden?.Friends ?? throw new InvalidDataException("Social mail requires the canonical friendship graph."),
            data.FriendEnergy ?? throw new InvalidDataException("Social mail requires the canonical blacklist."), account, peer);
    private static (bool Sent, bool Claimable) GiftFlags(FriendEnergyState state, ulong account, ulong peer, uint day) =>
        (state.Gifts.Any(row => row.SenderId == account && row.RecipientId == peer && row.BusinessDay == day),
         state.Gifts.Any(row => row.SenderId == peer && row.RecipientId == account && row.BusinessDay == day && row.ClaimedAtMs is null && row.CancelledAtMs is null));

    public static void ValidateEnergyOperation(OperationRecord operation, ushort command)
    {
        var r = operation.FriendEnergyReceipt;
        if (command is not (125 or 126 or 127 or 129 or 130) || operation.ReceiptFormat != FriendEnergyMigration.Version || r is null ||
            r.BeforeGraph is null || r.AfterGraph is null || r.Before is null || r.After is null || r.BeforeAccounts is null || r.AfterAccounts is null ||
            r.BeforeAccounts.Any(row=>row is null) || r.AfterAccounts.Any(row=>row is null) || r.Request is null || r.Response is null ||
            r.Command != command || r.AccountId == 0 || r.AtMs != operation.CommittedAtMs || r.AtMs <= 0 ||
            r.Sequence == 0 || r.BeforeGraph.NextSequence != r.Sequence || r.AfterGraph.NextSequence != checked(r.Sequence + 1) ||
            Hash(r.Request) != operation.RequestSha256 || !r.Response.AsSpan().SequenceEqual(operation.Response) || r.BeforeAccounts.Length != (command == 130 ? 1 : 2) ||
            !r.BeforeAccounts.Select(row => row.AccountId).SequenceEqual(command == 130 ? new[] { r.AccountId } : new[] { r.AccountId, r.TargetId }) ||
            !r.BeforeAccounts.Select(row => row.AccountId).SequenceEqual(r.AfterAccounts.Select(row => row.AccountId)) ||
            r.Before.Version != FriendEnergyMigration.Version || r.BeforeAccounts.Any(row => row.FriendEnergyRuleVersion != FriendEnergyMigration.Version ||
                row.DailyTasks is { } task && task.CounterRuleVersion != DailyTaskService.CurrentCounterVersion(row)))
            throw new InvalidDataException("Friend-energy receipt lost source, request/response, actual accounts or canonical sequence closure.");
        var request = ParseEnergyRequest(r.Request, command); ValidateEnergyRequest(request);
        var graph = Clone(r.BeforeGraph); var state = Clone(r.Before); var accounts = r.BeforeAccounts.Select(Clone).ToArray();
        var targetData = new SaveData { SchemaVersion = 1, NextAccountId = 1, TicketSigningKey = [], Accounts = accounts.ToList(), Operations = [] };
        if (EnergyTarget(targetData, request) != r.TargetId || command != 130 && r.TargetId == r.AccountId)
            throw new InvalidDataException("Friend-energy receipt has another exact request target.");
        var historicalVersion=DailyTaskService.ReplayCounterVersion(r.AfterAccounts[0].DailyTasks);
        if(r.AfterAccounts.Any(row=>DailyTaskService.ReplayCounterVersion(row.DailyTasks)!=historicalVersion))throw new InvalidDataException("Friend-energy receipt actors disagree on their signed daily rule version.");
        var claimed = ApplyEnergyTransition(graph, state, accounts, r.AccountId, r.TargetId, command, request, r.AtMs,historicalVersion); graph.NextSequence++;
        if (!Same(graph, r.AfterGraph) || !Same(state, r.After)) throw new InvalidDataException("Friend-energy graph or gift/block facts cannot reproduce the approved transition.");
        for (var i = 0; i < accounts.Length; i++)
        {
            var expected = EnterWorldResponse.Parser.ParseFrom(accounts[i].World); var actual = EnterWorldResponse.Parser.ParseFrom(r.AfterAccounts[i].World);
            ValidateEnergySocial(actual.Social, graph, state, accounts[i].AccountId, Day(r.AtMs));
            expected.Social = actual.Social.Clone(); accounts[i].World = expected.ToByteArray();
            if (!Same(accounts[i], r.AfterAccounts[i])) throw new InvalidDataException("Friend-energy actual asset/recovery/task transition differs from replayed source.");
        }
        var response = ParseEnergyResponse(r.Response, command);
        var (op, peer, replayed) = response switch
        {
            SendFriendRequestResponse row => (row.OpId, row.Peer, row.Replayed), ResolveFriendRequestResponse row => (row.OpId, row.Peer, row.Replayed),
            ChangeSocialRelationResponse row => (row.OpId, row.Peer, row.Replayed), SendFriendEnergyResponse row => (row.OpId, row.Peer, row.Replayed),
            ClaimFriendEnergyResponse row => (row.OpId, (SocialPeerState?)null, row.Replayed), _ => throw new InvalidDataException("Unsupported social receipt.")
        };
        if (op != EnergyOperation(request) || replayed) throw new InvalidDataException("Friend-energy original response lost its operation echo or was replaced by a replay.");
        if (response is ClaimFriendEnergyResponse claim)
        {
            var energy = EnterWorldResponse.Parser.ParseFrom(accounts[0].World).Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 8);
            if (!claim.ClaimedSenderPlayerIds.SequenceEqual(claimed) || claim.ClaimedCount != claimed.Length || claim.ClaimedCount == 0 || !energy.Equals(claim.Energy) || claim.EnergyClaimRemaining != Remaining(state, r.AccountId, Day(r.AtMs)))
                throw new InvalidDataException("Friend-energy original claim differs from actual ascending capacity/quota prefix and resource balance.");
        }
        else
        {
            var flags = GiftFlags(state, r.AccountId, r.TargetId, Day(r.AtMs));
            if (peer?.Player?.PlayerId != r.TargetId || peer.Relation != EnergyRelation(graph, state, r.AccountId, r.TargetId) || peer.EnergySentToday != flags.Sent || peer.EnergyClaimable != flags.Claimable)
                throw new InvalidDataException("Friend-energy original peer response differs from exact relation and gift facts.");
        }
    }
    private static void ValidateEnergySocial(SocialBaseline social, ForbiddenFriendGraph graph, FriendEnergyState state, ulong account, uint day)
    {
        var peers = graph.Accepted.Where(row => row.FirstAccountId == account || row.SecondAccountId == account)
            .Select(row => row.FirstAccountId == account ? row.SecondAccountId : row.FirstAccountId).Order();
        if (social.BusinessDay != day || social.FriendLimit != 70 || social.EnergyClaimTotal != DailyEnergyLimit || social.EnergyClaimRemaining != Remaining(state,account,day) ||
            !social.Friends.Select(row => row.Player.PlayerId).SequenceEqual(peers) ||
            !social.IncomingRequests.Select(row => row.PlayerId).SequenceEqual(graph.Pending.Where(row => row.RecipientAccountId == account).OrderBy(row => row.Sequence).Select(row => row.RequesterAccountId)) ||
            !social.Blacklist.Select(row => row.PlayerId).SequenceEqual(state.Blocks.Where(row => row.AccountId == account).OrderBy(row => row.TargetId).Select(row => row.TargetId)))
            throw new InvalidDataException("Friend-energy social projection differs from canonical relation, quota or actual identities.");
        foreach (var peer in social.Friends)
        {
            var flags=GiftFlags(state,account,peer.Player.PlayerId,day);
            if(peer.EnergySentToday != flags.Sent || peer.EnergyClaimable != flags.Claimable)
                throw new InvalidDataException("Friend-energy projected sent/claimable flags differ from actual gift facts.");
        }
    }
}
