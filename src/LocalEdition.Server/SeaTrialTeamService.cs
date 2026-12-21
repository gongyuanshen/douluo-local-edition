using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.HiddenWeapon.V1;
using DLHH.Protocol.World.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;
using LocalEdition.PlayerActions;

namespace LocalEdition.Server;

public sealed partial class SeaTrialTeamService(
    ZoneRegistry registry,
    TimeProvider clock,
    string catalogRoot,
    DungeonEnemyCatalog enemies,
    Func<int, int> draw)
{
    public const string Version = "sea-trial-team-v1";
    public const string MirrorFeature = "seatrialteam";
    private const long OpenRoomLifetimeMs = 300_000;
    private const long SettledRoomLifetimeMs = 86_400_000;
    private const long InvitationLifetimeMs = 300_000;
    private const int MaxOnlinePlayersReturned = 50;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private readonly Lazy<SeaTrialCatalog> _catalog = new(() => new(catalogRoot, enemies));
    private readonly Lazy<AcquisitionRewards> _rewards = new(() => new(catalogRoot));
    private readonly Lazy<ArenaCatalog> _portraits = new(() => new(catalogRoot));
    private readonly object _mutations = new();

    public static bool IsLeaderReceipt(OperationRecord operation) =>
        operation.ReceiptFormat == Version && operation.SeaTrialTeamSettlement is not null;

    public static bool IsHomeReceipt(OperationRecord operation) =>
        operation.SeaTrialTeamSettlement is not null &&
        (IsLeaderReceipt(operation) ||
         (CrossFoundationService.IsMirrorReceipt(operation) &&
          operation.CrossMirrorReceipt?.Feature == MirrorFeature));

    public GetFeatureViewResponse GetView(uint callerZoneId, ulong accountId, GetFeatureViewRequest request)
    {
        if (request.Feature != SeaTrialTeamWire.Feature)
            throw Reject(ResultCode.BadPayload, "海神试炼组队视图特性键不匹配。");

        var homeZone = registry.RequireZone(callerZoneId);
        var crossPlayerId = CrossRoleKey.ForHomeRole(callerZoneId, accountId);

        if (request.View == "state")
        {
            RequireSeaTrialActivated(homeZone.Store, accountId);
            var stateDto = BuildStateDto(callerZoneId, crossPlayerId, clock.GetUtcNow(), replayed: false);
            return new GetFeatureViewResponse
            {
                ProjectionJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(stateDto))
            };
        }

        if (request.View.StartsWith("players:", StringComparison.Ordinal))
        {
            var stageText = request.View["players:".Length..];
            if (!uint.TryParse(stageText, NumberStyles.None, CultureInfo.InvariantCulture, out var stageId) ||
                !SeaTrialService.IsStage(stageId))
                throw Reject(ResultCode.BadPayload, "海神试炼组队在线列表关卡编号无效。");

            RequireSeaTrialActivated(homeZone.Store, accountId);
            var playersDto = ListOnlinePlayers(crossPlayerId, stageId, clock.GetUtcNow());
            return new GetFeatureViewResponse
            {
                ProjectionJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(playersDto))
            };
        }

        throw Reject(ResultCode.BadPayload, "未知的海神试炼组队视图：" + request.View);
    }

    public ExecuteFeatureActionResponse ExecuteAction(uint callerZoneId, ulong accountId, ExecuteFeatureActionRequest request)
    {
        if (request.Feature != SeaTrialTeamWire.Feature)
            throw Reject(ResultCode.BadPayload, "海神试炼组队操作特性键不匹配。");
        if (request.OperationId.Length != 16)
            throw Reject(ResultCode.BadPayload, "海神试炼组队操作需要 16 字节唯一操作标识。");

        var action = request.Action;
        if (action is not ("create" or "invite" or "respond" or "choose" or "reorder" or "kick" or "leave"))
            throw Reject(ResultCode.BadPayload, "未知的海神试炼组队操作：" + action);

        SeaTrialTeamActionRequestDto payload;
        try
        {
            payload = request.PayloadJson.IsEmpty
                ? new SeaTrialTeamActionRequestDto()
                : JsonSerializer.Deserialize<SeaTrialTeamActionRequestDto>(request.PayloadJson.Span, Json)
                  ?? throw new JsonException("Null payload.");
        }
        catch (JsonException)
        {
            throw Reject(ResultCode.BadPayload, "海神试炼组队操作参数 JSON 格式无效。");
        }

        var crossPlayerId = CrossRoleKey.ForHomeRole(callerZoneId, accountId);
        var raw = request.ToByteArray();
        var rawHash = FormationReceiptPolicy.Hash(raw);
        var crossOpKey = CrossOpKey(crossPlayerId, request.OperationId);

        lock (_mutations)
        {
            var now = clock.GetUtcNow();
            var ts = now.ToUnixTimeMilliseconds();
            var crossRead = registry.CrossStore.Read();
            if (crossRead.Operations.TryGetValue(crossOpKey, out var priorOp))
            {
                using var doc = JsonDocument.Parse(priorOp.Payload);
                var recordedHash = doc.RootElement.GetProperty("request_sha256").GetString();
                if (recordedHash != rawHash)
                    throw Reject(ResultCode.RequestConflict, "海神试炼组队操作 ID 已被其他参数使用。");
                var replayState = BuildStateDto(callerZoneId, crossPlayerId, now, replayed: true);
                return new ExecuteFeatureActionResponse
                {
                    ResultJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(replayState))
                };
            }

            var pushTargets = new HashSet<ulong>();
            switch (action)
            {
                case "create":
                    ExecuteCreate(callerZoneId, crossPlayerId, payload, crossOpKey, rawHash, now, ts, pushTargets);
                    break;
                case "invite":
                    ExecuteInvite(callerZoneId, crossPlayerId, payload, crossOpKey, rawHash, now, ts, pushTargets);
                    break;
                case "respond":
                    ExecuteRespond(callerZoneId, crossPlayerId, payload, crossOpKey, rawHash, now, ts, pushTargets);
                    break;
                case "choose":
                    ExecuteChoose(callerZoneId, crossPlayerId, payload, crossOpKey, rawHash, now, ts, pushTargets);
                    break;
                case "reorder":
                    ExecuteReorder(callerZoneId, crossPlayerId, payload, crossOpKey, rawHash, now, ts, pushTargets);
                    break;
                case "kick":
                    ExecuteKick(callerZoneId, crossPlayerId, payload, crossOpKey, rawHash, now, ts, pushTargets);
                    break;
                case "leave":
                    ExecuteLeave(callerZoneId, crossPlayerId, payload, crossOpKey, rawHash, now, ts, pushTargets);
                    break;
            }

            foreach (var target in pushTargets)
                registry.Sessions.EnqueuePush(target, SeaTrialTeamWire.PushCommandId, []);

            var resultState = BuildStateDto(callerZoneId, crossPlayerId, now, replayed: false);
            return new ExecuteFeatureActionResponse
            {
                ResultJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(resultState))
            };
        }
    }

    private void ExecuteCreate(
        uint callerZoneId, ulong playerId, SeaTrialTeamActionRequestDto payload,
        string crossOpKey, string rawHash, DateTimeOffset now, long ts, HashSet<ulong> pushTargets)
    {
        if (!SeaTrialService.IsStage(payload.stage_id))
            throw Reject(ResultCode.BadPayload, "海神试炼组队关卡编号无效。");

        var homeZone = registry.RequireZone(callerZoneId);
        var world = RequireStageEligibleWorld(homeZone.Store, playerId, payload.stage_id);
        var defaultChosen = DefaultChosenForLeader(world);

        registry.CrossStore.Commit(working =>
        {
            var state = EnsureState(working, ts);
            CleanupExpired(state, ts);
            if (FindActiveRoomForPlayer(state, playerId) is { } existing)
            {
                if (existing.Status == "ready")
                    throw Reject(ResultCode.GroupDupStateChanged, "您当前已在海神试炼队伍中。");
                throw Reject(ResultCode.GroupDupStateChanged, "您有尚未查看结算的海神试炼组队战报。");
            }

            var roomId = state.NextRoomId++;
            var seq = checked(++state.Sequence);
            var room = new CrossSeaTrialTeamRoom
            {
                RoomId = roomId,
                StageId = payload.stage_id,
                LeaderPlayerId = playerId,
                LeaderZoneId = callerZoneId,
                Version = 1,
                Status = "ready",
                CreatedAtMs = ts,
                ExpiresAtMs = ts + OpenRoomLifetimeMs,
                Chosen = defaultChosen,
                Members = [new CrossSeaTrialTeamMember { PlayerId = playerId, ZoneId = callerZoneId, JoinedAtMs = ts }],
                ClaimedPlayerIds = []
            };
            state.Rooms[RoomKey(roomId)] = room;
            state.ObservedAtMs = Math.Max(state.ObservedAtMs, ts);
            RecordCrossAction(working, crossOpKey, ts, "create", seq, roomId, playerId, rawHash);
            return true;
        });
        _ = now;
        _ = pushTargets;
    }

    private void ExecuteInvite(
        uint callerZoneId, ulong playerId, SeaTrialTeamActionRequestDto payload,
        string crossOpKey, string rawHash, DateTimeOffset now, long ts, HashSet<ulong> pushTargets)
    {
        if (payload.room_id == 0 || payload.target_player_id == 0 || payload.target_player_id == playerId)
            throw Reject(ResultCode.BadPayload, "海神试炼组队邀请参数无效。");
        if (!CrossRoleKey.TryDecode(payload.target_player_id, out var targetZoneId, out _, out _) ||
            !registry.TryGetZone(targetZoneId, out var targetZone))
            throw Reject(ResultCode.ActivityUnavailable, "受邀玩家所在区服不存在。");
        if (!registry.Sessions.IsOnline(payload.target_player_id))
            throw Reject(ResultCode.GroupDupStateChanged, "对方当前不在线，无法邀请。");

        // Pre-read room stage to validate target's stage eligibility outside CrossStore commit lock
        uint stageId;
        var preCross = registry.CrossStore.Read();
        if (preCross.SeaTrialTeam is null || !preCross.SeaTrialTeam.Rooms.TryGetValue(RoomKey(payload.room_id), out var preRoom) ||
            preRoom.Status != "ready" || preRoom.LeaderPlayerId != playerId)
            throw Reject(ResultCode.GroupDupStateChanged, "队伍不存在或已变更。");
        stageId = preRoom.StageId;

        _ = RequireStageEligibleWorld(targetZone!.Store, payload.target_player_id, stageId);

        registry.CrossStore.Commit(working =>
        {
            var state = EnsureState(working, ts);
            CleanupExpired(state, ts);
            var room = RequireOpenLeaderRoom(state, payload.room_id, playerId, payload.version);
            if (room.Members.Count >= 3)
                throw Reject(ResultCode.GroupDupStateChanged, "海神试炼队伍人数已满（最多 3 人）。");
            if (room.Members.Any(m => m.PlayerId == payload.target_player_id))
                throw Reject(ResultCode.GroupDupStateChanged, "该玩家已在当前队伍中。");
            if (FindActiveRoomForPlayer(state, payload.target_player_id) is { Status: "ready" })
                throw Reject(ResultCode.GroupDupStateChanged, "该玩家当前正在其他队伍中。");

            // Replace any older pending invitation from the same room to the same target
            foreach (var oldKey in state.Invitations
                .Where(kv => kv.Value.RoomId == room.RoomId && kv.Value.TargetPlayerId == payload.target_player_id)
                .Select(kv => kv.Key).ToArray())
            {
                state.Invitations.Remove(oldKey);
            }

            var invSeq = state.NextInvitationSeq++;
            var invId = string.Create(CultureInfo.InvariantCulture, $"st-inv-{room.RoomId}-{invSeq}");
            state.Invitations[invId] = new CrossSeaTrialTeamInvitation
            {
                InvitationId = invId,
                RoomId = room.RoomId,
                StageId = room.StageId,
                SenderPlayerId = playerId,
                SenderZoneId = callerZoneId,
                TargetPlayerId = payload.target_player_id,
                TargetZoneId = targetZoneId,
                CreatedAtMs = ts,
                ExpiresAtMs = Math.Min(room.ExpiresAtMs, ts + InvitationLifetimeMs)
            };
            var seq = checked(++state.Sequence);
            state.ObservedAtMs = Math.Max(state.ObservedAtMs, ts);
            RecordCrossAction(working, crossOpKey, ts, "invite", seq, room.RoomId, playerId, rawHash);
            return true;
        });

        pushTargets.Add(payload.target_player_id);
        _ = now;
    }

    private void ExecuteRespond(
        uint callerZoneId, ulong playerId, SeaTrialTeamActionRequestDto payload,
        string crossOpKey, string rawHash, DateTimeOffset now, long ts, HashSet<ulong> pushTargets)
    {
        if (string.IsNullOrWhiteSpace(payload.invitation_id))
            throw Reject(ResultCode.BadPayload, "缺少海神试炼组队邀请编号。");

        var preCross = registry.CrossStore.Read();
        if (preCross.SeaTrialTeam is null ||
            !preCross.SeaTrialTeam.Invitations.TryGetValue(payload.invitation_id, out var preInv) ||
            preInv.TargetPlayerId != playerId)
            throw Reject(ResultCode.GroupDupStateChanged, "该海神试炼组队邀请已失效。");

        EnterWorldResponse? joinerWorld = null;
        if (payload.accept)
        {
            var homeZone = registry.RequireZone(callerZoneId);
            joinerWorld = RequireStageEligibleWorld(homeZone.Store, playerId, preInv.StageId);
        }

        ulong[] notifyMembers = [];
        registry.CrossStore.Commit(working =>
        {
            var state = EnsureState(working, ts);
            CleanupExpired(state, ts);
            if (!state.Invitations.TryGetValue(payload.invitation_id, out var inv) || inv.TargetPlayerId != playerId)
                throw Reject(ResultCode.GroupDupStateChanged, "该海神试炼组队邀请已过期或取消。");

            state.Invitations.Remove(payload.invitation_id);
            var seq = checked(++state.Sequence);
            state.ObservedAtMs = Math.Max(state.ObservedAtMs, ts);

            if (!payload.accept)
            {
                notifyMembers = [inv.SenderPlayerId];
                RecordCrossAction(working, crossOpKey, ts, "respond-decline", seq, inv.RoomId, playerId, rawHash);
                return true;
            }

            if (!state.Rooms.TryGetValue(RoomKey(inv.RoomId), out var room) || room.Status != "ready")
                throw Reject(ResultCode.GroupDupStateChanged, "目标海神试炼队伍已解散或已开战。");
            if (room.Members.Count >= 3)
                throw Reject(ResultCode.GroupDupStateChanged, "目标海神试炼队伍人数已满。");
            if (FindActiveRoomForPlayer(state, playerId) is { } existing)
            {
                if (existing.Status == "ready")
                    throw Reject(ResultCode.GroupDupStateChanged, "您当前已在海神试炼队伍中。");
                throw Reject(ResultCode.GroupDupStateChanged, "您有尚未查看结算的海神试炼组队战报。");
            }

            var newIndex = room.Members.Count;
            room.Members.Add(new CrossSeaTrialTeamMember
            {
                PlayerId = playerId,
                ZoneId = callerZoneId,
                JoinedAtMs = ts
            });
            // Auto-fill any empty hero slots or hidden weapon slot from the newly joined teammate
            FillEmptyChosenFromMember(room.Chosen, joinerWorld!, (uint)newIndex);
            room.Version = checked(room.Version + 1);
            room.ExpiresAtMs = Math.Max(room.ExpiresAtMs, ts + OpenRoomLifetimeMs);

            // Clear any other pending invitations to the same target for this room
            foreach (var dupKey in state.Invitations
                .Where(kv => kv.Value.RoomId == room.RoomId && kv.Value.TargetPlayerId == playerId)
                .Select(kv => kv.Key).ToArray())
            {
                state.Invitations.Remove(dupKey);
            }

            notifyMembers = room.Members.Select(m => m.PlayerId).ToArray();
            RecordCrossAction(working, crossOpKey, ts, "respond-accept", seq, room.RoomId, playerId, rawHash);
            return true;
        });

        foreach (var memberId in notifyMembers) pushTargets.Add(memberId);
        _ = now;
    }

    private void ExecuteChoose(
        uint callerZoneId, ulong playerId, SeaTrialTeamActionRequestDto payload,
        string crossOpKey, string rawHash, DateTimeOffset now, long ts, HashSet<ulong> pushTargets)
    {
        if (payload.room_id == 0 || payload.version == 0 || payload.chosen is not { Length: 7 })
            throw Reject(ResultCode.BadPayload, "海神试炼布阵参数必须包含 6 个魂师位和 1 个暗器位。");

        var preCross = registry.CrossStore.Read();
        if (preCross.SeaTrialTeam is null || !preCross.SeaTrialTeam.Rooms.TryGetValue(RoomKey(payload.room_id), out var preRoom) ||
            preRoom.Status != "ready" || preRoom.LeaderPlayerId != playerId)
            throw Reject(ResultCode.GroupDupStateChanged, "队伍不存在或只有队长可以布阵。");
        if (preRoom.Version != payload.version)
            throw Reject(ResultCode.GroupDupStateChanged, "队伍状态已变化，请刷新后再布阵。");

        var memberWorlds = LoadMemberWorlds(preRoom.Members);
        ValidateChosenLineup(payload.chosen, preRoom.Members, memberWorlds);

        ulong[] notifyMembers = [];
        registry.CrossStore.Commit(working =>
        {
            var state = EnsureState(working, ts);
            CleanupExpired(state, ts);
            var room = RequireOpenLeaderRoom(state, payload.room_id, playerId, payload.version);
            room.Chosen = payload.chosen.ToArray();
            room.Version = checked(room.Version + 1);
            var seq = checked(++state.Sequence);
            state.ObservedAtMs = Math.Max(state.ObservedAtMs, ts);
            notifyMembers = room.Members.Select(m => m.PlayerId).ToArray();
            RecordCrossAction(working, crossOpKey, ts, "choose", seq, room.RoomId, playerId, rawHash);
            return true;
        });

        foreach (var memberId in notifyMembers) pushTargets.Add(memberId);
        _ = callerZoneId;
        _ = now;
    }

    private void ExecuteReorder(
        uint callerZoneId, ulong playerId, SeaTrialTeamActionRequestDto payload,
        string crossOpKey, string rawHash, DateTimeOffset now, long ts, HashSet<ulong> pushTargets)
    {
        if (payload.room_id == 0 || payload.version == 0 ||
            payload.position_one is < 1 or > 6 || payload.position_two is < 1 or > 6 ||
            payload.position_one == payload.position_two)
            throw Reject(ResultCode.BadPayload, "海神试炼换位参数必须是 1–6 中两个不同位置。");

        ulong[] notifyMembers = [];
        registry.CrossStore.Commit(working =>
        {
            var state = EnsureState(working, ts);
            CleanupExpired(state, ts);
            var room = RequireOpenLeaderRoom(state, payload.room_id, playerId, payload.version);
            var i = (int)payload.position_one - 1;
            var j = (int)payload.position_two - 1;
            (room.Chosen[i], room.Chosen[j]) = (room.Chosen[j], room.Chosen[i]);
            room.Version = checked(room.Version + 1);
            var seq = checked(++state.Sequence);
            state.ObservedAtMs = Math.Max(state.ObservedAtMs, ts);
            notifyMembers = room.Members.Select(m => m.PlayerId).ToArray();
            RecordCrossAction(working, crossOpKey, ts, "reorder", seq, room.RoomId, playerId, rawHash);
            return true;
        });

        foreach (var memberId in notifyMembers) pushTargets.Add(memberId);
        _ = callerZoneId;
        _ = now;
    }

    private void ExecuteKick(
        uint callerZoneId, ulong playerId, SeaTrialTeamActionRequestDto payload,
        string crossOpKey, string rawHash, DateTimeOffset now, long ts, HashSet<ulong> pushTargets)
    {
        if (payload.room_id == 0 || payload.version == 0 || payload.target_player_id == 0 || payload.target_player_id == playerId)
            throw Reject(ResultCode.BadPayload, "海神试炼踢人参数无效。");

        ulong[] notifyMembers = [];
        registry.CrossStore.Commit(working =>
        {
            var state = EnsureState(working, ts);
            CleanupExpired(state, ts);
            var room = RequireOpenLeaderRoom(state, payload.room_id, playerId, payload.version);
            var idx = room.Members.FindIndex(m => m.PlayerId == payload.target_player_id);
            if (idx <= 0)
                throw Reject(ResultCode.GroupDupStateChanged, "目标队员不在当前队伍中。");

            var beforeIds = room.Members.Select(m => m.PlayerId).ToArray();
            room.Members.RemoveAt(idx);
            RemapChosenAfterMemberRemoved(room.Chosen, idx);
            room.Version = checked(room.Version + 1);
            var seq = checked(++state.Sequence);
            state.ObservedAtMs = Math.Max(state.ObservedAtMs, ts);
            notifyMembers = beforeIds;
            RecordCrossAction(working, crossOpKey, ts, "kick", seq, room.RoomId, playerId, rawHash);
            return true;
        });

        foreach (var memberId in notifyMembers) pushTargets.Add(memberId);
        _ = callerZoneId;
        _ = now;
    }

    private void ExecuteLeave(
        uint callerZoneId, ulong playerId, SeaTrialTeamActionRequestDto payload,
        string crossOpKey, string rawHash, DateTimeOffset now, long ts, HashSet<ulong> pushTargets)
    {
        ulong[] notifyMembers = [];
        registry.CrossStore.Commit(working =>
        {
            var state = EnsureState(working, ts);
            CleanupExpired(state, ts);
            var room = payload.room_id != 0 && state.Rooms.TryGetValue(RoomKey(payload.room_id), out var byId)
                ? byId
                : FindActiveRoomForPlayer(state, playerId);
            if (room is null || !room.Members.Any(m => m.PlayerId == playerId))
            {
                var seqNoop = checked(++state.Sequence);
                state.ObservedAtMs = Math.Max(state.ObservedAtMs, ts);
                RecordCrossAction(working, crossOpKey, ts, "leave-noop", seqNoop, payload.room_id, playerId, rawHash);
                return true;
            }

            var seq = checked(++state.Sequence);
            state.ObservedAtMs = Math.Max(state.ObservedAtMs, ts);

            if (room.Status == "settled")
            {
                if (!room.ClaimedPlayerIds.Contains(playerId))
                    room.ClaimedPlayerIds.Add(playerId);
                if (room.Members.All(m => room.ClaimedPlayerIds.Contains(m.PlayerId)))
                    state.Rooms.Remove(RoomKey(room.RoomId));
                notifyMembers = [playerId];
                RecordCrossAction(working, crossOpKey, ts, "leave-settled", seq, room.RoomId, playerId, rawHash);
                return true;
            }

            if (room.LeaderPlayerId == playerId)
            {
                notifyMembers = room.Members.Select(m => m.PlayerId).ToArray();
                state.Rooms.Remove(RoomKey(room.RoomId));
                RemoveRoomInvitations(state, room.RoomId);
                RecordCrossAction(working, crossOpKey, ts, "disband", seq, room.RoomId, playerId, rawHash);
                return true;
            }

            var idx = room.Members.FindIndex(m => m.PlayerId == playerId);
            notifyMembers = room.Members.Select(m => m.PlayerId).ToArray();
            room.Members.RemoveAt(idx);
            RemapChosenAfterMemberRemoved(room.Chosen, idx);
            room.Version = checked(room.Version + 1);
            RecordCrossAction(working, crossOpKey, ts, "leave", seq, room.RoomId, playerId, rawHash);
            return true;
        });

        foreach (var memberId in notifyMembers) pushTargets.Add(memberId);
        _ = callerZoneId;
        _ = now;
    }

    private SeaTrialTeamStateDto BuildStateDto(uint callerZoneId, ulong playerId, DateTimeOffset now, bool replayed)
    {
        var ts = now.ToUnixTimeMilliseconds();
        CrossSeaTrialTeamRoom? roomSnapshot = null;
        CrossSeaTrialTeamInvitation[] inviteSnapshots = [];
        registry.CrossStore.ReadProjection(cross =>
        {
            if (cross.SeaTrialTeam is not { } st) return 0;
            roomSnapshot = FindActiveRoomForPlayer(st, playerId);
            if (roomSnapshot is not null && IsRoomExpired(roomSnapshot, ts))
                roomSnapshot = null;
            inviteSnapshots = st.Invitations.Values
                .Where(inv => inv.TargetPlayerId == playerId && inv.ExpiresAtMs > ts &&
                              st.Rooms.TryGetValue(RoomKey(inv.RoomId), out var targetRoom) &&
                              targetRoom.Status == "ready" && !IsRoomExpired(targetRoom, ts))
                .OrderByDescending(inv => inv.CreatedAtMs)
                .ToArray();
            return 0;
        });

        var roomDto = roomSnapshot is null ? null : ProjectRoom(roomSnapshot, playerId);
        var inviteDtos = inviteSnapshots.Select(ProjectInvitation).Where(dto => dto is not null).Select(dto => dto!).ToArray();
        _ = callerZoneId;
        return new SeaTrialTeamStateDto
        {
            room = roomDto,
            invitations = inviteDtos,
            replayed = replayed
        };
    }

    private SeaTrialOnlinePlayersDto ListOnlinePlayers(ulong callerPlayerId, uint stageId, DateTimeOffset now)
    {
        var ts = now.ToUnixTimeMilliseconds();
        var busyPlayers = new HashSet<ulong>();
        registry.CrossStore.ReadProjection(cross =>
        {
            if (cross.SeaTrialTeam is not { } st) return 0;
            foreach (var r in st.Rooms.Values)
            {
                if (r.Status == "ready" && !IsRoomExpired(r, ts))
                {
                    foreach (var m in r.Members) busyPlayers.Add(m.PlayerId);
                }
            }
            return 0;
        });

        var online = registry.Sessions.Snapshot()
            .Select(s => s.CrossPlayerId)
            .Distinct()
            .Where(pid => pid != callerPlayerId && !busyPlayers.Contains(pid))
            .ToArray();

        var players = new List<SeaTrialOnlinePlayerDto>();
        foreach (var group in online.GroupBy(pid => CrossRoleKey.Decode(pid).ZoneId))
        {
            if (!registry.TryGetZone(group.Key, out var zone)) continue;
            var zoneName = zone!.Entry.Name;
            var candidates = group.ToHashSet();
            zone.Store.ReadUnsettledProjection(data =>
            {
                if (data.SeaTrialRuleVersion != SeaTrialCatalog.Version) return 0;
                foreach (var account in data.Accounts)
                {
                    if (!candidates.Contains(account.AccountId) || account.World is null || account.SeaTrial is null) continue;
                    var world = EnterWorldResponse.Parser.ParseFrom(account.World);
                    if (!IsStageEligible(world, stageId)) continue;
                    var role = world.Profile.Baseline.Role;
                    players.Add(new SeaTrialOnlinePlayerDto
                    {
                        player_id = account.AccountId,
                        zone_id = group.Key,
                        zone_name = zoneName,
                        name = role.Name,
                        level = role.Level,
                        vip_level = world.Profile.Baseline.VipLevel,
                        avatar_id = role.AvatarId,
                        quality = HeroAppearance(world).DisplayQuality,
                        battle_power = world.Formation.Baseline.CombatPower
                    });
                }
                return 0;
            });
        }

        return new SeaTrialOnlinePlayersDto
        {
            stage_id = stageId,
            players = players
                .OrderByDescending(p => p.battle_power)
                .ThenBy(p => p.player_id)
                .Take(MaxOnlinePlayersReturned)
                .ToArray()
        };
    }

    private SeaTrialTeamRoomDto ProjectRoom(CrossSeaTrialTeamRoom room, ulong viewerPlayerId)
    {
        var memberWorlds = LoadMemberWorlds(room.Members);
        var members = new List<SeaTrialTeamMemberDto>(room.Members.Count);
        for (var i = 0; i < room.Members.Count; i++)
        {
            var m = room.Members[i];
            var world = memberWorlds[m.PlayerId];
            var role = world.Profile.Baseline.Role;
            var appearance = HeroAppearance(world);
            var zoneName = registry.TryGetZone(m.ZoneId, out var z) ? z!.Entry.Name : $"区{m.ZoneId}";
            members.Add(new SeaTrialTeamMemberDto
            {
                player_id = m.PlayerId,
                zone_id = m.ZoneId,
                zone_name = zoneName,
                name = role.Name,
                level = role.Level,
                vip_level = world.Profile.Baseline.VipLevel,
                avatar_id = role.AvatarId,
                quality = appearance.DisplayQuality,
                model_id = appearance.ModelId,
                battle_power = world.Formation.Baseline.CombatPower,
                online = registry.Sessions.IsOnline(m.PlayerId),
                fighters = ProjectFighters(world, (uint)(i * 7)).ToArray()
            });
        }

        return new SeaTrialTeamRoomDto
        {
            room_id = room.RoomId,
            stage_id = room.StageId,
            leader_player_id = room.LeaderPlayerId,
            version = room.Version,
            status = room.Status,
            claimed = room.ClaimedPlayerIds.Contains(viewerPlayerId),
            chosen = room.Chosen.ToArray(),
            members = members.ToArray(),
            created_at_ms = room.CreatedAtMs,
            expires_at_ms = room.ExpiresAtMs
        };
    }

    private SeaTrialTeamInvitationDto? ProjectInvitation(CrossSeaTrialTeamInvitation inv)
    {
        if (!registry.TryGetZone(inv.SenderZoneId, out var zone)) return null;
        var zoneName = zone!.Entry.Name;
        return zone.Store.ReadUnsettledProjection<SeaTrialTeamInvitationDto?>(data =>
        {
            var account = data.Accounts.SingleOrDefault(a => a.AccountId == inv.SenderPlayerId);
            if (account?.World is null) return null;
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            var role = world.Profile.Baseline.Role;
            return new SeaTrialTeamInvitationDto
            {
                invitation_id = inv.InvitationId,
                room_id = inv.RoomId,
                stage_id = inv.StageId,
                sender_player_id = inv.SenderPlayerId,
                sender_name = role.Name,
                zone_id = inv.SenderZoneId,
                zone_name = zoneName,
                level = role.Level,
                avatar_id = role.AvatarId,
                quality = HeroAppearance(world).DisplayQuality,
                expires_at_ms = inv.ExpiresAtMs
            };
        });
    }

    private IEnumerable<SeaTrialTeamFighterDto> ProjectFighters(EnterWorldResponse world, uint offset)
    {
        var heroes = world.Heroes.SelectMany(row => row.BaselineChunk.Heroes).ToDictionary(row => row.HeroInstanceId);
        var slots = MainSlots(world);
        var growth = _rewards.Value.Growth;
        for (var index = 0; index < slots.Count; index++)
        {
            if (slots[index] == 0) continue;
            var hero = heroes[slots[index]];
            var starter = hero.HeroInstanceId == 1;
            var appearance = growth.PartnerBattle.Appearance(hero.HeroDefinitionId, hero.BreakthroughLevel, hero.AscensionLevel, hero.GoldAdvanced);
            var portrait = _portraits.Value.HeroAppearance(hero);
            yield return new SeaTrialTeamFighterDto
            {
                source_index = checked((uint)index + 1 + offset),
                definition_id = hero.HeroDefinitionId,
                icon_id = portrait.Icon,
                quality = appearance.DisplayQuality,
                name = starter ? world.Profile.Baseline.Role.Name : portrait.Name,
                starter = starter,
                hidden_weapon = false
            };
        }
        var weapon = BattleWeapon(world);
        if (weapon != 0)
        {
            yield return new SeaTrialTeamFighterDto
            {
                source_index = offset + 7,
                definition_id = weapon,
                icon_id = weapon,
                quality = 5,
                name = string.Empty,
                starter = false,
                hidden_weapon = true
            };
        }
    }

    private BattlePartnerAppearance HeroAppearance(EnterWorldResponse world)
    {
        var hero = world.Heroes.SelectMany(row => row.BaselineChunk.Heroes).Single(row => row.HeroInstanceId == 1);
        return _rewards.Value.Growth.PartnerBattle.Appearance(hero.HeroDefinitionId, hero.BreakthroughLevel, hero.AscensionLevel, hero.GoldAdvanced);
    }

    private static IReadOnlyList<ulong> MainSlots(EnterWorldResponse world) =>
        world.Formation.Baseline.Formations.Single(row => row.FormationId == 1).MainHeroInstanceIds;

    private static uint BattleWeapon(EnterWorldResponse world)
    {
        var slot = HiddenWeaponService.Loadouts(world).SingleOrDefault(row => row.Mode == HiddenWeaponLoadoutMode.Battle);
        return slot is null ? 0 : HiddenWeaponService.Items(world).Single(row => row.HiddenWeaponInstanceId == slot.HiddenWeaponInstanceId).HiddenWeaponDefinitionId;
    }

    private static uint[] DefaultChosenForLeader(EnterWorldResponse world)
    {
        var chosen = new uint[7];
        var slots = MainSlots(world);
        var cursor = 0;
        for (var i = 0; i < slots.Count && cursor < 6; i++)
        {
            if (slots[i] != 0) chosen[cursor++] = (uint)(i + 1);
        }
        chosen[6] = BattleWeapon(world) != 0 ? 7u : 0u;
        return chosen;
    }

    private static void FillEmptyChosenFromMember(uint[] chosen, EnterWorldResponse world, uint memberIndex)
    {
        var offset = checked(memberIndex * 7);
        var slots = MainSlots(world);
        for (var i = 0; i < slots.Count; i++)
        {
            if (slots[i] == 0) continue;
            var emptySlot = Array.FindIndex(chosen, 0, 6, v => v == 0);
            if (emptySlot < 0) break;
            chosen[emptySlot] = offset + (uint)(i + 1);
        }
        if (chosen[6] == 0 && BattleWeapon(world) != 0)
            chosen[6] = offset + 7;
    }

    private static void RemapChosenAfterMemberRemoved(uint[] chosen, int removedIndex)
    {
        for (var i = 0; i < chosen.Length; i++)
        {
            var value = chosen[i];
            if (value == 0) continue;
            var ownerIdx = (int)((value - 1) / 7);
            if (ownerIdx == removedIndex) chosen[i] = 0;
            else if (ownerIdx > removedIndex) chosen[i] = checked(value - 7);
        }
    }

    private void ValidateChosenLineup(uint[] chosen, IReadOnlyList<CrossSeaTrialTeamMember> members, IReadOnlyDictionary<ulong, EnterWorldResponse> memberWorlds)
    {
        if (chosen.Length != 7)
            throw Reject(ResultCode.BadPayload, "海神试炼组队布阵必须为 7 格（6 魂师 + 1 暗器）。");
        var maxIndex = checked((uint)(members.Count * 7));
        var seen = new HashSet<uint>();
        var leaderProtagonistFound = false;
        var heroCount = 0;

        var validHeroIndices = new HashSet<uint>();
        var validWeaponIndices = new HashSet<uint>();
        uint leaderProtagonistIndex = 0;

        for (var m = 0; m < members.Count; m++)
        {
            var world = memberWorlds[members[m].PlayerId];
            var slots = MainSlots(world);
            var offset = (uint)(m * 7);
            for (var s = 0; s < slots.Count; s++)
            {
                if (slots[s] == 0) continue;
                var idx = offset + (uint)(s + 1);
                validHeroIndices.Add(idx);
                if (m == 0 && slots[s] == 1) leaderProtagonistIndex = idx;
            }
            if (BattleWeapon(world) != 0)
                validWeaponIndices.Add(offset + 7);
        }

        for (var i = 0; i < 6; i++)
        {
            var v = chosen[i];
            if (v == 0) continue;
            if (v > maxIndex || v % 7 == 0 || !seen.Add(v) || !validHeroIndices.Contains(v))
                throw Reject(ResultCode.BadPayload, $"海神试炼布阵魂师位置 {i + 1} 引用了无效或重复来源 {v}。");
            heroCount++;
            if (v == leaderProtagonistIndex) leaderProtagonistFound = true;
        }

        if (heroCount == 0 || !leaderProtagonistFound)
            throw Reject(ResultCode.BadPayload, "海神试炼组队布阵必须包含队长主角，主角无法取消。");

        var w = chosen[6];
        if (w != 0 && (w > maxIndex || w % 7 != 0 || !validWeaponIndices.Contains(w)))
            throw Reject(ResultCode.BadPayload, $"海神试炼布阵暗器来源 {w} 无效。");
    }

    private Dictionary<ulong, EnterWorldResponse> LoadMemberWorlds(IReadOnlyList<CrossSeaTrialTeamMember> members)
    {
        var result = new Dictionary<ulong, EnterWorldResponse>(members.Count);
        foreach (var group in members.GroupBy(m => m.ZoneId))
        {
            var zone = registry.RequireZone(group.Key);
            var ids = group.Select(m => m.PlayerId).ToArray();
            zone.Store.ReadUnsettledProjection(data =>
            {
                foreach (var pid in ids)
                {
                    var account = WorldService.RequireAccount(data, pid);
                    result[pid] = WorldService.ReadSavedWorld(account);
                }
                return 0;
            });
        }
        return result;
    }

    private void RequireSeaTrialActivated(LocalStore store, ulong accountId)
    {
        store.ReadUnsettledProjection(data =>
        {
            var account = WorldService.RequireAccount(data, accountId);
            if (data.SeaTrialRuleVersion != SeaTrialCatalog.Version || account.SeaTrial is null)
                throw Reject(ResultCode.ActivityUnavailable, "海神试炼尚未启用。");
            return 0;
        });
    }

    private EnterWorldResponse RequireStageEligibleWorld(LocalStore store, ulong accountId, uint stageId)
    {
        return store.ReadUnsettledProjection(data =>
        {
            var account = WorldService.RequireAccount(data, accountId);
            if (data.SeaTrialRuleVersion != SeaTrialCatalog.Version || account.SeaTrial is null)
                throw Reject(ResultCode.ActivityUnavailable, "海神试炼尚未启用。");
            var world = WorldService.ReadSavedWorld(account);
            if (!IsStageEligible(world, stageId))
                throw Reject(ResultCode.DungeonStageLocked, "当前海神试炼关卡尚未解锁或已三星通关。");
            return world;
        });
    }

    private bool IsStageEligible(EnterWorldResponse world, uint stageId)
    {
        var stage = _catalog.Value.Stages.SingleOrDefault(row => row.Id == stageId);
        if (stage is null) return false;
        var previousChapter = SeaTrialChapter9Extension.PreviousChapter(stage.ChapterId);
        if (previousChapter is { } prevChapter && !SeaTrialService.ChapterPassed(world, prevChapter))
            return false;

        if (stage.ChapterId == SeaTrialChapter9Extension.ChapterId &&
            !SeaTrialService.HasChapter(world, SeaTrialChapter9Extension.ChapterId))
        {
            return stage.PreviousStageId is null;
        }

        var checkpoint = SeaTrialService.Checkpoint(world, stage.Id);
        if (checkpoint.PassedStarMask == 7) return false;
        if (stage.PreviousStageId is { } prev && SeaTrialService.Checkpoint(world, prev).PassedStarMask == 0)
            return false;
        return true;
    }

    private static CrossSeaTrialTeamState EnsureState(CrossSaveData working, long ts)
    {
        working.SeaTrialTeam ??= new CrossSeaTrialTeamState
        {
            Version = Version,
            ActivatedAtMs = ts,
            ObservedAtMs = ts
        };
        if (ts < working.SeaTrialTeam.ObservedAtMs)
            throw new InvalidDataException("CrossSeaTrialTeam clock predates durable observation.");
        return working.SeaTrialTeam;
    }

    private static CrossSeaTrialTeamRoom RequireOpenLeaderRoom(CrossSeaTrialTeamState state, ulong roomId, ulong leaderPlayerId, ulong expectedVersion)
    {
        if (!state.Rooms.TryGetValue(RoomKey(roomId), out var room) || room.Status != "ready")
            throw Reject(ResultCode.GroupDupStateChanged, "海神试炼队伍不存在或已结束。");
        if (room.LeaderPlayerId != leaderPlayerId)
            throw Reject(ResultCode.GroupDupStateChanged, "只有队长可以执行该操作。");
        if (expectedVersion != 0 && room.Version != expectedVersion)
            throw Reject(ResultCode.GroupDupStateChanged, "队伍状态已变化，请刷新重试。");
        return room;
    }

    private static CrossSeaTrialTeamRoom? FindActiveRoomForPlayer(CrossSeaTrialTeamState state, ulong playerId)
    {
        return state.Rooms.Values
            .Where(r => r.Members.Any(m => m.PlayerId == playerId) &&
                        (r.Status == "ready" || !r.ClaimedPlayerIds.Contains(playerId)))
            .OrderByDescending(r => r.CreatedAtMs)
            .FirstOrDefault();
    }

    private static bool IsRoomExpired(CrossSeaTrialTeamRoom room, long ts) =>
        room.Status == "ready"
            ? ts >= room.ExpiresAtMs
            : ts >= room.ExpiresAtMs + SettledRoomLifetimeMs;

    private static void CleanupExpired(CrossSeaTrialTeamState state, long ts)
    {
        foreach (var key in state.Rooms.Where(kv => IsRoomExpired(kv.Value, ts)).Select(kv => kv.Key).ToArray())
        {
            var id = state.Rooms[key].RoomId;
            state.Rooms.Remove(key);
            RemoveRoomInvitations(state, id);
        }
        foreach (var key in state.Invitations
            .Where(kv => ts >= kv.Value.ExpiresAtMs ||
                         !state.Rooms.TryGetValue(RoomKey(kv.Value.RoomId), out var r) ||
                         r.Status != "ready")
            .Select(kv => kv.Key).ToArray())
        {
            state.Invitations.Remove(key);
        }
    }

    private static void RemoveRoomInvitations(CrossSeaTrialTeamState state, ulong roomId)
    {
        foreach (var key in state.Invitations.Where(kv => kv.Value.RoomId == roomId).Select(kv => kv.Key).ToArray())
            state.Invitations.Remove(key);
    }

    private void RecordCrossAction(CrossSaveData working, string crossOpKey, long ts, string action, ulong seq, ulong roomId, ulong actor, string rawHash)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "sea-trial-team-action-v1",
            action,
            sequence = seq,
            room_id = roomId,
            actor,
            request_sha256 = rawHash
        });
        registry.CrossStore.RecordOperation(working, crossOpKey, MirrorFeature, Version, ts, payload);
    }

    internal static string RoomKey(ulong roomId) => roomId.ToString(CultureInfo.InvariantCulture);

    internal static string CrossOpKey(ulong playerId, ByteString opId) =>
        $"{playerId}/{MirrorFeature}/{Convert.ToHexString(opId.Span)}";

    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
