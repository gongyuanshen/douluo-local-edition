using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.GroupDup.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class CrossGroupDupService(
    ZoneRegistry registry,
    TimeProvider clock,
    string catalogRoot,
    DungeonEnemyCatalog enemies,
    Func<int, int> draw)
{
    public const string Version = "GD-cross-team-local-v1";

    public static bool IsLeaderReceipt(OperationRecord operation) =>
        operation.ReceiptFormat == Version;
    public const string MirrorFeature = "groupdup";
    private const uint MinimumLevel = 80;
    private const uint DailyTimes = 3;
    private const long RoomLifetimeMs = 300_000;
    internal const long InviteCooldownMs = 10_000;
    private const int MaxFriendEntries = 50;
    private static readonly TimeSpan BusinessOffset = TimeSpan.FromHours(8);

    private readonly Lazy<GroupDupCatalog> _catalog = new(() => new(enemies));
    private readonly Lazy<AcquisitionRewards> _rewards = new(() => new(catalogRoot));
    private readonly Lazy<ArenaCatalog> _portraits = new(() => new(catalogRoot));
    private readonly object _mutations = new();
    private readonly ConditionalWeakTable<CrossGroupDupState, ActiveRoomIndex> _activeRoomIndexes = new();
    private readonly Dictionary<(ulong Leader, ulong Target), long> _inviteCooldownUntilMs = [];

    public bool IsActivated => registry.CrossStore.ReadProjection(static data => data.GroupDup is not null);

    private bool IsPlayerOnline(ulong crossPlayerId)
    {
        if (registry.Sessions.IsOnline(crossPlayerId)) return true;
        if (!CrossRoleKey.TryDecode(crossPlayerId, out var zId, out _, out _)) return false;
        return registry.TryGetZone(zId, out var z) && z!.Dungeon.GroupDup.IsLocallyOnline(crossPlayerId);
    }

    public string? InvitationRevision(uint callerZoneId, ulong id)
    {
        if (!IsActivated) return null;
        var homeZone = registry.RequireZone(callerZoneId);
        var observed = homeZone.Store.ReadActivityProjectionWithVersion<(DateTimeOffset Now, DateOnly Week, ulong Points)?>((homeData, version) =>
        {
            if (homeData.GroupDup is not { } homeState) return null;
            var now = clock.GetUtcNow();
            var week = GroupDupService.BusinessWeek(now);
            return (now, week, GroupDupService.PublishedRevisionScore(homeState, version, week));
        });
        if (observed is not { } home) return null;
        return registry.CrossStore.ReadProjection(data =>
        {
            var state = data.GroupDup ?? throw new InvalidDataException("Activated CrossGroupDup disappeared during projection.");
            var invites = string.Join(",", AvailableInvites(state, id, home.Now).Select(r => r.Key).Order(StringComparer.Ordinal));
            var (roomId, room) = LookupActiveRooms(state).Find(state, id, home.Now);
            var roomStamp = room is null ? "" : $"{roomId}:{room.Member}:{room.BattleOperation ?? "open"}:{string.Join(",", room.Chosen)}";
            return FormattableString.Invariant($"{invites}|{roomStamp}|{home.Week:yyyy-MM-dd}|{home.Points}");
        });
    }

    public GetGroupDupStateResponse GetState(uint callerZoneId, ulong id)
    {
        var (read, at) = ReadRoomView(id);
        return new() { State = ProjectRoomView(read, callerZoneId, id, at, includeRankings: true) };
    }

    // Detach only the current room, available invites and ticket before taking any home gate.
    private (RoomRead View, DateTimeOffset At) ReadRoomView(ulong id, DateTimeOffset? at = null) =>
        registry.CrossStore.ReadProjection(cross =>
        {
            var state = cross.GroupDup ?? throw new InvalidDataException("CrossGroupDup is not activated.");
            var now = at ?? clock.GetUtcNow();
            return (CaptureRoomRead(state, id, now), now);
        });

    private GroupDupState ProjectRoomView(RoomRead read, uint callerZoneId, ulong id, DateTimeOffset at, bool includeRankings)
    {
        var zones = NeedsFriendCandidates(read.Room.Value, id, at) ? null : new HashSet<uint> { callerZoneId };
        if (zones is not null)
        {
            AddRoomZones(zones, read.Room.Value);
            foreach (var invitation in read.Invites) zones.Add(invitation.LeaderZoneId);
        }
        return ReadZoneViews(zones, homes => Project(read, homes, callerZoneId, id, at, includeTicket: true, includeRankings));
    }

    public ExecuteGroupDupActionResponse Execute(uint callerZoneId, ulong id, ExecuteGroupDupActionRequest request, Func<ExecuteGroupDupActionResponse> localFallback)
    {
        GroupDupService.ValidateRequestStatic(request);
        if (request.Action is "buy-times" or "battle-single")
        {
            var localRes = request.Action == "battle-single" ? ExecuteSolo(id, localFallback) : localFallback();
            var (view, at) = ReadRoomView(id);
            localRes.State = ProjectRoomView(view, callerZoneId, id, at, includeRankings: false);
            return localRes;
        }

        if (request.Action == "sync")
        {
            lock (_mutations)
            {
                var (view, at) = ReadRoomView(id, clock.GetUtcNow());
                RequireEligibleHome(callerZoneId, id);
                return new() { Action = "sync", State = ProjectRoomView(view, callerZoneId, id, at, includeRankings: false) };
            }
        }

        var raw = request.ToByteArray();
        var rawHash = FormationReceiptPolicy.Hash(raw);
        var crossOpKey = CrossOpKey(id, request.OperationId);

        lock (_mutations)
        {
            var now = clock.GetUtcNow();
            var crossRead = registry.CrossStore.Read();
            var crossState = crossRead.GroupDup ?? throw new InvalidDataException("CrossGroupDup is not activated.");
            RequireEligibleHome(callerZoneId, id);

            if (crossRead.Operations.TryGetValue(crossOpKey, out var priorOp))
            {
                using var doc = JsonDocument.Parse(priorOp.Payload);
                var recordedReqHash = doc.RootElement.GetProperty("request_sha256").GetString();
                if (recordedReqHash != rawHash)
                    throw Reject(ResultCode.RequestConflict, "共战操作 ID 已被其他参数使用。");
                return BuildReplayResponse(crossRead.GroupDup!, callerZoneId, id, request.Action, priorOp, now);
            }

            if (request.Action == "claim-room")
            {
                var room = ParticipantRoom(crossState, request.RoomId, id);
                if (room.BattleOperation is not { } battleOpKey || FindBattle(crossState, battleOpKey) is not { } battleRec)
                    throw Reject(ResultCode.GroupDupStateChanged, "该共战房间还没有已提交的战斗。");
                return ReadZoneViews(ProjectionZones(crossState, callerZoneId, id, now, request.RoomId), homes =>
                    BuildBattleResponse(crossState, homes, callerZoneId, id, "claim-room", request.RoomId, battleRec, now, replayed: true));
            }

            if (request.Action == "respond-invite")
            {
                var err = InvitationError(crossState, id, request, now);
                if (err != 0)
                {
                    return new ExecuteGroupDupActionResponse
                    {
                        Action = request.Action,
                        State = ProjectPublished(crossState, callerZoneId, id, now),
                        BusinessError = err
                    };
                }
            }

            if (request.Action == "leave-room" && FindRoom(crossState, request.RoomId) is { BattleOperation: not null } settled &&
                settled.Acknowledged.Contains(id))
            {
                return new ExecuteGroupDupActionResponse
                {
                    Action = request.Action,
                    Replayed = true,
                    State = ProjectPublished(crossState, callerZoneId, id, now)
                };
            }

            if (request.Action == "battle-room")
                return ExecuteBattleRoom(callerZoneId, id, request, raw, rawHash, crossOpKey);

            ulong? pushTarget = null;
            ulong? secondPushTarget = null;
            long committedTs = 0;
            ulong acceptedLeaderId = 0;
            registry.CrossStore.Commit(working =>
            {
                var state = working.GroupDup!;
                var commitNow = clock.GetUtcNow();
                var ts = commitNow.ToUnixTimeMilliseconds();
                committedTs = ts;
                if (ts < state.ObservedAtMs)
                    throw new InvalidDataException("CrossGroupDup clock predates durable observation.");

                RemoveExpired(state, commitNow);
                RemoveExpiredTickets(state.Tickets, ts);
                return ReadZoneViews(AdmissionZones(state, callerZoneId, request), homes => ApplyRoomAction(working, state, commitNow, ts, homes));
            });

            if (request.Action == "invite")
                _inviteCooldownUntilMs[(id, request.TargetPlayerId)] = checked(committedTs + InviteCooldownMs);
            else if (request.Action == "respond-invite" && request.Accept && acceptedLeaderId != 0)
                _inviteCooldownUntilMs.Remove((acceptedLeaderId, id));

            if (pushTarget is { } p1) registry.Sessions.EnqueuePush(p1, 222, []);
            if (secondPushTarget is { } p2) registry.Sessions.EnqueuePush(p2, 222, []);

            var afterCross = registry.CrossStore.Read().GroupDup!;
            return new ExecuteGroupDupActionResponse
            {
                Action = request.Action,
                State = ProjectPublished(afterCross, callerZoneId, id, clock.GetUtcNow())
            };

            bool ApplyRoomAction(CrossSaveData working, CrossGroupDupState state, DateTimeOffset commitNow, long ts,
                IReadOnlyDictionary<uint, SaveData> zoneReads)
            {
                var callerData = zoneReads[callerZoneId];
                var callerWorld = GroupDupService.EligibleRoleStatic(callerData, id);
                var seq = checked(state.Sequence + 1);

                switch (request.Action)
                {
                    case "create-room":
                    {
                        RequireUnassigned(state, id, commitNow);
                        var stage = RequireStage(callerData, request.StageId, id, commitNow);
                        state.Tickets.Remove(id);
                        var newRoomId = "group-" + seq.ToString(CultureInfo.InvariantCulture);
                        state.Rooms.Add(newRoomId, new CrossGroupDupRoomRecord
                        {
                            Leader = id,
                            LeaderZoneId = callerZoneId,
                            Stage = stage.Id,
                            ExpiresAtMs = checked(ts + RoomLifetimeMs),
                            Chosen = GroupDupService.DefaultChosenStatic(callerWorld, null)
                        });
                        break;
                    }
                    case "auto-match":
                    {
                        if (callerData.GroupDupMatch is null)
                            throw Reject(ResultCode.UnsupportedCommand, "此共战扩展入口尚未启用。");
                        RequireUnassigned(state, id, commitNow);
                        if (!IsPlayerOnline(id))
                            throw Reject(ResultCode.GroupDupStateChanged, "共战匹配需要当前真实在线角色。");
                        _ = RequireStage(callerData, request.StageId, id, commitNow);

                        if (state.Tickets.TryGetValue(id, out var existingTicket))
                        {
                            if (request.RoomId != existingTicket.TicketId || request.StageId != existingTicket.StageId)
                                throw Reject(ResultCode.GroupDupStateChanged, "角色已有匹配票据，续配需要同一票据和关卡。");
                        }
                        else
                        {
                            if (request.RoomId.Length != 0)
                                throw Reject(ResultCode.GroupDupStateChanged, "共战匹配票据已使用、到期或不属于本人。");
                            existingTicket = new CrossGroupDupMatchTicket(
                                id,
                                callerZoneId,
                                request.StageId,
                                "gd-ticket-" + seq.ToString(CultureInfo.InvariantCulture),
                                ts,
                                MatchDeadline(commitNow),
                                callerWorld.Formation.Baseline.CombatPower);
                            state.Tickets.Add(id, existingTicket);
                        }

                        var candidates = state.Tickets.Values
                            .Where(t => t.CrossPlayerId != id && t.StageId == existingTicket.StageId && IsPlayerOnline(t.CrossPlayerId))
                            .Where(t =>
                            {
                                if (t.ZoneId == callerZoneId && GroupDupService.IsBlockedStatic(callerData.FriendEnergy, id, t.CrossPlayerId))
                                    return false;
                                if (!zoneReads.TryGetValue(t.ZoneId, out var candData)) return false;
                                if (ActiveRoom(state, t.CrossPlayerId, commitNow).Value is not null) return false;
                                var stageRule = _catalog.Value.Stage(t.StageId);
                                return HasEligibleUnlockedRole(candData, t.CrossPlayerId, stageRule);
                            })
                            .OrderBy(t => PowerGap(existingTicket.CombatPower, t.CombatPower))
                            .ThenBy(t => t.CreatedAtMs)
                            .ThenBy(t => t.CrossPlayerId)
                            .ToArray();

                        if (candidates.Length > 0)
                        {
                            var partner = candidates[0];
                            var selfLeads = (existingTicket.CreatedAtMs, id).CompareTo((partner.CreatedAtMs, partner.CrossPlayerId)) < 0;
                            var leaderId = selfLeads ? id : partner.CrossPlayerId;
                            var leaderZone = selfLeads ? callerZoneId : partner.ZoneId;
                            var memberId = selfLeads ? partner.CrossPlayerId : id;
                            var memberZone = selfLeads ? partner.ZoneId : callerZoneId;
                            var leaderWorld = GroupDupService.EligibleRoleStatic(zoneReads[leaderZone], leaderId);
                            var memberWorld = GroupDupService.EligibleRoleStatic(zoneReads[memberZone], memberId);
                            var pairedRoomId = "group-" + seq.ToString(CultureInfo.InvariantCulture);
                            state.Rooms.Add(pairedRoomId, new CrossGroupDupRoomRecord
                            {
                                Leader = leaderId,
                                LeaderZoneId = leaderZone,
                                Member = memberId,
                                MemberZoneId = memberZone,
                                Stage = existingTicket.StageId,
                                ExpiresAtMs = MatchDeadline(commitNow),
                                Chosen = GroupDupService.DefaultChosenStatic(leaderWorld, memberWorld)
                            });
                            state.Tickets.Remove(leaderId);
                            state.Tickets.Remove(memberId);
                            pushTarget = partner.CrossPlayerId;
                        }
                        break;
                    }
                    case "cancel-match":
                    {
                        if (callerData.GroupDupMatch is null)
                            throw Reject(ResultCode.UnsupportedCommand, "此共战扩展入口尚未启用。");
                        if (!state.Tickets.TryGetValue(id, out var ticket) || ticket.TicketId != request.RoomId)
                            throw Reject(ResultCode.GroupDupStateChanged, "共战匹配票据已使用、到期或不属于本人。");
                        state.Tickets.Remove(id);
                        break;
                    }
                    case "invite":
                    {
                        var room = OpenRoom(state, request.RoomId, id, commitNow, leader: true);
                        if (room.Member != 0) throw Reject(ResultCode.GroupDupRoomFull, "共战房间已满。");
                        var target = request.TargetPlayerId;
                        if (target == id || !CrossRoleKey.TryDecode(target, out var targetZoneId, out _, out _) || !zoneReads.TryGetValue(targetZoneId, out var targetZoneData))
                            throw Reject(ResultCode.GroupDupStateChanged, "目标玩家不存在。");
                        if (!IsPlayerOnline(target))
                            throw Reject(ResultCode.GroupDupStateChanged, "目标玩家当前不在线。");
                        if (targetZoneId == callerZoneId && !GroupDupService.CanInviteStatic(callerData, id, target))
                            throw Reject(ResultCode.GroupDupStateChanged, "同服邀请需要真实在线好友或同宗成员，且双方未屏蔽。");
                        _ = GroupDupService.EligibleRoleStatic(targetZoneData, target);
                        RequireUnassigned(state, target, commitNow);
                        _ = RequireStage(targetZoneData, room.Stage, target, commitNow);
                        if (state.Invites.Values.Any(inv => inv.RoomId == request.RoomId && inv.Target == target))
                            throw Reject(ResultCode.GroupDupStateChanged, "该玩家已有此房间的待处理邀请。");
                        if (_inviteCooldownUntilMs.TryGetValue((id, target), out var cooldownUntil) && ts < cooldownUntil)
                            throw Reject(ResultCode.RequestConflict, "邀请冷却中，请10秒后再试。");
                        state.Invites.Add("invite-" + seq.ToString(CultureInfo.InvariantCulture),
                            new CrossGroupDupInviteRecord(request.RoomId, id, callerZoneId, target, targetZoneId, ts));
                        pushTarget = target;
                        break;
                    }
                    case "respond-invite":
                    {
                        if (InvitationError(state, id, request, commitNow) != 0)
                            throw Reject(ResultCode.GroupDupStateChanged, "共战邀请在提交前已到期。");
                        var invite = state.Invites[request.InvitationId];
                        var room = state.Rooms[invite.RoomId];
                        if (request.Accept)
                        {
                            RequireUnassigned(state, id, commitNow);
                            if (room.LeaderZoneId == callerZoneId && !GroupDupService.CanInviteStatic(callerData, room.Leader, id))
                                throw Reject(ResultCode.GroupDupStateChanged, "邀请的好友或同宗关系已改变。");
                            _ = RequireStage(callerData, room.Stage, id, commitNow);
                            var leaderWorld = GroupDupService.EligibleRoleStatic(zoneReads[room.LeaderZoneId], room.Leader);
                            room.Member = id;
                            room.MemberZoneId = callerZoneId;
                            room.Chosen = GroupDupService.DefaultChosenStatic(leaderWorld, callerWorld);
                            state.Tickets.Remove(id);
                            RemoveInvites(state, invite.RoomId);
                            acceptedLeaderId = room.Leader;
                            pushTarget = room.Leader;
                        }
                        else
                        {
                            state.Invites.Remove(request.InvitationId);
                        }
                        break;
                    }
                    case "leave-room":
                    {
                        var room = ParticipantRoom(state, request.RoomId, id);
                        if (room.BattleOperation is not null)
                        {
                            if (!room.Acknowledged.Add(id))
                                throw Reject(ResultCode.GroupDupStateChanged, "此账号已确认该场共战。");
                        }
                        else if (room.Leader == id)
                        {
                            if (room.Member != 0) pushTarget = room.Member;
                            state.Rooms.Remove(request.RoomId);
                            RemoveInvites(state, request.RoomId);
                        }
                        else
                        {
                            var leaderWorld = GroupDupService.EligibleRoleStatic(zoneReads[room.LeaderZoneId], room.Leader);
                            pushTarget = room.Leader;
                            room.Member = 0;
                            room.MemberZoneId = 0;
                            room.Chosen = GroupDupService.DefaultChosenStatic(leaderWorld, null);
                        }
                        break;
                    }
                    case "kick":
                    {
                        var room = OpenRoom(state, request.RoomId, id, commitNow, leader: true);
                        if (room.Member != request.TargetPlayerId)
                            throw Reject(ResultCode.GroupDupRoomInvalid, "该账号不是当前共战队员。");
                        pushTarget = room.Member;
                        room.Member = 0;
                        room.MemberZoneId = 0;
                        room.Chosen = GroupDupService.DefaultChosenStatic(callerWorld, null);
                        break;
                    }
                    case "choose":
                    case "reorder":
                    {
                        var room = OpenRoom(state, request.RoomId, id, commitNow, leader: true);
                        var chosen = request.Action == "choose" ? request.Chosen.ToArray() : room.Chosen.ToArray();
                        if (request.Action == "reorder")
                        {
                            var first = (int)request.PositionOne - 1;
                            var second = (int)request.PositionTwo - 1;
                            (chosen[first], chosen[second]) = (chosen[second], chosen[first]);
                        }
                        var memberWorld = room.Member == 0 ? null : GroupDupService.EligibleRoleStatic(zoneReads[room.MemberZoneId], room.Member);
                        GroupDupService.CheckChosenStatic(callerWorld, memberWorld, chosen);
                        room.Chosen = chosen;
                        if (room.Member != 0) pushTarget = room.Member;
                        break;
                    }
                    default:
                        throw new InvalidOperationException($"Unsupported CrossGroupDup room action: {request.Action}");
                }

                state.Sequence = seq;
                state.ObservedAtMs = ts;
                var opPayload = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    schema = "cross-groupdup-op-v1",
                    sequence = seq,
                    actor = id,
                    actor_zone = callerZoneId,
                    action = request.Action,
                    request_sha256 = rawHash,
                    request_base64 = Convert.ToBase64String(raw)
                });
                registry.CrossStore.RecordOperation(working, crossOpKey, MirrorFeature, Version, ts, opPayload);
                return true;
            }
        }
    }

    private ExecuteGroupDupActionResponse ExecuteSolo(ulong id, Func<ExecuteGroupDupActionResponse> settleAtHome)
    {
        // The match/room gate must stay held until the home-zone battle is committed.
        lock (_mutations)
        {
            var now = clock.GetUtcNow();
            var hasTicket = registry.CrossStore.ReadProjection(data =>
            {
                var state = data.GroupDup ?? throw new InvalidDataException("CrossGroupDup is not activated.");
                if (LookupActiveRooms(state).FindRoomId(id, now) is not null)
                    throw Reject(ResultCode.GroupDupStateChanged, "该角色已有跨服共战房间或未确认的战斗。");
                return state.Tickets.ContainsKey(id);
            });
            if (hasTicket)
            {
                registry.CrossStore.Commit(working =>
                {
                    working.GroupDup!.Tickets.Remove(id);
                    working.GroupDup.ObservedAtMs = Math.Max(working.GroupDup.ObservedAtMs, now.ToUnixTimeMilliseconds());
                    return true;
                });
            }
            return settleAtHome();
        }
    }

    private ExecuteGroupDupActionResponse ExecuteBattleRoom(
        uint callerZoneId,
        ulong id,
        ExecuteGroupDupActionRequest request,
        byte[] raw,
        string rawHash,
        string crossOpKey)
    {
        var preCross = registry.CrossStore.Read().GroupDup!;
        var preNow = clock.GetUtcNow();
        var preRoom = OpenRoom(preCross, request.RoomId, id, preNow, leader: true);
        if (preRoom.Member == 0)
            throw Reject(ResultCode.GroupDupStateChanged, "双人共战必须有两位实际成员。");

        var leaderZoneRuntime = registry.RequireZone(preRoom.LeaderZoneId);
        var memberZoneRuntime = registry.RequireZone(preRoom.MemberZoneId);
        var targetZones = leaderZoneRuntime == memberZoneRuntime
            ? new[] { (preRoom.LeaderZoneId, leaderZoneRuntime.Store) }
            : new[] { (preRoom.LeaderZoneId, leaderZoneRuntime.Store), (preRoom.MemberZoneId, memberZoneRuntime.Store) };

        ulong memberToPush = 0;
        CrossGroupDupBattleRecord committedBattle = null!;

        registry.CrossStore.CommitWithZones(targetZones, (working, zoneDataById) =>
        {
            var state = working.GroupDup!;
            var commitNow = clock.GetUtcNow();
            var ts = commitNow.ToUnixTimeMilliseconds();
            if (ts < state.ObservedAtMs)
                throw new InvalidDataException("CrossGroupDup battle clock predates durable observation.");

            RemoveExpired(state, commitNow);
            RemoveExpiredTickets(state.Tickets, ts);

            var room = OpenRoom(state, request.RoomId, id, commitNow, leader: true);
            if (room.Member == 0 || room.LeaderZoneId != preRoom.LeaderZoneId || room.MemberZoneId != preRoom.MemberZoneId)
                throw Reject(ResultCode.GroupDupStateChanged, "共战房间状态已变更，请刷新。");

            var leaderData = zoneDataById[room.LeaderZoneId];
            var memberData = zoneDataById[room.MemberZoneId];
            if (leaderData.Operations.ContainsKey(GroupDupService.Key(room.Leader, request.OperationId)))
                throw Reject(ResultCode.RequestConflict, "GroupDup battle operation ID is already used in the leader home ledger.");
            GroupDupWeekMailService.RequireUnsettledBattleWeek(leaderData, commitNow);
            if (room.MemberZoneId != room.LeaderZoneId)
                GroupDupWeekMailService.RequireUnsettledBattleWeek(memberData, commitNow);

            var stage = RequireStage(leaderData, room.Stage, room.Leader, commitNow);
            _ = RequireStage(memberData, room.Stage, room.Member, commitNow);

            var leaderAccount = WorldService.RequireAccount(leaderData, room.Leader);
            var leaderWorld = GroupDupService.EligibleRoleStatic(leaderData, room.Leader);
            var memberAccount = WorldService.RequireAccount(memberData, room.Member);
            var memberWorld = GroupDupService.EligibleRoleStatic(memberData, room.Member);
            GroupDupService.CheckChosenStatic(leaderWorld, memberWorld, room.Chosen);

            var seq = checked(state.Sequence + 1);
            var battleFact = GroupDupBattleRules.RunCross(
                leaderZoneRuntime.Dungeon, leaderData, leaderAccount, leaderWorld,
                memberZoneRuntime.Dungeon, memberData, memberAccount, memberWorld,
                _catalog.Value, stage.Id, room.Chosen, commitNow, seq, draw);
            var battleBytes = JsonSerializer.SerializeToUtf8Bytes(battleFact);

            var participants = new Dictionary<ulong, GroupDupPersonalReceipt>();
            var mirrorKeys = new Dictionary<ulong, string>();

            // Prepare cross operation payload first so its exact SHA256 binds into both home-zone mirror receipts
            var leaderBeforeBytes = JsonSerializer.SerializeToUtf8Bytes(leaderAccount);
            var memberBeforeBytes = JsonSerializer.SerializeToUtf8Bytes(memberAccount);

            var leaderPersonal = SettleCrossParticipant(leaderData, leaderAccount, leaderWorld, stage, battleFact.Won, commitNow,
                out var leaderHomeSeq, out var leaderBeforeDom, out var leaderAfterDom);
            participants[room.Leader] = leaderPersonal;

            var memberPersonal = SettleCrossParticipant(memberData, memberAccount, memberWorld, stage, battleFact.Won, commitNow,
                out var memberHomeSeq, out var memberBeforeDom, out var memberAfterDom);
            participants[room.Member] = memberPersonal;

            var opPayload = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = "cross-groupdup-battle-v1",
                sequence = seq,
                room_id = request.RoomId,
                stage_id = stage.Id,
                leader = room.Leader,
                leader_zone = room.LeaderZoneId,
                member = room.Member,
                member_zone = room.MemberZoneId,
                request_sha256 = rawHash,
                request_base64 = Convert.ToBase64String(raw),
                battle_sha256 = FormationReceiptPolicy.Hash(battleBytes),
                participants
            });
            var crossOp = registry.CrossStore.RecordOperation(working, crossOpKey, MirrorFeature, Version, ts, opPayload);

            mirrorKeys[room.Leader] = WriteBattleMirror(
                leaderData, room.LeaderZoneId, room.Leader, leaderAccount, leaderBeforeBytes,
                crossOp, seq, leaderHomeSeq, ts, stage.Id, battleFact.Won, leaderBeforeDom, leaderAfterDom, leaderPersonal, raw, request.OperationId);

            mirrorKeys[room.Member] = WriteBattleMirror(
                memberData, room.MemberZoneId, room.Member, memberAccount, memberBeforeBytes,
                crossOp, seq, memberHomeSeq, ts, stage.Id, battleFact.Won, memberBeforeDom, memberAfterDom, memberPersonal);

            committedBattle = new CrossGroupDupBattleRecord(
                crossOpKey, seq, request.RoomId, stage.Id, ts,
                room.Leader, room.LeaderZoneId, room.Member, room.MemberZoneId,
                battleBytes, participants, mirrorKeys);

            state.Battles.Add(crossOpKey, committedBattle);
            room.BattleOperation = crossOpKey;
            RemoveInvites(state, request.RoomId);
            state.Sequence = seq;
            state.ObservedAtMs = ts;
            memberToPush = room.Member;
            return true;
        });

        if (memberToPush != 0)
            registry.Sessions.EnqueuePush(memberToPush, 222, []);

        var finalCross = registry.CrossStore.Read().GroupDup!;
        var replyAt = clock.GetUtcNow();
        return ReadZoneViews(ProjectionZones(finalCross, callerZoneId, id, replyAt, request.RoomId), homes =>
            BuildBattleResponse(finalCross, homes, callerZoneId, id, "battle-room", request.RoomId, committedBattle, replyAt, replayed: false));
    }

    private GroupDupPersonalReceipt SettleCrossParticipant(
        SaveData homeData,
        AccountRecord account,
        EnterWorldResponse world,
        GroupDupStageRule stage,
        bool won,
        DateTimeOffset now,
        out ulong homeSequence,
        out string beforeDomainSha,
        out string afterDomainSha)
    {
        var state = GroupDupService.RequireStateStatic(homeData);
        var ts = now.ToUnixTimeMilliseconds();
        if (ts < state.ObservedAtMs || account.ObservedWorldInteractionAtMs > (ulong)ts || world.Ready.ServerTimeMs > (ulong)ts)
            throw new InvalidDataException($"CrossGroupDup settlement clock precedes participant {account.AccountId}.");

        beforeDomainSha = GroupDupService.DomainHash(state);
        if (!state.Players.TryGetValue(account.AccountId, out var player))
        {
            player = new GroupDupPlayerRecord();
            state.Players.Add(account.AccountId, player);
        }
        var day = GroupDupService.DayStatic(now);
        var beforeTimes = GroupDupService.TimesStatic(player, day);
        var beforeScore = GroupDupService.WeeklyScoreStatic(player, now);
        var beforeCurrency = GroupDupService.CurrencyStatic(world);
        var beforeBox = GroupDupService.BoxStatic(world, stage.BoxDefinitionId);

        var award = GroupDupBattleRules.CalculateAward(
            account.AccountId, stage.Id, group: true, won, firstClear: false,
            eligible: beforeTimes > 0, now, stage.Score, stage.SoulCrystals, GroupDupService.BaseRewardsStatic(stage));

        player.Day = day;
        player.Remaining = checked(beforeTimes - (award.ConsumedAttempt ? 1u : 0u));
        player.Score = checked(beforeScore + award.Settlement.Score);
        if (award.ConsumedAttempt)
        {
            var actual = award.Settlement.Rewards.Select(r => new ResourceRewardSummary
            {
                RewardType = r.RewardType,
                DefinitionId = r.DefinitionId,
                Quantity = r.Quantity
            }).ToArray();
            _rewards.Value.Validate(actual);
            _rewards.Value.Grant(account, world, now, actual);
        }
        account.ObservedWorldInteractionAtMs = checked((ulong)ts);
        account.World = world.ToByteArray();

        homeSequence = checked(state.Sequence + 1);
        state.Sequence = homeSequence;
        state.ObservedAtMs = ts;
        GroupDupService.Seal(homeData);
        afterDomainSha = GroupDupService.DomainHash(state);

        return new GroupDupPersonalReceipt(
            award.Settlement.ToByteArray(),
            beforeTimes,
            player.Remaining,
            beforeScore,
            player.Score,
            beforeCurrency,
            GroupDupService.CurrencyStatic(world),
            beforeBox,
            GroupDupService.BoxStatic(world, stage.BoxDefinitionId));
    }

    private static string WriteBattleMirror(
        SaveData homeData,
        uint homeZoneId,
        ulong roleAccountId,
        AccountRecord account,
        byte[] beforeAccountBytes,
        CrossOperationRecord crossOp,
        ulong crossSeq,
        ulong homeSeq,
        long ts,
        uint stageId,
        bool won,
        string beforeDomainSha,
        string afterDomainSha,
        GroupDupPersonalReceipt personal, byte[]? request = null, ByteString? operationId = null)
    {
        var hex32 = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(FormattableString.Invariant($"{Version}/{crossOp.Key}/{roleAccountId}"))).AsSpan(0, 16));
        var afterAccountBytes = JsonSerializer.SerializeToUtf8Bytes(account);
        var responseBytes = new ExecuteGroupDupActionResponse
        {
            Action = "battle-room",
            Settlement = GroupDupSettlement.Parser.ParseFrom(personal.Settlement)
        }.ToByteArray();

        var settlementFact = new GroupDupCrossSettlementReceipt(
            homeSeq, crossSeq, crossOp.Key, ts, stageId, won, beforeDomainSha, afterDomainSha, personal,
            request is null ? null : crossOp.PayloadSha256, request);

        var audit = homeData.FormationReceiptAudit
            ?? throw new InvalidDataException("CrossGroupDup home mirror requires activated FormationReceiptAudit.");
        var key = operationId is null ? CrossFoundationService.MirrorOperationKey(roleAccountId, MirrorFeature, hex32)
            : GroupDupService.Key(roleAccountId, operationId);
        var mirror = operationId is null ? new CrossHomeMirrorReceipt(
            CrossWorldStore.RuleVersion,
            MirrorFeature,
            crossOp.Key,
            crossOp.PayloadSha256,
            homeZoneId,
            roleAccountId,
            ts,
            beforeAccountBytes,
            afterAccountBytes,
            audit.CurrentReceipts.Length,
            FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts)) : null;
        var record = new OperationRecord
        {
            ReceiptFormat = request is null ? CrossFoundationService.MirrorReceiptFormat : Version,
            RequestSha256 = request is null ? crossOp.PayloadSha256 : FormationReceiptPolicy.Hash(request),
            CommittedAtMs = ts,
            Response = responseBytes,
            CrossMirrorReceipt = mirror,
            GroupDupCrossSettlement = settlementFact
        };
        homeData.Operations.Add(key, record);
        FormationReceiptPolicy.AddCurrent(homeData, key, record);
        return key;
    }

    private ExecuteGroupDupActionResponse BuildReplayResponse(
        CrossGroupDupState crossState,
        uint callerZoneId,
        ulong id,
        string action,
        CrossOperationRecord priorOp,
        DateTimeOffset now)
    {
        if (FindBattle(crossState, priorOp.Key) is { } battleRec)
            return ReadZoneViews(ProjectionZones(crossState, callerZoneId, id, now, battleRec.RoomId), homes =>
                BuildBattleResponse(crossState, homes, callerZoneId, id, action, battleRec.RoomId, battleRec, now, replayed: true));

        return new ExecuteGroupDupActionResponse
        {
            Action = action,
            Replayed = true,
            State = ProjectPublished(crossState, callerZoneId, id, now)
        };
    }

    private ExecuteGroupDupActionResponse BuildBattleResponse(
        CrossGroupDupState crossState,
        IReadOnlyDictionary<uint, SaveData> zoneReads,
        uint callerZoneId,
        ulong id,
        string action,
        string settledRoomId,
        CrossGroupDupBattleRecord battleRec,
        DateTimeOffset now,
        bool replayed)
    {
        var settlement = GroupDupSettlement.Parser.ParseFrom(battleRec.Participants[id].Settlement);
        var stateView = Project(crossState, zoneReads, callerZoneId, id, now, includeTicket: false);
        if (stateView.Room?.RoomId != settledRoomId && FindRoom(crossState, settledRoomId) is { } room)
            stateView.Room = RoomView(zoneReads, settledRoomId, room, battleRec.BattleBytes, now);

        var callerData = zoneReads[callerZoneId];
        var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(callerData, id));
        var response = new ExecuteGroupDupActionResponse
        {
            Action = action,
            Replayed = replayed,
            State = stateView,
            Battle = GroupDupService.ParseBattle(battleRec.BattleBytes).ToBattle(),
            Settlement = settlement
        };
        response.Rewards.Add(settlement.Rewards);
        response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Where(row => row.CurrencyId == 87));
        foreach (var item in settlement.Rewards.Where(row => row.RewardType == 4))
            response.ItemStacks.Add(new ItemStack { ItemId = item.DefinitionId, Quantity = GroupDupService.BoxStatic(world, item.DefinitionId) });
        return response;
    }

    private readonly record struct InvitingRoom(string InviteId, string RoomId, ulong Leader, uint LeaderZoneId, uint Stage, long CreatedAtMs);

    private sealed record RoomRead(KeyValuePair<string, CrossGroupDupRoomRecord> Room, byte[]? Battle,
        InvitingRoom[] Invites, CrossGroupDupMatchTicket? Ticket, ActiveRoomIndex ActiveRooms);

    private RoomRead CaptureRoomRead(CrossGroupDupState state, ulong id, DateTimeOffset now)
    {
        var activeRooms = LookupActiveRooms(state);
        var (key, room) = activeRooms.Find(state, id, now);
        var roomCopy = room is null ? default : KeyValuePair.Create(key, new CrossGroupDupRoomRecord
        {
            Leader = room.Leader, LeaderZoneId = room.LeaderZoneId, Member = room.Member, MemberZoneId = room.MemberZoneId,
            Stage = room.Stage, ExpiresAtMs = room.ExpiresAtMs, Chosen = room.Chosen.ToArray(), BattleOperation = room.BattleOperation,
            Acknowledged = new(room.Acknowledged)
        });
        var invites = AvailableInvites(state, id, now).Select(pair =>
        {
            var invitingRoom = state.Rooms[pair.Value.RoomId];
            return new InvitingRoom(pair.Key, pair.Value.RoomId, invitingRoom.Leader, invitingRoom.LeaderZoneId, invitingRoom.Stage,
                pair.Value.CreatedAtMs);
        }).ToArray();
        return new(roomCopy, room is null ? null : BattleBytes(state, room)?.ToArray(), invites, state.Tickets.GetValueOrDefault(id), activeRooms);
    }

    private GroupDupState Project(
        CrossGroupDupState crossState,
        IReadOnlyDictionary<uint, SaveData> zoneReads,
        uint callerZoneId,
        ulong id,
        DateTimeOffset now,
        bool includeTicket = true,
        bool includeRankings = false) =>
        Project(CaptureRoomRead(crossState, id, now), zoneReads, callerZoneId, id, now, includeTicket, includeRankings);

    private GroupDupState Project(
        RoomRead roomRead, IReadOnlyDictionary<uint, SaveData> zoneReads, uint callerZoneId,
        ulong id, DateTimeOffset now, bool includeTicket, bool includeRankings)
    {
        var callerData = zoneReads[callerZoneId];
        var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(callerData, id));
        var weekday = GroupDupService.WeekdayStatic(now);
        var at = checked((ulong)now.ToUnixTimeMilliseconds());
        var projection = new GroupDupState { ServerTimeMs = at, Weekday = weekday };
        if (callerData.GroupDup is not { } homeState || world.Profile.Baseline.Role.Level < MinimumLevel)
            return projection;

        projection.Open = true;
        var player = homeState.Players.GetValueOrDefault(id);
        var day = GroupDupService.DayStatic(now);
        var titlesActive = callerData.GroupDupTitleActivation is not null;
        var ranked = includeRankings || titlesActive ? GroupDupService.CurrentRanks(callerData, homeState, now) : [];

        projection.RewardTimes = GroupDupService.TimesStatic(player, day);
        GroupDupService.ProjectPurchasesStatic(callerData, player, world, day, projection);
        projection.Score = GroupDupService.WeeklyScoreStatic(player, now);
        if (includeRankings || titlesActive) projection.MyRank = GroupDupRankRules.RankOf(ranked, id);
        if (includeRankings)
        {
            GroupDupService.ProjectRankingsStatic(callerData, projection, ranked, _portraits.Value, _rewards.Value.Growth, now);
            projection.RankRewards.Add(GroupDupWeekMailService.ProjectRankRewards());
        }
        if (titlesActive) projection.Titles.Add(GroupDupTitleRules.Project());
        projection.Currency = GroupDupService.CurrencyStatic(world);
        var today = player?.SoloProgress.GetValueOrDefault(weekday) ?? 0;
        projection.CurrentStageId = (weekday - 1) * 20 + Math.Min(20, today + 1);
        projection.Progress.Add(Enumerable.Range(1, 7).Select(d => new GroupDupProgress
        {
            Weekday = (uint)d,
            HighestSoloDifficulty = player?.SoloProgress.GetValueOrDefault((uint)d) ?? 0
        }));
        projection.Stages.Add(_catalog.Value.Stages.Values.OrderBy(r => r.Id).Select(r => new GroupDupStage
        {
            DefinitionId = r.Id, Weekday = r.Day, Difficulty = r.Difficulty, Name = r.Name, FormationId = r.FormationId,
            RecommendedPower = r.RecommendedPower, Score = r.Score, Currency = r.SoulCrystals, HeroIconId = r.BossIconId,
            DisplayModelId = r.DisplayModelId, Quality = r.Quality, Characteristics = r.Description,
            DifficultyText = r.DifficultyText, SoulMasterText = r.SoulMasterText, FirstClearRefundsAttempt = r.FirstClearRefundsAttempt,
            Rewards = { GroupDupService.BaseRewardsStatic(r) }
        }));

        var activeRooms = roomRead.ActiveRooms;
        var (roomId, room) = roomRead.Room;
        if (room is not null)
        {
            projection.Room = RoomView(zoneReads, roomId, room, roomRead.Battle, now);
            if (NeedsFriendCandidates(room, id, now))
            {
                var stage = _catalog.Value.Stage(room.Stage);
                var callerZoneName = registry.RequireZone(callerZoneId).Summary.Name;
                var addedIds = new HashSet<ulong>();

                // Tier 1: Same-zone online unblocked friends/guildmates
                foreach (var peer in callerData.Accounts.Where(a => a.AccountId != id && a.World is not null &&
                    IsPlayerOnline(a.AccountId) && GroupDupService.CanInviteStatic(callerData, id, a.AccountId)))
                {
                    if (projection.Friends.Count >= MaxFriendEntries) break;
                    var peerWorld = WorldService.ReadSavedWorld(peer);
                    var role = peerWorld.Profile.Baseline.Role;
                    if (role.Level < MinimumLevel || !IsUnlocked(homeState, peer.AccountId, stage) ||
                        activeRooms.FindRoomId(peer.AccountId, now) is not null) continue;
                    addedIds.Add(peer.AccountId);
                    projection.Friends.Add(new GroupDupFriend
                    {
                        PlayerId = peer.AccountId,
                        Name = role.Name,
                        ZoneName = callerZoneName,
                        GuildName = GuildService.CurrentGuildName(callerData, peer.AccountId),
                        Level = role.Level,
                        AvatarId = role.AvatarId,
                        Quality = HeroAppearance(peerWorld).DisplayQuality,
                        CombatPower = peerWorld.Formation.Baseline.CombatPower,
                        LastSeenAtMs = at
                    });
                }

                // Tier 2: Cross-zone eligible online roles ordered by CombatPower desc, CrossPlayerId asc (cap 50)
                if (projection.Friends.Count < MaxFriendEntries)
                {
                    var crossCandidates = new List<(GroupDupFriend Friend, ulong Power, ulong Id)>();
                    foreach (var zRuntime in registry.Zones)
                    {
                        if (zRuntime.Entry.ZoneId == callerZoneId) continue;
                        if (!zoneReads.TryGetValue(zRuntime.Entry.ZoneId, out var zData) || zData.GroupDup is not { } zGroupDup) continue;
                        foreach (var peer in zData.Accounts.Where(a => a.World is not null && IsPlayerOnline(a.AccountId)))
                        {
                            if (addedIds.Contains(peer.AccountId)) continue;
                            var peerWorld = WorldService.ReadSavedWorld(peer);
                            var role = peerWorld.Profile.Baseline.Role;
                            if (role.Level < MinimumLevel || !IsUnlocked(zGroupDup, peer.AccountId, stage) ||
                                activeRooms.FindRoomId(peer.AccountId, now) is not null) continue;
                            var friend = new GroupDupFriend
                            {
                                PlayerId = peer.AccountId,
                                Name = role.Name,
                                ZoneName = zRuntime.Summary.Name,
                                GuildName = GuildService.CurrentGuildName(zData, peer.AccountId),
                                Level = role.Level,
                                AvatarId = role.AvatarId,
                                Quality = HeroAppearance(peerWorld).DisplayQuality,
                                CombatPower = peerWorld.Formation.Baseline.CombatPower,
                                LastSeenAtMs = at
                            };
                            crossCandidates.Add((friend, friend.CombatPower, peer.AccountId));
                        }
                    }

                    foreach (var item in crossCandidates
                        .OrderByDescending(c => c.Power)
                        .ThenBy(c => c.Id)
                        .Take(MaxFriendEntries - projection.Friends.Count))
                    {
                        projection.Friends.Add(item.Friend);
                    }
                }
            }
        }

        foreach (var invite in roomRead.Invites)
        {
            var senderZoneData = zoneReads[invite.LeaderZoneId];
            var senderZoneName = registry.RequireZone(invite.LeaderZoneId).Summary.Name;
            var senderMember = Member(senderZoneData, invite.Leader, 0, now);
            var stage = _catalog.Value.Stage(invite.Stage);
            var senderDisplayName = invite.LeaderZoneId == callerZoneId
                ? senderMember.Name
                : $"【{senderZoneName}】{senderMember.Name}";
            projection.Invitations.Add(new GroupDupInvitation
            {
                InvitationId = invite.InviteId,
                RoomId = invite.RoomId,
                StageId = stage.Id,
                SenderPlayerId = senderMember.PlayerId,
                SenderName = senderDisplayName,
                GuildName = GuildService.CurrentGuildName(senderZoneData, senderMember.PlayerId),
                Quality = senderMember.Fighters.Single(r => r.Starter).Quality,
                Level = senderMember.Level,
                AvatarId = senderMember.AvatarId,
                StageName = stage.Name,
                DifficultyText = stage.DifficultyText,
                CreatedAtMs = checked((ulong)invite.CreatedAtMs)
            });
        }

        if (includeTicket && room is null && roomRead.Ticket is { } crossTicket &&
            crossTicket.ExpiresAtMs > now.ToUnixTimeMilliseconds())
        {
            return GroupDupMatchProtocol.Bind(projection, new GroupDupMatchTicket(
                crossTicket.TicketId, crossTicket.StageId, crossTicket.CreatedAtMs, crossTicket.ExpiresAtMs));
        }
        return projection;
    }

    private static byte[]? BattleBytes(CrossGroupDupState state, CrossGroupDupRoomRecord room) =>
        room.BattleOperation is { } battleKey && state.Battles.TryGetValue(battleKey, out var battle) ? battle.BattleBytes : null;

    private GroupDupRoom RoomView(
        IReadOnlyDictionary<uint, SaveData> zoneReads,
        string roomId,
        CrossGroupDupRoomRecord room,
        byte[]? battleBytes,
        DateTimeOffset now)
    {
        var view = new GroupDupRoom
        {
            RoomId = roomId,
            StageId = room.Stage,
            LeaderPlayerId = room.Leader,
            ExpiresAtMs = checked((ulong)room.ExpiresAtMs),
            Status = room.BattleOperation is null ? "waiting" : "settled",
            Chosen = { room.Chosen }
        };
        view.Members.Add(Member(zoneReads[room.LeaderZoneId], room.Leader, 0, now));
        if (room.Member != 0)
            view.Members.Add(Member(zoneReads[room.MemberZoneId], room.Member, 7, now));
        if (battleBytes is not null) view.Battle = GroupDupService.ParseBattle(battleBytes).ToBattle();
        return view;
    }

    private GroupDupMember Member(SaveData memberZoneData, ulong id, uint offset, DateTimeOffset now)
    {
        var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(memberZoneData, id));
        var role = world.Profile.Baseline.Role;
        var homeState = GroupDupService.RequireStateStatic(memberZoneData);
        var ranks = memberZoneData.GroupDupTitleActivation is null
            ? null
            : GroupDupService.CurrentRanks(memberZoneData, homeState, now)
                .Select((r, idx) => (r.AccountId, Rank: checked((uint)idx + 1)))
                .ToDictionary(x => x.AccountId, x => x.Rank);
        return new GroupDupMember
        {
            PlayerId = id,
            Name = role.Name,
            Level = role.Level,
            VipLevel = world.Profile.Baseline.VipLevel,
            AvatarId = role.AvatarId,
            ModelId = HeroAppearance(world).ModelId,
            BattlePower = world.Formation.Baseline.CombatPower,
            Score = GroupDupService.WeeklyScoreStatic(homeState.Players.GetValueOrDefault(id), now),
            Rank = ranks?.GetValueOrDefault(id) ?? 0,
            Fighters = { GroupDupService.FightersStatic(world, offset, _portraits.Value, _rewards.Value.Growth) }
        };
    }

    private BattlePartnerAppearance HeroAppearance(EnterWorldResponse world)
    {
        var hero = world.Heroes.SelectMany(r => r.BaselineChunk.Heroes).Single(r => r.HeroInstanceId == 1);
        return _rewards.Value.Growth.PartnerBattle.Appearance(hero.HeroDefinitionId, hero.BreakthroughLevel, hero.AscensionLevel, hero.GoldAdvanced);
    }

    private T ReadZoneViews<T>(HashSet<uint>? selected, Func<IReadOnlyDictionary<uint, SaveData>, T> project)
    {
        var zones = registry.Zones.Where(zone => selected is null || selected.Contains(zone.Entry.ZoneId))
            .OrderBy(zone => zone.Entry.ZoneId).ToArray();
        var homes = new Dictionary<uint, SaveData>(zones.Length);
        // Match the cross-batch home lock order; project detached data before releasing those gates.
        return ReadNext(0);

        T ReadNext(int index)
        {
            if (index == zones.Length) return project(homes);
            var zone = zones[index];
            return zone.Store.ReadUnsettledProjection(data =>
            {
                homes.Add(zone.Entry.ZoneId, data);
                return ReadNext(index + 1);
            });
        }
    }

    private GroupDupState ProjectPublished(CrossGroupDupState state, uint callerZoneId, ulong id, DateTimeOffset now) =>
        ReadZoneViews(ProjectionZones(state, callerZoneId, id, now), homes => Project(state, homes, callerZoneId, id, now));

    private HashSet<uint>? ProjectionZones(CrossGroupDupState state, uint callerZoneId, ulong id, DateTimeOffset now,
        string? settledRoomId = null)
    {
        var (_, active) = LookupActiveRooms(state).Find(state, id, now);
        if (NeedsFriendCandidates(active, id, now)) return null;

        var zones = new HashSet<uint> { callerZoneId };
        AddRoomZones(zones, active);
        if (settledRoomId is not null) AddRoomZones(zones, FindRoom(state, settledRoomId));
        foreach (var invite in AvailableInvites(state, id, now)) zones.Add(state.Rooms[invite.Value.RoomId].LeaderZoneId);
        return zones;
    }

    private void RequireEligibleHome(uint callerZoneId, ulong id) =>
        registry.RequireZone(callerZoneId).Store.ReadUnsettledProjection(data =>
        {
            _ = GroupDupService.RequireStateStatic(data);
            _ = GroupDupService.EligibleRoleStatic(data, id);
            return true;
        });

    // The leader's empty-room candidate listing may use every online zone.
    private bool NeedsFriendCandidates(CrossGroupDupRoomRecord? room, ulong id, DateTimeOffset now) =>
        room is not null && room.Leader == id && room.Member == 0 && room.BattleOperation is null &&
        _catalog.Value.Stage(room.Stage).Day == GroupDupService.WeekdayStatic(now);

    private static void AddRoomZones(HashSet<uint> zones, CrossGroupDupRoomRecord? room)
    {
        if (room is null) return;
        zones.Add(room.LeaderZoneId);
        if (room.Member != 0) zones.Add(room.MemberZoneId);
    }

    private HashSet<uint> AdmissionZones(CrossGroupDupState state, uint callerZoneId, ExecuteGroupDupActionRequest request)
    {
        var zones = new HashSet<uint> { callerZoneId };
        if (request.Action == "auto-match")
            zones.UnionWith(state.Tickets.Values.Where(ticket => ticket.StageId == request.StageId).Select(ticket => ticket.ZoneId));
        if (request.Action == "invite" && CrossRoleKey.TryDecode(request.TargetPlayerId, out var targetZoneId, out _, out _))
            zones.Add(targetZoneId);
        var roomId = request.Action == "respond-invite" && state.Invites.TryGetValue(request.InvitationId, out var invite)
            ? invite.RoomId : request.RoomId;
        AddRoomZones(zones, FindRoom(state, roomId));
        return zones;
    }

    private GroupDupStageRule RequireStage(SaveData zoneData, uint stageId, ulong player, DateTimeOffset now)
    {
        var state = GroupDupService.RequireStateStatic(zoneData);
        if (!_catalog.Value.Stages.TryGetValue(stageId, out var stage) || stage.Day != GroupDupService.WeekdayStatic(now))
            throw Reject(ResultCode.GroupDupStageInvalid, "只能挑战当前轮换的共战关卡。");
        if (!IsUnlocked(state, player, stage))
            throw Reject(ResultCode.DungeonStageLocked, "共战难度尚未单人解锁。");
        return stage;
    }

    private static bool HasEligibleUnlockedRole(SaveData zoneData, ulong id, GroupDupStageRule stage)
    {
        if (zoneData.GroupDup is not { } state) return false;
        var acc = zoneData.Accounts.SingleOrDefault(a => a.AccountId == id && a.World is not null);
        if (acc is null) return false;
        return WorldService.ReadSavedRoleHeader(acc).Profile.Baseline.Role.Level >= MinimumLevel && IsUnlocked(state, id, stage);
    }

    private static bool IsUnlocked(GroupDupWorldState state, ulong id, GroupDupStageRule stage) =>
        stage.Difficulty <= 1 + (state.Players.GetValueOrDefault(id)?.SoloProgress.GetValueOrDefault(stage.Day) ?? 0);

    private static bool IsParticipant(CrossGroupDupRoomRecord room, ulong id) => room.Leader == id || room.Member == id;
    private static bool IsOpen(CrossGroupDupRoomRecord room, DateTimeOffset now) =>
        room.BattleOperation is null && room.ExpiresAtMs > now.ToUnixTimeMilliseconds();

    private static KeyValuePair<string, CrossGroupDupRoomRecord> ActiveRoom(CrossGroupDupState state, ulong id, DateTimeOffset now) =>
        state.Rooms.SingleOrDefault(r => IsParticipant(r.Value, id) &&
            (IsOpen(r.Value, now) || r.Value.BattleOperation is not null && !r.Value.Acknowledged.Contains(id)));

    private ActiveRoomIndex LookupActiveRooms(CrossGroupDupState snapshot) => _activeRoomIndexes.GetValue(snapshot, static state => new(state));

    // Indexed only on committed views, not room-mutation drafts; archive and source replay stay intact.
    private sealed class ActiveRoomIndex(CrossGroupDupState snapshot)
    {
        private readonly record struct Candidate(ulong Owner, string RoomId, long ExpiresAtMs, bool AwaitingAck);
        private readonly ILookup<ulong, Candidate> _potential = Rows(snapshot).ToLookup(row => row.Owner);

        public string? FindRoomId(ulong id, DateTimeOffset now)
        {
            var at = now.ToUnixTimeMilliseconds();
            return _potential[id].Where(row => row.AwaitingAck || row.ExpiresAtMs > at).Select(row => row.RoomId).SingleOrDefault();
        }

        public KeyValuePair<string, CrossGroupDupRoomRecord> Find(CrossGroupDupState state, ulong id, DateTimeOffset now) =>
            FindRoomId(id, now) is { } key ? KeyValuePair.Create(key, state.Rooms[key]) : default;

        private static IEnumerable<Candidate> Rows(CrossGroupDupState state)
        {
            foreach (var (key, room) in state.Rooms)
            {
                var settled = room.BattleOperation is not null;
                if (!settled || !room.Acknowledged.Contains(room.Leader)) yield return new(room.Leader, key, room.ExpiresAtMs, settled);
                // Zero denotes the empty member slot, not a participant.
                if (room.Member != 0 && room.Member != room.Leader && (!settled || !room.Acknowledged.Contains(room.Member)))
                    yield return new(room.Member, key, room.ExpiresAtMs, settled);
            }
        }
    }

    private CrossGroupDupRoomRecord? FindRoom(CrossGroupDupState state, string roomId) =>
        state.Rooms.GetValueOrDefault(roomId) ?? registry.CrossStore.ReadArchivedRoom(roomId)?.Room;

    private CrossGroupDupBattleRecord? FindBattle(CrossGroupDupState state, string key) =>
        state.Battles.GetValueOrDefault(key) ?? registry.CrossStore.ReadArchivedBattle(key)?.Battle;

    private CrossGroupDupRoomRecord ParticipantRoom(CrossGroupDupState state, string roomId, ulong player)
    {
        if (FindRoom(state, roomId) is not { } room || !IsParticipant(room, player))
            throw Reject(ResultCode.GroupDupRoomInvalid, "共战房间不存在或该账号不属于房间。");
        return room;
    }

    private CrossGroupDupRoomRecord OpenRoom(CrossGroupDupState state, string roomId, ulong player, DateTimeOffset now, bool leader)
    {
        var room = ParticipantRoom(state, roomId, player);
        if (!IsOpen(room, now)) throw Reject(ResultCode.GroupDupStateChanged, "共战房间已结束或到期。");
        if (leader && room.Leader != player) throw Reject(ResultCode.GroupDupNotLeader, "该操作仅限共战队长。");
        return room;
    }

    private static void RequireUnassigned(CrossGroupDupState state, ulong id, DateTimeOffset now)
    {
        if (ActiveRoom(state, id, now).Value is not null)
            throw Reject(ResultCode.GroupDupStateChanged, "该角色已有共战房间或未确认的战斗。");
    }

    private static uint InvitationError(CrossGroupDupState state, ulong id, ExecuteGroupDupActionRequest request, DateTimeOffset now)
    {
        if (!state.Invites.TryGetValue(request.InvitationId, out var invite) || invite.Target != id ||
            !state.Rooms.TryGetValue(invite.RoomId, out var room) || !IsOpen(room, now))
            return 1u;
        return request.Accept && room.Member != 0 ? 2u : 0u;
    }

    private static IEnumerable<KeyValuePair<string, CrossGroupDupInviteRecord>> AvailableInvites(CrossGroupDupState state, ulong id, DateTimeOffset now) =>
        state.Invites.Where(r => r.Value.Target == id && state.Rooms.TryGetValue(r.Value.RoomId, out var rm) && IsOpen(rm, now) && rm.Member == 0);

    private static void RemoveInvites(CrossGroupDupState state, string roomId)
    {
        foreach (var k in state.Invites.Where(r => r.Value.RoomId == roomId).Select(r => r.Key).ToArray())
            state.Invites.Remove(k);
    }

    private static void RemoveExpired(CrossGroupDupState state, DateTimeOffset now)
    {
        foreach (var k in state.Rooms.Where(r => r.Value.BattleOperation is null && !IsOpen(r.Value, now)).Select(r => r.Key).ToArray())
        {
            RemoveInvites(state, k);
            state.Rooms.Remove(k);
        }
    }

    private static void RemoveExpiredTickets(Dictionary<ulong, CrossGroupDupMatchTicket> tickets, long at)
    {
        foreach (var id in tickets.Where(r => r.Value.ExpiresAtMs <= at).Select(r => r.Key).ToArray())
            tickets.Remove(id);
    }

    private static long MatchDeadline(DateTimeOffset now)
    {
        var nextDay = now.ToOffset(BusinessOffset).Date.AddDays(1);
        return Math.Min(checked(now.ToUnixTimeMilliseconds() + RoomLifetimeMs), new DateTimeOffset(nextDay, BusinessOffset).ToUnixTimeMilliseconds());
    }

    private static ulong PowerGap(ulong a, ulong b) => a < b ? b - a : a - b;
    internal static string CrossOpKey(ulong id, ByteString op) => FormattableString.Invariant($"groupdup/{id}/{Convert.ToHexString(op.Span)}");
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);

    public static void ValidateCrossStore(CrossSaveData crossData, IReadOnlyDictionary<uint, SaveData> zoneDataById) =>
        ValidateCrossStore(crossData, zoneDataById, archive: null);

    internal static void ValidateCrossStore(CrossSaveData crossData, IReadOnlyDictionary<uint, SaveData> zoneDataById,
        CrossGroupDupArchiveStorage? archive)
    {
        if (crossData.GroupDupArchive is not null && archive is null)
            throw new InvalidDataException("An archived cross-groupdup snapshot requires its authenticated cold history.");
        if (crossData.GroupDup is not { } state) return;
        if (state.Version != Version || state.SourceSha256 != GroupDupCatalog.SourceSha256 ||
            state.ActivatedAtMs <= 0 || state.ObservedAtMs < state.ActivatedAtMs)
            throw new InvalidDataException("CrossGroupDupState header is invalid.");

        var battles = state.Battles.Concat(archive?.Entries.Select(row => KeyValuePair.Create(row.Battle.CrossOperationKey, row.Battle)) ?? []);
        foreach (var (battleKey, battleRec) in battles)
        {
            if (!crossData.Operations.ContainsKey(battleKey) || battleRec.Participants.Count != 2)
                throw new InvalidDataException($"CrossGroupDup battle {battleKey} is missing its CrossOperationRecord or 2 participants.");
            var fact = GroupDupService.ParseBattle(battleRec.BattleBytes);
            GroupDupBattleRules.ValidateReplay(fact);
            if (battleRec.HomeMirrorKeys.Count != 2 || !battleRec.Participants.Keys.ToHashSet().SetEquals(battleRec.HomeMirrorKeys.Keys))
                throw new InvalidDataException($"CrossGroupDup battle {battleKey} lacks both distinct home mirrors.");
            foreach (var (pid, mirrorKey) in battleRec.HomeMirrorKeys)
            {
                var (zId, _, _) = CrossRoleKey.Decode(pid);
                if (!zoneDataById.TryGetValue(zId, out var zData) || !zData.Operations.TryGetValue(mirrorKey, out var homeOp) ||
                    homeOp.GroupDupCrossSettlement is not { } cs || cs.CrossOperationKey != battleKey || cs.CrossSequence != battleRec.CrossSequence ||
                    (IsLeaderReceipt(homeOp) ? pid != battleRec.Leader || cs.CrossOperationSha256 != crossData.Operations[battleKey].PayloadSha256
                        : homeOp.CrossMirrorReceipt?.CrossOperationSha256 != crossData.Operations[battleKey].PayloadSha256))
                    throw new InvalidDataException($"CrossGroupDup battle {battleKey} participant {pid} home mirror {mirrorKey} failed cross-zone reconciliation.");
            }
        }
    }
}
