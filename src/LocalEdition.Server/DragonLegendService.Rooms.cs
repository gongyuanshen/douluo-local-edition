using System.Globalization;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.DragonLegend.V1;

namespace LocalEdition.Server;

public sealed partial class DragonLegendService
{
    private void ApplyRoomAction(DragonLegendWorldState state, ulong id, ExecuteDragonLegendRequest request,
        DragonLegendExpectation expected, ulong sequence, long at, ulong chatWatermark,
        IReadOnlyList<ulong>? quickOnlineEligible = null, IReadOnlyList<FriendEnergyBlock>? blocks = null, bool teamP2bActive = false,
        bool botFillActive = false)
    {
        switch (request.Action)
        {
            case "advance":
            case "advance-timeouts":
                AdvanceRooms(state, at, chatWatermark);
                return;
            case "create-team":
            {
                RequireUnassigned(state, id);
                var teamId = checked((uint)sequence);
                var team = new DragonLegendTeamRecord { Leader = id, Open = true, CreatedAtMs = at, UpdatedAtMs = at };
                state.Teams.Add(teamId, team);
                Join(state, teamId, team, id, sequence, at, chatWatermark);
                return;
            }
            case "auto-match":
            {
                RequireUnassigned(state, id);
                var (teamId, team) = state.Teams.Where(pair => pair.Value.Open && pair.Value.Members.Count < TeamSize && pair.Value.Queue is null)
                    .OrderBy(pair => pair.Value.CreatedAtMs).ThenBy(pair => pair.Key).FirstOrDefault();
                if (team is null) throw Reject(RoomUnavailable, "没有开放且有空席的龙神传说队伍。");
                Join(state, teamId, team, id, sequence, at, chatWatermark);
                return;
            }
            case "mute-invitations":
            {
                if (!teamP2bActive) throw Reject(ResultCode.UnsupportedCommand, "该龙神传说功能尚未显式启用。");
                if (!state.Players.TryGetValue(id, out var player))
                {
                    player = new();
                    state.Players.Add(id, player);
                }
                player.InvitationsMuted = request.Selection == 1;
                if (player.InvitationsMuted)
                {
                    foreach (var key in state.Invites.Where(pair => pair.Value.Target == id).Select(pair => pair.Key).ToArray())
                        state.Invites.Remove(key);
                }
                return;
            }
            case "respond-invite":
            {
                var offer = InviteFor(state, request.TargetUuid, id);
                if (Expired(offer, at) || !state.Teams.TryGetValue(offer.TeamId, out var team))
                    throw Reject(InvalidTarget, "龙神传说邀请已到期或队伍已解散。");
                state.Invites.Remove(request.TargetUuid);
                if (request.Selection == 0) return;
                RequireUnassigned(state, id);
                if (team.Members.Count == TeamSize || team.Queue is not null)
                    throw Reject(RoomUnavailable, "龙神传说队伍已满或已开始匹配。");
                Join(state, offer.TeamId, team, id, sequence, at, chatWatermark);
                return;
            }
            case "claim-result":
                if (state.Players.GetValueOrDefault(id)?.Pending != request.TargetId) throw InvalidBattle();
                return;
            case "confirm-result":
                ConfirmBattle(state, id, request.TargetId, at);
                return;
        }

        var leaderOnly = request.Action is "set-room" or "kick" or "change-position" or "start-battle" or "cancel-match" or "quick-invite";
        var current = ScopedTeam(state, id, expected, leaderOnly);
        switch (request.Action)
        {
            case "set-room":
                current.Open = request.Selection == 1;
                break;
            case "invite":
            {
                var target = ParseId(request.TargetId);
                RequireUnassigned(state, target);
                if (current.Members.Count == TeamSize) throw Reject(RoomUnavailable, "龙神传说队伍已满。");
                if (state.Invites.Values.Any(offer => offer.TeamId == expected.TeamId && offer.Target == target))
                    throw Reject(Changed, "该好友已有此队伍的未处理邀请。");
                state.Invites.Add("dl-invite-" + Number(sequence), new(expected.TeamId, id, expected.MembershipGeneration, target, at));
                if (!teamP2bActive)
                    current.LatestInviteAtMs = at;
                break;
            }
            case "quick-invite":
            {
                if (!teamP2bActive) throw Reject(ResultCode.UnsupportedCommand, "该龙神传说功能尚未显式启用。");
                if (current.Members.Count == TeamSize || current.Queue is not null)
                    throw Reject(RoomUnavailable, "龙神传说队伍已满或正在匹配中。");
                if (current.LatestInviteAtMs != 0 && at - current.LatestInviteAtMs < QuickInviteCooldownMs)
                    throw Reject(Changed, "邀请太频繁，1分钟内不能重复邀请。");
                foreach (var targetId in quickOnlineEligible ?? [])
                {
                    if (targetId == id || FindTeam(state, targetId).Value is not null) continue;
                    if (state.Players.TryGetValue(targetId, out var targetPlayer) && targetPlayer.InvitationsMuted) continue;
                    if (IsBlocked(blocks, id, targetId)) continue;
                    foreach (var oldKey in state.Invites.Where(p => p.Value.TeamId == expected.TeamId && p.Value.Target == targetId).Select(p => p.Key).ToArray())
                        state.Invites.Remove(oldKey);
                    state.Invites.Add(QuickInviteKey(sequence, targetId),
                        new(expected.TeamId, id, expected.MembershipGeneration, targetId, at, Broadcast: true));
                }
                current.LatestInviteAtMs = at;
                break;
            }
            case "leave":
                Depart(state, expected.TeamId, current, id, at, chatWatermark);
                return;
            case "kick":
            {
                var target = ParseId(request.TargetId);
                if (target == id || !current.Members.ContainsKey(target))
                    throw Reject(InvalidTarget, "只能踢出当前队伍的其他成员。");
                Depart(state, expected.TeamId, current, target, at, chatWatermark);
                return;
            }
            case "change-position":
            {
                var source = current.Members.Values.SingleOrDefault(member => member.Position == request.Count) ??
                    throw Reject(InvalidTarget, "原出战位置已空。");
                var target = current.Members.Values.SingleOrDefault(member => member.Position == request.Selection);
                if (target is not null) target.Position = request.Count;
                source.Position = request.Selection;
                ClearReadiness(current);
                break;
            }
            case "ready":
            {
                if (current.Leader == id) throw Reject(Changed, "龙神传说队长直接发起匹配。");
                var member = current.Members[id];
                if (request.Selection == 0 && current.Queue is not null) ClearReadiness(current);
                else
                {
                    member.Ready = request.Selection == 1;
                    current.FightDeadlineAtMs = AllReady(current) && current.Queue is null
                        ? current.FightDeadlineAtMs == 0 ? checked(at + FightDeadlineMs) : current.FightDeadlineAtMs
                        : 0;
                }
                break;
            }
            case "start-battle":
                if (AllReady(current))
                {
                    if (current.Queue is not null || current.FightDeadlineAtMs <= at)
                        throw Reject(Changed, "当前龙神传说队伍不再处于可开战状态。");
                }
                else if (botFillActive && DragonLegendBotFill.PartialReady(current))
                {
                    // F29: one to four real roles queue without the full-team countdown; empty seats are filled after the wait.
                    if (current.Queue is not null) throw Reject(Changed, "当前龙神传说队伍不再处于可开战状态。");
                    RequirePartialStart(state, current, at);
                }
                else throw Reject(RoomUnavailable, botFillActive
                    ? "其余真人队员均已准备后才能开战，空席由机器人补齐。"
                    : "需要五名队员，且四名非队长队员均已准备。");
                current.Queue = new("dl-queue-" + Number(sequence), at, checked(at + QueueLifetimeMs));
                current.FightDeadlineAtMs = 0;
                break;
            case "cancel-match":
                if (current.Queue is not { } queue || queue.Id != expected.QueueId)
                    throw Reject(Changed, "龙神传说本次排队已经结束。");
                ClearReadiness(current);
                break;
            default:
                throw new InvalidOperationException($"Validated DragonLegend action {request.Action} has no mutation.");
        }
        current.UpdatedAtMs = at;
    }

    private static bool AllReady(DragonLegendTeamRecord team) =>
        team.Members.Count == TeamSize && team.Members.All(pair => pair.Key == team.Leader || pair.Value.Ready);

    private static void ClearReadiness(DragonLegendTeamRecord team)
    {
        team.Queue = null;
        team.FightDeadlineAtMs = 0;
        foreach (var member in team.Members.Values) member.Ready = false;
    }

    private IEnumerable<KeyValuePair<uint, DragonLegendTeamRecord>> EligibleQueues(DragonLegendWorldState state, HashSet<ulong> connected) =>
        state.Teams.Where(pair => pair.Value.Queue is not null && pair.Value.Members.Count == TeamSize &&
                pair.Value.Members.Keys.All(connected.Contains) && CanMatch(state, pair.Value))
            .OrderBy(pair => pair.Value.Queue!.EnqueuedAtMs).ThenBy(pair => pair.Key);

    private static void Join(DragonLegendWorldState state, uint teamId, DragonLegendTeamRecord team, ulong id,
        ulong sequence, long at, ulong chatWatermark)
    {
        var position = Enumerable.Range(1, TeamSize).Select(value => (uint)value)
            .First(value => team.Members.Values.All(member => member.Position != value));
        team.Members.Add(id, new() { Generation = sequence, Position = position });
        state.Memberships.Add(sequence, new(teamId, id, at, chatWatermark));
        foreach (var key in state.Invites.Where(pair => pair.Value.Target == id).Select(pair => pair.Key).ToArray())
            state.Invites.Remove(key);
        ClearReadiness(team);
        team.UpdatedAtMs = at;
    }

    private static void Depart(DragonLegendWorldState state, uint teamId, DragonLegendTeamRecord team, ulong id, long at, ulong chatWatermark)
    {
        var generation = team.Members[id].Generation;
        state.Memberships[generation] = state.Memberships[generation] with { LeftAtMs = at, LeftAfterChatSequence = chatWatermark };
        team.Members.Remove(id);
        foreach (var key in state.Invites.Where(pair => pair.Value.TeamId == teamId &&
                    (team.Members.Count == 0 || pair.Value.Inviter == id)).Select(pair => pair.Key).ToArray())
            state.Invites.Remove(key);
        if (team.Members.Count == 0)
        {
            state.Teams.Remove(teamId);
            return;
        }
        if (id == team.Leader) team.Leader = team.Members.MinBy(pair => pair.Value.Position).Key;
        ClearReadiness(team);
        team.UpdatedAtMs = at;
    }

    private static void AdvanceRooms(DragonLegendWorldState state, long at, ulong chatWatermark)
    {
        foreach (var (teamId, team) in state.Teams.OrderBy(pair => pair.Key).ToArray())
        {
            if (team.FightDeadlineAtMs != 0 && team.FightDeadlineAtMs <= at)
                Depart(state, teamId, team, team.Leader, at, chatWatermark);
            else if (team.Queue is { } queue && queue.ExpiresAtMs <= at)
            {
                ClearReadiness(team);
                team.UpdatedAtMs = at;
            }
        }
        foreach (var key in state.Invites.Where(pair => Expired(pair.Value, at)).Select(pair => pair.Key).ToArray())
            state.Invites.Remove(key);
    }

    private static bool Due(DragonLegendTeamRecord team, long at) =>
        team.FightDeadlineAtMs != 0 && team.FightDeadlineAtMs <= at || team.Queue is { } queue && queue.ExpiresAtMs <= at;

    private static bool Expired(DragonLegendInviteRecord invite, long at) => invite.CreatedAtMs + InvitationLifetimeMs <= at;

    private static KeyValuePair<uint, DragonLegendTeamRecord> FindTeam(DragonLegendWorldState state, ulong id) =>
        state.Teams.SingleOrDefault(pair => pair.Value.Members.ContainsKey(id));

    private static void RequireUnassigned(DragonLegendWorldState state, ulong id)
    {
        if (FindTeam(state, id).Value is not null) throw Reject(Changed, "该角色已有龙神传说队伍。");
    }

    private static DragonLegendInviteRecord InviteFor(DragonLegendWorldState state, string inviteId, ulong id)
    {
        if (!state.Invites.TryGetValue(inviteId, out var invite) || invite.Target != id)
            throw Reject(InvalidTarget, "龙神传说邀请无效或不属于该角色。");
        return invite;
    }

    private static DragonLegendTeamRecord ScopedTeam(DragonLegendWorldState state, ulong id, DragonLegendExpectation expected, bool leader = false)
    {
        if (!state.Teams.TryGetValue(expected.TeamId, out var team) ||
            !team.Members.TryGetValue(id, out var member) || member.Generation != expected.MembershipGeneration)
            throw Reject(Changed, "龙神传说队伍或入队代际已经改变。");
        if (leader && team.Leader != id) throw Reject(NotLeader, "该操作仅限龙神传说队长。");
        return team;
    }

    internal static DragonLegendTeamChatScope? TeamChatScope(SaveData data, ulong id)
    {
        if (data.DragonLegend is not { } state) return null;
        var (teamId, team) = FindTeam(state, id);
        if (team is null) return null;
        var generation = team.Members[id].Generation;
        return new(teamId, generation, state.Memberships[generation].JoinedAfterChatSequence);
    }

    internal static bool HasHistoricalTeamChatScope(SaveData data, ulong accountId, uint teamId, ulong membershipGeneration,
        long sentAtMs, ulong sequence) =>
        data.DragonLegend is { } state && state.Memberships.TryGetValue(membershipGeneration, out var member) &&
        member.AccountId == accountId && member.TeamId == teamId &&
        member.JoinedAtMs <= sentAtMs && member.JoinedAfterChatSequence < sequence &&
        (member.LeftAtMs is null || sentAtMs <= member.LeftAtMs && sequence <= member.LeftAfterChatSequence);

    private static DragonLegendExpectation ValidateRequest(ExecuteDragonLegendRequest request, bool internalAction = false)
    {
        var scope = DragonLegendProtocol.Read(request);
        var expected = new ExecuteDragonLegendRequest { Action = request.Action, OperationId = request.OperationId };
        var scoped = true;
        switch (request.Action)
        {
            case "advance" or "advance-timeouts" when internalAction:
            case "create-team" or "auto-match":
                scoped = false;
                break;
            case "invite" or "kick" when PlayerId(request.TargetId):
                expected.TargetId = request.TargetId;
                break;
            case "ready" or "set-room" when request.Selection <= 1:
                expected.Selection = request.Selection;
                break;
            case "change-position" when request.Count is >= 1 and <= TeamSize &&
                request.Selection is >= 1 and <= TeamSize && request.Count != request.Selection:
                expected.Count = request.Count;
                expected.Selection = request.Selection;
                break;
            case "respond-invite" when NumberedId(request.TargetUuid, "dl-invite-") && request.Selection <= 1:
                scoped = false;
                expected.TargetUuid = request.TargetUuid;
                expected.Selection = request.Selection;
                break;
            case "claim-result" or "confirm-result" when PlayerId(request.TargetId):
                scoped = false;
                expected.TargetId = request.TargetId;
                break;
            case "start-battle" or "cancel-match" or "leave":
                break;
            case "buy-attempt" when request.Count is >= 1 and <= HighPurchaseLimit && request.Selection <= HighPurchaseLimit && PurchaseDay(request.TargetUuid):
                scoped = false;
                expected.Count = request.Count;
                expected.Selection = request.Selection;
                expected.TargetUuid = request.TargetUuid;
                break;
            case "buy-store-item" when request.Count is >= 1 and <= int.MaxValue &&
                DragonLegendShopCatalog.Contains(request.Selection) && PurchaseDay(request.TargetUuid) && ShopOrdinal(request.TargetId):
                scoped = false;
                expected.Count = request.Count;
                expected.Selection = request.Selection;
                expected.TargetUuid = request.TargetUuid;
                expected.TargetId = request.TargetId;
                break;
            case "quick-invite":
                break;
            case "mute-invitations" when request.Selection <= 1:
                scoped = false;
                expected.Selection = request.Selection;
                break;
            default:
                throw Reject(ResultCode.BadPayload, "无效的龙神传说操作或参数。");
        }
        if (request.OperationId.Length != 16 || scoped != (scope.TeamId != 0) ||
            (request.Action == "cancel-match" ? !NumberedId(scope.QueueId, "dl-queue-") : scope.QueueId.Length != 0) ||
            !request.Equals(DragonLegendProtocol.Bind(expected, scope)))
            throw Reject(ResultCode.BadPayload, "龙神传说操作需要 16 字节 ID 和对应的队伍、代际或队列字段。");
        return scope;
    }

    private static bool NumberedId(string id, string prefix) =>
        id.StartsWith(prefix, StringComparison.Ordinal) && PlayerId(id[prefix.Length..]);
    private static bool PlayerId(string id) => ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value) &&
        value != 0 && id == Number(value);
    private static ulong ParseId(string id) => ulong.Parse(id, CultureInfo.InvariantCulture);
}
