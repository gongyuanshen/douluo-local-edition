using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed partial class WorldBossService
{
    internal object Projection(SaveData data, AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        if (data.WorldBosses is not { } state) return new { open = false, active = false,
            name = "本地世界Boss待显式启用", rank_settlement_state = "unavailable" };
        var period = CurrentPeriod(state, now, false);
        var open = world.Profile.Baseline.Role.Level >= 65;
        var at = now.ToUnixTimeMilliseconds();
        var active = period is not null && at >= period.OpensAtMs && at < period.ClosesAtMs;
        var participant = period?.Participants.GetValueOrDefault(account.AccountId);
        var vip = world.Profile.Baseline.VipLevel;
        var bought = participant?.BoughtTimes ?? 0;
        var maximumBuy = Catalog.MaximumBuyTimes(vip);
        var remaining = period is null || !active ? 0 : Math.Max(0, (long)MaximumAttempts(period, participant ?? new(), now) - (participant?.Attacks ?? 0));
        object[] Progress(bool kill)
        {
            var rules = kill ? Catalog.KillRewards : Catalog.HonorRewards;
            var claims = kill ? participant?.KillClaims : participant?.HonorClaims;
            var value = kill ? period?.KillCount ?? 0 : participant?.Honor ?? 0;
            return rules.Select(x => (object)new { definition_id = x.DefinitionId, condition = x.Condition, progress = value,
                state = claims?.Contains(x.DefinitionId) == true || period?.Settled == true && participant?.Attacks > 0 && value >= x.Condition ? "claimed" :
                    participant?.Attacks > 0 && value >= x.Condition ? "claimable" : "locked",
                grant = x.Rewards.Count == 1 ? GrantView(x.Rewards[0]) : null }).ToArray();
        }
        object[] Ranks(bool honor)
        {
            if (period is null || participant is null) return [];
            return Ranked(period, participant.Faction, honor).Select((p, i) =>
            {
                var acc = WorldService.RequireAccount(data, p.AccountId);
                var role = WorldService.ReadSavedWorld(acc);
                var rule = Catalog.RankRewards.SingleOrDefault(x => i + 1 >= x.StartRank && i + 1 <= x.EndRank);
                return (object)new { rank = i + 1, server_id = 1, server_name = "本地区", player_id = p.AccountId.ToString(),
                    player_name = role.Profile.Baseline.Role.Name, level = role.Profile.Baseline.Role.Level,
                    battle_power = checked((long)role.Formation.Baseline.CombatPower), avatar_id = role.Profile.Baseline.Role.AvatarId,
                    avatar_frame_id = 0, color = 5, faction = checked((int)p.Faction),
                    title_id = checked((int)TitleService.RankingTitleId(data, acc, now)),
                    value = checked((long)(honor ? p.Honor : p.MaximumDamage)),
                    rewards = rule is null ? [] : (honor ? rule.HonorRewards : rule.DamageRewards).Select(GrantView).ToArray() };
            }).ToArray();
        }
        var nextOpen = now.ToOffset(TimeSpan.FromHours(8));
        nextOpen = new(nextOpen.Year, nextOpen.Month, nextOpen.Day, 12, 0, 0, nextOpen.Offset);
        while (nextOpen <= now || nextOpen.DayOfWeek is not (DayOfWeek.Wednesday or DayOfWeek.Friday)) nextOpen = nextOpen.AddDays(1);
        var last = period?.Reports.LastOrDefault(x => x.Kind == "last-hit");
        return new
        {
            open, active = open && active, remaining_seconds = active ? checked((int)DeadlineSeconds(period!.ClosesAtMs - at)) : 0,
            next_open_at = nextOpen.ToUnixTimeSeconds(), name = "毁灭魔尊·本地规则", icon_id = 30034,
            faction = checked((int)(participant?.Faction ?? 0)), guild_id = GuildService.CurrentMembership(data,account.AccountId).GuildId.ToString(),
            level = checked((int)(period?.Level ?? 1)), current_hp = checked((long)(period?.CurrentHp[0] ?? 0)),
            maximum_hp = checked((long)(40000UL * (period?.Level ?? 1))), respawns_at = DeadlineSeconds(period?.RespawnsAtMs ?? 0),
            last_attacker = last is null ? "" : WorldService.ReadSavedWorld(WorldService.RequireAccount(data, last.AccountId)).Profile.Baseline.Role.Name,
            killed_levels = checked((int)(period?.KillCount ?? 0)), attack_times = checked((int)(participant?.Attacks ?? 0)),
            available_attack_times = checked((int)remaining), bought_times = checked((int)bought),
            next_recovery_at = active && at < period!.OpensAtMs + 7 * 3600000L ? (period.OpensAtMs + ((at - period.OpensAtMs) / 3600000 + 1) * 3600000) / 1000 : 0,
            maximum_buy_times = checked((int)maximumBuy), next_buy_price = bought < maximumBuy ? checked((int)Catalog.PurchasePrice(bought)) : 0,
            purchase_prices = Enumerable.Range(0, checked((int)maximumBuy)).Select(i => checked((int)Catalog.PurchasePrice((uint)i))).ToArray(),
            maximum_damage = checked((long)(participant?.MaximumDamage ?? 0)), honor = checked((long)(participant?.Honor ?? 0)), damage = checked((long)(participant?.Damage ?? 0)),
            honor_rewards = Progress(false), kill_rewards = Progress(true), honor_rank = Ranks(true), damage_rank = Ranks(false),
            faction_rank = period is null || data.WorldBossGuild is null ? [] : (data.WorldBossGuild.Settlements.TryGetValue(period.Id,out var guildSettlement)?guildSettlement.Ranks:WorldBossGuildService.Ranked(data,period.Id,data.Guilds!.NextSequence))
                .Select((row,i)=>(object)new {rank=i+1,player_id=row.GuildId.ToString(),player_name=row.Name,faction=0,value=checked((long)row.Honor),
                    rewards=Catalog.GuildRankRewards.TryGetValue((uint)i+1,out var box)?new[]{GrantView(Reward(4,box,1))}:Array.Empty<object>()}).ToArray(),
            rank_rewards = Catalog.RankRewards.Select(x => new { rank=x.StartRank,
                honor_rewards = x.HonorRewards.Select(GrantView).ToArray(), damage_rewards = x.DamageRewards.Select(GrantView).ToArray(),
                faction_rewards = data.WorldBossGuild is not null&&Catalog.GuildRankRewards.TryGetValue(x.StartRank,out var box)?new[]{GrantView(Reward(4,box,1))}:Array.Empty<object>() }).ToArray(),
            reports = period?.Reports.TakeLast(20).Select(x => new { id = x.Kind+"/"+x.BossLevel, player_id=x.AccountId.ToString(), boss_level = x.BossLevel, damage=x.Damage, honor=x.Honor, war_merit=x.WarMerit,
                player_name = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, x.AccountId)).Profile.Baseline.Role.Name,
                attack_type = x.Kind == "first-attack" ? 1 : 2, created_at = x.AtMs / 1000, rewards = x.Rewards.Select(GrantView).ToArray() }).ToArray() ?? [],
            rank_settlement_state = period?.Settled == true ? "settled" : active ? "pending" : "unavailable",
            rank_settlement_rewards = period?.MailAwards.Where(x => x.AccountId == account.AccountId).SelectMany(x => x.Rewards).Select(GrantView).ToArray() ?? []
        };
    }

    // A seconds-only client must not wake before the authoritative millisecond deadline.
    private static long DeadlineSeconds(long milliseconds) => checked((milliseconds + 999) / 1000);
}
