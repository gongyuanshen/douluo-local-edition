using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GuildService
{
    private static readonly Lazy<GuildCatalog> economyBaseRules = new(() => new());
    public static (GuildLevelRule Rule, ulong Experience) EconomyProgress(SaveData data,ulong guildId) => EconomyProgress(data,guildId,null);
    private static (GuildLevelRule Rule, ulong Experience) EconomyProgress(SaveData data,ulong guildId,ResearchHistory? history)
    {
        if (data.GuildResearch is { } research)
            return ResearchProgress(data,guildId,data.GuildEconomy!.NextSequence,research.Guilds.GetValueOrDefault(guildId)?.SpentFunds ?? 0,
                research.NextSequence,data.GuildDungeon?.NextSequence ?? 0,GuildWarIncome.Current(data),history,includePendingPublication:true);
        var experience = data.GuildEconomy?.Guilds.GetValueOrDefault(guildId)?.EarnedExperience ?? 0;
        var source = economyBaseRules.Value;
        foreach (var rule in source.BaseRules.Levels)
        {
            if (rule.Level == 10) return (rule.Clone(), Math.Min(experience, rule.MaximumExperience));
            if (experience < rule.MaximumExperience) return (rule.Clone(), experience);
            experience -= rule.MaximumExperience;
        }
        throw new InvalidDataException("The original guild level table has no level10 terminal row.");
    }
    public static GuildLevelRule EconomyLevel(SaveData data, ulong guildId) => EconomyProgress(data, guildId).Rule;

    private void ApplyEconomyEntry(SaveData data,ulong accountId,GuildEntrySnapshot entry)
    {
        if (data.GuildEconomy is null || entry.Membership.GuildId == 0) return;
        var expected = new GuildExpectation(entry.Membership.GuildId, CurrentMembership(data, accountId).Generation);
        var player = data.GuildEconomy.Accounts.GetValueOrDefault(accountId);
        var today = BusinessDay(clock.GetUtcNow()); var day = player?.Days.GetValueOrDefault(today);
        var memberKey = EconomyMembershipKey(expected);
        var chapter=GuildDungeonChapterRewardService.EarnedTotals(data,accountId,expected,GuildDungeonService.Day(clock.GetUtcNow()));
        entry.Membership.TotalContribution = checked((player?.MembershipContribution.GetValueOrDefault(memberKey) ?? 0)+GuildDungeonService.Earned(data,accountId,expected)+chapter.Total+GuildDungeonTreasureService.Earned(data,accountId,expected)+GuildBossService.Earned(data,accountId,expected)+GuildBossRewardService.Earned(data,accountId,expected)+GuildWarService.Earned(data,accountId,expected));
        entry.Membership.DailyContribution = checked((day?.MembershipContribution.GetValueOrDefault(memberKey) ?? 0)+GuildDungeonService.Earned(data,accountId,expected,GuildDungeonService.Day(clock.GetUtcNow()))+chapter.Daily+GuildDungeonTreasureService.Earned(data,accountId,expected,GuildDungeonService.Day(clock.GetUtcNow()))+GuildBossService.Earned(data,accountId,expected,GuildDungeonService.Day(clock.GetUtcNow()))+GuildBossRewardService.Earned(data,accountId,expected,GuildDungeonService.Day(clock.GetUtcNow()))+GuildWarService.Earned(data,accountId,expected,GuildDungeonService.Day(clock.GetUtcNow())));
        var hand = player is { ActiveHand: not 0 } ? player.Hands[player.ActiveHand] : null;
        if (hand?.Membership != expected || hand?.BusinessDay != today) hand = null;
        entry.FlipRules = catalog.FlipRules(hand?.Level ?? entry.Guild.Level);
        entry.FlipRules.ReplacementBoundary = data.GuildTimedShop is null
            ? "普通翻牌按六牌独立概率；只换凶牌，首换免费。宝箱按宗门当天成功翻牌次数，支付50钻领取；额外发牌与限时店未开放。"
            : "普通翻牌按六牌独立概率；只换凶牌，首换免费。宝箱按宗门当天成功翻牌次数，支付50钻领取；珍品店按GTS-window-v1刷新与共享限购，额外发牌未开放。";
        entry.Flip = new() { BusinessDay = today, DealsUsed = day?.Deals ?? 0, ChangeCount = hand?.Changes ?? 0,
            TotalRewardCardCount = GuildDayDeals(data, expected.GuildId, today),
            MilestoneClaimBits = Enumerable.Range(1, 5).Aggregate(0u, (bits, id) => player?.MilestoneClaims?.ContainsKey(MilestoneKey(today, (uint)id)) == true ? bits | (1u << (id - 1)) : bits) };
        if (hand is not null) entry.Flip.Cards.Add(hand.Cards);
    }

    public GuildFeatureJsonResponse EconomyFeatureView(SaveData data,ulong accountId,GuildExpectation expected,EnterWorldResponse? currentWorld=null) =>
        EconomyFeatureViewCore(data,accountId,expected,currentWorld,null,null);

    internal GuildFeatureJsonResponse EconomyFeatureViewCore(SaveData data,ulong accountId,GuildExpectation expected,EnterWorldResponse? currentWorld,
        GuildEntrySnapshot? currentEntry,ulong? currentFunds=null)
    {
        var state = RequireEconomy(data); GuildProtocol.Require(data, accountId, expected); _ = Own(Require(data), accountId, expected.GuildId);
        var player = state.Accounts.GetValueOrDefault(accountId); var day = player?.Days.GetValueOrDefault(BusinessDay(clock.GetUtcNow()));
        var source = GuildEconomyCatalog.Shared; var entry=currentEntry??Entry(data,accountId); var summary = entry.Guild;
        var world = currentWorld ?? World(Account(data, accountId)); var role = world.Profile.Baseline.Role;
        var experienceBase = catalog.BaseRules.Levels.Where(row => row.Level < summary.Level).Aggregate(0uL, (sum, row) => checked(sum + row.MaximumExperience));
        var body = new { has_guild = true, server_time = clock.GetUtcNow().ToUnixTimeSeconds(),
            guild = new { id = expected.GuildId.ToString(CultureInfo.InvariantCulture), guild_id = expected.GuildId.ToString(CultureInfo.InvariantCulture),
                server_id = summary.ZoneId, name = summary.Name, leader_name = summary.LeaderName, level = summary.Level,
                icon = checked(summary.Icon.EmblemId * 100 + summary.Icon.BorderId), member_count = summary.MemberCount, member_limit = summary.MemberCapacity,
                manifesto = summary.Declaration, declaration = summary.Declaration, notice = summary.InternalNotice,
                experience = checked(experienceBase + summary.Experience), last_rename_at = summary.LastRenamedAtMs / 1000,
                funds=currentFunds??GuildResearchService.FundsAtCurrentExperience(data,expected.GuildId,summary.Experience),
                research_levels = GuildResearchService.ResearchLevels(data, expected.GuildId) },
            membership = new { guild_id = expected.GuildId.ToString(CultureInfo.InvariantCulture), player_id = accountId.ToString(CultureInfo.InvariantCulture),
                player_name = role.Name, player_level = role.Level, avatar_id = role.AvatarId,
                role = entry.Membership.Role switch { GuildRole.Leader => 4, GuildRole.Deputy => 3, _ => 1 },
                contribution = Contribution(world), lifetime_contribution = entry.Membership.TotalContribution, daily_contribution = entry.Membership.DailyContribution,
                joined_at = entry.Membership.JoinedAtMs / 1000, flip_count = entry.Flip.DealsUsed, flip_cards = entry.Flip.Cards.ToArray(),
                flip_change_count = entry.Flip.ChangeCount, flip_reward_card_count = entry.Flip.TotalRewardCardCount,
                flip_box_claims = Enumerable.Range(1, 5).Where(id => (entry.Flip.MilestoneClaimBits & (1u << (id - 1))) != 0).ToArray(),
                learned_research_levels = GuildResearchService.LearnedLevels(data, accountId),
                shop_purchase_counts = source.Offers.Values.OrderBy(row => row.Id).Select(row => new { offer_id = row.Id,
                    count = day?.ShopCounts.GetValueOrDefault(row.Id) ?? 0, daily_count = day?.ShopCounts.GetValueOrDefault(row.Id) ?? 0,
                    total_count = player?.ShopTotalCounts.GetValueOrDefault(row.Id) ?? 0 }).ToArray(),
                dungeon_attempts = 0, dungeon_purchase_count = 0, dungeon_damage = 0 },
            rules = new { research = catalog.Research(),
                shop = source.Offers.Values.OrderBy(row => row.Id).Select(row => new { offer_id = row.Id, tab_no = row.Tab, sort_weight = row.Sort,
                    minimum_guild_level = row.GuildLevel, minimum_player_level = row.PlayerLevel,
                    contribution_cost = row.Costs.Single(cost => cost.RewardType == 57).Quantity, daily_limit = row.DailyLimit, total_limit = row.TotalLimit,
                    rebate = row.Rebate, player_costs = row.Costs.Where(cost => cost.RewardType != 57).Select(EconomyGrantJson).ToArray(),
                    rewards = new[] { EconomyGrantJson(row.Reward) } }).ToArray(), timed_shop = data.GuildTimedShop is not null }, shop_reward_available = false };
        return GuildProtocol.Bind(new GuildFeatureJsonResponse { JsonPayload = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(body)) }, expected);
    }

    public ListGuildFlipRankResponse FlipRank(ulong accountId, ListGuildFlipRankRequest request)
    {
        SettleNow();
        return store.ReadActivityProjection(data =>
    {
        _ = Read(data, accountId); var state = RequireEconomy(data);
        var expected = GuildProtocol.Read(request);
        if (request.Limit is < 1 or > 100 || !request.Equals(GuildProtocol.Bind(new ListGuildFlipRankRequest { Limit = request.Limit }, expected)))
            throw Reject(ResultCode.BadPayload, "Guild flip rank limit must be1–100 without unknown fields.");
        GuildProtocol.Require(data, accountId, expected);
        if (CurrentMembership(data, accountId).GuildId == 0) throw Reject((ResultCode)34, "Guild flip ranking requires an actual current guild membership.");
        var response = new ListGuildFlipRankResponse();
        response.Entries.Add(state.Accounts.Where(pair => pair.Value.DealCount != 0).OrderByDescending(pair => pair.Value.RewardCards)
            .ThenByDescending(pair => pair.Value.DealCount).ThenBy(pair => pair.Value.RankingReachedAtMs).ThenBy(pair => pair.Key)
            .Take(checked((int)request.Limit)).Select((pair, index) => new GuildFlipRankEntry { Rank = checked((uint)index + 1),
                PlayerId = pair.Key, PlayerName = World(Account(data, pair.Key)).Profile.Baseline.Role.Name,
                TotalRewardCardCount = pair.Value.RewardCards, DealsUsed = pair.Value.DealCount }));
        return GuildProtocol.Bind(response, expected);
    });
    }
    private static object EconomyGrantJson(DLHH.Protocol.Resource.V1.ResourceRewardSummary reward) => new
        { reward_type = reward.RewardType, definition_id = reward.DefinitionId, quantity = reward.Quantity };
}
