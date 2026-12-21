using System.Globalization;
using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.AncientRuins.V1;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.DragonLegend.V1;
using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.Mine.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.SoulBone.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

internal sealed record WanFaQuickEntryView(
    int FunctionId,
    int Status,
    int UiId,
    string Caption,
    string IconKey,
    bool HasReward,
    bool WorldBoss);

public static class WanFaQuickEntriesService
{
    public const string Feature = "wanfa-quick-entries-v1";
    public const string ViewName = "state";
    private static readonly int[] BottomRedPointIds = [8, 10, 14, 20, 21, 43];

    public static GetFeatureViewResponse GetView(
        WorldService worlds,
        DungeonService dungeon,
        TimeProvider clock,
        uint zoneId,
        ulong accountId,
        GetFeatureViewRequest request,
        ReadOnlySpan<byte> wire)
    {
        var canonical = new GetFeatureViewRequest { Feature = Feature, View = ViewName };
        if (!request.Equals(canonical) || !wire.SequenceEqual(canonical.ToByteArray()))
            throw new CommandRejectedException(ResultCode.BadPayload, "征战快捷栏查询只接受 wanfa-quick-entries-v1/state 规范请求。");

        var data = worlds.ReadSaveForWanFa();
        var account = WorldService.RequireAccount(data, accountId);
        var world = WorldService.ReadSavedWorld(account);
        var now = clock.GetUtcNow();
        ResourceRecovery.Settle(world, now);
        var level = world.Profile.Baseline.Role.Level;
        var diamonds = Currency(world, 3u);

        var opened = new List<int>(16);
        var entries = new List<WanFaQuickEntryView>(16);
        var redPoints = new Dictionary<int, bool>(16);

        void AddEntry(int functionId, int status, int uiId, string caption, string iconKey, bool hasReward, bool worldBoss = false)
            => entries.Add(new(functionId, status, uiId, caption, iconKey, hasReward, worldBoss));

        // 1. 斗魂场 (8, lv10)
        if (data.Arena is not null && level >= 10)
        {
            opened.Add(8);
            var hasPrestige = worlds.Arena.HasWanFaPrestigeReward(account, world, now);
            redPoints[8] = hasPrestige;
            if (hasPrestige) AddEntry(8, 1, 130, "斗魂场", "arena", hasReward: true);
        }

        // 2. 夺宝 / 魂骨争夺 (10, lv15)
        if (data.SoulBoneRob is not null && level >= 15)
        {
            opened.Add(10);
            var hasRob = worlds.SoulBoneRob.HasWanFaAction(world);
            redPoints[10] = hasRob;
            if (hasRob) AddEntry(10, 1, 18, "夺宝", "hunguhecheng", hasReward: true);
        }

        // 3 & 5. 神禁之地 (14, lv22) & 秘境寻宝 (20, lv32)
        if (data.Forbidden is not null && account.Forbidden is not null && level >= 22)
        {
            opened.Add(14);
            var (forbiddenActive, forbiddenReward, patrolIdle, patrolClaimable) =
                worlds.Forbidden.ReadWanFaStatus(account, world, now);
            redPoints[14] = forbiddenActive;
            if (forbiddenActive) AddEntry(14, 1, 4210, "神禁奖励", "wushuangchongzhi", hasReward: forbiddenReward);

            if (level >= 32)
            {
                opened.Add(20);
                redPoints[20] = patrolIdle || patrolClaimable;
                if (patrolIdle) AddEntry(20, 1, 113, "秘境寻宝", "xunluo", hasReward: false);
                if (patrolClaimable) AddEntry(20, 2, 113, "寻宝奖励", "xunluo", hasReward: true);
            }
        }

        // 4. 日常副本 (16, lv26 — 保留本地 26 级门槛，不照搬 5.0 引导层 25 级)
        if (data.DailyDungeon is not null && level >= 26)
        {
            opened.Add(16);
            var hasDaily = dungeon.HasWanFaDailyDungeon(accountId, level, now);
            redPoints[16] = hasDaily;
            if (hasDaily) AddEntry(16, 1, 60, "日常副本", "dailydup", hasReward: false);
        }

        // 6. 兽族入侵 (21, lv35)
        if (data.Beasts is not null && level >= 35)
        {
            opened.Add(21);
            var (claimable, canAttack, doubleMerit, halfCost) =
                dungeon.Beasts.ReadWanFaStatus(data, account, world, now);
            redPoints[21] = claimable || canAttack;
            if (claimable) AddEntry(21, 1, 160, "入侵奖励", "ruqingjiangli", hasReward: true);
            if (doubleMerit) AddEntry(21, 2, 160, "双倍功勋", "shuangbeizhangong", hasReward: false);
            if (halfCost) AddEntry(21, 3, 160, "消耗减半", "shuangbeizhangong", hasReward: false);
        }

        // 7. 世界Boss (42, lv65 — 与 WorldBossService.Projection.cs:12 保持一致)
        if (data.WorldBosses is not null && level >= 65)
        {
            opened.Add(42);
            var (canAttackBoss, hasBossReward) =
                dungeon.WorldBosses.ReadWanFaStatus(data, account, now);
            redPoints[42] = canAttackBoss || hasBossReward;
            if (canAttackBoss) AddEntry(42, 1, 160, "世界boss", "boss", hasReward: false, worldBoss: true);
            if (hasBossReward) AddEntry(42, 2, 160, "boss奖励", "boss", hasReward: true, worldBoss: true);
        }

        // 8. 跨服争霸 (43, lv60)
        if (worlds.CrossHegemony is { } hegemony && hegemony.IsActivated() && level >= CrossServerHegemonyCatalog.OpenLevel)
        {
            opened.Add(43);
            var (hegemonyActive, hegemonyReward) = SafeRead(() => hegemony.ReadWanFaStatus(zoneId, accountId, level, now));
            redPoints[43] = hegemonyActive;
            if (hegemonyActive) AddEntry(43, 1, 1900, "跨服争霸", "kafuzezhengba", hasReward: hegemonyReward);
        }

        // 9. 龙神传说 (62, lv65)
        if (dungeon.DragonLegend.IsWanFaOpened(data, level))
        {
            opened.Add(62);
            var (dragonActive, dragonReward) = SafeRead(() => dungeon.DragonLegend.ReadWanFaStatus(data, account, world, now));
            redPoints[62] = dragonActive;
            if (dragonActive) AddEntry(62, 1, 4100, "龙神传说", "icon_longwangchuanshuo", hasReward: dragonReward);
        }

        // 10. 远古遗迹 (77, lv70)
        if (level >= AncientRuinsCatalog.MinimumPlayerLevel)
        {
            opened.Add(77);
            var (ruinsActive, resetOnly, hasBox) = worlds.AncientRuins.ReadWanFaStatus(account, world, now);
            redPoints[77] = ruinsActive;
            if (ruinsActive)
                AddEntry(77, resetOnly ? 2 : 1, 5100, resetOnly ? "战场重置" : "远古遗迹", "icon_tangmenbaoku", hasReward: hasBox);
        }

        // 11. 神秘矿洞 (100, lv45)
        if (data.FormationReceiptAudit?.Mine is not null && account.Mine is not null && level >= 45)
        {
            opened.Add(100);
            var (mineActive, mineStoreReward) = worlds.Mine.ReadWanFaStatus(data, account, world, now);
            redPoints[100] = mineActive;
            if (mineActive) AddEntry(100, 1, 342, "神秘矿洞", "kuaijierukou", hasReward: mineStoreReward);
        }

        // 12. 巅峰斗魂场 (103, lv100)
        if (worlds.PeakArena is { } peakArena && peakArena.IsActivated() && level >= PeakArenaCatalog.OpenLevel)
        {
            opened.Add(103);
            var (peakActive, peakReward) = SafeRead(() => peakArena.ReadWanFaStatus(zoneId, accountId, account, diamonds, now));
            redPoints[103] = peakActive;
            if (peakActive) AddEntry(103, 1, 10800, "巅峰斗魂场", "icon_diandeng", hasReward: peakReward);
        }

        // 13. 共战神界 (106, lv80)
        if (dungeon.GroupDup.IsWanFaOpened(data, level))
        {
            opened.Add(106);
            var (groupActive, groupReward) = SafeRead(() => dungeon.GroupDup.ReadWanFaStatus(data, account, now));
            redPoints[106] = groupActive;
            if (groupActive) AddEntry(106, 1, 10850, "共战神界", "icon_gongzhan", hasReward: groupReward);
        }

        // 14. 神王之路 (109, lv30)
        if (worlds.Arena.IsGodKingOpened(data, level))
        {
            opened.Add(109);
            var (godKingActive, godKingReward) = worlds.Arena.ReadGodKingWanFaStatus(data, account, now);
            redPoints[109] = godKingActive;
            if (godKingActive) AddEntry(109, 1, 2800, "神王之路", "ui_fenzheng_shenwang", hasReward: godKingReward);
        }

        // 15. 领域争夺 (110, lv50)
        if (dungeon.FieldFight.IsWanFaOpened(data, level))
        {
            opened.Add(110);
            var (fieldActive, fieldReward) = dungeon.FieldFight.ReadWanFaStatus(data, account, now);
            redPoints[110] = fieldActive;
            if (fieldActive) AddEntry(110, 1, 3201, "领域争夺", "icon_lingyuzhengduo", hasReward: fieldReward);
        }

        // 16. 奇境探险 (114, lv60)
        if (data.WonderlandCheckpoints is not null && level >= 60)
        {
            opened.Add(114);
            var (wonderlandActive, wonderlandReward) = dungeon.WonderlandCheckpoints.ReadWanFaStatus(data, account, world, now);
            redPoints[114] = wonderlandActive;
            if (wonderlandActive) AddEntry(114, 1, 3900, "奇境探险", "ui_explore_icon", hasReward: wonderlandReward);
        }

        var bottomRedPoint = BottomRedPointIds.Any(id => redPoints.TryGetValue(id, out var v) && v);

        var payload = new
        {
            feature = Feature,
            server_time_ms = now.ToUnixTimeMilliseconds(),
            player_level = level,
            opened_function_ids = opened,
            entries = entries.Select(e => new
            {
                function_id = e.FunctionId,
                status = e.Status,
                ui_id = e.UiId,
                caption = e.Caption,
                icon_key = e.IconKey,
                has_reward = e.HasReward,
                world_boss = e.WorldBoss
            }),
            feature_red_points = redPoints.ToDictionary(kv => kv.Key.ToString(CultureInfo.InvariantCulture), kv => kv.Value),
            bottom_red_point = bottomRedPoint
        };

        return new GetFeatureViewResponse
        {
            ProjectionJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(payload))
        };
    }

    private static (bool Active, bool Reward) SafeRead(Func<(bool Active, bool Reward)> reader)
    {
        try
        {
            return reader();
        }
        catch (CommandRejectedException)
        {
            return (false, false);
        }
    }

    internal static ulong Currency(EnterWorldResponse world, uint currencyId) =>
        world.Wallet.Baseline.Currencies.SingleOrDefault(c => c.CurrencyId == currencyId)?.Balance ?? 0;

    internal static ulong ItemCount(EnterWorldResponse world, uint itemId) =>
        world.Inventory.Baseline.Items.SingleOrDefault(i => i.ItemId == itemId)?.Quantity ?? 0;

    internal static bool CanAfford(EnterWorldResponse world, IEnumerable<ResourceRewardSummary> costs)
    {
        foreach (var cost in costs)
        {
            if (cost.Quantity == 0) continue;
            if (cost.RewardType == 4)
            {
                if (ItemCount(world, cost.DefinitionId) < cost.Quantity) return false;
            }
            else
            {
                var currencyId = cost.RewardType switch { 51 or 95 => 3u, 52 => 2u, _ => cost.RewardType };
                if (Currency(world, currencyId) < cost.Quantity) return false;
            }
        }
        return true;
    }
}

public sealed partial class WorldService
{
    internal SaveData ReadSaveForWanFa() => store.ReadBusiness();
}

public sealed partial class DungeonService
{
    internal bool HasWanFaDailyDungeon(ulong accountId, uint playerLevel, DateTimeOffset now)
    {
        if (playerLevel < 26) return false;
        var view = DailyDungeons.View(accountId);
        var local = now.ToOffset(TimeSpan.FromHours(8));
        var today = checked((uint)(local.Year * 10000 + local.Month * 100 + local.Day));
        uint weekday = local.DayOfWeek == DayOfWeek.Sunday ? 7u : (uint)local.DayOfWeek;
        var chapter = view.StageProgress.SelectMany(b => b.BaselineChunk.Chapters)
            .FirstOrDefault(c => c.ChapterId == DailyDungeonCatalog.ChapterId);

        foreach (var group in view.RewardPreviews.Where(r => r.DailyGroupId != 0).GroupBy(r => r.DailyGroupId))
        {
            var eligible = group.FirstOrDefault(r => r.DailyLevelLimit <= playerLevel && r.DailyOpenWeekDays.Contains(weekday));
            if (eligible is null) continue;
            var stageIds = group.Select(r => r.StageId).ToHashSet();
            ulong used = chapter is not null && chapter.AttemptBusinessDay == today
                ? chapter.Checkpoints.Where(c => stageIds.Contains(c.StageId)).Aggregate(0uL, (sum, c) => sum + c.UsedCount)
                : 0uL;
            if (used < eligible.DailyChallengeLimit) return true;
        }
        return false;
    }
}

public sealed partial class ArenaService
{
    internal bool HasWanFaPrestigeReward(AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        if (account.Arena is null) return false;
        var level = world.Profile.Baseline.Role.Level;
        var highest = account.Arena.HighestRank;
        var shopClone = world.Shop.Baseline.Clone();
        RecruitService.Settle(shopClone, now);
        foreach (var product in _catalog.Products.Values)
        {
            if (product.Tab != 2) continue;
            if (level < product.MinimumPlayerLevel) continue;
            if (product.Condition != 0 && (highest == 0 || highest > product.Condition)) continue;
            var counter = shopClone.Purchases.SingleOrDefault(p => p.OfferId == product.OfferId);
            if (product.DailyLimit != 0 && (counter?.Purchased ?? 0) >= product.DailyLimit) continue;
            if (product.TotalLimit != 0 && (counter?.TotalPurchased ?? 0) >= product.TotalLimit) continue;
            var affordable = product.Costs.All(cost =>
                (cost.RewardType == 4 ? WanFaQuickEntriesService.ItemCount(world, cost.DefinitionId) : WanFaQuickEntriesService.Currency(world, cost.RewardType)) >= cost.Quantity);
            if (affordable) return true;
        }
        return false;
    }

    internal bool IsGodKingOpened(SaveData data, uint playerLevel) =>
        data.GodKing is not null && playerLevel >= GodKingRules.OpenLevel;

    internal (bool Active, bool Reward) ReadGodKingWanFaStatus(SaveData data, AccountRecord account, DateTimeOffset now)
    {
        if (data.GodKing is not { } state) return (false, false);
        var unclaimed = state.Seasons.Values.SelectMany(x => x.DailyAwards)
            .Any(x => x.AccountId == account.AccountId && !x.Claimed);
        var season = CurrentGodSeason(state, now);
        var participant = season?.Participants.GetValueOrDefault(account.AccountId);
        var quota = participant?.Quotas.GetValueOrDefault(GodDay(now));
        var matchCount = checked(GodKingRules.DailyFreeMatches - (quota?.FreeUsed ?? 0) + (quota?.Bought ?? 0) - (quota?.BoughtUsed ?? 0));
        var matchOpen = GodMatchesOpen(now);
        return (unclaimed || (matchOpen && matchCount > 0), unclaimed);
    }
}

public sealed partial class SoulBoneRobService
{
    internal bool HasWanFaAction(EnterWorldResponse world)
    {
        foreach (var rule in _catalog.SoulBones.ComposeRules.Values)
        {
            if (rule.FragmentItemIds.Count > 0 && rule.FragmentItemIds.All(id => WanFaQuickEntriesService.ItemCount(world, id) >= 1))
                return true;
        }
        var block = Block(world);
        if (block.Achievements.Count == 0) return false;
        var states = block.Achievements.ToDictionary(row => row.AchievementDefinitionId);
        foreach (var def in _catalog.Achievements.Values)
        {
            if (!states.TryGetValue(def.DefinitionId, out var current) || current.Claimed || current.Progress < def.RequiredProgress)
                continue;
            var previous = _catalog.Achievements.Values.SingleOrDefault(row => row.NextDefinitionId == def.DefinitionId);
            if (previous is null || (states.TryGetValue(previous.DefinitionId, out var prevState) && prevState.Claimed))
                return true;
        }
        return false;
    }
}

public sealed partial class ForbiddenService
{
    internal (bool ForbiddenActive, bool ForbiddenReward, bool PatrolIdle, bool PatrolClaimable) ReadWanFaStatus(
        AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        var progress = account.Forbidden!;
        var today = Day(now);
        var vip = world.Profile.Baseline.VipLevel;
        uint freeRemaining = !progress.Opened || world.ForbiddenLand.Baseline.BusinessDay != today
            ? ForbiddenCatalog.U(catalog.Table("viptimes")[vip], "sjzd")
            : world.ForbiddenLand.Baseline.FreeAttemptsRemaining;
        bool hasPendingBoxes = progress.PendingBoxes.Count > 0;
        bool forbiddenActive = freeRemaining > 0 || hasPendingBoxes;

        bool patrolIdle = false;
        bool patrolClaimable = false;
        if (world.Profile.Baseline.Role.Level >= 32)
        {
            if (!progress.Opened)
            {
                patrolIdle = true;
            }
            else
            {
                var nowMs = now.ToUnixTimeMilliseconds();
                var jobsByLand = progress.PatrolLands.ToDictionary(l => l.LandId, l => l.Job);
                foreach (var land in world.ForbiddenLand.Baseline.PatrolLands)
                {
                    if (!land.Opened) continue;
                    jobsByLand.TryGetValue(land.LandId, out var job);
                    if (job is null && land.PartnerInstanceId == 0)
                        patrolIdle = true;
                    if (job is not null && job.StartedAtMs != 0 && job.ReadyAtMs != 0 && job.ReadyAtMs <= nowMs)
                        patrolClaimable = true;
                }
            }
        }
        return (forbiddenActive, hasPendingBoxes || freeRemaining > 0, patrolIdle, patrolClaimable);
    }
}

public sealed partial class BeastService
{
    internal (bool Claimable, bool CanAttack, bool DoubleMeritActive, bool HalfCostActive) ReadWanFaStatus(
        SaveData data, AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        if (data.Beasts is not { } state || world.Profile.Baseline.Role.Level < 35)
            return (false, false, false, false);
        var dayKey = Day(now);
        var today = state.Days.GetValueOrDefault(dayKey);
        var participant = today?.Participants.GetValueOrDefault(account.AccountId);
        var rewardLevel = participant?.FrozenPlayerLevel ?? world.Profile.Baseline.Role.Level;
        var tier = _catalog.MeritTier(rewardLevel);
        var merit = participant?.Merit ?? 0;
        var claimed = account.BeastDay is { } beastDay && beastDay.BusinessDay == dayKey
            ? beastDay.ClaimedMeritIds
            : null;
        var claimable = participant is not null && _catalog.MeritRewards.Any(rule =>
            rule.Conditions[tier] > 0 &&
            merit >= rule.Conditions[tier] &&
            (claimed is null || !claimed.Contains(rule.DefinitionId)));

        var nowMs = now.ToUnixTimeMilliseconds();
        var tokens = WanFaQuickEntriesService.Currency(world, 9u);
        var canAttack = tokens >= 1 && state.Invasions.Values
            .Where(inv => inv.ExpiresAtMs > nowMs)
            .GroupBy(inv => inv.OwnerAccountId)
            .Select(g => g.MaxBy(inv => inv.InvasionId)!)
            .Any(inv => (inv.OwnerAccountId == account.AccountId || inv.Shared) &&
                        inv.CurrentHp.Aggregate(0uL, (sum, hp) => checked(sum + hp)) > 0);
        return (claimable, canAttack, canAttack && DoubleMerit(now), canAttack && HalfCost(now));
    }
}

public sealed partial class WorldBossService
{
    internal (bool CanAttack, bool HasReward) ReadWanFaStatus(SaveData data, AccountRecord account, DateTimeOffset now)
    {
        if (data.WorldBosses is not { } state) return (false, false);
        var period = CurrentPeriod(state, now, false);
        if (period is null) return (false, false);
        var at = now.ToUnixTimeMilliseconds();
        var active = at >= period.OpensAtMs && at < period.ClosesAtMs;
        var participant = period.Participants.GetValueOrDefault(account.AccountId);
        var remaining = !active ? 0 : Math.Max(0, (long)MaximumAttempts(period, participant ?? new(), now) - (participant?.Attacks ?? 0));
        var canAttack = active && remaining > 0 && period.CurrentHp.Length > 0 && period.CurrentHp[0] > 0 && period.RespawnsAtMs <= at;
        var hasHonorReward = !period.Settled && participant is { Attacks: > 0 } &&
            Catalog.HonorRewards.Any(x => participant.Honor >= x.Condition && !participant.HonorClaims.Contains(x.DefinitionId));
        var hasKillReward = !period.Settled && participant is { Attacks: > 0 } &&
            Catalog.KillRewards.Any(x => period.KillCount >= x.Condition && !participant.KillClaims.Contains(x.DefinitionId));
        return (canAttack, hasHonorReward || hasKillReward);
    }
}

public sealed partial class AncientRuinsService
{
    internal (bool Active, bool ResetOnly, bool HasBox) ReadWanFaStatus(AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        var state = account.AncientRuins;
        var today = Day(now);
        if (state is null || state.BusinessDay != today)
            return (true, false, false);
        var projected = Project(state, world);
        var diamonds = WanFaQuickEntriesService.Currency(world, 3u);
        bool hasBattle = projected.BattleRemaining > 0 && projected.Targets.Any(t => t.Status == 1);
        bool hasBox = projected.Boxes.Any(b => b.Claimable && !b.Claimed && diamonds >= b.DiamondPrice);
        bool hasFreeReset = projected.FreeResetUsed < projected.FreeResetLimit;
        bool hasPaidReset = projected.PaidResetCount < projected.ResetLimit && diamonds >= projected.PaidResetCost;
        if (hasBattle || hasBox) return (true, false, hasBox);
        if (hasFreeReset || hasPaidReset) return (true, true, false);
        return (false, false, false);
    }
}

public sealed partial class MineService
{
    internal (bool Active, bool StoreReward) ReadWanFaStatus(SaveData data, AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        if (data.FormationReceiptAudit?.Mine is null || account.Mine is null) return (false, false);
        var projected = Copy(account.Mine);
        var worldClone = world.Clone();
        var timing = MineTitleTiming.CaptureInTransaction(data, account, projected.Meters.Values.Min(x => x.SettledAtMs), now.ToUnixTimeMilliseconds());
        if (MineStorage.Calendar(now).Week != projected.WeekId)
            ResetWeek(projected, now, timing);
        else
            Settle(projected, now, timing);
        var commit = new MineCommandCommit { Mode = MineMode.Normal };
        Project(commit, projected, worldClone, timing);
        var normal = commit.NormalState;
        bool mapAction = HasNormalMapAction(normal);
        return (mapAction || commit.NormalStoreRedPoint, commit.NormalStoreRedPoint);
    }

    private static bool HasNormalMapAction(DLHH.Protocol.Mine.V1.MineState? state)
    {
        if (state is null) return false;
        if (!state.Initialized) return state.DigRemaining != 0;
        foreach (var block in state.Blocks)
        {
            if (block.Opened || HasAdjacentMonster(state, block.Position)) continue;
            if (!block.Revealed)
            {
                if (state.DigRemaining != 0) return true;
            }
            else if (block.Type == MineBlockType.Formation)
            {
                if (state.AttackRemaining != 0) return true;
            }
            else if (block.Type is MineBlockType.SilverBox or MineBlockType.GoldBox or MineBlockType.Entry or MineBlockType.HighEntry)
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasAdjacentMonster(DLHH.Protocol.Mine.V1.MineState state, uint position)
    {
        int x = (int)(position - 1) % 6;
        int y = (int)(position - 1) / 6;
        return state.Blocks.Any(row =>
            row.Position != position && row.Revealed && !row.Opened &&
            row.Type == MineBlockType.Formation &&
            Math.Abs(x - (int)(row.Position - 1) % 6) <= 1 &&
            Math.Abs(y - (int)(row.Position - 1) / 6) <= 1);
    }
}

public sealed partial class CrossServerHegemonyService
{
    internal (bool Active, bool Reward) ReadWanFaStatus(uint callerZoneId, ulong callerRoleAccountId, uint playerLevel, DateTimeOffset now)
    {
        return _host.ProjectCross(cross =>
        {
            if (cross.CrossHegemonyActivation is null || cross.CrossHegemony is null)
                return (false, false);
            var window = CrossServerHegemonyCatalog.ResolveWindow(cross.CrossHegemonyActivation.ActivatedAtMs, now);
            ulong callerCrossId = CrossRoleKey.ForHomeRole(callerZoneId, callerRoleAccountId);
            string dayKey = CrossServerHegemonyCatalog.DayKeyUtc8(now);
            var weekRec = cross.CrossHegemony.Weeks.GetValueOrDefault(window.WeekKey);
            var arenaRec = cross.CrossHegemony.CycleArenas.GetValueOrDefault(window.CycleIndex);
            var qp = weekRec?.Participants.GetValueOrDefault(callerCrossId);
            var quota = qp?.DailyQuotas.GetValueOrDefault(dayKey);
            var finalist = arenaRec?.Finalists.GetValueOrDefault(callerCrossId);

            int qualRemaining = (int)Math.Max(0, (long)CrossServerHegemonyCatalog.QualifierDailyFreeChallenges + (quota?.BoughtChallenges ?? 0u) - (quota?.ChallengesUsed ?? 0u));
            int arenaRemaining = finalist is null
                ? 0
                : (int)Math.Max(0, (long)CrossServerHegemonyCatalog.ArenaFreeChallenges + finalist.BoughtChallenges - finalist.ChallengesUsed);

            uint todayWins = quota?.Wins ?? 0u;
            bool anyWinRewardClaimable = CrossServerHegemonyCatalog.DailyWinMilestones.Any(m =>
                !(quota?.ClaimedWinThresholds.Contains(m.Wins) ?? false) && todayWins >= (uint)m.Wins);

            bool anyServerRewardClaimable = false;
            if (window.Phase == "arena_settlement" && (arenaRec?.SaturdaySettled ?? false) && playerLevel >= CrossServerHegemonyCatalog.OpenLevel)
            {
                int count = Math.Min(10, arenaRec.LadderOrder.Count);
                for (int r = 1; r <= count; r++)
                {
                    var rFin = arenaRec.Finalists[arenaRec.LadderOrder[r - 1]];
                    bool claimed = arenaRec.ClaimedServerRewards.Contains($"{callerCrossId}:{r}");
                    if (!claimed && rFin.ZoneId == callerZoneId)
                    {
                        anyServerRewardClaimable = true;
                        break;
                    }
                }
            }

            bool q = anyWinRewardClaimable || (window.Phase == "qualifier_battle" && qp is not null && qualRemaining > 0);
            bool a = anyServerRewardClaimable || (window.Phase == "arena_battle" && finalist is not null && arenaRemaining > 0);
            return (q || a || anyServerRewardClaimable, anyWinRewardClaimable || anyServerRewardClaimable);
        });
    }
}

public sealed partial class PeakArenaService
{
    internal (bool Active, bool Reward) ReadWanFaStatus(uint callerZoneId, ulong callerRoleAccountId, AccountRecord account, ulong diamonds, DateTimeOffset now)
    {
        return _host.ProjectCross(cross =>
        {
            if (cross.PeakArenaActivation is null || cross.PeakArena is null)
                return (false, false);
            var window = ResolveWindow(cross, now);
            var season = window.IsActiveWeek
                ? cross.PeakArena.Seasons.GetValueOrDefault(window.SeasonIndex)
                : cross.PeakArena.Seasons.Values.OrderByDescending(s => s.SeasonIndex).FirstOrDefault();
            ulong callerCrossId = CrossRoleKey.ForHomeRole(callerZoneId, callerRoleAccountId);

            if (season is not null && ComputeRewardState(season, window, callerCrossId) == 1)
                return (true, true);

            if (window.Phase == 2)
            {
                bool registered = season?.Registrants.ContainsKey(callerCrossId) ?? false;
                uint rank = account.Arena?.Rank ?? 0u;
                return (!registered && rank != 0 && rank <= PeakArenaCatalog.MaxArenaSignupRank, false);
            }

            if (window.Phase is not (4 or 6 or 8 or 10 or 12 or 16) ||
                diamonds < PeakArenaCatalog.CheerCostDiamonds ||
                season is null)
                return (false, false);

            long nowMs = now.ToUnixTimeMilliseconds();
            uint revealCount = ComputeBattleRevealCount(season, window, nowMs);
            var myCheered = new HashSet<string>(StringComparer.Ordinal);
            foreach (var cheer in season.Cheers)
            {
                if (cheer.CheererCrossId == callerCrossId)
                    myCheered.Add(cheer.MatchId);
            }

            foreach (var m in season.Matches)
            {
                if (m.CheerPhase != window.Phase) continue;
                if (m.PlayerOneCrossId == 0 || m.PlayerTwoCrossId == 0) continue;
                if (m.WinnerCrossId != 0 || IsMatchRevealed(m, window, revealCount)) continue;
                if (window.Phase == m.BattlePhase) continue;
                if (string.IsNullOrEmpty(m.MatchId) || myCheered.Contains(m.MatchId)) continue;
                return (true, false);
            }
            return (false, false);
        });
    }
}

public sealed partial class DragonLegendService
{
    internal bool IsWanFaOpened(SaveData data, uint playerLevel) =>
        playerLevel >= MinimumLevel && data.DragonLegend is not null;

    internal (bool Active, bool Reward) ReadWanFaStatus(SaveData data, AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        if (data.DragonLegend is not { } state) return (false, false);
        if (TryCrossService() is { } cross)
            return cross.ReadWanFaStatus(_zoneId, data, account, world, now);

        var at = now.ToUnixTimeMilliseconds();
        var id = account.AccountId;
        var player = state.Players.GetValueOrDefault(id);
        bool storeReward = data.DragonLegendShopActivation is not null &&
            ShopRewardAvailable(player, world.Profile.Baseline.Role.Level, WeeklyHonor(player, now), BusinessDay(now), Points(world));
        bool pendingResult = PendingResult(state, id) is not null;
        bool muted = data.DragonLegendTeamP2bActivation is not null && player?.InvitationsMuted == true;
        bool hasInvite = !muted && state.Invites.Any(pair =>
            pair.Value.Target == id && !Expired(pair.Value, at) &&
            state.Teams.TryGetValue(pair.Value.TeamId, out var invTeam) &&
            invTeam.Members.Count < TeamSize && invTeam.Queue is null &&
            (pair.Value.Broadcast
                ? data.DragonLegendTeamP2bActivation is not null && !IsBlocked(data.FriendEnergy?.Blocks, pair.Value.Inviter, id)
                : CanInvite(data, pair.Value.Inviter, id)));
        uint attempts = Remaining(player, now);
        bool active = storeReward || pendingResult || hasInvite || attempts > 0;
        return (active, storeReward || pendingResult);
    }
}

public sealed partial class CrossDragonLegendService
{
    internal (bool Active, bool Reward) ReadWanFaStatus(uint callerZoneId, SaveData callerData, AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        if (callerData.DragonLegend is not { } homeState) return (false, false);
        return _registry.CrossStore.ReadProjection(cross =>
        {
            if (cross.DragonLegend is not { } state) return (false, false);
            var id = account.AccountId;
            var at = now.ToUnixTimeMilliseconds();
            var ranked = state.Players.GetValueOrDefault(id);
            var homePlayer = HomePlayer(callerData, id);
            bool storeReward = callerData.DragonLegendShopActivation is not null &&
                ShopRewardAvailable(homePlayer, world.Profile.Baseline.Role.Level, WeeklyHonor(ranked, now), DragonLegendService.BusinessDayStatic(now), Points(world));
            bool pendingResult = PendingResultProjection(state, homeState, id) is not null;
            bool hasInvite = VisibleInvitations(state, callerData, callerZoneId, id, at).Length != 0;
            uint attempts = Remaining(homePlayer, now);
            bool active = storeReward || pendingResult || hasInvite || attempts > 0;
            return (active, storeReward || pendingResult);
        });
    }
}

public sealed partial class GroupDupService
{
    internal bool IsWanFaOpened(SaveData data, uint playerLevel) =>
        playerLevel >= MinimumLevel && data.GroupDup is not null;

    internal (bool Active, bool Reward) ReadWanFaStatus(SaveData data, AccountRecord account, DateTimeOffset now)
    {
        if (data.GroupDup is not { } localState) return (false, false);
        var id = account.AccountId;
        var times = Times(localState.Players.GetValueOrDefault(id), Day(now));
        bool hasInvite = TryCrossService() is { } cross
            ? cross.HasWanFaInvites(id, now)
            : AvailableInvites(localState, id, now).Any();
        return (times > 0 || hasInvite, times > 0);
    }
}

public sealed partial class CrossGroupDupService
{
    internal bool HasWanFaInvites(ulong id, DateTimeOffset now) =>
        registry.CrossStore.ReadProjection(cross =>
            cross.GroupDup is { } state && AvailableInvites(state, id, now).Any());
}

public sealed partial class FieldFightService
{
    internal bool IsWanFaOpened(SaveData data, uint playerLevel) =>
        playerLevel >= 50 && data.FieldFight is not null;

    internal (bool Active, bool HasPendingReward) ReadWanFaStatus(SaveData data, AccountRecord account, DateTimeOffset now)
    {
        bool pendingReward = account.ClaimCenter?.Entries.Any(e =>
            !e.Claimed && e.SourceOperationKey.Split('/') is [_, var ns, _] && ClaimCenterService.IsFieldFightNamespace(ns)) == true;
        var at = now.ToUnixTimeMilliseconds();
        if (Closed(at)) return (pendingReward, pendingReward);

        if (TryCrossService() is { } && _zoneRegistry is { } reg)
        {
            var crossAction = reg.CrossStore.ReadProjection(cross =>
            {
                if (cross.FieldFight is not { } cs) return (bool?)null;
                var zone = reg.RequireZone(_zoneId);
                if (!cs.SwitchedZones.TryGetValue(zone.Entry.ZoneId, out var switchedAt) || at < switchedAt)
                    return null;
                var zId = zone.Entry.ZoneId;
                if (cs.Slots.Any(s => s.OwnerId != 0 && s.OwnerZoneId == zId && s.OwnerLocalAccountId == account.AccountId &&
                    Math.Min(s.EndsAtMs, TuesdayAfter(s.StartedAtMs)) > at))
                    return false;
                var day = CrossFieldFightService.Day(at);
                uint localUsed = data.FieldFight?.DailyUses.SingleOrDefault(u => u.Owner == account.AccountId && u.Day == day)?.Used ?? 0;
                uint crossUsed = data.Operations.Values
                    .Where(op => op.CrossFieldFightTransaction is { } tx && tx.OwnerCrossId == account.AccountId && CrossFieldFightService.Day(op.CommittedAtMs) == day)
                    .Select(op => op.CrossFieldFightTransaction!.AfterDailyUsed)
                    .DefaultIfEmpty(0u)
                    .Max();
                if (Math.Max(localUsed, crossUsed) >= 3) return false;
                return cs.Slots.Any(s => s.OwnerId == 0 || Math.Min(s.EndsAtMs, TuesdayAfter(s.StartedAtMs)) <= at || s.ProtectUntilMs <= at);
            });
            if (crossAction.HasValue) return (pendingReward || crossAction.Value, pendingReward);
        }

        if (data.FieldFight is not { } state) return (pendingReward, pendingReward);
        if (state.Slots.Any(row => row.OwnerId == account.AccountId && Terminal(row) > at))
            return (pendingReward, pendingReward);
        if (Remaining(state, account.AccountId, at) == 0)
            return (pendingReward, pendingReward);
        bool canOccupy = state.Slots.Any(row => row.OwnerId == 0 || Terminal(row) <= at || row.ProtectUntilMs <= at);
        return (pendingReward || canOccupy, pendingReward);
    }
}

public sealed partial class WonderlandCheckpointService
{
    internal (bool Active, bool HasReward) ReadWanFaStatus(SaveData data, AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        if (data.WonderlandCheckpoints is not { } state || world.Profile.Baseline.Role.Level < 60)
            return (false, false);
        var role = state.Roles.SingleOrDefault(r => r.AccountId == account.AccountId);
        if (role is null) return (false, false);

        var rules = ExplorationRules.Value;
        var at = now.ToUnixTimeMilliseconds();
        var progress = ExpandedProgress(role.Exploration, at);
        var altar = progress.Altar is null ? null : MatureAltar(progress.Altar, at);
        bool altarClaimable = altar is not null && altar.UnitLevels.Length > 0;

        bool chestClaimable = false;
        bool expeditionFinished = false;
        bool canDepart = false;
        var freeExperts = ExpertCapacity(progress) - ReservedExpandedExperts(progress, at, state.Gathering, account.AccountId);
        uint[] thresholds = [2u, 4u, 8u, 10u];
        foreach (var region in progress.Regions)
        {
            if (!RegionUnlocked(progress, region.RegionId)) continue;
            var cp = RegionalProgress(role, region.RegionId);
            if (thresholds.Any(t => cp.Completed >= t && !cp.ClaimedBoxes.Contains(t)))
                chestClaimable = true;
            if (region.Job is { } job)
            {
                if (at >= job.EndsAtMs) expeditionFinished = true;
            }
            else if (RegionalCleared(role, region.RegionId))
            {
                var raw = rules.Explore[region.RegionId];
                var requiredExperts = WonderlandExplorationCatalog.U(raw, "Explorer");
                var departCosts = WonderlandExplorationCatalog.Rewards(raw, "Consume");
                if (freeExperts >= requiredExperts && WanFaQuickEntriesService.CanAfford(world, departCosts))
                    canDepart = true;
            }
        }

        bool canUpgradeCamp = progress.CampLevel < 6 &&
            WanFaQuickEntriesService.CanAfford(world, WonderlandExplorationCatalog.Rewards(rules.Camp[progress.CampLevel + 1], "Consume"));

        bool hasReward = altarClaimable || chestClaimable || expeditionFinished;
        return (hasReward || canDepart || canUpgradeCamp, hasReward);
    }
}
