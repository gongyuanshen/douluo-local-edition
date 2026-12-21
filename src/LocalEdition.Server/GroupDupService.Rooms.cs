using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.GroupDup.V1;
using DLHH.Protocol.HiddenWeapon.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed partial class GroupDupService
{
    private GroupDupState Project(SaveData data, ulong id, DateTimeOffset now, bool includeTicket = true, bool includeRankings = false)
    {
        var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, id));
        var weekday = Weekday(now);
        var at = checked((ulong)now.ToUnixTimeMilliseconds());
        var projection = new GroupDupState { ServerTimeMs = at, Weekday = weekday };
        if (data.GroupDup is not { } state || world.Profile.Baseline.Role.Level < MinimumLevel) return projection;

        projection.Open = true;
        var player = state.Players.GetValueOrDefault(id);
        var day = Day(now);
        var titlesActive = data.GroupDupTitleActivation is not null;
        var ranked = includeRankings || titlesActive ? CurrentRanks(data, state, now) : [];
        var ranks = titlesActive ? RankIndex(ranked) : null;
        projection.RewardTimes = Times(player, day);
        ProjectPurchases(data, player, world, day, projection);
        projection.Score = WeeklyScore(player, now);
        if (includeRankings || titlesActive) projection.MyRank = GroupDupRankRules.RankOf(ranked, id);
        if (includeRankings)
        {
            ProjectRankings(data, projection, ranked, now);
            projection.RankRewards.Add(GroupDupWeekMailService.ProjectRankRewards());
        }
        if (titlesActive) projection.Titles.Add(GroupDupTitleRules.Project());
        projection.Currency = Currency(world);
        var today = player?.SoloProgress.GetValueOrDefault(weekday) ?? 0;
        projection.CurrentStageId = (weekday - 1) * 20 + Math.Min(20, today + 1);
        projection.Progress.Add(Enumerable.Range(1, 7).Select(day => new GroupDupProgress
        {
            Weekday = (uint)day, HighestSoloDifficulty = player?.SoloProgress.GetValueOrDefault((uint)day) ?? 0
        }));
        projection.Stages.Add(catalog.Value.Stages.Values.OrderBy(row => row.Id).Select(row => new GroupDupStage
        {
            DefinitionId = row.Id, Weekday = row.Day, Difficulty = row.Difficulty, Name = row.Name, FormationId = row.FormationId,
            RecommendedPower = row.RecommendedPower, Score = row.Score, Currency = row.SoulCrystals, HeroIconId = row.BossIconId,
            DisplayModelId = row.DisplayModelId, Quality = row.Quality, Characteristics = row.Description,
            DifficultyText = row.DifficultyText, SoulMasterText = row.SoulMasterText, FirstClearRefundsAttempt = row.FirstClearRefundsAttempt,
            Rewards = { BaseRewards(row) }
        }));
        var (roomId, room) = ActiveRoom(state, id, now);
        if (room is not null)
        {
            projection.Room = RoomView(data, state, roomId, room, now, ranks);
            if (room.Leader == id && room.Member == 0 && room.BattleOperation is null && catalog.Value.Stage(room.Stage).Day == weekday)
            {
                var onlineIds = Online();
                var stage = catalog.Value.Stage(room.Stage);
                foreach (var peer in data.Accounts.Where(row => row.AccountId != id && row.World is not null &&
                    onlineIds.Contains(row.AccountId) && CanInvite(data, id, row.AccountId)))
                {
                    var peerWorld = WorldService.ReadSavedWorld(peer);
                    var role = peerWorld.Profile.Baseline.Role;
                    if (role.Level < MinimumLevel || !IsUnlocked(state, peer.AccountId, stage) ||
                        ActiveRoom(state, peer.AccountId, now).Value is not null) continue;
                    projection.Friends.Add(new GroupDupFriend
                    {
                        PlayerId = peer.AccountId, Name = role.Name, ZoneName = "本地区", GuildName = GuildService.CurrentGuildName(data, peer.AccountId),
                        Level = role.Level, AvatarId = role.AvatarId, Quality = HeroAppearance(peerWorld).DisplayQuality,
                        CombatPower = peerWorld.Formation.Baseline.CombatPower, LastSeenAtMs = at
                    });
                }
            }
        }
        foreach (var (inviteId, invite) in AvailableInvites(state, id, now))
        {
            var invitingRoom = state.Rooms[invite.RoomId];
            var sender = Member(data, state, invitingRoom.Leader, 0, now, ranks);
            var stage = catalog.Value.Stage(invitingRoom.Stage);
            projection.Invitations.Add(new GroupDupInvitation
            {
                InvitationId = inviteId, RoomId = invite.RoomId, StageId = stage.Id, SenderPlayerId = sender.PlayerId,
                SenderName = sender.Name, GuildName = GuildService.CurrentGuildName(data, sender.PlayerId), Quality = sender.Fighters.Single(row => row.Starter).Quality,
                Level = sender.Level, AvatarId = sender.AvatarId, StageName = stage.Name, DifficultyText = stage.DifficultyText,
                CreatedAtMs = (ulong)invite.CreatedAtMs
            });
        }
        return includeTicket && room is null && data.GroupDupMatch?.Tickets.GetValueOrDefault(id) is { } ticket &&
            ticket.ExpiresAtMs > now.ToUnixTimeMilliseconds() ? GroupDupMatchProtocol.Bind(projection, ticket) : projection;
    }

    private GroupDupRoom RoomView(SaveData data, GroupDupWorldState state, string roomId, GroupDupRoomRecord room, DateTimeOffset now,
        Dictionary<ulong, uint>? ranks)
    {
        var view = new GroupDupRoom
        {
            RoomId = roomId, StageId = room.Stage, LeaderPlayerId = room.Leader,
            ExpiresAtMs = (ulong)room.ExpiresAtMs, Status = room.BattleOperation is null ? "waiting" : "settled",
            Chosen = { room.Chosen }
        };
        view.Members.Add(Member(data, state, room.Leader, 0, now, ranks));
        if (room.Member != 0) view.Members.Add(Member(data, state, room.Member, 7, now, ranks));
        if (room.BattleOperation is { } key)
            view.Battle = ParseBattle(data.Operations[key].GroupDupReceipt!.Battle!).ToBattle();
        return view;
    }

    private GroupDupMember Member(SaveData data, GroupDupWorldState state, ulong id, uint offset, DateTimeOffset now,
        Dictionary<ulong, uint>? ranks)
    {
        var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, id));
        var role = world.Profile.Baseline.Role;
        return new()
        {
            PlayerId = id, Name = role.Name, Level = role.Level, VipLevel = world.Profile.Baseline.VipLevel,
            AvatarId = role.AvatarId, ModelId = HeroAppearance(world).ModelId, BattlePower = world.Formation.Baseline.CombatPower,
            Score = WeeklyScore(state.Players.GetValueOrDefault(id), now), Rank = ranks?.GetValueOrDefault(id) ?? 0,
            Fighters = { Fighters(world, offset) }
        };
    }

    private static Dictionary<ulong, uint> RankIndex(GroupDupRankEntry[] ranked) =>
        ranked.Select((row, index) => (row.AccountId, Rank: checked((uint)index + 1))).ToDictionary(row => row.AccountId, row => row.Rank);

    private BattlePartnerAppearance HeroAppearance(EnterWorldResponse world)
    {
        var hero = world.Heroes.SelectMany(row => row.BaselineChunk.Heroes).Single(row => row.HeroInstanceId == 1);
        return rewards.Value.Growth.PartnerBattle.Appearance(hero.HeroDefinitionId, hero.BreakthroughLevel, hero.AscensionLevel, hero.GoldAdvanced);
    }

    private IEnumerable<GroupDupFighter> Fighters(EnterWorldResponse world, uint offset)
    {
        var heroes = world.Heroes.SelectMany(row => row.BaselineChunk.Heroes).ToDictionary(row => row.HeroInstanceId);
        var slots = MainSlots(world);
        for (var index = 0; index < slots.Count; index++)
        {
            if (slots[index] == 0) continue;
            var hero = heroes[slots[index]];
            var starter = hero.HeroInstanceId == 1;
            var growth = rewards.Value.Growth;
            var appearance = growth.PartnerBattle.Appearance(hero.HeroDefinitionId, hero.BreakthroughLevel, hero.AscensionLevel, hero.GoldAdvanced);
            var portrait = portraits.Value.HeroAppearance(hero);
            yield return new()
            {
                SourceIndex = (uint)index + 1 + offset, DefinitionId = hero.HeroDefinitionId, IconId = portrait.Icon,
                Name = starter ? world.Profile.Baseline.Role.Name : portrait.Name,
                Quality = appearance.DisplayQuality, Starter = starter
            };
        }
        var weapon = BattleWeapon(world);
        if (weapon != 0) yield return new() { SourceIndex = offset + 7, DefinitionId = weapon, IconId = weapon, HiddenWeapon = true };
    }

    private static IReadOnlyList<ulong> MainSlots(EnterWorldResponse world) =>
        MainSlots(world.Formation.Baseline);

    private static IReadOnlyList<ulong> MainSlots(FormationBaseline formation) =>
        formation.Formations.Single(row => row.FormationId == 1).MainHeroInstanceIds;

    private static uint BattleWeapon(EnterWorldResponse world)
    {
        var slot = HiddenWeaponService.Loadouts(world).SingleOrDefault(row => row.Mode == HiddenWeaponLoadoutMode.Battle);
        return slot is null ? 0 : HiddenWeaponService.Items(world).Single(row => row.HiddenWeaponInstanceId == slot.HiddenWeaponInstanceId).HiddenWeaponDefinitionId;
    }

    private static uint[] DefaultChosen(EnterWorldResponse leader, EnterWorldResponse? member) =>
        DefaultChosen(MainSlots(leader), BattleWeapon(leader) != 0, member is null ? null : MainSlots(member),
            member is not null && BattleWeapon(member) != 0);

    private static uint[] DefaultChosen(IReadOnlyList<ulong> leader, bool leaderWeapon, IReadOnlyList<ulong>? member, bool memberWeapon)
    {
        var left = Occupied(leader, 0);
        var right = member is null ? [] : Occupied(member, 7);
        var selected = member is null ? left : left.Take(3).Concat(right.Take(3)).Concat(left.Skip(3)).Concat(right.Skip(3)).Take(6).ToArray();
        var result = new uint[7];
        selected.CopyTo(result, 0);
        result[6] = leaderWeapon ? 7u : memberWeapon ? 14u : 0u;
        return result;
    }

    private static uint[] Occupied(EnterWorldResponse world, uint offset) => Occupied(MainSlots(world), offset);

    private static uint[] Occupied(IReadOnlyList<ulong> slots, uint offset) => slots
        .Select((id, index) => (id, index)).Where(row => row.id != 0).Select(row => (uint)row.index + offset + 1).ToArray();

    private static void CheckChosen(EnterWorldResponse leader, EnterWorldResponse? member, uint[] chosen)
    {
        var slots = MainSlots(leader);
        var starter = (uint)Enumerable.Range(0, slots.Count).Single(index => slots[index] == 1) + 1;
        var valid = Occupied(leader, 0).Concat(member is null ? [] : Occupied(member, 7)).ToHashSet();
        if (!chosen.Take(6).Contains(starter) || chosen.Take(6).Any(id => id != 0 && !valid.Contains(id)) ||
            chosen[6] == 7 && BattleWeapon(leader) == 0 || chosen[6] == 14 && (member is null || BattleWeapon(member) == 0) ||
            member is not null && chosen[6] != 14 && !chosen.Take(6).Any(id => id is >= 8 and <= 13))
            throw Reject(ResultCode.DungeonFormationInvalid, "共战阵容需要队长主角和实际队友，且所有位置必须属于当前阵容。");
    }

    private GroupDupStageRule RequireStage(GroupDupWorldState state, uint id, ulong player, DateTimeOffset now) =>
        RequireStage(state.Players, id, player, now);

    private GroupDupStageRule RequireStage(Dictionary<ulong, GroupDupPlayerRecord> players, uint id, ulong player, DateTimeOffset now)
    {
        if (!catalog.Value.Stages.TryGetValue(id, out var stage) || stage.Day != Weekday(now))
            throw Reject(ResultCode.GroupDupStageInvalid, "只能挑战当前轮换的共战关卡。");
        if (!IsUnlocked(players.GetValueOrDefault(player), stage)) throw Reject(ResultCode.DungeonStageLocked, "共战难度尚未单人解锁。");
        return stage;
    }

    private static bool IsUnlocked(GroupDupWorldState state, ulong id, GroupDupStageRule stage) =>
        IsUnlocked(state.Players.GetValueOrDefault(id), stage);

    private static bool IsUnlocked(GroupDupPlayerRecord? player, GroupDupStageRule stage) =>
        stage.Difficulty <= 1 + (player?.SoloProgress.GetValueOrDefault(stage.Day) ?? 0);

    private static bool IsBlocked(FriendEnergyState? social, ulong from, ulong to) =>
        social?.Blocks.Any(row => row.AccountId == from && row.TargetId == to || row.AccountId == to && row.TargetId == from) == true;

    private static bool CanInvite(SaveData data, ulong from, ulong to)
    {
        if (IsBlocked(data.FriendEnergy, from, to))
            return false;
        if (data.Forbidden?.Friends.Accepted.Any(row => row.FirstAccountId == from && row.SecondAccountId == to ||
            row.FirstAccountId == to && row.SecondAccountId == from) == true)
            return true;
        var guild = GuildService.CurrentMembership(data, from).GuildId;
        return guild != 0 && guild == GuildService.CurrentMembership(data, to).GuildId;
    }

    private static bool IsParticipant(GroupDupRoomRecord room, ulong id) => room.Leader == id || room.Member == id;
    private static bool IsOpen(GroupDupRoomRecord room, DateTimeOffset now) =>
        room.BattleOperation is null && room.ExpiresAtMs > now.ToUnixTimeMilliseconds();
    private static KeyValuePair<string, GroupDupRoomRecord> ActiveRoom(GroupDupWorldState state, ulong id, DateTimeOffset now) =>
        state.Rooms.SingleOrDefault(row => IsParticipant(row.Value, id) &&
            (IsOpen(row.Value, now) || row.Value.BattleOperation is not null && !row.Value.Acknowledged.Contains(id)));

    private static GroupDupRoomRecord ParticipantRoom(GroupDupWorldState state, string id, ulong player)
    {
        if (!state.Rooms.TryGetValue(id, out var room) || !IsParticipant(room, player))
            throw Reject(ResultCode.GroupDupRoomInvalid, "共战房间不存在或该账号不属于房间。");
        return room;
    }

    private static GroupDupRoomRecord OpenRoom(GroupDupWorldState state, string id, ulong player, DateTimeOffset now, bool leader)
    {
        var room = ParticipantRoom(state, id, player);
        if (!IsOpen(room, now)) throw Reject(ResultCode.GroupDupStateChanged, "共战房间已结束或到期。");
        if (leader && room.Leader != player) throw Reject(ResultCode.GroupDupNotLeader, "该操作仅限共战队长。");
        return room;
    }

    private static void RequireUnassigned(GroupDupWorldState state, ulong id, DateTimeOffset now)
    {
        if (ActiveRoom(state, id, now).Value is not null) throw Reject(ResultCode.GroupDupStateChanged, "该角色已有共战房间或未确认的战斗。");
    }

    private static uint InvitationError(GroupDupWorldState state, ulong id, ExecuteGroupDupActionRequest request, DateTimeOffset now)
    {
        if (!state.Invites.TryGetValue(request.InvitationId, out var invite) || invite.Target != id ||
            !state.Rooms.TryGetValue(invite.RoomId, out var room) || !IsOpen(room, now))
            return 1;
        return request.Accept && room.Member != 0 ? 2u : 0u;
    }

    private static IEnumerable<KeyValuePair<string, GroupDupInviteRecord>> AvailableInvites(GroupDupWorldState state, ulong id, DateTimeOffset now) =>
        state.Invites.Where(row => row.Value.Target == id && IsOpen(state.Rooms[row.Value.RoomId], now) && state.Rooms[row.Value.RoomId].Member == 0);

    private static void RemoveInvites(GroupDupWorldState state, string room)
    {
        foreach (var key in state.Invites.Where(row => row.Value.RoomId == room).Select(row => row.Key).ToArray())
            state.Invites.Remove(key);
    }

    private static void RemoveExpired(GroupDupWorldState state, DateTimeOffset now)
    {
        foreach (var key in state.Rooms.Where(row => row.Value.BattleOperation is null && !IsOpen(row.Value, now)).Select(row => row.Key).ToArray())
        {
            RemoveInvites(state, key);
            state.Rooms.Remove(key);
        }
    }

    private static void ClearMember(GroupDupRoomRecord room, EnterWorldResponse leader)
    {
        room.Member = 0;
        room.Chosen = DefaultChosen(leader, null);
    }

    private static void ValidateRequest(ExecuteGroupDupActionRequest request)
    {
        if (request.Action == "buy-times")
        {
            if (request.OperationId.Length != 16 || request.Count == 0 || request.Count > PurchasePrices.Length)
                throw Reject(ResultCode.BadPayload, "共战购次需要非零购买数量和 16 字节操作 ID。");
            _ = GroupDupPurchaseProtocol.Read(request);
            return;
        }
        var expected = new ExecuteGroupDupActionRequest { Action = request.Action, OperationId = request.OperationId };
        switch (request.Action)
        {
            case "sync":
                break;
            case "create-room" or "battle-single" when request.StageId != 0:
                expected.StageId = request.StageId;
                break;
            case "respond-invite" when request.InvitationId.Length is >= 8 and <= 40:
                expected.InvitationId = request.InvitationId;
                expected.Accept = request.Accept;
                break;
            case "battle-room" or "claim-room" or "leave-room":
                expected.RoomId = request.RoomId;
                break;
            case "invite" or "kick" when request.TargetPlayerId != 0:
                expected.RoomId = request.RoomId;
                expected.TargetPlayerId = request.TargetPlayerId;
                break;
            case "choose" when request.Chosen.Count == 7 && request.Chosen.Take(6).All(id => id <= 13 && id != 7) &&
                request.Chosen[6] is 0 or 7 or 14 && request.Chosen.Where(id => id != 0).Distinct().Count() == request.Chosen.Count(id => id != 0):
                expected.RoomId = request.RoomId;
                expected.Chosen.Add(request.Chosen);
                break;
            case "reorder" when request.PositionOne is >= 1 and <= 6 && request.PositionTwo is >= 1 and <= 6 && request.PositionOne != request.PositionTwo:
                expected.RoomId = request.RoomId;
                expected.PositionOne = request.PositionOne;
                expected.PositionTwo = request.PositionTwo;
                break;
            case "auto-match" when request.StageId != 0 && (request.RoomId.Length == 0 || IsMatchTicketId(request.RoomId)):
                expected.StageId = request.StageId;
                expected.RoomId = request.RoomId;
                break;
            case "cancel-match" when IsMatchTicketId(request.RoomId):
                expected.RoomId = request.RoomId;
                break;
            case "buy-shop":
                throw Reject(ResultCode.UnsupportedCommand, "此共战扩展入口尚未启用。");
            default:
                throw Reject(ResultCode.BadPayload, "无效的共战操作或参数。");
        }
        if (request.OperationId.Length != 16 || !request.Equals(expected) ||
            request.Action is not ("sync" or "create-room" or "battle-single" or "respond-invite" or "auto-match" or "cancel-match") &&
                request.RoomId.Length is < 7 or > 40)
            throw Reject(ResultCode.BadPayload, "共战操作必须使用原生字段和 16 字节操作 ID。");
    }
}
