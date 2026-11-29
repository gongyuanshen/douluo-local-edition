using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

internal static class VoucherCampaignRules
{
    internal const ulong Single = 6, Weekly = 7, First = 14, Group = 38, Daily = 39;
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    private sealed record Rule(uint Id, ulong Price, uint List, uint Required, uint Color, uint Icon, ResourceRewardSummary[] Rewards);
    internal sealed record Spend(string Key, ulong Owner, ulong Vouchers, long AtMs);
    internal sealed record Claim(ulong Activity, uint Window, uint Tier, ulong Owner, string? SourceSpend, int Prefix);
    internal sealed record Period(ulong Activity, uint Id, long Starts, long Ends, long PurchaseEnds);
    internal sealed record Selected(ResourceRewardSummary[] Rewards, uint Count, string? SourceSpend);

    private static readonly Rule[] FirstRules =
    [
        new(1, 1, 0, 0, 0, 0, [Item(40591, 1), Item(40002, 10), Item(40003, 10)]),
        new(2, 30, 0, 0, 0, 0, [Item(40209, 2), Item(40199, 2), Item(40017, 1888)]),
        new(3, 198, 0, 0, 0, 0, [Item(40057, 4), Item(64077, 2), Item(40011, 1888)])
    ];
    private static readonly Rule[] SingleRules = Local([6, 30, 50, 128], [1, 3, 5, 12], 40003);
    private static readonly Rule[] DailyRules = Local([6, 30, 50, 128], [1, 3, 5, 12], 40002);
    private static readonly Rule[] WeeklyRules = Local([30, 50, 128, 198], [3, 5, 12, 19], 40011);
    private static readonly Rule[] GroupRules =
    [
        new(1, 6, 1, 0, 3, 1, [Item(40002,2),Item(40003,2)]),
        new(2, 30, 1, 0, 4, 1, [Item(40004,100),Item(40005,100)]),
        new(3, 50, 1, 0, 5, 2, [Item(40493,7),Item(40011,50),Item(40446,40)]),
        new(4, 128, 1, 0, 6, 3, [Item(40494,2),Diamond(300)]),
        new(5, 6, 2, 30, 2, 1, [Item(40002,4),Item(40003,4)]),
        new(6, 30, 2, 20, 3, 1, [Item(40163,1),Item(40493,5)]),
        new(7, 50, 2, 15, 4, 2, [Item(40493,5),Item(40011,40),Item(40447,4)]),
        new(8, 128, 2, 12, 5, 3, [Item(40469,500),Diamond(500)]),
        new(9, 6, 3, 20, 3, 1, [Item(40002,3),Item(40003,3),Diamond(30)]),
        new(10, 30, 3, 15, 4, 1, [Item(40359,1)]),
        new(11, 50, 3, 10, 5, 2, [Item(40494,2)]),
        new(12, 128, 3, 8, 6, 3, [Item(40490,1),Diamond(1000)])
    ];

    internal static readonly ulong[] ActivityIds = [Single, Weekly, First, Group, Daily];
    internal static bool Contains(ulong activity) => activity is Single or Weekly or First or Group or Daily;

    internal static Period Current(ulong activity, DateTimeOffset now, long activatedAt)
    {
        var at = now.ToUnixTimeMilliseconds();
        if (activatedAt <= 0 || at < activatedAt)
            throw new InvalidDataException("Voucher campaign clock predates signed publication.");
        if (activity == First) return new(activity, 1, activatedAt, 0, long.MaxValue);
        if (!Contains(activity)) throw Reject("未知券充值活动。");
        var current = now.ToOffset(Beijing);
        var date = current.Date;
        var startDate = activity is Weekly or Group ? date.AddDays(-(((int)date.DayOfWeek + 6) % 7)) : date;
        var starts = new DateTimeOffset(startDate, Beijing);
        var ends = starts.AddDays(activity is Weekly or Group ? 7 : 1);
        var purchasesEnd = activity == Group ? ends.AddDays(-1) : ends;
        return new(activity, DayKey(starts), Math.Max(starts.ToUnixTimeMilliseconds(), activatedAt), ends.ToUnixTimeMilliseconds(), purchasesEnd.ToUnixTimeMilliseconds());
    }

    internal static GetHomeActivityDetailResponse Project(Period period, ulong owner, DateTimeOffset now,
        IReadOnlyList<Spend> signedDebits, IReadOnlyList<Claim> signedClaims)
    {
        var at = now.ToUnixTimeMilliseconds();
        var activityDebits = Debits(period, at, signedDebits);
        var mine = activityDebits.Where(row => row.Owner == owner).ToArray();
        var claims = ForOwner(period, owner, signedClaims);
        if (period.Activity == Group)
        {
            var detail = new RechargeGroupDetail { ActivityId = Group, WindowId = period.Id,
                StartsAtMs = ToWire(period.Starts), EndsAtMs = ToWire(period.Ends), ServerTimeMs = ToWire(at) };
            foreach (var rule in GroupRules)
            {
                var (has, count, qualifies) = GroupEligibility(rule, mine, activityDebits);
                var claimed = claims.Any(row => row.Tier == rule.Id);
                var row = new RechargeGroupTierRow
                {
                    TierId = rule.Id, ListIndex = rule.List, ThresholdFen = checked(rule.Price * 100),
                    HasRecharged = has, ChargeCount = count, RequiredCount = rule.Required, Icon = rule.Icon, Color = rule.Color,
                    RewardState = claimed ? 3u : qualifies ? 2u : !has && at < period.PurchaseEnds ? 0u : 1u
                };
                row.Rewards.Add(rule.Rewards.Select(Reward));
                detail.Tiers.Add(row);
            }
            return new() { RechargeGroup = detail };
        }

        var total = Total(mine);
        var result = new RechargeActivityDetail
        {
            ActivityId = period.Activity, WindowId = period.Id,
            Mode = period.Activity == Single ? RechargeActivityMode.Single : RechargeActivityMode.Cumulative,
            StartsAtMs = ToWire(period.Starts), EndsAtMs = ToWire(period.Ends),
            ProgressFen = checked(total * 100), BusinessDay = DayKey(now.ToOffset(Beijing)),
            RefreshAtMs = ToWire(period.Ends)
        };
        foreach (var rule in Rules(period.Activity))
        {
            var eligible = period.Activity == Single
                ? checked((uint)mine.Count(row => SingleTier(row.Vouchers) == rule.Id))
                : total >= rule.Price ? 1u : 0u;
            var used = checked((uint)claims.Count(row => row.Tier == rule.Id));
            if (used > eligible) throw new InvalidDataException("Voucher campaign claims exceed original signed debit evidence.");
            var row = new RechargeTierRow
            {
                TierId = rule.Id, ThresholdFen = checked(rule.Price * 100),
                DailyLimit = period.Activity == Single ? eligible : 1u, EligibleCount = eligible,
                ClaimedCount = used, Claimable = eligible > used
            };
            row.Rewards.Add(rule.Rewards.Select(Reward));
            result.Tiers.Add(row);
        }
        return new() { Recharge = result };
    }

    internal static Selected Select(Period period, ulong owner, DateTimeOffset now, uint tier, uint list,
        IReadOnlyList<Spend> signedDebits, IReadOnlyList<Claim> signedClaims)
    {
        var rule = Rules(period.Activity).SingleOrDefault(row => row.Id == tier && row.List == list)
            ?? throw Reject("券充值档位或页签不匹配。");
        var activityDebits = Debits(period, now.ToUnixTimeMilliseconds(), signedDebits);
        var mine = activityDebits.Where(row => row.Owner == owner).ToArray();
        var prior = ForOwner(period, owner, signedClaims).Where(row => row.Tier == tier).ToArray();
        if (period.Activity == Single)
        {
            var used = prior.Select(row => row.SourceSpend).ToHashSet(StringComparer.Ordinal);
            var earliest = mine.FirstOrDefault(debit => SingleTier(debit.Vouchers) == tier && !used.Contains(debit.Key));
            if (earliest is null) throw Reject("没有未领的对应档位实扣记录。");
            return new(rule.Rewards.Select(row => row.Clone()).ToArray(), checked((uint)prior.Length + 1), earliest.Key);
        }
        if (prior.Length != 0) throw Reject("本期此档奖励已经领取。");
        var eligible = period.Activity == Group
            ? GroupEligibility(rule, mine, activityDebits).Qualifies : Total(mine) >= rule.Price;
        if (!eligible) throw Reject("当前实扣券记录尚未满足领奖条件。");
        return new(rule.Rewards.Select(row => row.Clone()).ToArray(), 1, null);
    }

    private static Claim[] ForOwner(Period period, ulong owner, IReadOnlyList<Claim> claims) =>
        claims.Where(row => row.Activity == period.Activity && row.Window == period.Id && row.Owner == owner).ToArray();

    private static Spend[] Debits(Period period, long at, IReadOnlyList<Spend> debits) => debits
        .Where(row => row.AtMs >= period.Starts && row.AtMs <= at && row.AtMs < period.PurchaseEnds).ToArray();

    private static (bool Has, ulong Count, bool Qualifies) GroupEligibility(Rule rule, Spend[] mine, Spend[] debits)
    {
        var has = rule.List == 2 ? mine.Length != 0 : mine.Any(row => row.Vouchers == rule.Price);
        var count = checked((ulong)debits.Where(row => row.Vouchers == rule.Price).Select(row => row.Owner).Distinct().Count());
        return (has, count, has && count >= rule.Required);
    }

    private static Rule[] Rules(ulong activity) => activity switch
    {
        Single => SingleRules, Weekly => WeeklyRules, First => FirstRules, Group => GroupRules, Daily => DailyRules,
        _ => throw Reject("未知券充值活动。")
    };
    private static uint SingleTier(ulong vouchers) => SingleRules.Last(rule => rule.Price <= vouchers).Id;
    private static ulong Total(IEnumerable<Spend> rows) => rows.Aggregate(0UL, (total, row) => checked(total + row.Vouchers));
    private static uint DayKey(DateTimeOffset day) => checked((uint)(day.Year * 10000 + day.Month * 100 + day.Day));
    private static ulong ToWire(long at) => checked((ulong)at);
    private static Rule[] Local(ulong[] prices, ulong[] quantities, uint item) =>
        prices.Select((price, index) => new Rule(checked((uint)index + 1), price, 0, 0, 0, 0, [Item(item, quantities[index])])).ToArray();
    private static ActivityConfiguredReward Reward(ResourceRewardSummary row) =>
        new() { RewardType = row.RewardType, DefinitionId = row.DefinitionId, Quantity = row.Quantity };
    private static ResourceRewardSummary Item(uint id, ulong quantity) => new() { RewardType = 4, DefinitionId = id, Quantity = quantity };
    private static ResourceRewardSummary Diamond(ulong quantity) => new() { RewardType = 95, Quantity = quantity };
    private static CommandRejectedException Reject(string message) => new(ResultCode.ActivityUnavailable, message);
}
