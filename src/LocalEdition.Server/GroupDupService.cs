using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.GroupDup.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GroupDupService
{
    private const uint MinimumLevel = 80;
    private const uint DailyTimes = 3;
    private const long RoomLifetimeMs = 300_000;
    internal const long InviteCooldownMs = 10_000;
    private readonly LocalStore store;
    private readonly TimeProvider clock;
    private readonly DungeonService dungeon;
    private readonly Func<int, int> draw;
    private readonly Lazy<GroupDupCatalog> catalog;
    private readonly Lazy<AcquisitionRewards> rewards;
    private readonly Lazy<ArenaCatalog> portraits;
    private readonly object mutations = new();
    private readonly Dictionary<ulong, int> online = [];
    private readonly Dictionary<(ulong Leader, ulong Target), long> inviteCooldownUntilMs = [];
    private static readonly ConditionalWeakTable<object, RevisionWeekScore> RevisionScores = new();

    private sealed record CachedWeekScore(DateOnly Week, ulong Score);

    private sealed class RevisionWeekScore
    {
        public CachedWeekScore? Value;
    }

    internal GroupDupService(LocalStore store, TimeProvider clock, string catalogRoot, DungeonEnemyCatalog enemies,
        DungeonService dungeon, Func<int, int> draw)
    {
        this.store = store;
        this.clock = clock;
        this.dungeon = dungeon;
        this.draw = draw;
        catalog = new(() => new(enemies));
        rewards = new(() => new(catalogRoot));
        portraits = new(() => new(catalogRoot));
    }

    public void EnterSession(ulong id)
    {
        lock (online) online[id] = checked(online.GetValueOrDefault(id) + 1);
    }

    public void LeaveSession(ulong id)
    {
        lock (online)
        {
            if (online[id] == 1) online.Remove(id);
            else online[id]--;
        }
    }

    private HashSet<ulong> Online()
    {
        lock (online) return online.Keys.ToHashSet();
    }

    public GetGroupDupStateResponse GetState(ulong id)
    {
        if (TryCrossService() is { } cross) return cross.GetState(_zoneId, id);
        return store.ReadActivityProjection(data =>
            new GetGroupDupStateResponse { State = Project(data, id, clock.GetUtcNow(), includeRankings: true) });
    }

    internal string? InvitationRevision(ulong id)
    {
        if (TryCrossService() is { } cross) return cross.InvitationRevision(_zoneId, id);
        return store.ReadActivityProjectionWithVersion((data, version) =>
        {
            if (data.GroupDup is not { } state) return null;
            var now = clock.GetUtcNow();
            var invites = string.Join(",", AvailableInvites(state, id, now).Select(row => row.Key).Order(StringComparer.Ordinal));
            if (data.GroupDupTitleActivation is null) return invites;
            var week = BusinessWeek(now);
            return FormattableString.Invariant($"{invites}/{week:yyyy-MM-dd}/{PublishedRevisionScore(state, version, week)}");
        });
    }

    public ExecuteGroupDupActionResponse Execute(ulong id, ExecuteGroupDupActionRequest request)
    {
        if (TryCrossService() is { } cross)
            return cross.Execute(_zoneId, id, request, () => ExecuteLocalCore(id, request));
        return ExecuteLocalCore(id, request);
    }

    private ExecuteGroupDupActionResponse ExecuteLocalCore(ulong id, ExecuteGroupDupActionRequest request)
    {
        ValidateRequest(request);
        var raw = request.ToByteArray();
        var key = Key(id, request.OperationId);
        lock (mutations)
        {
            var at = clock.GetUtcNow();
            var existing = store.ReadActivityProjection(data => ReadAction(data, id, key, request, raw, at));
            if (existing is not null) return existing;
            if (request.Action is "battle-single" or "battle-room")
                return store.CommitWithBattleEquipmentOwners((data, keys) =>
                    Mutate(data, id, key, request, raw, clock.GetUtcNow(), keys));
            long committedAtMs = 0;
            ulong acceptedLeaderId = 0;
            var res = store.Commit(data =>
            {
                var commitNow = clock.GetUtcNow();
                committedAtMs = commitNow.ToUnixTimeMilliseconds();
                if (request.Action == "respond-invite" && request.Accept &&
                    data.GroupDup?.Invites.TryGetValue(request.InvitationId, out var inv) == true &&
                    data.GroupDup.Rooms.TryGetValue(inv.RoomId, out var rm))
                    acceptedLeaderId = rm.Leader;
                return Mutate(data, id, key, request, raw, commitNow);
            });
            if (request.Action == "invite")
                inviteCooldownUntilMs[(id, request.TargetPlayerId)] = checked(committedAtMs + InviteCooldownMs);
            else if (request.Action == "respond-invite" && request.Accept && acceptedLeaderId != 0)
                inviteCooldownUntilMs.Remove((acceptedLeaderId, id));
            return res;
        }
    }

    private ExecuteGroupDupActionResponse? ReadAction(SaveData data, ulong id, string key, ExecuteGroupDupActionRequest request,
        byte[] raw, DateTimeOffset now)
    {
        if (request.Action == "sync") return Reply(data, id, request.Action, now);
        if (IsMatchAction(request.Action) && data.GroupDupMatch is null)
            throw Reject(ResultCode.UnsupportedCommand, "此共战扩展入口尚未启用。");
        if (request.Action == "buy-times" && data.GroupDupPurchaseActivation is null)
            throw Reject(ResultCode.UnsupportedCommand, "共战购次尚未显式启用。");
        var state = RequireState(data);
        _ = EligibleRole(data, id);
        if (data.Operations.TryGetValue(key, out var old))
        {
            if (old.GroupDupReceipt is not { } receipt || !raw.AsSpan().SequenceEqual(receipt.Request))
                throw Reject(ResultCode.RequestConflict, "共战操作 ID 已被其他参数使用。");
            return Reply(data, id, request.Action, now, receipt, replayed: true);
        }
        if (request.Action == "claim-room")
        {
            var room = ParticipantRoom(state, request.RoomId, id);
            if (room.BattleOperation is not { } battle)
                throw Reject(ResultCode.GroupDupStateChanged, "该共战房间还没有已提交的战斗。");
            return Reply(data, id, request.Action, now, data.Operations[battle].GroupDupReceipt!, replayed: true);
        }
        if (request.Action == "respond-invite")
        {
            var code = InvitationError(state, id, request, now);
            if (code != 0) return new() { Action = request.Action, State = Project(data, id, now), BusinessError = code };
        }
        if (request.Action == "leave-room" && state.Rooms.TryGetValue(request.RoomId, out var settled) &&
            settled.Acknowledged.Contains(id))
            return Reply(data, id, request.Action, now, replayed: true);
        return null;
    }

    private ExecuteGroupDupActionResponse Mutate(SaveData data, ulong id, string key, ExecuteGroupDupActionRequest request,
        byte[] raw, DateTimeOffset now, Func<ulong, IReadOnlyList<string>>? equipmentKeys = null)
    {
        var state = RequireState(data);
        var world = EligibleRole(data, id);
        var timestamp = now.ToUnixTimeMilliseconds();
        var match = data.GroupDupMatch;
        if (timestamp < state.ObservedAtMs || WorldService.RequireAccount(data, id).ObservedWorldInteractionAtMs > (ulong)timestamp ||
            (ulong)timestamp < world.Ready.ServerTimeMs || match is not null && timestamp < match.ActivatedAtMs ||
            data.GroupDupPurchaseActivation is { } activation && timestamp < activation.AtMs)
            throw new InvalidDataException("GroupDup clock predates the durable observation.");
        if (request.Action == "respond-invite" && InvitationError(state, id, request, now) != 0)
            throw Reject(ResultCode.GroupDupStateChanged, "共战邀请在提交前已到期。");

        var before = DomainHash(state);
        RemoveExpired(state, now);
        var matchBefore = match is null ? null : TicketsHash(match.Tickets);
        if (match is not null) RemoveExpiredTickets(match.Tickets, timestamp);
        var sequence = checked(state.Sequence + 1);
        GroupDupBattleFact? battle = null;
        GroupDupMatchSeek? seek = null;
        GroupDupPurchaseFact? purchase = null;
        Dictionary<ulong, GroupDupPersonalReceipt> participants = [];
        var roomId = request.RoomId;
        switch (request.Action)
        {
            case "buy-times":
                purchase = PurchaseAttempts(data, state, id, world, request, now);
                break;
            case "create-room":
            {
                RequireUnassigned(state, id, now);
                var stage = RequireStage(state, request.StageId, id, now);
                roomId = RoomId(sequence);
                state.Rooms.Add(roomId, new()
                {
                    Leader = id, Stage = stage.Id, ExpiresAtMs = checked(timestamp + RoomLifetimeMs),
                    Chosen = DefaultChosen(world, null)
                });
                break;
            }
            case "auto-match":
            {
                RequireUnassigned(state, id, now);
                seek = MatchSeek(match!.Tickets, state.Players, id, request, sequence, now, Online().Order().ToArray(), data.FriendEnergy,
                    player =>
                    {
                        RequireUnassigned(state, player, now);
                        var candidate = WorldService.RequireAccount(data, player);
                        var candidateWorld = EligibleRole(data, player);
                        if (candidate.ObservedWorldInteractionAtMs > (ulong)timestamp || candidateWorld.Ready.ServerTimeMs > (ulong)timestamp)
                            throw new InvalidDataException($"GroupDup matching clock predates candidate {player}.");
                        return CaptureMatchRole(candidateWorld);
                    });
                if (seek.Room is { } paired)
                    state.Rooms.Add(paired.Id, new()
                    {
                        Leader = paired.Leader, Member = paired.Member, Stage = paired.StageId,
                        ExpiresAtMs = paired.ExpiresAtMs, Chosen = paired.Chosen
                    });
                break;
            }
            case "cancel-match":
                break;
            case "invite":
            {
                var room = OpenRoom(state, roomId, id, now, leader: true);
                if (room.Member != 0) throw Reject(ResultCode.GroupDupRoomFull, "共战房间已满。");
                var target = request.TargetPlayerId;
                if (target == id || !Online().Contains(target) || !CanInvite(data, id, target))
                    throw Reject(ResultCode.GroupDupStateChanged, "需要真实在线好友或同宗成员，且双方未屏蔽。");
                _ = EligibleRole(data, target);
                RequireUnassigned(state, target, now);
                _ = RequireStage(state, room.Stage, target, now);
                if (state.Invites.Values.Any(row => row.RoomId == roomId && row.Target == target))
                    throw Reject(ResultCode.GroupDupStateChanged, "该玩家已有此房间的待处理邀请。");
                if (inviteCooldownUntilMs.TryGetValue((id, target), out var cooldownUntil) && timestamp < cooldownUntil)
                    throw Reject(ResultCode.RequestConflict, "邀请冷却中，请10秒后再试。");
                state.Invites.Add("invite-" + sequence.ToString(CultureInfo.InvariantCulture), new(roomId, target, timestamp));
                break;
            }
            case "respond-invite":
            {
                var invite = state.Invites[request.InvitationId];
                var room = state.Rooms[invite.RoomId];
                if (request.Accept)
                {
                    RequireUnassigned(state, id, now);
                    if (!CanInvite(data, room.Leader, id)) throw Reject(ResultCode.GroupDupStateChanged, "邀请的好友或同宗关系已改变。");
                    _ = RequireStage(state, room.Stage, id, now);
                    room.Member = id;
                    room.Chosen = DefaultChosen(EligibleRole(data, room.Leader), world);
                    RemoveInvites(state, invite.RoomId);
                }
                else state.Invites.Remove(request.InvitationId);
                break;
            }
            case "leave-room":
            {
                var room = ParticipantRoom(state, roomId, id);
                if (room.BattleOperation is not null)
                {
                    if (!room.Acknowledged.Add(id))
                        throw Reject(ResultCode.GroupDupStateChanged, "此账号已确认该场共战。");
                }
                else if (room.Leader == id)
                {
                    state.Rooms.Remove(roomId);
                    RemoveInvites(state, roomId);
                }
                else ClearMember(room, EligibleRole(data, room.Leader));
                break;
            }
            case "kick":
            {
                var room = OpenRoom(state, roomId, id, now, leader: true);
                if (room.Member != request.TargetPlayerId)
                    throw Reject(ResultCode.GroupDupRoomInvalid, "该账号不是当前共战队员。");
                ClearMember(room, world);
                break;
            }
            case "choose":
            case "reorder":
            {
                var room = OpenRoom(state, roomId, id, now, leader: true);
                var chosen = request.Action == "choose" ? request.Chosen.ToArray() : room.Chosen.ToArray();
                if (request.Action == "reorder")
                {
                    var first = (int)request.PositionOne - 1;
                    var second = (int)request.PositionTwo - 1;
                    (chosen[first], chosen[second]) = (chosen[second], chosen[first]);
                }
                CheckChosen(world, room.Member == 0 ? null : EligibleRole(data, room.Member), chosen);
                room.Chosen = chosen;
                break;
            }
            case "battle-single":
            case "battle-room":
            {
                GroupDupWeekMailService.RequireUnsettledBattleWeek(data, now);
                var account = WorldService.RequireAccount(data, id);
                var ownerKeys = equipmentKeys ?? throw new InvalidOperationException("Local GroupDup battle requires current owner receipt keys.");
                if (request.Action == "battle-single")
                {
                    RequireUnassigned(state, id, now);
                    var stage = RequireStage(state, request.StageId, id, now);
                    battle = GroupDupBattleRules.RunWithCommittedEquipment(dungeon, data, account, world, null, null, catalog.Value, stage.Id, [], now, sequence, draw, ownerKeys);
                    participants.Add(id, Settle(state, account, world, stage, battle.Won, group: false, now));
                }
                else
                {
                    var room = OpenRoom(state, roomId, id, now, leader: true);
                    if (room.Member == 0) throw Reject(ResultCode.GroupDupStateChanged, "双人共战必须有两位实际成员。");
                    var stage = RequireStage(state, room.Stage, id, now);
                    _ = RequireStage(state, room.Stage, room.Member, now);
                    var member = WorldService.RequireAccount(data, room.Member);
                    var memberWorld = EligibleRole(data, room.Member);
                    CheckChosen(world, memberWorld, room.Chosen);
                    battle = GroupDupBattleRules.RunWithCommittedEquipment(dungeon, data, account, world, member, memberWorld, catalog.Value, stage.Id, room.Chosen, now, sequence, draw, ownerKeys);
                    participants.Add(id, Settle(state, account, world, stage, battle.Won, group: true, now));
                    participants.Add(room.Member, Settle(state, member, memberWorld, stage, battle.Won, group: true, now));
                    room.BattleOperation = key;
                    RemoveInvites(state, roomId);
                }
                break;
            }
            default:
                throw new InvalidOperationException($"Validated GroupDup action {request.Action} has no mutation.");
        }
        state.Sequence = sequence;
        state.ObservedAtMs = timestamp;
        Seal(data);
        GroupDupMatchReceipt? matching = null;
        if (match is not null)
        {
            EndTicket(match.Tickets, id, request);
            matching = new(matchBefore!, TicketsHash(match.Tickets), seek);
            SealMatch(data);
        }
        var receipt = new GroupDupReceipt(id, sequence, timestamp, raw, before, DomainHash(state),
            battle is null ? null : JsonSerializer.SerializeToUtf8Bytes(battle), participants, matching, purchase);
        var record = new OperationRecord
        {
            RequestSha256 = FormationReceiptPolicy.Hash(raw), ReceiptFormat = GroupDupCatalog.Version,
            GroupDupReceipt = receipt, CommittedAtMs = timestamp, Response = []
        };
        data.Operations.Add(key, record);
        var response = Reply(data, id, request.Action, now, receipt);
        // Replays project current balances and membership, never the original response snapshot.
        record.Response = ReceiptResponse(request.Action, receipt, id);
        FormationReceiptPolicy.AddCurrent(data, key, record);
        return response;
    }

    private GroupDupPersonalReceipt Settle(GroupDupWorldState state, AccountRecord account, EnterWorldResponse world,
        GroupDupStageRule stage, bool won, bool group, DateTimeOffset now)
    {
        var id = account.AccountId;
        var at = checked((ulong)now.ToUnixTimeMilliseconds());
        if (account.ObservedWorldInteractionAtMs > at || world.Ready.ServerTimeMs > at)
            throw new InvalidDataException($"GroupDup settlement clock precedes account {id}.");
        if (!state.Players.TryGetValue(id, out var player))
        {
            player = new();
            state.Players.Add(id, player);
        }
        var day = Day(now);
        var beforeTimes = Times(player, day);
        var beforeScore = WeeklyScore(player, now);
        var beforeCurrency = Currency(world);
        var beforeBox = Box(world, stage.BoxDefinitionId);
        var first = !group && stage.Difficulty > player.SoloProgress.GetValueOrDefault(stage.Day);
        var award = GroupDupBattleRules.CalculateAward(id, stage.Id, group, won, first && stage.FirstClearRefundsAttempt,
            beforeTimes > 0, now, stage.Score, stage.SoulCrystals, BaseRewards(stage));
        if (first && won) player.SoloProgress[stage.Day] = stage.Difficulty;
        player.Day = day;
        player.Remaining = checked(beforeTimes - (award.ConsumedAttempt ? 1u : 0u) + (award.RefundedAttempt ? 1u : 0u));
        player.Score = checked(beforeScore + award.Settlement.Score);
        if (award.ConsumedAttempt)
        {
            var actual = award.Settlement.Rewards.Select(row => new ResourceRewardSummary
                { RewardType = row.RewardType, DefinitionId = row.DefinitionId, Quantity = row.Quantity }).ToArray();
            rewards.Value.Validate(actual);
            rewards.Value.Grant(account, world, now, actual);
        }
        account.ObservedWorldInteractionAtMs = at;
        account.World = world.ToByteArray();
        return new(award.Settlement.ToByteArray(), beforeTimes, player.Remaining, beforeScore, player.Score,
            beforeCurrency, Currency(world), beforeBox, Box(world, stage.BoxDefinitionId));
    }

    private ExecuteGroupDupActionResponse Reply(SaveData data, ulong id, string action, DateTimeOffset now,
        GroupDupReceipt? receipt = null, bool replayed = false)
    {
        var settlement = receipt?.Battle is null ? null : GroupDupSettlement.Parser.ParseFrom(receipt.Participants[id].Settlement);
        var response = new ExecuteGroupDupActionResponse
        {
            Action = action, Replayed = replayed, State = Project(data, id, now, includeTicket: settlement?.Group != true)
        };
        if (receipt?.Purchase is not null)
            response.CurrencyBalances.Add(Diamonds(WorldService.ReadSavedWorld(WorldService.RequireAccount(data, id))));
        if (settlement is null) return response;
        var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, id));
        response.Battle = ParseBattle(receipt!.Battle!).ToBattle();
        if (settlement.Group)
        {
            // The close callback acknowledges the room whose battle it played, even after a concurrent rejoin.
            var settledRoomId = ExecuteGroupDupActionRequest.Parser.ParseFrom(receipt.Request).RoomId;
            var state = RequireState(data);
            if (response.State.Room?.RoomId != settledRoomId)
                response.State.Room = RoomView(data, state, settledRoomId, ParticipantRoom(state, settledRoomId, id), now,
                    data.GroupDupTitleActivation is null ? null : RankIndex(CurrentRanks(data, state, now)));
        }
        response.Settlement = settlement;
        response.Rewards.Add(settlement.Rewards);
        response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Where(row => row.CurrencyId == 87));
        foreach (var item in settlement.Rewards.Where(row => row.RewardType == 4))
            response.ItemStacks.Add(new DLHH.Protocol.Inventory.V1.ItemStack { ItemId = item.DefinitionId, Quantity = Box(world, item.DefinitionId) });
        return response;
    }

    internal static GroupDupBattleFact ParseBattle(byte[] bytes) =>
        JsonSerializer.Deserialize<GroupDupBattleFact>(bytes) ?? throw new InvalidDataException("Missing frozen GroupDup battle fact.");
    private static GroupDupReward[] BaseRewards(GroupDupStageRule row) =>
        [new() { RewardType = 4, DefinitionId = row.BoxDefinitionId, Quantity = row.BoxQuantity },
         new() { RewardType = 87, Quantity = row.SoulCrystals }];
    private static uint Times(GroupDupPlayerRecord? player, string day) => player?.Day == day ? player.Remaining : DailyTimes;
    private static ulong WeeklyScore(GroupDupPlayerRecord? player, DateTimeOffset now)
    {
        var monday = Day(now.AddDays(1 - (int)Weekday(now)));
        return player is not null && string.CompareOrdinal(player.Day, monday) >= 0 ? player.Score : 0;
    }

    // Concurrent lock-free readers may share this exact committed version. Publish week scores atomically by reference.
    internal static ulong PublishedRevisionScore(GroupDupWorldState state, object version, DateOnly week)
    {
        var memo = RevisionScores.GetValue(version, static _ => new());
        if (Volatile.Read(ref memo.Value) is { } previous && previous.Week == week) return previous.Score;
        var monday = week.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var total = 0UL;
        foreach (var player in state.Players.Values)
            if (string.CompareOrdinal(player.Day, monday) >= 0) total = checked(total + player.Score);
        Volatile.Write(ref memo.Value, new CachedWeekScore(week, total));
        return total;
    }
    private static ulong Currency(EnterWorldResponse world) => world.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == 87)?.Balance ?? 0;
    private static ulong Box(EnterWorldResponse world, uint item) => world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == item)?.Quantity ?? 0;
    internal static string Key(ulong id, ByteString op) => FormattableString.Invariant($"{id}/221/{Convert.ToHexString(op.Span)}");
    private static string Day(DateTimeOffset now) => now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static uint Weekday(DateTimeOffset now) => ((uint)now.ToOffset(TimeSpan.FromHours(8)).DayOfWeek + 6) % 7 + 1;
    internal static DateOnly BusinessWeek(DateTimeOffset now) =>
        DateOnly.FromDateTime(now.ToOffset(BusinessOffset).DateTime).AddDays(1 - (int)Weekday(now));
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
    private static GroupDupWorldState RequireState(SaveData data) => data.GroupDup ??
        throw Reject(ResultCode.GroupDupClosed, "共战神界尚未显式启用。");
    private static EnterWorldResponse EligibleRole(SaveData data, ulong id)
    {
        var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, id));
        if (world.Profile.Baseline.Role.Level < MinimumLevel)
            throw Reject(ResultCode.GroupDupClosed, "共战神界需要实际角色等级 80。");
        return world;
    }
}
