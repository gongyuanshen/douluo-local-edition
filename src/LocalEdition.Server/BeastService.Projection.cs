using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class BeastService
{
    // The maximum UTC+8 calendar date, within DateTimeOffset and the actual native ulong mailbox DTO.
    public const ulong PermanentRankMailExpiryMs = 253402271999999;

    internal object Projection(SaveData data, AccountRecord account, EnterWorldResponse world, BeastWorldState state, DateTimeOffset now)
    {
        var open = world.Profile.Baseline.Role.Level >= 35;
        var today = state.Days.GetValueOrDefault(Day(now));
        var participant = today?.Participants.GetValueOrDefault(account.AccountId);
        var rewardLevel = participant?.FrozenPlayerLevel ?? world.Profile.Baseline.Role.Level;
        var visible = state.Invasions.Values.Where(invasion => invasion.ExpiresAtMs > now.ToUnixTimeMilliseconds())
            .GroupBy(invasion => invasion.OwnerAccountId).Select(group => group.MaxBy(invasion => invasion.InvasionId)!)
            .Where(invasion => invasion.OwnerAccountId == account.AccountId || invasion.Shared).OrderBy(invasion => invasion.InvasionId);
        return new
        {
            state_version = checked((long)(state.StateVersion+(data.WorldBosses?.StateVersion??0))), server_time = now.ToUnixTimeSeconds(),
            policy_id = BeastCatalog.Version, policy_label = data.WorldBosses is null ? "本地兽族入侵" : "本地兽族入侵与世界Boss",
            policy_boundary = data.WorldBosses is null ? "共享对象仅为同一本地服务的真实账号；世界Boss未启用。" : "同一本地服务真实账号；世界Boss按本地规则提供战斗，真实个人双榜及已启用的宗门榜保留。",
            beast = new
            {
                open, merit = checked((long)(participant?.Merit ?? 0)), damage = checked((long)(participant?.Damage ?? 0)),
                war_merit = checked((long)Currency(world, 60)), tokens = checked((int)Currency(world, 9)), maximum_tokens = 10,
                half_cost_active = HalfCost(now), double_reward_active = DoubleMerit(now), normal_attack_cost = 1,
                full_attack_cost = HalfCost(now) ? 1 : 2,
                invasions = open ? visible.Select(invasion => InvasionView(data, invasion)).ToArray() : [],
                merit_rewards = open ? _catalog.MeritRewards.Where(rule => rule.Conditions[_catalog.MeritTier(rewardLevel)] > 0)
                    .Select(rule => MeritView(account, participant, rewardLevel, rule)).ToArray() : [],
                merit_rank = RankingView(data, today, merit: true, now), damage_rank = RankingView(data, today, merit: false, now),
                shop_offers = _catalog.ShopOffers.Values.OrderBy(offer => offer.DefinitionId).Select(offer => ShopView(account, world, offer)).ToArray(),
                rank_rewards = _catalog.RankRewards.Select(rule => new { start_rank = rule.From, end_rank = rule.To,
                    merit_reward = GrantView(Reward(60, 0, rule.MeritWarMerit)), damage_reward = GrantView(Reward(60, 0, rule.DamageWarMerit)) }).ToArray(),
                auto_settings = AutoSettingsView(account)
            },
            world_boss = WorldBosses?.Invoke().Projection(data,account,world,now) ?? (object)new { open = false, active = false, name = "世界Boss尚未开放", rank_settlement_state = "unavailable" }
        };
    }

    private static object AutoSettingsView(AccountRecord account) => new
    {
        strength = account.BeastAutoSettings?.Strength.ToArray() ?? [0, 0, 0],
        auto_use_tokens = account.BeastAutoSettings?.AutoUseTokens ?? false
    };

    private object MeritView(AccountRecord account, BeastParticipation? participant, uint level, BeastMeritRewardRule rule)
    {
        var tier = _catalog.MeritTier(level); var progress = participant?.Merit ?? 0;
        return new { definition_id = rule.DefinitionId, condition = rule.Conditions[tier], progress,
            state = account.BeastDay!.ClaimedMeritIds.Contains(rule.DefinitionId) ? "claimed" :
                participant is not null && progress >= rule.Conditions[tier] ? "claimable" : "locked",
            grant = GrantView(rule.Rewards[tier]!) };
    }

    private object ShopView(AccountRecord account, EnterWorldResponse world, BeastShopOffer offer)
    {
        var day = account.BeastDay!;
        var daily = day.ShopDailyPurchases[offer.DefinitionId]; var total = day.ShopLifetimePurchases[offer.DefinitionId];
        var maximum = offer.Costs.Min(cost => ResourceCount(world, cost.RewardType, cost.DefinitionId) / cost.Quantity);
        if (offer.DailyLimit != 0) maximum = Math.Min(maximum, offer.DailyLimit - daily);
        if (offer.TotalLimit != 0) maximum = Math.Min(maximum, offer.TotalLimit - total);
        if (world.Profile.Baseline.Role.Level < offer.MinimumLevel) maximum = 0;
        var fragment = offer.Reward.RewardType == 4
            ? growth.Partners.Definitions.SingleOrDefault(definition => definition.FragmentId == offer.Reward.DefinitionId) : null;
        return new
        {
            local_rule = false, local_rule_version = (string?)null,
            definition_id = offer.DefinitionId, tab = 1, required_level = offer.MinimumLevel,
            daily_limit = offer.DailyLimit, total_limit = offer.TotalLimit,
            daily_bought = checked((int)daily), total_bought = checked((int)total), max_purchase_count = checked((long)maximum),
            owned = checked((int)ResourceCount(world, offer.Reward.RewardType, offer.Reward.DefinitionId)),
            compose_required = fragment?.FragmentsPerHero ?? 0,
            state = world.Profile.Baseline.Role.Level < offer.MinimumLevel ? "level-locked" : maximum == 0 ? "unavailable" : "available",
            product = GrantView(offer.Reward), costs = offer.Costs.Select(GrantView).ToArray()
        };
    }

    private object[] RankingView(SaveData data, BeastRankingDay? day, bool merit, DateTimeOffset now)
    {
        if (day is null) return [];
        return Ranked(day, merit).Select((participation, index) =>
        {
            var account = data.Accounts.Single(value => value.AccountId == participation.AccountId);
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            var hero = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Single(value => value.HeroInstanceId == 1);
            var display = growth.PartnerBattle.Appearance(hero.HeroDefinitionId, hero.BreakthroughLevel, hero.AscensionLevel);
            var award = _catalog.RankRewards.SingleOrDefault(rule => (uint)index + 1 >= rule.From && (uint)index + 1 <= rule.To);
            return (object)new
            {
                rank = index + 1, server_id = 1, server_name = "本地区", player_id = account.AccountId.ToString(CultureInfo.InvariantCulture),
                player_name = world.Profile.Baseline.Role.Name, level = world.Profile.Baseline.Role.Level,
                battle_power = checked((long)world.Formation.Baseline.CombatPower), avatar_id = world.Profile.Baseline.Role.AvatarId,
                avatar_frame_id = 0, color = display.DisplayQuality, faction = 0,
                title_id = checked((int)TitleService.RankingTitleId(data, account, now)),
                value = checked((long)(merit ? participation.Merit : participation.Damage)),
                rewards = award is null ? Array.Empty<object>() : [GrantView(Reward(60, 0, merit ? award.MeritWarMerit : award.DamageWarMerit))]
            };
        }).ToArray();
    }

    private byte[] InvasionBytes(SaveData data, BeastInvasionState invasion) => JsonSerializer.SerializeToUtf8Bytes(InvasionView(data, invasion));
    private object InvasionView(SaveData data, BeastInvasionState invasion)
    {
        var definition = _catalog.Invasions[invasion.DefinitionId];
        var owner = data.Accounts.Single(value => value.AccountId == invasion.OwnerAccountId);
        var ownerWorld = EnterWorldResponse.Parser.ParseFrom(owner.World);
        var maximum = _catalog.CreateEnemies(invasion.DefinitionId, invasion.MonsterLevel).Aggregate(0uL, (sum, actor) => checked(sum + actor.Hero.Health));
        var current = invasion.CurrentHp.Aggregate(0uL, (sum, hp) => checked(sum + hp));
        var last = invasion.LastAttackerAccountId == 0 ? "" : EnterWorldResponse.Parser.ParseFrom(
            data.Accounts.Single(value => value.AccountId == invasion.LastAttackerAccountId).World).Profile.Baseline.Role.Name;
        return new
        {
            id = invasion.InvasionId.ToString(CultureInfo.InvariantCulture), owner_player_id = invasion.OwnerAccountId.ToString(CultureInfo.InvariantCulture),
            owner_name = ownerWorld.Profile.Baseline.Role.Name, definition_id = definition.Id, name = definition.Name,
            icon_id = definition.IconId, color = definition.Quality, formation_id = definition.FormationId, monster_level = invasion.MonsterLevel,
            current_hp = checked((long)current), maximum_hp = checked((long)maximum), created_at = invasion.CreatedAtMs / 1000,
            expires_at = invasion.ExpiresAtMs / 1000, shared = invasion.Shared, defeated = current == 0, last_attacker = last
        };
    }

    public static void SettleRankings(SaveData data, DateTimeOffset now, BeastCatalog catalog) =>
        SettleRankings(data, now, catalog, currentClock: false);

    internal static void SettleRankings(SaveData data, DateTimeOffset now, BeastCatalog catalog, bool currentClock)
    {
        if (data.Beasts is null) return; // Explicit unactivated legacy save; no new feature state is invented.
        var state = data.Beasts; var day = Day(now);
        List<BeastRankingDay>? due = null;
        // Check every committed date before awarding any mail, even if a due row comes first.
        foreach (var (key, previous) in state.Days)
        {
            if (string.CompareOrdinal(key, day) > 0)
            {
                if (!currentClock)
                    throw new InvalidDataException("Beast ranking clock moved behind a committed participation day.");
                // Only a valid committed source can defer a live settlement; malformed rows remain hard failures.
                ValidateShape(data);
                var latest = DateOnly.ParseExact(state.Days.Keys.Max(StringComparer.Ordinal)!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                var midnight = new DateTimeOffset(latest.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(8));
                throw new DurableClockBehindException("Beast ranking participation day", now.ToUnixTimeMilliseconds(), midnight.ToUnixTimeMilliseconds());
            }
            if (!previous.Settled && string.CompareOrdinal(previous.BusinessDay, day) < 0)
                (due ??= []).Add(previous);
        }
        if (due is null) return;
        foreach (var previous in due.OrderBy(value => value.BusinessDay))
        {
            foreach (var merit in new[] { true, false })
                foreach (var (participant, rank) in Ranked(previous, merit).Select((value, index) => (value, Rank: (uint)index + 1)))
                {
                    var rule = catalog.RankRewards.SingleOrDefault(value => rank >= value.From && rank <= value.To);
                    if (rule is null) continue;
                    var account = data.Accounts.Single(value => value.AccountId == participant.AccountId);
                    var world = EnterWorldResponse.Parser.ParseFrom(account.World);
                    var mailId = checked(world.Mailbox.Baseline.Mails.Aggregate(0uL, (maximum, mail) => Math.Max(maximum, mail.MailId)) + 1);
                    var quantity = merit ? rule.MeritWarMerit : rule.DamageWarMerit;
                    world.Mailbox.Baseline.Mails.Add(new MailEntry
                    {
                        MailId = mailId, Category = MailCategory.Battle,
                        Title = merit ? "兽族入侵功勋排行奖励" : "兽族入侵伤害排行奖励",
                        Content = $"本地兽族入侵 {previous.BusinessDay} {(merit ? "功勋" : "伤害")}榜第{rank}名，奖励{quantity}战功。邮件长期保留。",
                        CreatedAtMs = checked((ulong)now.ToUnixTimeMilliseconds()), ExpiresAtMs = PermanentRankMailExpiryMs,
                        Attachments = { new MailAttachment { RewardType = 60, DefinitionId = 50005, Quantity = quantity } }
                    });
                    MailService.ValidateMailbox(world.Mailbox);
                    account.World = world.ToByteArray();
                    if (!previous.AwardMailIds.TryGetValue(account.AccountId, out var ids)) ids = [];
                    previous.AwardMailIds[account.AccountId] = [.. ids, mailId];
                }
            previous.Settled = true; state.StateVersion = checked(state.StateVersion + 1);
        }
    }

    private static IEnumerable<BeastParticipation> Ranked(BeastRankingDay day, bool merit) => day.Participants.Values
        .OrderByDescending(value => merit ? value.Merit : value.Damage)
        .ThenBy(value => merit ? value.MeritReachedSequence : value.DamageReachedSequence).ThenBy(value => value.AccountId);

    private static ulong ResourceCount(EnterWorldResponse world, uint type, uint definitionId) => type switch
    {
        1 => checked((ulong)world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Count(hero => hero.HeroDefinitionId == definitionId)),
        3 => checked((ulong)world.SoulBones.SelectMany(block => block.BaselineChunk.SoulBones).Count(item => item.SoulBoneDefinitionId == definitionId)),
        4 => world.Inventory.Baseline.Items.SingleOrDefault(item => item.ItemId == definitionId)?.Quantity ?? 0,
        52 => Currency(world, 2), 95 => Currency(world, 3), 60 => Currency(world, 60),
        _ => throw new InvalidDataException($"Unpublished beast resource type {type}/{definitionId}.")
    };
}
