using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Shop.V1;

namespace LocalEdition.Server;

public sealed record PeakArenaRewardTier(
    uint RankBand,
    uint StartRank,
    uint EndRank,
    string Name,
    (uint RewardType, uint DefinitionId, ulong Quantity)[] Rewards);

public sealed record PeakArenaWindowInfo(
    uint SeasonIndex,
    string SeasonId,
    bool IsActiveWeek,
    uint Phase,
    long CycleMondayMs,
    long PhaseStartsAtMs,
    long PhaseEndsAtMs,
    uint RemainingSeconds);

public sealed class PeakArenaCatalog
{
    public const string Version = "PA-cross-local-v1";
    public const string AuditionSubVersion = "PA-audition-shop-local-v1";
    public const string KnockoutSubVersion = "PA-knockout-local-v1";
    public const string ShopVersion = "PA-shop-local-v1";

    public const uint BattleType = 27u;
    public const uint StageId = 9000004u;
    public const uint OpenLevel = 100u;
    public const uint MaxArenaSignupRank = 10u;
    public const ulong CheerCostDiamonds = 50UL;
    public const uint CheerWinPoints = 1u;
    public const uint CheerLosePoints = 0u;
    public const int BattleRevealSeconds = 5;

    public static readonly string SourceSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        "PA-cross-local-v1|biweekly|phases:0,1..13,16,17,19|toparena_enc:9|dianfengshop:4|cheer=50d,1/0")));

    // Strictly valid ETopArenaState values (14, 15, 18 are NEVER emitted!)
    public static readonly uint[] ActiveWeekPhases =
        [1u, 2u, 3u, 4u, 5u, 6u, 7u, 8u, 9u, 10u, 11u, 12u, 13u, 16u, 17u, 19u];

    public static readonly int[] Seeds64 = BuildBracketSeeds(64);

    // Exact 9 tiers from 半夏/对比分析/lua/app/data/toparena_enc.lua:1-382
    public static readonly IReadOnlyList<PeakArenaRewardTier> RankTiers =
    [
        new(1u,  1u,  1u,  "冠军奖励",   [(4u, 40520u, 115UL), (4u, 40521u, 5UL), (85u, 0u, 6800UL), (4u, 40495u, 3UL),  (4u, 42045u, 1UL)]),
        new(2u,  2u,  2u,  "亚军奖励",   [(4u, 40520u, 110UL), (4u, 40521u, 4UL), (85u, 0u, 6300UL), (4u, 40495u, 2UL),  (4u, 42046u, 1UL)]),
        new(3u,  3u,  3u,  "季军奖励",   [(4u, 40520u, 100UL), (4u, 40521u, 4UL), (85u, 0u, 5800UL), (4u, 40495u, 1UL),  (4u, 42047u, 1UL)]),
        new(4u,  4u,  4u,  "殿军奖励",   [(4u, 40520u, 95UL),  (4u, 40521u, 4UL), (85u, 0u, 5500UL), (4u, 40494u, 8UL),  (4u, 42048u, 1UL)]),
        new(8u,  5u,  8u,  "8强奖励",    [(4u, 40520u, 90UL),  (4u, 40521u, 3UL), (85u, 0u, 5000UL), (4u, 40494u, 5UL),  (4u, 42049u, 1UL)]),
        new(16u, 9u,  16u, "16强奖励",   [(4u, 40520u, 85UL),  (4u, 40521u, 3UL), (85u, 0u, 4800UL), (4u, 40494u, 3UL),  (4u, 42050u, 1UL)]),
        new(32u, 17u, 32u, "32强奖励",   [(4u, 40520u, 80UL),  (4u, 40521u, 3UL), (85u, 0u, 4500UL), (4u, 40493u, 15UL)]),
        new(64u, 33u, 64u, "64强奖励",   [(4u, 40520u, 75UL),  (4u, 40521u, 3UL), (85u, 0u, 4300UL), (4u, 40493u, 10UL)]),
        new(0u,  65u, 9999u, "参与奖励", [(4u, 40520u, 30UL),  (85u, 0u, 1500UL), (4u, 40493u, 3UL)])
    ];

    public static readonly uint[] OfferIds = [1017001u, 1017002u, 1017003u, 1017004u];

    public IReadOnlyList<NormalShopOffer> ShopOffers { get; }

    public PeakArenaCatalog(string catalogRoot)
    {
        var cold = ShopCatalog.Parser.ParseFrom(new BanxiaResourceCatalog(catalogRoot).ReadCatalog("ShopCatalog.bytes"));
        ShopOffers = VerifyAndBuildShopOffers(cold);
    }

    public static bool IsShopOffer(uint offerId) => OfferIds.Contains(offerId);

    public static PeakArenaRewardTier TierForBand(uint rankBand) =>
        RankTiers.Single(t => t.RankBand == rankBand);

    public static IEnumerable<ArenaRankReward> BuildProtocolRankRewards() =>
        RankTiers.Select(t =>
        {
            var row = new ArenaRankReward
            {
                StartRank = t.StartRank,
                EndRank = t.RankBand == 0u ? 0u : t.EndRank,
                Name = t.Name
            };
            row.Rewards.Add(t.Rewards.Select(r => new ArenaReward
            {
                RewardType = r.RewardType,
                DefinitionId = r.DefinitionId,
                Quantity = r.Quantity
            }));
            return row;
        });

    // Biweekly 14-day schedule anchored on Monday 00:00:00 UTC+8 of activation week
    public static PeakArenaWindowInfo ResolveWindow(long anchorActivatedAtMs, DateTimeOffset now, int finalBattleCount = 2)
    {
        var anchorMonday = MondayUtc8(DateTimeOffset.FromUnixTimeMilliseconds(anchorActivatedAtMs));
        var nowLocal = now.ToOffset(TimeSpan.FromHours(8));
        long anchorMs = anchorMonday.ToUnixTimeMilliseconds();
        long nowMs = nowLocal.ToUnixTimeMilliseconds();
        const long WeekMs = 7L * 86_400_000L;
        const long BiweekMs = 14L * 86_400_000L;

        long elapsed = Math.Max(0L, nowMs - anchorMs);
        long cycleIndex0 = elapsed / BiweekMs;
        uint seasonIndex = checked((uint)(cycleIndex0 + 1));
        string seasonId = seasonIndex.ToString(CultureInfo.InvariantCulture);
        long cycleStartMs = anchorMs + cycleIndex0 * BiweekMs;
        long offsetInBiweek = elapsed - cycleIndex0 * BiweekMs;

        if (offsetInBiweek >= WeekMs)
        {
            // Off-week: Phase = 0 (eNone)
            long offStart = cycleStartMs + WeekMs;
            long offEnd = cycleStartMs + BiweekMs;
            uint rem = (uint)Math.Max(1L, (offEnd - nowMs + 999L) / 1000L);
            return new PeakArenaWindowInfo(seasonIndex, seasonId, false, 0u, cycleStartMs, offStart, offEnd, rem);
        }

        // Active-week offsets from Monday 00:00 UTC+8
        var slots = ActiveWeekSlots(cycleStartMs, finalBattleCount);
        foreach (var s in slots)
        {
            if (nowMs >= s.StartsAtMs && nowMs < s.EndsAtMs)
            {
                uint rem = (uint)Math.Max(1L, (s.EndsAtMs - nowMs + 999L) / 1000L);
                return new PeakArenaWindowInfo(seasonIndex, seasonId, true, s.Phase, cycleStartMs, s.StartsAtMs, s.EndsAtMs, rem);
            }
        }
        var last = slots[^1];
        return new PeakArenaWindowInfo(seasonIndex, seasonId, true, last.Phase, cycleStartMs, last.StartsAtMs, last.EndsAtMs, 1u);
    }

    public static (uint Phase, string Name, long StartsAtMs, long EndsAtMs)[] ActiveWeekSlots(long mondayMs, int finalBattleCount = 2)
    {
        const long H = 3_600_000L;
        const long D = 24L * H;
        long finalStartMs = mondayMs + 6 * D + 14 * H;
        long finalEndMs = FinalsRevealEndMs(mondayMs, finalBattleCount);
        return
        [
            (1u,  "报名准备",     mondayMs + 0 * H,          mondayMs + 2 * H),
            (2u,  "报名阶段",     mondayMs + 2 * H,          mondayMs + 14 * H),
            (3u,  "海选阶段",     mondayMs + 14 * H,         mondayMs + D),
            (4u,  "64强准备助威", mondayMs + D,              mondayMs + D + 14 * H),
            (5u,  "64强比赛",     mondayMs + D + 14 * H,     mondayMs + 2 * D),
            (6u,  "32强准备助威", mondayMs + 2 * D,          mondayMs + 2 * D + 14 * H),
            (7u,  "32强比赛",     mondayMs + 2 * D + 14 * H, mondayMs + 3 * D),
            (8u,  "16强准备助威", mondayMs + 3 * D,          mondayMs + 3 * D + 14 * H),
            (9u,  "16强比赛",     mondayMs + 3 * D + 14 * H, mondayMs + 4 * D),
            (10u, "8强准备助威",  mondayMs + 4 * D,          mondayMs + 4 * D + 14 * H),
            (11u, "8强比赛",      mondayMs + 4 * D + 14 * H, mondayMs + 5 * D),
            (12u, "4强准备助威",  mondayMs + 5 * D,          mondayMs + 5 * D + 14 * H),
            (13u, "4强比赛",      mondayMs + 5 * D + 14 * H, mondayMs + 6 * D),
            (16u, "决赛准备助威", mondayMs + 6 * D,          mondayMs + 6 * D + 14 * H),
            (17u, "决赛与季军赛", finalStartMs, finalEndMs),
            (19u, "冠军展示结算", finalEndMs, mondayMs + 7 * D)
        ];
    }

    internal static long FinalsRevealEndMs(long mondayMs, int finalBattleCount) =>
        mondayMs + 6L * 86_400_000L + 14L * 3_600_000L + finalBattleCount * BattleRevealSeconds * 1000L;

    public static DateTimeOffset MondayUtc8(DateTimeOffset time)
    {
        var local = time.ToOffset(TimeSpan.FromHours(8));
        var midnight = new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, TimeSpan.FromHours(8));
        return midnight.AddDays(-(((int)local.DayOfWeek + 6) % 7));
    }

    private static NormalShopOffer[] VerifyAndBuildShopOffers(ShopCatalog cold)
    {
        // Exact verification against frozen ShopCatalog.bytes === dianfengshop.lua:1-98
        (uint Id, uint Sort, uint ItemId, uint Daily, (uint Type, uint Def, ulong Qty)[] Costs)[] expected =
        [
            (1017001u, 1u, 40520u, 0u,  [(85u, 0u, 40UL)]),
            (1017002u, 2u, 40521u, 10u, [(85u, 0u, 400UL), (4u, 40049u, 10UL)]),
            (1017003u, 3u, 40014u, 0u,  [(85u, 0u, 80UL)]),
            (1017004u, 4u, 40367u, 5u,  [(85u, 0u, 100UL), (4u, 40049u, 5UL)])
        ];

        var list = new List<NormalShopOffer>(expected.Length);
        foreach (var exp in expected)
        {
            var src = cold.Offers.Single(x => x.OfferId == exp.Id);
            if (src.OriginalShopType != 17 || src.ShopKey != "peak-arena" || src.SortWeight != exp.Sort ||
                src.Reward.RewardType != 4 || src.Reward.DefinitionId != exp.ItemId || src.Reward.Quantity != 1 ||
                src.DailyLimit != exp.Daily || src.TotalLimit != 0 || src.MinimumPlayerLevel != 0 ||
                src.Costs.Count != exp.Costs.Length)
                throw new InvalidDataException($"ShopCatalog.bytes offer {exp.Id} differs from dianfengshop.lua.");
            for (int i = 0; i < exp.Costs.Length; i++)
            {
                if (src.Costs[i].RewardType != exp.Costs[i].Type ||
                    src.Costs[i].DefinitionId != exp.Costs[i].Def ||
                    src.Costs[i].Quantity != exp.Costs[i].Qty)
                    throw new InvalidDataException($"ShopCatalog.bytes offer {exp.Id} cost[{i}] differs from dianfengshop.lua.");
            }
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

    private static int[] BuildBracketSeeds(int size)
    {
        int[] seeds = [1, 2];
        int current = 2;
        while (current < size)
        {
            current *= 2;
            var next = new int[current];
            for (int i = 0; i < seeds.Length; i++)
            {
                next[2 * i] = seeds[i];
                next[2 * i + 1] = current + 1 - seeds[i];
            }
            seeds = next;
        }
        return seeds;
    }
}
