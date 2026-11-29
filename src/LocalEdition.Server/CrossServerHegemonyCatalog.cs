using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Shop.V1;

namespace LocalEdition.Server;

public sealed record HegemonyWindowInfo(
    uint CycleIndex,
    string CycleId,
    int CycleWeek, // 1..4
    string WeekKey, // e.g. "C1-W1"
    string Phase, // "qualifier_prepare", "qualifier_battle", "qualifier_settlement", "arena_prepare", "arena_battle", "arena_settlement"
    string PhaseName,
    long WeekMondayMs,
    long PhaseStartsAtMs,
    long PhaseEndsAtMs,
    int RemainingSeconds,
    string CountdownMessage);

public sealed record HegemonyRankRewardTier(
    uint StartRank,
    uint EndRank,
    uint BoxItemId,
    uint TitleGiftItemId); // 0 if no title

public sealed class CrossServerHegemonyCatalog
{
    public const string Version = "CS-hegemony-4w-local-v1";
    public const string ShopVersion = "CS-hegemony-shop-local-v1";
    public const string FeatureName = "cross-server";

    public const uint OpenLevel = 60u;
    public const uint QualifierBattleType = 13u;
    public const uint QualifierStageId = 9000005u;
    public const uint ArenaBattleType = 16u;
    public const uint ArenaStageId = 9000006u;

    public const uint QualifierDailyFreeChallenges = 15u;
    public const uint QualifierDailyFreeRefreshes = 10u;
    public const ulong QualifierRefreshDiamondCost = 10UL;
    public const uint ArenaFreeChallenges = 10u;
    public const ulong ArenaChallengeFixedPoints = 200UL;

    public static readonly string SourceSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        "CS-hegemony-4w-local-v1|4weeks|Tue10:00-Fri22:00|Sat10:00-22:00|free=15/10,refresh=10d|arena=+200|dual-qual=25camp+50arena")));

    public static readonly string[] CampNames = ["善良", "邪恶", "兽族", "中立"];

    // Exact Banxia viptimes.lua VIP 0..20 arrays (Fix #6)
    public static readonly uint[] QualifierVipBuyLimits =
        [3, 5, 7, 9, 12, 15, 18, 21, 24, 27, 30, 33, 35, 35, 35, 35, 40, 40, 40, 45, 50];

    public static readonly uint[] ArenaVipBuyLimits =
        [3, 5, 7, 9, 12, 15, 18, 21, 24, 27, 30, 33, 35, 37, 39, 41, 43, 45, 50, 50, 50];

    // Exact Banxia kfbuyprice.lua 1..50 diamond prices (Wallet 3, Fix #6)
    public static readonly ulong[] BuyPrices =
    [
        10, 20, 20, 30, 30,
        50, 50, 50, 50, 50,
        80, 80, 80, 80, 80,
        100, 100, 100, 100, 100,
        120, 120, 120, 120, 120,
        150, 150, 150, 150, 150,
        180, 180, 180, 180, 180,
        200, 200, 200, 200, 200,
        230, 230, 230, 230, 230,
        260, 260, 260, 260, 260
    ];

    // Exact Banxia jifenwinenc.lua 9 daily win milestones -> Currency 65 (Fix #7)
    public static readonly (int Wins, ulong Points65)[] DailyWinMilestones =
    [
        (3,  150UL),
        (5,  200UL),
        (10, 300UL),
        (15, 450UL),
        (20, 600UL),
        (25, 800UL),
        (30, 1000UL),
        (40, 1200UL),
        (50, 1500UL)
    ];

    // Exact Banxia kfjfsortenc.lua 7 tiers (Top 100 per camp; >100 unrewarded, Fix #8)
    public static readonly HegemonyRankRewardTier[] QualifierRankTiers =
    [
        new(1u,  1u,   40154u, 42004u),
        new(2u,  2u,   40155u, 42005u),
        new(3u,  3u,   40156u, 42006u),
        new(4u,  10u,  40157u, 42007u),
        new(11u, 25u,  40158u, 42008u),
        new(26u, 50u,  40159u, 42009u),
        new(51u, 100u, 40160u, 42010u)
    ];

    // Exact Banxia kfarenasortenc.lua 10 tiers (Rank 1..3000, Fix #8)
    public static readonly HegemonyRankRewardTier[] ArenaRankTiers =
    [
        new(1u,    1u,    40220u, 42015u),
        new(2u,    2u,    40221u, 42016u),
        new(3u,    3u,    40222u, 42017u),
        new(4u,    10u,   40223u, 42018u),
        new(11u,   25u,   40224u, 42019u),
        new(26u,   50u,   40225u, 42020u),
        new(51u,   100u,  40226u, 42021u),
        new(101u,  300u,  40227u, 0u),
        new(301u,  1000u, 40228u, 0u),
        new(1001u, 3000u, 40229u, 0u)
    ];

    // 5 remaining offers in kfshop.lua === ShopCatalog.bytes (1007003 & 1007004 already registered)
    public static readonly uint[] NewOfferIds = [1007001u, 1007002u, 1007005u, 1007006u, 1007007u];

    public IReadOnlyList<NormalShopOffer> ShopOffers { get; }

    public CrossServerHegemonyCatalog(string catalogRoot)
    {
        var cold = ShopCatalog.Parser.ParseFrom(new BanxiaResourceCatalog(catalogRoot).ReadCatalog("ShopCatalog.bytes"));
        ShopOffers = VerifyAndBuildShopOffers(cold);
    }

    public static bool IsShopOffer(uint offerId) => NewOfferIds.Contains(offerId);

    public static string CampName(int campId) =>
        campId is >= 1 and <= 4 ? CampNames[campId - 1] : string.Empty;

    public static uint QualifierBuyLimit(uint vipLevel) =>
        QualifierVipBuyLimits[Math.Min(vipLevel, 20u)];

    public static uint ArenaBuyLimit(uint vipLevel) =>
        ArenaVipBuyLimits[Math.Min(vipLevel, 20u)];

    public static ulong SumPurchaseCost(uint alreadyBought, uint count)
    {
        ulong sum = 0UL;
        for (uint i = 0; i < count; i++)
        {
            int idx = (int)Math.Min(alreadyBought + i, (uint)(BuyPrices.Length - 1));
            sum = checked(sum + BuyPrices[idx]);
        }
        return sum;
    }

    public static ulong NextPurchaseCost(uint alreadyBought) =>
        BuyPrices[Math.Min((int)alreadyBought, BuyPrices.Length - 1)];

    // Exact Banxia JiFenSaiUI.lua:458-489 7-piecewise quadratic polynomial (Fix #7)
    public static uint CalcZhengbadianRaw(ulong targetCombatPower)
    {
        double zdl = targetCombatPower;
        double w = Math.Floor(zdl / 10000.0);
        double zbd;
        if (zdl < 21_000_000.0)
            zbd = 2e-5 * w * w + 0.075 * w + 106.0;
        else if (zdl < 41_000_000.0)
            zbd = 2e-7 * w * w + 0.0486 * w + 251.0;
        else if (zdl < 100_000_000.0)
            zbd = 1e-7 * w * w + 0.0186 * w + 375.0;
        else if (zdl < 500_000_000.0)
            zbd = -0.7e-7 * w * w + 0.007 * w + 510.0;
        else if (zdl < 2_000_000_000.0)
            zbd = -0.02e-7 * w * w + 0.0008 * w + 650.0;
        else if (zdl < 10_000_000_000.0)
            zbd = -0.001e-7 * w * w + 0.0002 * w + 800.0;
        else if (zdl < 100_000_000_000.0)
            zbd = -0.001e-8 * w * w + 0.0002 * w + 700.0;
        else
            zbd = Math.Floor(zdl / 200_000_000.0) + 1200.0;

        return checked((uint)Math.Max(1.0, Math.Floor(zbd)));
    }

    public static HegemonyRankRewardTier? MatchQualifierTier(uint rank) =>
        QualifierRankTiers.FirstOrDefault(t => rank >= t.StartRank && rank <= t.EndRank);

    public static HegemonyRankRewardTier? MatchArenaTier(uint rank) =>
        ArenaRankTiers.FirstOrDefault(t => rank >= t.StartRank && rank <= t.EndRank);

    // Exact 4-week (28-day) schedule per help.lua:668 (Fix #5 & Fix #6)
    public static HegemonyWindowInfo ResolveWindow(long anchorActivatedAtMs, DateTimeOffset now)
    {
        var anchorMonday = PeakArenaCatalog.MondayUtc8(DateTimeOffset.FromUnixTimeMilliseconds(anchorActivatedAtMs));
        var nowLocal = now.ToOffset(TimeSpan.FromHours(8));
        long anchorMs = anchorMonday.ToUnixTimeMilliseconds();
        long nowMs = nowLocal.ToUnixTimeMilliseconds();

        const long H = 3_600_000L;
        const long D = 24L * H;
        const long WeekMs = 7L * D;
        const long CycleMs = 28L * D;

        long elapsed = Math.Max(0L, nowMs - anchorMs);
        long cycleIdx0 = elapsed / CycleMs;
        uint cycleIndex = checked((uint)(cycleIdx0 + 1));
        string cycleId = $"C{cycleIndex}";
        long cycleStartMs = anchorMs + cycleIdx0 * CycleMs;
        long inCycle = elapsed - cycleIdx0 * CycleMs;
        int weekIdx0 = (int)(inCycle / WeekMs); // 0..3
        int cycleWeek = weekIdx0 + 1; // 1..4
        string weekKey = $"{cycleId}-W{cycleWeek}";
        long weekMondayMs = cycleStartMs + weekIdx0 * WeekMs;

        long tue10 = weekMondayMs + 1 * D + 10 * H;
        long fri22 = weekMondayMs + 4 * D + 22 * H;
        long sat10 = weekMondayMs + 5 * D + 10 * H;
        long sat22 = weekMondayMs + 5 * D + 22 * H;
        long nextMon00 = weekMondayMs + 7 * D;

        string phase;
        string phaseName;
        long pStart;
        long pEnd;
        string labelPrefix;

        if (nowMs < tue10)
        {
            phase = "qualifier_prepare";
            phaseName = "大陆预选赛准备阶段";
            pStart = weekMondayMs;
            pEnd = tue10;
            labelPrefix = "距离预选赛开始：";
        }
        else if (nowMs < fri22)
        {
            phase = "qualifier_battle";
            phaseName = "大陆预选赛比赛阶段";
            pStart = tue10;
            pEnd = fri22;
            labelPrefix = "距离预选赛结束：";
        }
        else if (cycleWeek < 4)
        {
            phase = "qualifier_settlement";
            phaseName = "大陆预选赛结算阶段";
            pStart = fri22;
            pEnd = nextMon00;
            labelPrefix = "距离下轮开启：";
        }
        else if (nowMs < sat10)
        {
            phase = "arena_prepare";
            phaseName = "神界争霸赛准备阶段";
            pStart = fri22;
            pEnd = sat10;
            labelPrefix = "距离争霸赛开始：";
        }
        else if (nowMs < sat22)
        {
            phase = "arena_battle";
            phaseName = "神界争霸赛比赛阶段";
            pStart = sat10;
            pEnd = sat22;
            labelPrefix = "距离争霸赛结束：";
        }
        else
        {
            phase = "arena_settlement";
            phaseName = "神界争霸赛结算阶段";
            pStart = sat22;
            pEnd = nextMon00;
            labelPrefix = "领奖剩余时间：";
        }

        int remSec = (int)Math.Max(1L, (pEnd - nowMs + 999L) / 1000L);
        return new HegemonyWindowInfo(
            cycleIndex,
            cycleId,
            cycleWeek,
            weekKey,
            phase,
            phaseName,
            weekMondayMs,
            pStart,
            pEnd,
            remSec,
            labelPrefix + FormatDuration(remSec));
    }

    public static string DayKeyUtc8(DateTimeOffset now) =>
        now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string FormatDuration(int totalSeconds)
    {
        int d = totalSeconds / 86400;
        int h = (totalSeconds % 86400) / 3600;
        int m = (totalSeconds % 3600) / 60;
        int s = totalSeconds % 60;
        return d > 0
            ? $"{d}天{h:D2}:{m:D2}:{s:D2}"
            : $"{h:D2}:{m:D2}:{s:D2}";
    }

    private static NormalShopOffer[] VerifyAndBuildShopOffers(ShopCatalog cold)
    {
        // Exact verification against ShopCatalog.bytes === kfshop.lua (Fix #2)
        (uint Id, uint Sort, uint ItemId, ulong Qty, ulong Cost65, uint Daily)[] expected =
        [
            (1007001u, 1u, 40049u, 1UL,  500UL,  0u),
            (1007002u, 2u, 40048u, 1UL,  500UL,  0u),
            (1007005u, 5u, 42011u, 1UL,  500UL,  1u),
            (1007006u, 6u, 42012u, 1UL,  2000UL, 1u),
            (1007007u, 7u, 40063u, 10UL, 500UL,  10u)
        ];

        var list = new List<NormalShopOffer>(expected.Length);
        foreach (var exp in expected)
        {
            var src = cold.Offers.Single(x => x.OfferId == exp.Id);
            if (src.OriginalShopType != 7 || src.ShopKey != "domination-store" || src.SortWeight != exp.Sort ||
                src.Reward.RewardType != 4 || src.Reward.DefinitionId != exp.ItemId || src.Reward.Quantity != exp.Qty ||
                src.DailyLimit != exp.Daily || src.TotalLimit != 0 || src.MinimumPlayerLevel != 0 ||
                src.Costs.Count != 1 || src.Costs[0].RewardType != 65 || src.Costs[0].DefinitionId != 0 || src.Costs[0].Quantity != exp.Cost65)
                throw new InvalidDataException($"ShopCatalog.bytes offer {exp.Id} differs from kfshop.lua.");

            var runtime = new ShopRuntimeOffer
            {
                OfferId = src.OfferId,
                Enabled = true,
                Reward = src.Reward.Clone(),
                ShopKey = src.ShopKey,
                OriginalShopType = src.OriginalShopType,
                Tab = src.Tab,
                SortWeight = src.SortWeight,
                MinimumPlayerLevel = 0,
                Condition = src.Condition,
                DailyLimit = src.DailyLimit,
                TotalLimit = src.TotalLimit
            };
            runtime.Costs.Add(src.Costs.Select(c => c.Clone()));
            uint[] vipCaps = exp.Daily == 0 ? [] : Enumerable.Repeat(exp.Daily, 21).ToArray();
            list.Add(new NormalShopOffer(runtime, [], vipCaps, ShopVersion, SourceSha256));
        }
        return list.ToArray();
    }
}
