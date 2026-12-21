using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.DragonLegend.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class DragonLegendService
{
    public const string Version = "DL-local-v1";
    private const uint MinimumLevel = 65;
    private const int TeamSize = 5;
    private const long InvitationLifetimeMs = 60_000;
    private const long FightDeadlineMs = 30_000;
    private const long QueueLifetimeMs = 300_000;
    private const ResultCode Changed = (ResultCode)9;
    private const ResultCode RoomUnavailable = (ResultCode)24;
    private const ResultCode NotLeader = (ResultCode)40;
    private const ResultCode Closed = (ResultCode)46;
    private const ResultCode InvalidTarget = (ResultCode)190;

    private readonly LocalStore store;
    private readonly TimeProvider clock;
    private readonly string catalogRootPath;
    private readonly Lazy<AcquisitionRewards> rewards;
    private readonly DungeonService? dungeon;
    private readonly Func<int, int> draw;
    private readonly object mutations = new();
    private readonly Dictionary<ulong, int> online = [];

    public DragonLegendService(LocalStore store, TimeProvider clock, string catalogRoot, DungeonService? dungeon = null, Func<int, int>? draw = null)
    {
        this.store = store;
        this.clock = clock;
        catalogRootPath = catalogRoot;
        this.dungeon = dungeon;
        this.draw = draw ?? RandomNumberGenerator.GetInt32;
        rewards = new(() => new(catalogRoot));
    }

    public void EnterSession(ulong id)
    {
        lock (mutations) online[id] = checked(online.GetValueOrDefault(id) + 1);
    }

    public void LeaveSession(ulong id)
    {
        lock (mutations)
        {
            if (online[id] == 1) online.Remove(id);
            else online[id]--;
        }
    }

    private HashSet<ulong> Online() => online.Keys.ToHashSet();

    internal ulong[] SnapshotLocallyOnline()
    {
        lock (mutations) return online.Keys.ToArray();
    }

    public GetDragonLegendViewResponse GetView(ulong id, GetDragonLegendViewRequest request)
    {
        if (TryCrossService() is { } cross) return cross.GetView(_zoneId, id, request);
        if (request.View is not ("state" or "team" or "friends" or "invitations" or "records" or "result" or "store" or "ranking") ||
            !request.Equals(new GetDragonLegendViewRequest { View = request.View }))
            throw Reject(ResultCode.BadPayload, "无效的龙神传说页面。");
        lock (mutations)
        {
            if (request.View == "store")
                return store.ReadActivityProjection(data => new GetDragonLegendViewResponse
                    { ProjectionJson = Json(ShopProjection(data, id, clock.GetUtcNow().ToUnixTimeMilliseconds())) });
            var connected = Online();
            if (request.View == "ranking")
                return store.ReadActivityProjection(data => new GetDragonLegendViewResponse
                    { ProjectionJson = Json(RankingProjection(data, id, clock.GetUtcNow().ToUnixTimeMilliseconds(), connected)) });
            var at = clock.GetUtcNow().ToUnixTimeMilliseconds();
            Advance(at, connected, match: false);
            return store.ReadActivityProjection(data => new GetDragonLegendViewResponse
                { ProjectionJson = Json(Project(data, id, request.View, at, connected)) });
        }
    }

    public ExecuteDragonLegendResponse Execute(ulong id, ExecuteDragonLegendRequest request)
    {
        if (TryCrossService() is { } cross) return cross.Execute(_zoneId, id, request);
        var expected = ValidateRequest(request);
        var key = Key(id, request.OperationId);
        var raw = request.ToByteArray();
        var economy = request.Action is "buy-attempt" or "buy-store-item";
        lock (mutations)
        {
            var at = clock.GetUtcNow().ToUnixTimeMilliseconds();
            var connected = Online();
            if (!economy && request.Action != "claim-result") Advance(at, connected, match: false);
            var replay = store.ReadActivityProjection(data =>
            {
                var state = RequireState(data);
                _ = EligibleRole(data, id);
                if (data.Operations.TryGetValue(key, out var old))
                {
                    if (old.DragonLegendReceipt is not { } receipt || !raw.AsSpan().SequenceEqual(receipt.Request))
                        throw Reject(ResultCode.RequestConflict, "龙神传说操作 ID 已被其他参数使用。");
                    if (expected.TeamId != 0) _ = ScopedTeam(state, id, expected);
                    if (request.Action == "claim-result")
                    {
                        var result = ReadBattleAction(data, id, request, at);
                        result.Replayed = true;
                        return result;
                    }
                    var replyAt = economy ? clock.GetUtcNow().ToUnixTimeMilliseconds() : at;
                    return CommittedReply(data, id, request, replyAt, connected, receipt, replayed: true);
                }
                return null;
            });
            if (replay is not null) return replay;
            return store.Commit(data =>
            {
                // Prices, daily entitlement and match week use the serialized commit clock.
                var committedAt = economy || request.Action == "auto-match-or-start" || request.Action == "start-battle" && data.DragonLegendWeekMail is not null
                    ? clock.GetUtcNow().ToUnixTimeMilliseconds() : at;
                CheckAdmission(data, id, request, expected, connected, committedAt);
                var receipt = Mutate(data, id, request, expected, key, raw, committedAt, connected, match: request.Action == "start-battle");
                if (request.Action == "claim-result") return ReadBattleAction(data, id, request, at);
                return CommittedReply(data, id, request, committedAt, connected, receipt, replayed: false);
            });
        }
    }

    public void Advance()
    {
        if (TryCrossService() is { } cross) { cross.Advance(); return; }
        lock (mutations) Advance(clock.GetUtcNow().ToUnixTimeMilliseconds(), Online(), match: true);
    }

    private void Advance(long at, HashSet<ulong> connected, bool match)
    {
        var timeoutOwner = store.ReadActivityProjection(data =>
        {
            if (data.DragonLegend is not { } state) return 0UL;
            foreach (var team in state.Teams.OrderBy(pair => pair.Key).Select(pair => pair.Value))
                if (Due(team, at)) return team.Leader;
            foreach (var invite in state.Invites.Values)
                if (Expired(invite, at)) return invite.Inviter;
            return 0UL;
        });
        if (timeoutOwner != 0) CommitAdvance(timeoutOwner, at, match: false);
        if (!match) return;

        // The historical "advance" receipt proves a match whenever a legacy bot queue was due.
        // Timeout-only receipts never match; each "advance" selects a real pair before a due bot queue.
        var (owner, matchAt) = store.ReadActivityProjection(data =>
        {
            if (data.DragonLegend is not { } state) return (0UL, at);
            var candidateAt = data.DragonLegendWeekMail is not null ? clock.GetUtcNow().ToUnixTimeMilliseconds() : at;
            var queues = EligibleQueues(state, connected).Where(row => candidateAt < row.Value.Queue!.ExpiresAtMs).Take(2).ToArray();
            if (queues.Length == 2) return (queues[0].Value.Leader, candidateAt);
            var bot = BotFillCandidate(data.DragonLegendBotFillActivation, checked(state.Sequence + 1), state, connected, candidateAt);
            return (bot?.Value.Leader ?? 0, candidateAt);
        });
        if (owner != 0) CommitAdvance(owner, matchAt, match: true);

        void CommitAdvance(ulong actor, long receiptAt, bool match)
        {
            var request = new ExecuteDragonLegendRequest
            {
                Action = match ? "advance" : "advance-timeouts",
                OperationId = ByteString.CopyFrom(Guid.NewGuid().ToByteArray())
            };
            var key = Key(actor, request.OperationId);
            store.Commit(data => Mutate(data, actor, request, new(0, 0), key, request.ToByteArray(), receiptAt, connected, match));
        }
    }

    internal string? Revision(ulong id)
    {
        if (TryCrossService() is { } cross) return cross.Revision(_zoneId, id);
        return store.ReadActivityProjection(data =>
    {
        if (data.DragonLegend is not { } state) return null;
        var nowMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var (teamId, team) = FindTeam(state, id);
        var invites = state.Invites.Where(pair => pair.Value.Target == id).Select(pair => pair.Key);
        var muted = state.Players.GetValueOrDefault(id)?.InvitationsMuted ?? false;
        var bonusPct = team is not null && data.DragonLegendTeamP2bActivation is not null
            ? ComputeTeamBonusLive(data, team, nowMs).TotalBonusPercent : 0u;
        var revision = JsonSerializer.Serialize(new
        {
            teamId, team, invites, muted, bonusPct,
            pending = PendingResult(state, id)
        });
        return data.DragonLegendTitleActivation is null ? revision :
            $"{revision}/{DayText(BusinessWeek(clock.GetUtcNow()))}/{Number((ulong)state.Battles.Count)}";
        });
    }

    private DragonLegendReceipt Mutate(SaveData data, ulong id, ExecuteDragonLegendRequest request, DragonLegendExpectation expected,
        string key, byte[] raw, long at, HashSet<ulong> connected, bool match)
    {
        var state = RequireState(data);
        var actor = WorldService.RequireAccount(data, id);
        if (at < state.ObservedAtMs || data.DragonLegendPurchaseActivation is { } activation && at < activation.AtMs ||
            data.DragonLegendShopActivation is { } shopActivation && at < shopActivation.AtMs ||
            data.DragonLegendTitleActivation is { } titleActivation && at < titleActivation.AtMs ||
            data.DragonLegendTeamP2bActivation is { } teamP2bActivation && at < teamP2bActivation.AtMs ||
            data.DragonLegendBotFillActivation is { } botFillActivation && at < botFillActivation.AtMs ||
            (ulong)at < actor.ObservedWorldInteractionAtMs ||
            (ulong)at < WorldService.ReadSavedWorld(actor).Ready.ServerTimeMs)
            throw new InvalidDataException("DragonLegend mutation predates the durable observation.");
        var before = DomainHash(state);
        var sequence = checked(state.Sequence + 1);
        var watermark = ChatWatermark(data);
        var recordedOnline = request.Action switch
        {
            "quick-invite" => connected.Where(peer => HasEligibleRole(data, peer)).Order().ToArray(),
            "invite" or "start-battle" or "auto-match-or-start" or "advance" => connected.Order().ToArray(),
            _ => []
        };
        DragonLegendPurchaseFact? purchase = null;
        DragonLegendShopPurchaseFact? shopPurchase = null;
        if (request.Action == "buy-attempt") purchase = PurchaseAttempts(data, actor, request, sequence, at);
        else if (request.Action == "buy-store-item") shopPurchase = BuyStoreItem(data, actor, request, sequence, at);
        else ApplyRoomAction(state, id, request, expected, sequence, at, watermark, recordedOnline, data.FriendEnergy?.Blocks,
            IsTeamP2bActiveAt(data, sequence), IsBotFillActiveAt(data, sequence), allowLegacyAutoStart: false);
        var battle = match ? Match(data, state, sequence, at, connected, before, allowBotFill: request.Action == "advance") : null;
        state.Sequence = sequence;
        state.ObservedAtMs = at;
        Seal(data);
        var receipt = new DragonLegendReceipt(id, sequence, at, raw, before, DomainHash(state), watermark,
            recordedOnline, battle, purchase, shopPurchase);
        var operation = new OperationRecord
        {
            RequestSha256 = FormationReceiptPolicy.Hash(raw), ReceiptFormat = Version,
            DragonLegendReceipt = receipt, CommittedAtMs = at, Response = ReceiptResponse(request.Action, receipt)
        };
        data.Operations.Add(key, operation);
        FormationReceiptPolicy.AddCurrent(data, key, operation);
        return receipt;
    }

    private void CheckAdmission(SaveData data, ulong id, ExecuteDragonLegendRequest request,
        DragonLegendExpectation expected, HashSet<ulong> connected, long at)
    {
        var state = RequireState(data);
        switch (request.Action)
        {
            case "invite":
            {
                var room = ScopedTeam(state, id, expected);
                if (room.Members.Count == TeamSize) throw Reject(RoomUnavailable, "龙神传说队伍已满。");
                var target = ParseId(request.TargetId);
                if (!connected.Contains(target) || !CanInvite(data, id, target))
                    throw Reject(InvalidTarget, "只有在线的合格好友可以受邀。");
                _ = EligibleRole(data, target);
                break;
            }
            case "quick-invite":
            {
                _ = RequireTeamP2b(data);
                var room = ScopedTeam(state, id, expected, leader: true);
                if (room.Members.Count == TeamSize || room.Queue is not null)
                    throw Reject(RoomUnavailable, "龙神传说队伍已满或正在匹配中。");
                if (room.LatestInviteAtMs != 0 && at - room.LatestInviteAtMs < QuickInviteCooldownMs)
                    throw Reject(Changed, "邀请太频繁，1分钟内不能重复邀请。");
                break;
            }
            case "mute-invitations":
                _ = RequireTeamP2b(data);
                break;
            case "respond-invite" when request.Selection == 1:
            {
                var offer = InviteFor(state, request.TargetUuid, id);
                if (offer.Broadcast)
                {
                    _ = RequireTeamP2b(data);
                    if (IsBlocked(data.FriendEnergy?.Blocks, offer.Inviter, id))
                        throw Reject(InvalidTarget, "邀请关系已经改变。");
                }
                else if (!CanInvite(data, offer.Inviter, id))
                {
                    throw Reject(InvalidTarget, "邀请关系已经改变。");
                }
                break;
            }
        }
    }

    private object Project(SaveData data, ulong id, string view, long at, HashSet<ulong> connected)
    {
        var state = RequireState(data);
        var world = EligibleRole(data, id);
        var now = DateTimeOffset.FromUnixTimeMilliseconds(at);
        var ranks = TitleRanks(data, state, now);
        var self = TitleRank(ranks, id);
        var invitations = Invitations(data, state, id, at, connected, ranks);
        var player = state.Players.GetValueOrDefault(id);
        var storeAvailable = data.DragonLegendShopActivation is not null &&
            ShopRewardAvailable(player, world.Profile.Baseline.Role.Level, WeeklyHonor(player, now), BusinessDay(now), Points(world));
        var friends = view == "friends"
            ? data.Accounts.Where(peer => peer.AccountId != id && peer.World is not null && CanInvite(data, id, peer.AccountId) &&
                    WorldService.ReadSavedWorld(peer).Profile.Baseline.Role.Level >= MinimumLevel)
                .OrderByDescending(peer => connected.Contains(peer.AccountId)).ThenBy(peer => peer.AccountId)
                .Select(peer => MemberProjection(data, state, peer.AccountId, at, connected, rank: TitleRank(ranks, peer.AccountId))).ToArray()
            : [];
        var (_, currentTeam) = FindTeam(state, id);
        var teamBonus = currentTeam is not null && data.DragonLegendTeamP2bActivation is not null
            ? ComputeTeamBonusLive(data, currentTeam, at) : null;
        var projection = new Dictionary<string, object?>
        {
            ["activity_state"] = "open", ["server_time"] = Seconds(at), ["view"] = view, ["policy_boundary"] = Version,
            ["player"] = MemberProjection(data, state, id, at, connected, rank: self), ["counters"] = Counters(data, state, id, at, rank: self?.Rank),
            ["team"] = TeamProjection(data, state, id, at, connected, ranks, teamBonus), ["friends"] = friends, ["invitations"] = invitations,
            ["records"] = view == "records" ? BattleRecords(state, id) : [],
            ["pending_result"] = PendingResult(state, id), ["invitation_red_point"] = invitations.Length != 0,
            ["store_balance"] = Points(world), ["store_reward_available"] = storeAvailable
        };
        if (data.DragonLegendTeamP2bActivation is not null)
        {
            projection["active_bonus_percent"] = (int)(teamBonus?.ActiveBonusPercent ?? 0);
            projection["friend_bonus_percent"] = (int)(teamBonus?.FriendBonusPercent ?? 0);
            projection["guild_bonus_percent"] = (int)(teamBonus?.GuildBonusPercent ?? 0);
            projection["total_bonus_percent"] = (int)(teamBonus?.TotalBonusPercent ?? 0);
        }
        AddTitles(projection, self);
        return projection;
    }

    private object[] Invitations(SaveData data, DragonLegendWorldState state, ulong id, long at, HashSet<ulong> connected,
        Dictionary<ulong, DragonLegendRankEntry>? ranks)
    {
        if (data.DragonLegendTeamP2bActivation is not null &&
            state.Players.TryGetValue(id, out var selfPlayer) && selfPlayer.InvitationsMuted)
            return [];
        return state.Invites.Where(pair => pair.Value.Target == id && !Expired(pair.Value, at) &&
                state.Teams.TryGetValue(pair.Value.TeamId, out var invTeam) &&
                invTeam.Members.Count < TeamSize && invTeam.Queue is null &&
                (pair.Value.Broadcast
                    ? data.DragonLegendTeamP2bActivation is not null && !IsBlocked(data.FriendEnergy?.Blocks, pair.Value.Inviter, id)
                    : CanInvite(data, pair.Value.Inviter, id)))
            .Select(pair => new
            {
                id = pair.Key, team_id = Number(pair.Value.TeamId), created_at = Seconds(pair.Value.CreatedAtMs),
                leader = MemberProjection(data, state, state.Teams[pair.Value.TeamId].Leader, at, connected,
                    rank: TitleRank(ranks, state.Teams[pair.Value.TeamId].Leader))
            }).ToArray();
    }

    private object? TeamProjection(SaveData data, DragonLegendWorldState state, ulong id, long at, HashSet<ulong> connected,
        Dictionary<ulong, DragonLegendRankEntry>? ranks, DragonLegendTeamBonusSummary? precomputedBonus = null)
    {
        var (teamId, team) = FindTeam(state, id);
        if (team is null) return null;
        var bonus = precomputedBonus ?? (data.DragonLegendTeamP2bActivation is not null ? ComputeTeamBonusLive(data, team, at) : null);
        var result = new Dictionary<string, object?>
        {
            ["id"] = Number(teamId), ["leader_id"] = Number(team.Leader), ["open"] = team.Open,
            ["members"] = team.Members.OrderBy(pair => pair.Value.Position)
                .Select(pair => MemberProjection(data, state, pair.Key, at, connected, pair.Value, TitleRank(ranks, pair.Key),
                    bonus?.ByMember.GetValueOrDefault(pair.Key))).ToArray(),
            ["membership_generation"] = team.Members[id].Generation, ["queue_id"] = team.Queue?.Id ?? "",
            ["queue_started_at"] = Seconds(team.Queue?.EnqueuedAtMs ?? 0), ["queue_deadline_at"] = Seconds(team.Queue?.ExpiresAtMs ?? 0),
            ["latest_invite_at"] = Seconds(team.LatestInviteAtMs), ["fight_deadline_at"] = Seconds(team.FightDeadlineAtMs),
            ["created_at"] = Seconds(team.CreatedAtMs), ["updated_at"] = Seconds(team.UpdatedAtMs)
        };
        if (bonus is not null)
        {
            result["bonus_percent"] = (int)bonus.TotalBonusPercent;
            result["active_bonus_percent"] = (int)bonus.ActiveBonusPercent;
            result["friend_bonus_percent"] = (int)bonus.FriendBonusPercent;
            result["guild_bonus_percent"] = (int)bonus.GuildBonusPercent;
        }
        return result;
    }

    private object MemberProjection(SaveData data, DragonLegendWorldState state, ulong id, long at, HashSet<ulong> connected,
        DragonLegendTeamMember? member = null, DragonLegendRankEntry? rank = null, DragonLegendSeatBonus? seatBonus = null)
    {
        var account = WorldService.RequireAccount(data, id);
        var world = rank is not null ? WorldService.ReadSavedWorld(account) : EligibleRole(data, id);
        var role = world.Profile.Baseline.Role;
        var hero = world.Heroes.SelectMany(row => row.BaselineChunk.Heroes).Single(row => row.HeroInstanceId == 1);
        var appearance = rewards.Value.Growth.PartnerBattle.Appearance(hero.HeroDefinitionId, hero.BreakthroughLevel, hero.AscensionLevel, hero.GoldAdvanced);
        var view = new Dictionary<string, object>
        {
            ["player_id"] = Number(id), ["name"] = role.Name, ["server_id"] = 1, ["server_name"] = "本地区",
            ["position"] = member?.Position ?? 0, ["level"] = role.Level, ["vip_level"] = world.Profile.Baseline.VipLevel,
            ["avatar_id"] = role.AvatarId, ["model_id"] = appearance.ModelId, ["quality"] = appearance.DisplayQuality,
            ["battle_power"] = world.Formation.Baseline.CombatPower, ["ready"] = member?.Ready ?? false, ["robot"] = false,
            ["faction_name"] = GuildService.CurrentGuildName(data, id), ["last_active_at"] = connected.Contains(id) ? Seconds(at) : 0,
            ["title_id"] = checked((int)TitleService.RankingTitleId(data, account, DateTimeOffset.FromUnixTimeMilliseconds(at)))
        };
        if (rank is { } ranking)
        {
            view["rank"] = ranking.Rank;
            view["honor"] = ranking.Honor;
        }
        if (seatBonus is not null)
        {
            view["exp_bits"] = (int)seatBonus.ExpBits;
            view["exp_buff"] = (int)seatBonus.ExpBuff;
            view["active_bonus"] = seatBonus.ActiveBonus;
            view["friend_bonus"] = seatBonus.FriendBonus;
            view["guild_bonus"] = seatBonus.GuildBonus;
        }
        return view;
    }

    private ExecuteDragonLegendResponse CommittedReply(SaveData data, ulong id, ExecuteDragonLegendRequest request, long at,
        HashSet<ulong> connected, DragonLegendReceipt receipt, bool replayed)
    {
        if (receipt.Purchase is { } purchase) return PurchaseReply(data, id, at, purchase, replayed);
        if (receipt.ShopPurchase is { } shop) return ShopReply(data, id, at, shop, replayed);
        return Reply(data, id, request, at, connected, receipt.Battle, replayed);
    }

    private ExecuteDragonLegendResponse Reply(SaveData data, ulong id, ExecuteDragonLegendRequest request, long at,
        HashSet<ulong> connected, DragonLegendBattleFact? battle, bool replayed = false)
    {
        var state = RequireState(data);
        var ranks = TitleRanks(data, state, DateTimeOffset.FromUnixTimeMilliseconds(at));
        if (request.Action == "confirm-result") battle = state.Battles[request.TargetId];
        if (battle is not null && !battle.First.Concat(battle.Second).Any(role => role.Fighter.AccountId == id))
            battle = null;
        var confirmedAt = battle is null ? 0 : state.Players[id].Confirmed.GetValueOrDefault(battle.Id);
        var invitedCount = request.Action switch
        {
            "invite" => 1,
            "quick-invite" => state.Invites.Values.Count(inv => inv.Broadcast && inv.Inviter == id && inv.CreatedAtMs == at),
            _ => 0
        };
        var result = new Dictionary<string, object?>
        {
            ["activity_state"] = "open", ["server_time"] = Seconds(at), ["action"] = request.Action,
            ["result_id"] = battle?.Id ?? "", ["team"] = TeamProjection(data, state, id, at, connected, ranks),
            ["settlement"] = battle is null ? null : BattleSettlement(battle, id, confirmedAt),
            ["record"] = battle is null || request.Action == "confirm-result" ? null : BattleRecord(battle, id),
            ["invited"] = invitedCount, ["target_id"] = request.TargetId
        };
        AddTitles(result, TitleRank(ranks, id));
        var response = new ExecuteDragonLegendResponse { ResultJson = Json(result), Replayed = replayed };
        if (battle is not null)
            response.CurrencyBalances.Add(EligibleRole(data, id).Wallet.Baseline.Currencies.Where(row => row.CurrencyId == 72));
        return response;
    }

    private static bool CanInvite(SaveData data, ulong from, ulong to) =>
        ForbiddenFriendService.AreFriends(data, from, to) &&
        data.FriendEnergy?.Blocks.Any(row => row.AccountId == from && row.TargetId == to || row.AccountId == to && row.TargetId == from) != true;

    private static ByteString Json(object value) => ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(value));
    private static string Number(ulong value) => value.ToString(CultureInfo.InvariantCulture);
    private static long Seconds(long at) => at / 1000;
    private static string Key(ulong id, ByteString operationId) => $"{Number(id)}/203/{Convert.ToHexString(operationId.Span)}";
    private static ulong ChatWatermark(SaveData data) => data.Chat is null ? 0 : data.Chat.NextSequence - 1;
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
    private static DragonLegendWorldState RequireState(SaveData data) => data.DragonLegend ??
        throw Reject(Closed, "龙神传说尚未显式启用。");
    private static EnterWorldResponse EligibleRole(SaveData data, ulong id)
    {
        var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, id));
        if (world.Profile.Baseline.Role.Level < MinimumLevel)
            throw Reject(Closed, "龙神传说需要实际角色等级 65。");
        return world;
    }
}
