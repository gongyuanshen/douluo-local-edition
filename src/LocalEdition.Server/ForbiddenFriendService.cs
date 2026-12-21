using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Social.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

// Necessary same-local-zone friendship for actual patrol assistance. Existing
// Operations owns the one durable receipt; there is no second payment/journal.
public sealed partial class ForbiddenFriendService(LocalStore store, TimeProvider clock, string catalogRoot)
{
    public const string Version = "personal-forbidden-real-friends-v1";
    private readonly HeroGrowth growth = ReadGrowth(catalogRoot);
    private static HeroGrowth ReadGrowth(string root)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root, "forbidden-land/ForbiddenFriendRules.json"));
        if (Hash(bytes) != "32D8131A7FA06240056D397941A3B01130A1B9854D906352B4560102E5E374B5")
            throw new InvalidDataException("Real-friend rules differ from the pinned source70 cap and approved necessary local contract.");
        return new(Path.Combine(root, "formation-catalog.json"), Path.Combine(root, "partner-development-catalog.json"));
    }

    public GetSocialOverviewResponse Overview(ulong accountId)
    {
        if (store.Read().FriendEnergy is not null) return (GetSocialOverviewResponse)PublishCaptured(accountId,263,data => { ValidateShape(data); FriendEnergyMigration.Validate(data); _ = Role(data,accountId); return new GetSocialOverviewResponse { Social = Project(data,accountId) }; });
        var data = store.Read(); ForbiddenService.RequireCurrent(data); ValidateShape(data);
        return new() { Social = Project(data, accountId) };
    }
    public GetPublicPlayerCardResponse Card(ulong accountId, GetPublicPlayerCardRequest request)
    {
        var data = store.Read(); ForbiddenService.RequireCurrent(data); ValidateShape(data); _ = Role(data, accountId);
        if (request.TargetPlayerId == 0) throw Reject(ResultCode.BadPayload, "Public peer card requires an actual player identity.");
        return new() { Peer = Peer(data, accountId, request.TargetPlayerId) };
    }
    public RecommendFriendsResponse Recommend(ulong accountId)
    {
        var data = store.Read(); ForbiddenService.RequireCurrent(data); ValidateShape(data); _ = Role(data, accountId);
        return new() { Players = { data.Accounts.Where(account => account.World is not null && account.AccountId != accountId).OrderBy(account => account.AccountId).Select(account => Summary(data, account.AccountId)) },
            NextRefreshAtMs = checked((ulong)clock.GetUtcNow().AddSeconds(10).ToUnixTimeMilliseconds()) };
    }
    public SendFriendRequestResponse Send(ulong accountId, SendFriendRequestRequest request) => (SendFriendRequestResponse)(store.Read().FriendEnergy is null ? Mutate(accountId, 125, request) : MutateEnergy(accountId, 125, request));
    public ResolveFriendRequestResponse Resolve(ulong accountId, ResolveFriendRequestRequest request) => (ResolveFriendRequestResponse)(store.Read().FriendEnergy is null ? Mutate(accountId, 126, request) : MutateEnergy(accountId, 126, request));
    public ChangeSocialRelationResponse Change(ulong accountId, ChangeSocialRelationRequest request) => (ChangeSocialRelationResponse)(store.Read().FriendEnergy is null ? Mutate(accountId, 127, request) : MutateEnergy(accountId, 127, request));

    private IMessage Mutate(ulong accountId, ushort command, IMessage request)
    {
        var op = Operation(request);
        if (op.Length != 16 || request switch
        {
            SendFriendRequestRequest value => (value.TargetPlayerId != 0) == !string.IsNullOrEmpty(value.TargetName),
            ResolveFriendRequestRequest value => value.RequesterPlayerId == 0 || value.Decision is not (FriendRequestDecision.Accept or FriendRequestDecision.Refuse),
            ChangeSocialRelationRequest value => value.TargetPlayerId == 0 || value.Action != SocialRelationAction.DeleteFriend,
            _ => true
        }) throw Reject(ResultCode.BadPayload, "Real friendship mutation requires exact original parameters and a16-byte operation; energy/chat/blacklist are separate unimplemented actions.");
        var bytes = request.ToByteArray(); var hash = Hash(bytes); var key = $"{accountId}/{command}/{Convert.ToHexString(op.Span)}";
        return store.Commit(data =>
        {
            ForbiddenService.RequireCurrent(data); ValidateShape(data); _ = Role(data, accountId);
            if (data.Operations.TryGetValue(key, out var old))
            {
                ValidateOperationSource(old, command);
                if (old.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "Friend operation ID belongs to different exact peer/action parameters.");
                return Response(command, op, Peer(data, accountId, old.ForbiddenFriendReceipt!.TargetAccountId), true);
            }
            var target = request switch
            {
                SendFriendRequestRequest value when value.TargetPlayerId != 0 => value.TargetPlayerId,
                SendFriendRequestRequest value => ByName(data, value.TargetName),
                ResolveFriendRequestRequest value => value.RequesterPlayerId,
                ChangeSocialRelationRequest value => value.TargetPlayerId,
                _ => throw new InvalidDataException("Validated friend request lost its actual route.")
            };
            var actor = Role(data, accountId); var peer = Role(data, target);
            if (accountId == target) throw Reject(ResultCode.InvalidRoleSelection, "A role cannot request, accept or delete itself as a friend.");
            var at = clock.GetUtcNow().ToUnixTimeMilliseconds();
            var actorWorld = EnterWorldResponse.Parser.ParseFrom(actor.World); var peerWorld = EnterWorldResponse.Parser.ParseFrom(peer.World);
            if (at <= 0 || (ulong)at < actorWorld.Ready.ServerTimeMs || (ulong)at < peerWorld.Ready.ServerTimeMs ||
                data.Operations.Values.Where(operation => operation.ForbiddenFriendReceipt is not null).Any(operation => operation.CommittedAtMs > at))
                throw new InvalidDataException("Friend transition time moved behind an actual observed role or prior relationship transition.");
            var graph = data.Forbidden!.Friends; var before = Clone(graph); var sequence = graph.NextSequence;
            var beforeAccounts = new[] { Clone(actor), Clone(peer) };
            Apply(graph, command, accountId, target, request is ResolveFriendRequestRequest resolve ? resolve.Decision : FriendRequestDecision.Unspecified, at);
            graph.NextSequence = checked(sequence + 1);
            // Pure friendship carries no wallet result: preserve every balance,
            // recovery anchor and Ready timestamp. Only the actual social domain changes.
            actorWorld.Social = Project(data, accountId); peerWorld.Social = Project(data, target);
            actor.World = actorWorld.ToByteArray(); peer.World = peerWorld.ToByteArray();
            var response = Response(command, op, Peer(data, accountId, target), false);
            var receipt = new ForbiddenFriendReceipt { Command = command, AccountId = accountId, TargetAccountId = target, Sequence = sequence,
                AtMs = at, Request = bytes, Response = response.ToByteArray(), Before = before, After = Clone(graph),
                BeforeAccounts = beforeAccounts, AfterAccounts = [Clone(actor), Clone(peer)] };
            data.Operations.Add(key, new OperationRecord { RequestSha256 = hash, Response = receipt.Response, CommittedAtMs = at,
                ReceiptFormat = Version, ForbiddenRuleVersion = Version, ForbiddenSourceSha256 = ForbiddenCatalog.ManifestSha256, ForbiddenFriendReceipt = receipt });
            FormationReceiptPolicy.AddCurrent(data, key, data.Operations[key]);
            return response;
        });
    }

    private static void Apply(ForbiddenFriendGraph graph, ushort command, ulong account, ulong target, FriendRequestDecision decision, long at)
    {
        var relation = Relation(graph, account, target);
        if (command == 125)
        {
            if (relation != SocialRelationKind.None) throw Reject(ResultCode.RequestConflict, "This real peer is already accepted or has an explicit pending request; resolve that request instead.");
            graph.Pending.Add(new(account, target, at, graph.NextSequence)); return;
        }
        if (command == 126)
        {
            if (relation != SocialRelationKind.IncomingRequest) throw Reject(ResultCode.RequestConflict, "Only the actual recipient may resolve an existing incoming request.");
            if (decision == FriendRequestDecision.Accept && (Count(graph, account) >= 70 || Count(graph, target) >= 70))
                throw Reject(ResultCode.RequestConflict, "Either actual role has reached the source70-friend limit.");
            graph.Pending.Remove(graph.Pending.Single(row => row.RequesterAccountId == target && row.RecipientAccountId == account));
            if (decision == FriendRequestDecision.Accept) graph.Accepted.Add(new(Math.Min(account, target), Math.Max(account, target), at, graph.NextSequence));
            return;
        }
        if (command != 127 || relation != SocialRelationKind.Friend) throw Reject(ResultCode.RequestConflict, "Only an actual mutually accepted friendship can be deleted.");
        graph.Accepted.Remove(graph.Accepted.Single(row => Pair(row.FirstAccountId, row.SecondAccountId, account, target)));
    }
    public static bool AreFriends(SaveData data, ulong first, ulong second)
    { ForbiddenService.RequireCurrent(data); return first != second && Relation(data.Forbidden!.Friends, first, second) == SocialRelationKind.Friend; }
    private static SocialRelationKind Relation(ForbiddenFriendGraph graph, ulong account, ulong peer) =>
        graph.Accepted.Any(row => Pair(row.FirstAccountId, row.SecondAccountId, account, peer)) ? SocialRelationKind.Friend :
        graph.Pending.Any(row => row.RequesterAccountId == account && row.RecipientAccountId == peer) ? SocialRelationKind.OutgoingRequest :
        graph.Pending.Any(row => row.RequesterAccountId == peer && row.RecipientAccountId == account) ? SocialRelationKind.IncomingRequest : SocialRelationKind.None;
    private static bool Pair(ulong first, ulong second, ulong account, ulong peer) => first == Math.Min(account, peer) && second == Math.Max(account, peer);
    private static int Count(ForbiddenFriendGraph graph, ulong account) => graph.Accepted.Count(row => row.FirstAccountId == account || row.SecondAccountId == account);
    private SocialPeerState Peer(SaveData data, ulong account, ulong peer, DateTimeOffset? observedAt = null)
    {
        var result = new SocialPeerState { Player = Summary(data, peer), Relation = Relation(data.Forbidden!.Friends, account, peer) };
        if (data.FriendEnergy is { } energy)
        {
            result.Relation = EnergyRelation(data.Forbidden.Friends, energy, account, peer);
            var flags = GiftFlags(energy, account, peer, Day((observedAt ?? clock.GetUtcNow()).ToUnixTimeMilliseconds()));
            result.EnergySentToday = flags.Sent; result.EnergyClaimable = flags.Claimable;
        }
        return result;
    }
    internal SocialBaseline Project(SaveData data, ulong accountId, DateTimeOffset? observedAt = null) =>
        Project(data, accountId, EnterWorldResponse.Parser.ParseFrom(Role(data, accountId).World), observedAt);

    internal SocialBaseline Project(SaveData data, ulong accountId, EnterWorldResponse world, DateTimeOffset? observedAt = null)
    {
        var baseline = world.Social.Clone(); var graph = data.Forbidden!.Friends;
        if (data.Chat is not null) baseline.ChatAccess = ChatService.ProjectAccess(world);
        baseline.Friends.Clear(); baseline.IncomingRequests.Clear();
        baseline.FriendLimit = 70;
        baseline.Friends.Add(graph.Accepted.Where(row => row.FirstAccountId == accountId || row.SecondAccountId == accountId)
            .Select(row => row.FirstAccountId == accountId ? row.SecondAccountId : row.FirstAccountId).Order()
            .Select(id => new FriendEntry { Player = Summary(data, id) }));
        baseline.IncomingRequests.Add(graph.Pending.Where(row => row.RecipientAccountId == accountId).OrderBy(row => row.Sequence).Select(row => Summary(data, row.RequesterAccountId)));
        if (data.FriendEnergy is { } energy)
        {
            var day = Day((observedAt ?? clock.GetUtcNow()).ToUnixTimeMilliseconds());
            if (baseline.BusinessDay > day) throw new InvalidDataException("Social projection business day moved backwards.");
            baseline.BusinessDay = day; baseline.EnergyClaimTotal = DailyEnergyLimit; baseline.EnergyClaimRemaining = Remaining(energy, accountId, day);
            baseline.Blacklist.Clear(); baseline.Blacklist.Add(energy.Blocks.Where(row => row.AccountId == accountId).OrderBy(row => row.TargetId).Select(row => Summary(data, row.TargetId)));
            foreach (var friend in baseline.Friends) { var flags = GiftFlags(energy, accountId, friend.Player.PlayerId, day); friend.EnergySentToday = flags.Sent; friend.EnergyClaimable = flags.Claimable; }
        }
        return baseline;
    }
    internal PublicPlayerSummary Summary(SaveData data, ulong accountId)
    {
        var account = Role(data, accountId);
        var observed = account.ObservedWorldInteractionAtMs is { } actual ? actual : 0;
        var world = EnterWorldResponse.Parser.ParseFrom(account.World); var role = world.Profile.Baseline.Role;
        var main = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Single(hero => hero.HeroInstanceId == 1);
        return new() { PlayerId = role.PlayerId, Name = role.Name, GuildName = GuildService.CurrentGuildName(data, accountId), AvatarId = role.AvatarId, AvatarFrameId = TitleService.CurrentAvatarFrameId(account), Level = role.Level,
            VipLevel = world.Profile.Baseline.VipLevel, Quality = growth.PartnerBattle.Appearance(main.HeroDefinitionId, main.BreakthroughLevel, main.AscensionLevel).DisplayQuality,
            CombatPower = world.Formation.Baseline.CombatPower, LastSeenAtMs = observed };
        // A recorded interaction is not an assertion of a still-live connection.
        // No background event, migration or another player's lookup updates it.
    }
    private static AccountRecord Role(SaveData data, ulong id) => data.Accounts.SingleOrDefault(account => account.AccountId == id && account.World is not null)
        ?? throw Reject(ResultCode.InvalidRoleSelection, "The peer is not an actual role in this local server's only zone1.");
    private static ulong ByName(SaveData data, string name)
    {
        var matches = data.Accounts.Where(account => account.World is not null && EnterWorldResponse.Parser.ParseFrom(account.World).Profile.Baseline.Role.Name == name).ToArray();
        if (matches.Length != 1) throw Reject(ResultCode.InvalidRoleSelection, "Exact role name is absent or ambiguous; use the actual player identity.");
        return matches[0].AccountId;
    }
    private static ByteString Operation(IMessage message) => message switch
    { SendFriendRequestRequest value => value.OpId, ResolveFriendRequestRequest value => value.OpId, ChangeSocialRelationRequest value => value.OpId,
        _ => throw new InvalidDataException("Unsupported actual friend mutation type.") };
    private static IMessage Response(ushort command, ByteString op, SocialPeerState peer, bool replayed) => command switch
    { 125 => new SendFriendRequestResponse { OpId = op, Peer = peer, Replayed = replayed }, 126 => new ResolveFriendRequestResponse { OpId = op, Peer = peer, Replayed = replayed },
        127 => new ChangeSocialRelationResponse { OpId = op, Peer = peer, Replayed = replayed }, _ => throw new InvalidDataException("Unknown actual friend command.") };

    public static void ValidateOperationSource(OperationRecord operation, ushort command)
    {
        var r = operation.ForbiddenFriendReceipt;
        if (command is not (125 or 126 or 127) || r is null || operation.ReceiptFormat != Version || operation.ForbiddenRuleVersion != Version ||
            operation.ForbiddenSourceSha256 != ForbiddenCatalog.ManifestSha256 || operation.ForbiddenReceipt is not null || r.Command != command ||
            r.AccountId == 0 || r.TargetAccountId == 0 || r.AccountId == r.TargetAccountId || r.Sequence == 0 || r.AtMs <= 0 ||
            r.Before is null || r.After is null || r.Before.NextSequence != r.Sequence || r.After.NextSequence != checked(r.Sequence + 1) ||
            r.BeforeAccounts is null || r.AfterAccounts is null || r.BeforeAccounts.Length != 2 || r.AfterAccounts.Length != 2 ||
            !r.BeforeAccounts.Select(account => account.AccountId).SequenceEqual(new[] { r.AccountId, r.TargetAccountId }) ||
            !r.AfterAccounts.Select(account => account.AccountId).SequenceEqual(new[] { r.AccountId, r.TargetAccountId }) ||
            r.AtMs != operation.CommittedAtMs || Hash(r.Request) != operation.RequestSha256 || !r.Response.AsSpan().SequenceEqual(operation.Response))
            throw new InvalidDataException("Real-friend receipt lost exact command/source/accounts/sequence/request/response closure.");
        IMessage request = command switch { 125 => SendFriendRequestRequest.Parser.ParseFrom(r.Request), 126 => ResolveFriendRequestRequest.Parser.ParseFrom(r.Request), _ => ChangeSocialRelationRequest.Parser.ParseFrom(r.Request) };
        var targetRole = EnterWorldResponse.Parser.ParseFrom(r.BeforeAccounts[1].World).Profile.Baseline.Role;
        var invalidTarget = request switch
        {
            SendFriendRequestRequest value => value.TargetPlayerId == 0 ? string.IsNullOrEmpty(value.TargetName) || value.TargetName != targetRole.Name : value.TargetPlayerId != r.TargetAccountId || value.TargetName.Length != 0,
            ResolveFriendRequestRequest value => value.RequesterPlayerId != r.TargetAccountId || value.Decision is not (FriendRequestDecision.Accept or FriendRequestDecision.Refuse),
            ChangeSocialRelationRequest value => value.TargetPlayerId != r.TargetAccountId || value.Action != SocialRelationAction.DeleteFriend,
            _ => true
        };
        var (op, peer, replayed) = command switch
        {
            125 => Read(SendFriendRequestResponse.Parser.ParseFrom(r.Response)),
            126 => Read(ResolveFriendRequestResponse.Parser.ParseFrom(r.Response)),
            _ => Read(ChangeSocialRelationResponse.Parser.ParseFrom(r.Response))
        };
        if (invalidTarget || op != Operation(request) || replayed || peer?.Player is null || peer.Player.PlayerId != r.TargetAccountId ||
            peer.Relation != Relation(r.After, r.AccountId, r.TargetAccountId))
            throw new InvalidDataException("Real-friend frozen request/response lost its actual target, action, exact echo or relationship.");
        var expected = Clone(r.Before);
        Apply(expected, command, r.AccountId, r.TargetAccountId, request is ResolveFriendRequestRequest resolve ? resolve.Decision : FriendRequestDecision.Unspecified, r.AtMs);
        expected.NextSequence = checked(r.Sequence + 1);
        if (Operation(request).Length != 16 || !Same(expected, r.After)) throw new InvalidDataException("Real-friend frozen graph cannot reproduce its actual source transition.");
        for (var index = 0; index < 2; index++)
        {
            var before = Clone(r.BeforeAccounts[index]); var after = r.AfterAccounts[index];
            var world = EnterWorldResponse.Parser.ParseFrom(before.World); var actual = EnterWorldResponse.Parser.ParseFrom(after.World);
            world.Social = actual.Social.Clone(); before.World = world.ToByteArray();
            if (!Same(before, after)) throw new InvalidDataException("Pure real-friend mutation changed a non-social domain or unreplied recovery anchor.");
        }
        static (ByteString Op, SocialPeerState Peer, bool Replayed) Read(IMessage response) => response switch
        { SendFriendRequestResponse value => (value.OpId, value.Peer, value.Replayed), ResolveFriendRequestResponse value => (value.OpId, value.Peer, value.Replayed),
            ChangeSocialRelationResponse value => (value.OpId, value.Peer, value.Replayed), _ => throw new InvalidDataException("Unknown real-friend response type.") };
    }
    public static void ValidateShape(SaveData data)
    {
        if (data.Forbidden is null) return;
        var graph = data.Forbidden.Friends;
        if (graph is null || graph.NextSequence == 0 || graph.Accepted is null || graph.Pending is null)
            throw new InvalidDataException("Actual friendship graph lost explicit initialization or its persistent sequence.");
        var roleIds = data.Accounts.Where(account => account.World is not null).Select(account => account.AccountId).ToHashSet(); var pairs = new HashSet<(ulong, ulong)>();
        foreach (var row in graph.Accepted)
            if (row.FirstAccountId >= row.SecondAccountId || !roleIds.Contains(row.FirstAccountId) || !roleIds.Contains(row.SecondAccountId) ||
                row.Sequence == 0 || row.Sequence >= graph.NextSequence || row.AcceptedAtMs <= 0 || !pairs.Add((row.FirstAccountId, row.SecondAccountId)))
                throw new InvalidDataException("Mutual friendship has a duplicate, non-role, self, foreign or missing-source identity.");
        foreach (var row in graph.Pending)
            if (row.RequesterAccountId == row.RecipientAccountId || !roleIds.Contains(row.RequesterAccountId) || !roleIds.Contains(row.RecipientAccountId) ||
                row.Sequence == 0 || row.Sequence >= graph.NextSequence || row.RequestedAtMs <= 0 || !pairs.Add((Math.Min(row.RequesterAccountId, row.RecipientAccountId), Math.Max(row.RequesterAccountId, row.RecipientAccountId))))
                throw new InvalidDataException("Pending friendship overlaps a real relationship or lost its actual requester/recipient.");
        if (roleIds.Any(id => Count(graph, id) > 70)) throw new InvalidDataException("A real role exceeds the source70-friend limit.");
        var receipts = data.Operations.Where(pair => pair.Value.ForbiddenFriendReceipt is not null || pair.Value.FriendEnergyReceipt is not null).OrderBy(pair => pair.Value.ForbiddenFriendReceipt?.Sequence ?? pair.Value.FriendEnergyReceipt!.Sequence).ToArray();
        FriendEnergyState? expectedEnergy = data.FriendEnergy is null ? null : new() { Version = data.FriendEnergy.Version, Activation = Clone(data.FriendEnergy.Activation), Blocks = [], Gifts = [] };
        var expected = new ForbiddenFriendGraph { NextSequence = 1, Accepted = [], Pending = [] };
        foreach (var (key, operation) in receipts)
        {
            if (operation.FriendEnergyReceipt is { } energyReceipt)
            {
                ValidateEnergyOperation(operation, energyReceipt.Command);
                if (expectedEnergy is null || energyReceipt.Sequence < expectedEnergy.Activation.InitialGraphSequence || !Same(expectedEnergy, energyReceipt.Before) ||
                    energyReceipt.Sequence != expected.NextSequence || !Same(expected, energyReceipt.BeforeGraph) ||
                    key != $"{energyReceipt.AccountId}/{energyReceipt.Command}/{Convert.ToHexString(EnergyOperation(ParseEnergyRequest(energyReceipt.Request, energyReceipt.Command)).Span)}")
                    throw new InvalidDataException("Canonical social-energy history was deleted, reordered, duplicated or moved across activation.");
                expected = energyReceipt.AfterGraph; expectedEnergy = energyReceipt.After; continue;
            }
            var r = operation.ForbiddenFriendReceipt!; ValidateOperationSource(operation, r.Command);
            if (expectedEnergy is not null && r.Sequence >= expectedEnergy.Activation.InitialGraphSequence)
                throw new InvalidDataException("A new social transition was downgraded to the historical friend-only version.");
            IMessage request = r.Command switch { 125 => SendFriendRequestRequest.Parser.ParseFrom(r.Request), 126 => ResolveFriendRequestRequest.Parser.ParseFrom(r.Request), _ => ChangeSocialRelationRequest.Parser.ParseFrom(r.Request) };
            if (r.Sequence != expected.NextSequence || !Same(expected, r.Before) || key != $"{r.AccountId}/{r.Command}/{Convert.ToHexString(Operation(request).Span)}")
                throw new InvalidDataException("Canonical friend history was deleted, moved, duplicated or rolled back.");
            expected = r.After;
        }
        if (!Same(expected, graph)) throw new InvalidDataException("Current real-friend graph differs from its complete canonical source history.");
        if (!Same(expectedEnergy, data.FriendEnergy)) throw new InvalidDataException("Current gifts/blacklist differ from complete canonical social source facts.");
    }
    private static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value))!;
    private static bool Same<T>(T first, T second) => JsonSerializer.SerializeToUtf8Bytes(first).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(second));
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
