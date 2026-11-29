using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.DragonLegend.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class DragonLegendPlayerRecord
{
    public DateOnly Day { get; set; }
    public uint Remaining { get; set; }
    public DateOnly Week { get; set; }
    public uint Honor { get; set; }
    public uint Wins { get; set; }
    public uint Losses { get; set; }
    public string? Pending { get; set; }
    public List<string> Recent { get; init; } = [];
    public Dictionary<string, long> Confirmed { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool InvitationsMuted { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DragonLegendPurchaseDay? Purchases { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DragonLegendShopCounters? Shop { get; set; }
}

// Real seats carry Before/Source; F29 robot seats carry only Bot and never an account, award or bonus.
public sealed record DragonLegendBattleRole(DragonLegendFighter Fighter, AccountRecord? Before,
    SoulCoreBattleRoleInputs? Source, string AfterWorldSha256, uint BeforeAttempts, uint BaseAward, uint Award,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DragonLegendMemberBonusFact? Bonus = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DragonLegendBotSeat? Bot = null)
{
    public AccountRecord RealBefore() => Before ?? throw new InvalidDataException(
        $"Dragon Legend seat {Fighter.AccountId} is a robot and has no real source role.");

    public SoulCoreBattleRoleInputs RealSource() => Source ?? throw new InvalidDataException(
        $"Dragon Legend seat {Fighter.AccountId} is a robot and has no real source inputs.");
}

public sealed record DragonLegendBattleFact(string Id, ulong Sequence, long AtMs, uint FirstTeamId, uint SecondTeamId,
    ulong FirstLeader, ulong SecondLeader, string FirstQueueId, string SecondQueueId,
    DragonLegendBattleRole[] First, DragonLegendBattleRole[] Second, DragonLegendFight Fight,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GroupDupTitleBattleContext? GroupTitleContext = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BonusRuleVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] uint FirstBonusPercent = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] uint SecondBonusPercent = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? MvpNames = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BotFillRuleVersion = null);

public sealed partial class DragonLegendService
{
    private const uint DragonPoints = 72;
    private const uint FreeAttempts = 3;

    private bool CanMatch(DragonLegendWorldState state, DragonLegendTeamRecord team) =>
        team.Members.Keys.All(id => state.Players.GetValueOrDefault(id)?.Pending is null);

    private DragonLegendBattleFact? Match(SaveData data, DragonLegendWorldState state, ulong sequence, long at, HashSet<ulong> online,
        string beforeDomainSha256, bool allowBotFill)
    {
        var pair = EligibleQueues(state, online).Where(row => at < row.Value.Queue!.ExpiresAtMs).Take(2).ToArray();
        KeyValuePair<uint, DragonLegendTeamRecord>? solo = null;
        if (pair.Length != 2)
        {
            // F29: real full teams always pair first; only a periodic advance fills one due queue with robots.
            if (!allowBotFill || BotFillCandidate(data.DragonLegendBotFillActivation, sequence, state, online, at) is not { } due)
                return null;
            solo = due;
        }
        KeyValuePair<uint, DragonLegendTeamRecord>[] teams = solo is { } single ? [single] : pair;
        var now = DateTimeOffset.FromUnixTimeMilliseconds(at);
        DragonLegendWeekMailService.RequireUnsettledBattleWeek(data, now);
        var titleRanks = TitleRanks(data, state, now);
        var week = BusinessWeek(now);
        var (groupTitleContext, groupTitles) = GroupDupTitleService.Capture(data, new(state.Sequence, beforeDomainSha256), now,
            teams.SelectMany(row => row.Value.Members.Keys));
        var engine = dungeon ?? throw new InvalidOperationException("Dragon Legend match requires the actual PVP engine.");
        var equipmentKeys = engine.ReadHomeBattleEquipmentKeys(teams.SelectMany(row => row.Value.Members.Keys));
        var sourceInputs = new SoulCoreBattleRoleInputs.BeforeCurrentAction(data);
        var p2bActive = IsTeamP2bActiveAt(data, sequence);
        var firstBonus = p2bActive ? ComputeTeamBonusLive(data, teams[0].Value, at) : null;
        var secondBonus = p2bActive && solo is null ? ComputeTeamBonusLive(data, pair[1].Value, at) : null;
        DragonLegendBattleRole[] first;
        DragonLegendBattleRole[] second;
        if (solo is null)
        {
            first = Freeze(pair[0].Value);
            second = Freeze(pair[1].Value);
        }
        else (first, second) = DragonLegendBotFill.Fill(DragonLegendBotFill.Arena(catalogRootPath), sequence,
            Freeze(teams[0].Value), HumanPower);
        var fight = DragonLegendBattleRules.Play(sequence, first.Select(row => row.Fighter).ToArray(),
            second.Select(row => row.Fighter).ToArray(), draw);
        var (mvpIds, mvpNames) = p2bActive ? ComputeMatchMvps(first, second, fight) : ([], null);
        var battle = new DragonLegendBattleFact(sequence.ToString(CultureInfo.InvariantCulture), sequence, at,
            teams[0].Key, solo is null ? pair[1].Key : 0, teams[0].Value.Leader, solo is null ? pair[1].Value.Leader : second[0].Fighter.AccountId,
            teams[0].Value.Queue!.Id, solo is null ? pair[1].Value.Queue!.Id : "",
            Grant(first, fight.FirstWon, firstBonus), Grant(second, !fight.FirstWon, secondBonus), fight, groupTitleContext,
            p2bActive ? BonusRuleVersion : null,
            firstBonus?.TotalBonusPercent ?? 0,
            secondBonus?.TotalBonusPercent ?? 0,
            mvpNames,
            solo is null ? null : DragonLegendBotFill.Version);
        ApplyFrozenMatch(state, battle);
        return battle;

        DragonLegendBattleRole[] Freeze(DragonLegendTeamRecord team) => team.Members.OrderBy(row => row.Value.Position).Select(row =>
        {
            var account = WorldService.RequireAccount(data, row.Key);
            var world = EligibleRole(data, row.Key);
            RequireBattleClock(account, world, at);
            var actors = engine.PrepareCurrentBattlePlayersWithEquipmentKeys(data, account, world.Clone(), now,
                equipmentKeys[account.AccountId], dressPvp: true);
            var fighter = new DragonLegendFighter(row.Key, row.Value.Generation, row.Value.Position,
                DungeonBattleSimulation.CaptureActors(actors).ToArray(), FreezeTitle(titleRanks, week, row.Key), groupTitles?[row.Key]);
            return new DragonLegendBattleRole(fighter, BattleAccount(account), sourceInputs.Capture(account),
                "", Remaining(state.Players.GetValueOrDefault(row.Key), now), 0, 0);
        }).ToArray();

        DragonLegendBattleRole[] Grant(DragonLegendBattleRole[] roles, bool won, DragonLegendTeamBonusSummary? bonusSummary) => roles.Select(role =>
        {
            if (role.Bot is not null) return role;
            uint baseAward, totalAward;
            DragonLegendMemberBonusFact? bonusFact = null;
            if (bonusSummary is not null)
            {
                var seat = bonusSummary.ByMember[role.Fighter.AccountId];
                var (rawBase, windowBase, bonusAward, total) = DragonLegendBattleRules.PointAwardWithTeamBonus(
                    won, role.BeforeAttempts, now, bonusSummary.TotalBonusPercent);
                baseAward = rawBase;
                totalAward = total;
                bonusFact = new DragonLegendMemberBonusFact(
                    seat.ExpBits, seat.ExpBuff, seat.ActiveBonus, seat.FriendBonus, seat.GuildBonus,
                    seat.DailyScore, bonusSummary.LeaderId, seat.MemberGuildId, bonusSummary.LeaderGuildId,
                    windowBase, bonusAward, mvpIds.Contains(role.Fighter.AccountId));
            }
            else
            {
                var amount = DragonLegendBattleRules.PointAward(won, role.BeforeAttempts, now);
                baseAward = amount.Base;
                totalAward = amount.Amount;
            }
            var account = WorldService.RequireAccount(data, role.Fighter.AccountId);
            if (totalAward != 0) GrantPoints(account, now, totalAward);
            account.ObservedWorldInteractionAtMs = checked((ulong)at);
            return role with { BaseAward = baseAward, Award = totalAward, AfterWorldSha256 = FormationReceiptPolicy.Hash(account.World!), Bonus = bonusFact };
        }).ToArray();
    }

    private static AccountRecord BattleAccount(AccountRecord source) => new()
    {
        AccountId = source.AccountId, Username = "dragon-battle-source", PasswordSalt = [], PasswordHash = [],
        ResumeCredential = [], RegistrationId = [], RegistrationRequestHash = "",
        World = source.World, PartnerState = source.PartnerState,
        ObservedWorldInteractionAtMs = source.ObservedWorldInteractionAtMs,
        HeartMethods = source.HeartMethods, SoulCore = source.SoulCore, Titles = source.Titles, DressState = source.DressState,
        DailyTasks = source.DailyTasks is null ? null : JsonSerializer.Deserialize<DailyTaskState>(JsonSerializer.SerializeToUtf8Bytes(source.DailyTasks))
    };

    private static void RequireBattleClock(AccountRecord account, EnterWorldResponse world, long at)
    {
        if (account.ObservedWorldInteractionAtMs > (ulong)at || world.Ready.ServerTimeMs > (ulong)at)
            throw new InvalidDataException($"Dragon Legend match predates participant {account.AccountId}'s durable observation.");
    }

    private void GrantPoints(AccountRecord account, DateTimeOffset now, uint amount)
    {
        var world = WorldService.ReadSavedWorld(account);
        var grant = new ResourceRewardSummary { RewardType = DragonPoints, Quantity = amount };
        var acquisition = rewards.Value;
        acquisition.Validate([grant]);
        acquisition.Grant(account, world, now, [grant]);
        account.World = world.ToByteArray();
    }

    private void ApplyFrozenMatch(DragonLegendWorldState state, DragonLegendBattleFact battle)
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(battle.AtMs);
        var robots = battle.BotFillRuleVersion is not null;
        if (battle.Id != battle.Sequence.ToString(CultureInfo.InvariantCulture) || battle.FirstTeamId == battle.SecondTeamId ||
            robots && (battle.BotFillRuleVersion != DragonLegendBotFill.Version || battle.SecondTeamId != 0 || battle.SecondQueueId.Length != 0 ||
                battle.Second.Length != 5 || battle.Second.Any(role => role.Bot is null) || battle.SecondLeader != battle.Second[0].Fighter.AccountId) ||
            !robots && battle.First.Concat(battle.Second).Any(role => role.Bot is not null))
            throw new InvalidDataException("Dragon Legend match identity disagrees with its queue transition.");
        UpdateTeam(battle.FirstTeamId, battle.FirstLeader, battle.FirstQueueId, battle.First, battle.Fight.FirstWon, battle.FirstBonusPercent);
        if (!robots)
            UpdateTeam(battle.SecondTeamId, battle.SecondLeader, battle.SecondQueueId, battle.Second, !battle.Fight.FirstWon, battle.SecondBonusPercent);
        state.Battles.Add(battle.Id, battle);

        void UpdateTeam(uint teamId, ulong leader, string queue, DragonLegendBattleRole[] roles, bool won, uint sideBonusPercent)
        {
            var team = state.Teams[teamId];
            var humans = roles.Where(role => role.Bot is null).ToArray();
            if (team.Leader != leader || team.Queue?.Id != queue || roles.Length != 5 ||
                (robots ? team.Members.Count is < 1 or > 5 : team.Members.Count != 5) ||
                !roles.Select(role => role.Fighter.Position).SequenceEqual([1u, 2u, 3u, 4u, 5u]) ||
                !humans.Select(role => (role.Fighter.AccountId, role.Fighter.Generation, role.Fighter.Position))
                    .SequenceEqual(team.Members.OrderBy(row => row.Value.Position).Select(row => (row.Key, row.Value.Generation, row.Value.Position))))
                throw new InvalidDataException("Dragon Legend match source does not contain the exact queued seats.");
            foreach (var role in humans)
            {
                var id = role.Fighter.AccountId;
                if (!state.Players.TryGetValue(id, out var player))
                {
                    player = new();
                    state.Players.Add(id, player);
                }
                var remaining = Remaining(player, now);
                if (player.Pending is not null || remaining != role.BeforeAttempts)
                    throw new InvalidDataException("Dragon Legend participant or frozen award entitlement does not replay.");
                if (battle.BonusRuleVersion == BonusRuleVersion)
                {
                    var expected = DragonLegendBattleRules.PointAwardWithTeamBonus(won, remaining, now, sideBonusPercent);
                    if (role.Bonus is null ||
                        (role.BaseAward, role.Bonus.WindowBaseAward, role.Bonus.BonusAward, role.Award) != expected)
                        throw new InvalidDataException("Dragon Legend Phase 2B team-bonus award entitlement does not replay.");
                }
                else
                {
                    var amount = DragonLegendBattleRules.PointAward(won, remaining, now);
                    if (amount != (role.BaseAward, role.Award))
                        throw new InvalidDataException("Dragon Legend participant or frozen award entitlement does not replay.");
                }
                var week = BusinessWeek(now);
                player.Honor = checked((player.Week == week ? player.Honor : 0) + role.Award);
                player.Week = week;
                player.Day = BusinessDay(now);
                player.Remaining = remaining == 0 ? 0 : remaining - 1;
                if (won) player.Wins = checked(player.Wins + 1);
                else player.Losses = checked(player.Losses + 1);
                player.Pending = battle.Id;
                player.Recent.Insert(0, battle.Id);
                if (player.Recent.Count > 5) player.Recent.RemoveAt(5);
            }
            ClearReadiness(team);
            team.UpdatedAtMs = battle.AtMs;
        }
    }

    private void ValidateFrozenBattle(SaveData data, string key, DragonLegendBattleFact battle)
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(battle.AtMs);
        var engine = dungeon ?? throw new InvalidOperationException("Dragon Legend replay requires the actual PVP engine.");
        if (battle.BotFillRuleVersion is not null)
        {
            if (battle.BotFillRuleVersion != DragonLegendBotFill.Version || !IsBotFillActiveAt(data, battle.Sequence) ||
                battle.AtMs < data.DragonLegendBotFillActivation!.AtMs)
                throw new InvalidDataException($"Dragon Legend robot match {battle.Id} predates or lacks its signed F29 activation.");
            DragonLegendBotFill.ValidateFill(DragonLegendBotFill.Arena(catalogRootPath), battle.Sequence, battle.First, battle.Second, HumanPower);
        }
        else if (battle.First.Concat(battle.Second).Any(role => role.Bot is not null))
            throw new InvalidDataException($"Dragon Legend real match {battle.Id} carries robot seats without the F29 rule version.");
        foreach (var role in battle.First.Concat(battle.Second).Where(role => role.Bot is null))
        {
            var before = role.RealBefore();
            if (before.AccountId != role.Fighter.AccountId || before.World is null || before.PartnerState is null || role.Source is null)
                throw new InvalidDataException("Dragon Legend source role is absent or belongs to another seat.");
            var account = BattleAccount(before);
            var world = WorldService.ReadSavedWorld(account);
            RequireBattleClock(account, world, battle.AtMs);
            var history = role.RealSource().Restore(account, data, key);
            var actors = DungeonBattleSimulation.CaptureActors(engine.PrepareCurrentBattlePlayers(data, account, world.Clone(), now, history, dressPvp: true));
            if (!JsonSerializer.SerializeToUtf8Bytes(actors).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(role.Fighter.Actors)))
                throw new InvalidDataException("Dragon Legend frozen actors differ from their source account and formation.");
            if (role.Award != 0) GrantPoints(account, now, role.Award);
            if (FormationReceiptPolicy.Hash(account.World!) != role.AfterWorldSha256)
                throw new InvalidDataException("Dragon Legend frozen grant differs from the actual wallet credit.");
        }
        DragonLegendBattleRules.Replay(battle.Sequence, battle.First.Select(row => row.Fighter).ToArray(),
            battle.Second.Select(row => row.Fighter).ToArray(), battle.Fight);
    }

    private static bool ConfirmBattle(DragonLegendWorldState state, ulong id, string battleId, long at)
    {
        if (!state.Players.TryGetValue(id, out var player))
            throw InvalidBattle();
        if (player.Confirmed.ContainsKey(battleId)) return false;
        if (player.Pending != battleId) throw InvalidBattle();
        player.Pending = null;
        player.Confirmed.Add(battleId, at);
        return true;
    }

    private ExecuteDragonLegendResponse ReadBattleAction(SaveData data, ulong id, ExecuteDragonLegendRequest request, long at)
    {
        var state = data.DragonLegend ?? throw new CommandRejectedException(ResultCode.ActivityUnavailable, "龙神传说尚未开放。");
        var world = EligibleRole(data, id);
        if (!state.Players.TryGetValue(id, out var player) || player.Pending != request.TargetId)
            throw InvalidBattle();
        var battle = state.Battles[request.TargetId];
        var ranks = TitleRanks(data, state, DateTimeOffset.FromUnixTimeMilliseconds(at));
        var result = new Dictionary<string, object?>
        {
            ["activity_state"] = "open", ["server_time"] = Seconds(at), ["action"] = request.Action, ["result_id"] = battle.Id,
            ["team"] = TeamProjection(data, state, id, at, Online(), ranks), ["record"] = BattleRecord(battle, id),
            ["settlement"] = BattleSettlement(battle, id)
        };
        AddTitles(result, TitleRank(ranks, id));
        var response = new ExecuteDragonLegendResponse
        {
            ResultJson = Json(result)
        };
        response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Where(row => row.CurrencyId == DragonPoints));
        return response;
    }

    private static CommandRejectedException InvalidBattle() =>
        new(ResultCode.RequestConflict, "龙神传说战果不存在、已确认或不属于当前角色。");

    private static ulong Points(EnterWorldResponse world) =>
        world.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == DragonPoints)?.Balance ?? 0;

    private static DateOnly BusinessDay(DateTimeOffset now) =>
        DateOnly.FromDateTime(now.ToOffset(TimeSpan.FromHours(8)).DateTime);

    internal static DateOnly BusinessWeek(DateTimeOffset now)
    {
        var day = BusinessDay(now);
        return day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
    }

    private static uint Remaining(DragonLegendPlayerRecord? player, DateTimeOffset now) =>
        player is not null && player.Day == BusinessDay(now) ? player.Remaining : FreeAttempts;

    private object Counters(SaveData data, DragonLegendWorldState state, ulong id, long at, int? rank = null)
    {
        var player = state.Players.GetValueOrDefault(id);
        var now = DateTimeOffset.FromUnixTimeMilliseconds(at);
        var world = EligibleRole(data, id);
        var counters = new Dictionary<string, object>
        {
            ["points"] = Points(world), ["honor"] = WeeklyHonor(player, now),
            ["attempts"] = Remaining(player, now), ["wins"] = player?.Wins ?? 0, ["losses"] = player?.Losses ?? 0
        };
        if (rank is { } selfRank) counters["rank"] = selfRank;
        if (data.DragonLegendTeamP2bActivation is not null)
            counters["invitations_muted"] = player?.InvitationsMuted ?? false;
        if (data.DragonLegendPurchaseActivation is not null)
        {
            var day = BusinessDay(now);
            var bought = Bought(player, day);
            var limit = PurchaseLimit(world.Profile.Baseline.VipLevel);
            counters["purchase_day"] = DayText(day);
            counters["bought_attempts"] = bought;
            counters["maximum_daily_purchases"] = limit;
            counters["next_purchase_cost"] = bought < limit ? PurchasePrices[checked((int)bought)] : 0;
            counters["purchase_costs"] = PurchasePrices;
        }
        return counters;
    }

    private static object? PendingResult(DragonLegendWorldState state, ulong id) =>
        state.Players.GetValueOrDefault(id)?.Pending is { } key ? BattleSettlement(state.Battles[key], id) : null;

    private static object[] BattleRecords(DragonLegendWorldState state, ulong id) =>
        state.Players.TryGetValue(id, out var player) ? player.Recent.Select(key => BattleRecord(state.Battles[key], id)).ToArray() : [];

    private static object BattleSettlement(DragonLegendBattleFact battle, ulong id, long? confirmedAtMs = null)
    {
        var isFirst = battle.First.Any(row => row.Fighter.AccountId == id);
        var role = battle.First.Concat(battle.Second).Single(row => row.Fighter.AccountId == id);
        var won = isFirst == battle.Fight.FirstWon;
        if (battle.BonusRuleVersion == BonusRuleVersion && role.Bonus is { } bonus)
        {
            var teamPct = isFirst ? battle.FirstBonusPercent : battle.SecondBonusPercent;
            var honorMultiplier = DragonLegendBattleRules.IsDoubleHour(DateTimeOffset.FromUnixTimeMilliseconds(battle.AtMs)) ? 2 : 1;
            return new
            {
                id = battle.Id + "/" + id.ToString(CultureInfo.InvariantCulture), battle_id = battle.Id,
                player_id = id.ToString(CultureInfo.InvariantCulture), outcome = won ? "win" : "lose",
                points_change = role.Award, honor_change = role.Award,
                base_points = bonus.WindowBaseAward, base_honor = bonus.WindowBaseAward,
                bonus_points = bonus.BonusAward, bonus_honor = bonus.BonusAward,
                bonus_percent = (int)teamPct,
                honor_multiplier = honorMultiplier,
                attempts_left = role.BeforeAttempts == 0 ? 0 : role.BeforeAttempts - 1,
                rewarded = role.Award != 0, created_at = battle.AtMs / 1000, claimed_at = (confirmedAtMs ?? 0) / 1000,
                rewards = role.Award != 0 ? new[] { new { reward_type = DragonPoints, definition_id = 50019u, quantity = role.Award } } : []
            };
        }
        return new
        {
            id = battle.Id + "/" + id.ToString(CultureInfo.InvariantCulture), battle_id = battle.Id,
            player_id = id.ToString(CultureInfo.InvariantCulture), outcome = won ? "win" : "lose",
            points_change = role.Award, honor_change = role.Award, base_points = role.BaseAward, base_honor = role.BaseAward,
            bonus_points = role.Award - role.BaseAward, bonus_honor = role.Award - role.BaseAward,
            honor_multiplier = role.Award > role.BaseAward ? 2 : 1,
            attempts_left = role.BeforeAttempts == 0 ? 0 : role.BeforeAttempts - 1,
            rewarded = role.Award != 0, created_at = battle.AtMs / 1000, claimed_at = (confirmedAtMs ?? 0) / 1000,
            rewards = role.Award != 0 ? new[] { new { reward_type = DragonPoints, definition_id = 50019u, quantity = role.Award } } : []
        };
    }

    private static object BattleRecord(DragonLegendBattleFact battle, ulong id)
    {
        var first = battle.First.Any(row => row.Fighter.AccountId == id);
        var friends = first ? battle.First : battle.Second;
        var opponents = first ? battle.Second : battle.First;
        var enemyLeader = first ? battle.SecondLeader : battle.FirstLeader;
        var self = friends.Single(row => row.Fighter.AccountId == id);
        var rounds = battle.Fight.Rounds.Select(round => new
        {
            winner_side = first == round.FirstWon ? "friend" : "enemy",
            friend_position = first ? round.FirstPosition : round.SecondPosition,
            enemy_position = first ? round.SecondPosition : round.FirstPosition,
            friend_hp_left = DragonLegendBattleRules.Total((first ? round.FirstHp : round.SecondHp).Values),
            enemy_hp_left = DragonLegendBattleRules.Total((first ? round.SecondHp : round.FirstHp).Values),
            friend_retired = first ? round.FirstRetired : round.SecondRetired,
            enemy_retired = first ? round.SecondRetired : round.FirstRetired
        }).ToArray();
        var record = new Dictionary<string, object?>
        {
            ["id"] = battle.Id,
            ["outcome"] = first == battle.Fight.FirstWon ? "win" : "lose",
            ["created_at"] = battle.AtMs / 1000,
            ["point_change"] = self.Award,
            ["honor_change"] = self.Award,
            ["enemy_name"] = opponents.Single(row => row.Fighter.AccountId == enemyLeader) is { Bot: { } enemyBot } ? enemyBot.Name :
                WorldService.ReadSavedWorld(opponents.Single(row => row.Fighter.AccountId == enemyLeader).RealBefore()).Profile.Baseline.Role.Name,
            ["members"] = friends.Select(row => View(row, true)).Concat(opponents.Select(row => View(row, false))).ToArray(),
            ["rounds"] = rounds
        };
        if (battle.BonusRuleVersion == BonusRuleVersion)
        {
            record["mvps"] = battle.MvpNames ?? [];
            record["bonus_percent"] = (int)(first ? battle.FirstBonusPercent : battle.SecondBonusPercent);
        }
        return record;

        object View(DragonLegendBattleRole row, bool friend)
        {
            if (row.Bot is not null) return DragonLegendBotFill.MemberView(row, battle.Fight, friend, first);
            var world = WorldService.ReadSavedWorld(row.RealBefore());
            var profile = world.Profile.Baseline;
            var fighter = row.Fighter;
            var heroes = fighter.Actors.Where(actor => actor.HiddenWeapon is null)
                .Select(actor => (Actor: actor, Hero: HeroSummary.Parser.ParseFrom(actor.HeroSnapshot))).ToArray();
            var main = heroes.Single(pair => pair.Hero.HeroInstanceId == 1).Actor;
            var maximum = DragonLegendBattleRules.Total(heroes.Select(pair => pair.Hero.Health));
            var member = new Dictionary<string, object>
            {
                ["player_id"] = Number(fighter.AccountId),
                ["name"] = profile.Role.Name, ["server_id"] = 1, ["server_name"] = "本地区", ["position"] = fighter.Position,
                ["level"] = profile.Role.Level, ["vip_level"] = profile.VipLevel, ["avatar_id"] = profile.Role.AvatarId,
                ["model_id"] = main.ModelId, ["quality"] = main.DisplayQuality, ["battle_power"] = world.Formation.Baseline.CombatPower,
                ["side"] = friend ? "friend" : "enemy", ["maximum_hp"] = maximum, ["current_hp"] = maximum,
                ["win_times"] = battle.Fight.Rounds.Count(round => friend == (round.FirstWon == first) &&
                    fighter.Position == (friend == first ? round.FirstPosition : round.SecondPosition))
            };
            if (fighter.Title is { } title)
            {
                member.Add("honor", title.Honor);
                member.Add("rank", title.Rank);
            }
            if (row.Bonus is { } rowBonus)
            {
                member.Add("mvp", rowBonus.IsMvp);
                member.Add("exp_bits", (int)rowBonus.ExpBits);
                member.Add("exp_buff", (int)rowBonus.ExpBuff);
                member.Add("active_bonus", rowBonus.ActiveBonus);
                member.Add("friend_bonus", rowBonus.FriendBonus);
                member.Add("guild_bonus", rowBonus.GuildBonus);
            }
            return member;
        }
    }
}

