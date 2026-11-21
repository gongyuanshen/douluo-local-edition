using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record WeekendRouletteDraw(string SourceSha256, uint WindowId, uint DayId, int WeightBound, int Roll,
    uint Slot, ulong AwardBalanceBefore, string PlayerName, uint PlayerColor);

public sealed partial class PremiumRouletteService
{
    public const string WeekendVersion = "WK-free-v1";
    private const string WeekendRule = "weekend-1";

    private GetHomeActivityDetailResponse GetWeekendDetail(ulong accountId, GetHomeActivityDetailRequest request)
    {
        return store.ReadActivityProjection(data =>
        {
            var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, accountId));
            var now = clock.GetUtcNow();
            if (data.WeekendDiamondRouletteActivation is { } paid && now.ToUnixTimeMilliseconds() < paid.AtMs)
                throw new InvalidDataException("Weekend diamond detail clock predates its explicit activation.");
            var window = RequireWeekendOpen(data, request.WindowId, now);
            var catalog = WeekendRouletteCatalog.Shared;
            var detail = new PremiumRouletteDetail
            {
                ActivityId = ActivityId, WindowId = window.Id, Phase = "weekend", StartsAtMs = Stamp(window.Start),
                EndsAtMs = Stamp(window.End), RefreshAtMs = Stamp(LocalDay(now).AddDays(1)),
                TicketCost = Ticket.Configured(), TicketBalance = TicketBalance(world)
            };
            detail.WeekdayPool.Add(PremiumRouletteCatalog.Shared.ForLevel(world.Profile.Baseline.Role.Level).Slots
                .Select(prize => new PremiumRoulettePoolEntry { Slot = prize.Slot, Reward = prize.Reward.Configured() }));
            for (var index = 0; index < catalog.Pools.Length; index++)
            {
                var tier = new PremiumRouletteTier
                {
                    Id = index == 0 ? WeekendRule : $"weekend-diamond-{index + 1}", Name = index == 0 ? "每日免费" : $"{WeekendDiamondCost((uint)index + 1)}钻石购买",
                    RechargeThresholdFen = 0,
                    Reached = index == 0 || data.WeekendDiamondRouletteActivation is not null &&
                        world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3).Balance >= WeekendDiamondCost((uint)index + 1),
                    Drawn = index == 0 ? WeekendHistory(data).Any(row => row.Owner == accountId && row.Fact.DayId == DayId(now)) :
                        WeekendDiamondHistory(data).Any(row => row.Owner == accountId && row.Fact.DayId == DayId(now) && row.Fact.TierId == (uint)index + 1)
                };
                tier.Pool.Add(catalog.Pools[index].Slots.Select(prize => new PremiumRoulettePoolEntry { Slot = prize.Slot, Reward = prize.Reward.Configured() }));
                detail.WeekendTiers.Add(tier);
            }
            var records = WeekendHistory(data).Where(row => row.Fact.WindowId == window.Id)
                .Select(row => (row.Key, row.Owner, row.At, row.Fact.PlayerName, row.Fact.PlayerColor,
                    Prize: catalog.Pools[0].Slots[(int)row.Fact.Slot - 1]));
            records = records.Concat(WeekendDiamondHistory(data).Where(row => row.Fact.WindowId == window.Id)
                .Select(row => (row.Key, row.Owner, row.At, row.Fact.PlayerName, row.Fact.PlayerColor,
                    Prize: catalog.Pools[checked((int)row.Fact.TierId - 1)].Slots[checked((int)row.Fact.Slot - 1)])));
            if (data.PremiumRouletteActivation is not null)
                records = records.Concat(History(data).Where(row => row.Fact.WindowId == window.Id)
                    .Select(row => (row.Key, row.Owner, row.At, row.Fact.PlayerName, row.Fact.PlayerColor,
                        Prize: PremiumRouletteCatalog.Shared.ForLevel(row.Fact.Level).Slots[(int)row.Fact.Slot - 1])));
            foreach (var row in records.OrderByDescending(row => row.At).ThenByDescending(row => row.Key, StringComparer.Ordinal))
            {
                if (row.Owner != accountId && (!row.Prize.Announce || detail.ServerRecords.Count == 50)) continue;
                var projected = new PremiumRouletteRecord { PlayerName = row.PlayerName, Color = row.PlayerColor,
                    CreatedAtMs = checked((ulong)row.At), Reward = row.Prize.Reward.Configured() };
                if (row.Owner == accountId) detail.MyRecords.Add(projected);
                if (row.Prize.Announce && detail.ServerRecords.Count < 50) detail.ServerRecords.Add(projected.Clone());
            }
            return new GetHomeActivityDetailResponse { PremiumRoulette = detail };
        });
    }

    private ExecuteActivityActionResponse ExecuteWeekend(ulong accountId, ExecuteActivityActionRequest request)
    {
        if (request.OpId.Length != 16 || request.WindowId == 0 || !request.Equals(WeekendRequest(request.OpId, request.WindowId)))
            throw Reject(ResultCode.BadPayload, "周末免费转盘请求的窗口或参数无效。");
        var key = $"{accountId}/{(uint)CommandId.ExecuteActivityAction}/{Convert.ToHexString(request.OpId.Span)}";
        var hash = FormationReceiptPolicy.Hash(request.ToByteArray());
        return store.Commit(data =>
        {
            if (data.WeekendRouletteActivation is null)
                throw Reject(ResultCode.ActivityUnavailable, "周末免费转盘规则尚未启用。");
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            var now = clock.GetUtcNow();
            ResourceRecovery.Settle(world, now);
            // A committed operation remains replayable after its day/window closes; it never samples or grants twice.
            if (data.Operations.TryGetValue(key, out var saved))
            {
                if (saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "操作编号已用于其他活动参数。");
                if (saved.ReceiptFormat != WeekendVersion) throw new InvalidDataException("Weekend replay lacks its signed free draw receipt.");
                var replay = ExecuteActivityActionResponse.Parser.ParseFrom(saved.Response);
                _rewards.Value.Reconcile(replay.Grant, world);
                replay.Replayed = true;
                RefreshHome(data, world, now);
                account.World = world.ToByteArray();
                return replay;
            }
            var window = RequireWeekendOpen(data, request.WindowId, now);
            var committedAt = now.ToUnixTimeMilliseconds();
            var history = WeekendHistory(data).Where(row => row.Owner == accountId).ToArray();
            if (history.Any(row => row.At > committedAt)) throw new InvalidDataException("Weekend draw clock predates the latest signed free draw.");
            if (history.Any(row => row.Fact.DayId == DayId(now)))
                throw Reject(ResultCode.ActivityUnavailable, "今日周末免费抽奖已领取。");
            var pool = WeekendRouletteCatalog.Shared.Pools[0];
            var roll = _draw(pool.TotalWeight);
            var prize = pool.Select(roll);
            var before = prize.Reward.RewardType == 4
                ? world.Inventory.Baseline.Items.SingleOrDefault(stack => stack.ItemId == prize.Reward.DefinitionId)?.Quantity ?? 0
                : world.Wallet.Baseline.Currencies.SingleOrDefault(balance => balance.CurrencyId == prize.Reward.CurrencyId)?.Balance ?? 0;
            var role = world.Profile.Baseline.Role;
            var protagonist = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Single(hero => hero.HeroInstanceId == 1);
            var color = _rewards.Value.Growth.PartnerBattle.Appearance(protagonist.HeroDefinitionId, protagonist.BreakthroughLevel, protagonist.AscensionLevel).DisplayQuality;
            var fact = new WeekendRouletteDraw(WeekendRouletteCatalog.SourceSha256, window.Id, DayId(now), pool.TotalWeight,
                roll, prize.Slot, before, role.Name, color);
            var response = new ExecuteActivityActionResponse
            {
                OpId = request.OpId, ActivityId = ActivityId, WindowId = window.Id, ActionKind = request.ActionKind,
                ActionId = 100, ActionCount = 1, RuleId = WeekendRule, DrawSlot = prize.Slot,
                Grant = _rewards.Value.Grant(account, world, now, [prize.Reward.Summary()])
            };
            var operation = new OperationRecord
            {
                RequestSha256 = hash, Response = response.ToByteArray(), CommittedAtMs = committedAt, ReceiptFormat = WeekendVersion,
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256,
                WeekendRouletteDraw = fact
            };
            data.Operations.Add(key, operation);
            FormationReceiptPolicy.AddCurrent(data, key, operation);
            RefreshHome(data, world, now);
            account.World = world.ToByteArray();
            return response;
        });
    }

    private static void RefreshWeekendHome(SaveData data, EnterWorldResponse world, DateTimeOffset now)
    {
        var entries = world.Home.Baseline.Activities;
        var existing = entries.SingleOrDefault(row => row.DefinitionId == DefinitionId);
        if (existing is not null && existing.ActivityId != ActivityId) throw new InvalidDataException("Original Home definition16 is owned by another activity.");
        if (data.WeekendRouletteActivation is null)
        {
            if (existing is not null) entries.Remove(existing);
            return;
        }
        if (existing is null) { existing = new ActivityEntry { DefinitionId = DefinitionId, ActivityId = ActivityId }; entries.Add(existing); }
        existing.WindowId = WeekendWindow(now).Id;
        var owner = world.Profile.Baseline.Role.PlayerId;
        existing.RedDot = !WeekendHistory(data).Any(row => row.Owner == owner && row.Fact.DayId == DayId(now)) ||
            data.WeekendDiamondRouletteActivation is not null && Enumerable.Range(2, 3).Any(tier =>
                world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3).Balance >= WeekendDiamondCost((uint)tier) &&
                !WeekendDiamondHistory(data).Any(row => row.Owner == owner && row.Fact.DayId == DayId(now) && row.Fact.TierId == (uint)tier));
        var next = Stamp(LocalDay(now).AddDays(1));
        if (world.Home.Baseline.NextBoundaryMs <= Stamp(now) || world.Home.Baseline.NextBoundaryMs > next) world.Home.Baseline.NextBoundaryMs = next;
    }

    internal static bool IsWeekendReceipt(OperationRecord operation) => operation.ReceiptFormat == WeekendVersion || operation.WeekendRouletteDraw is not null;

    internal static void ValidateWeekendOperation(OperationRecord operation, string key, ushort command)
    {
        if (!IsWeekendReceipt(operation)) return;
        if (operation.ReceiptFormat != WeekendVersion || command != (ushort)CommandId.ExecuteActivityAction ||
            operation.WeekendRouletteDraw is not { Slot: >= 1 and <= 8 } fact || fact.SourceSha256 != WeekendRouletteCatalog.SourceSha256 ||
            string.IsNullOrWhiteSpace(fact.PlayerName) || fact.PlayerColor == 0 || operation.ResourceRuleVersion != BanxiaResourceCatalog.Version ||
            operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
            throw new InvalidDataException("Weekend roulette receipt has an invalid format, source or free draw fact.");
        var at = DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs);
        var window = WeekendWindow(at);
        var response = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
        if (!IsWeekend(at) || fact.DayId != DayId(at) || fact.WindowId != window.Id || response.OpId.Length != 16 ||
            !key.EndsWith("/" + Convert.ToHexString(response.OpId.Span), StringComparison.Ordinal) || response.ActivityId != ActivityId ||
            response.WindowId != window.Id || response.ActionKind != ActivityActionKind.DrawPremiumRoulette || response.ActionId != 100 ||
            response.ActionCount != 1 || response.TargetType != 0 || response.RuleId != WeekendRule || response.DrawSlot != fact.Slot ||
            response.Replayed || response.Grant is not { Rewards.Count: 1 } ||
            operation.RequestSha256 != FormationReceiptPolicy.Hash(WeekendRequest(response.OpId, window.Id).ToByteArray()))
            throw new InvalidDataException("Weekend roulette receipt differs from its canonical free request or UTC+8 day.");
    }

    private void ValidateWeekendSourceReceipts(SaveData data)
    {
        if (data.WeekendRouletteActivation is null) return;
        _ = _rewards.Value;
        var pool = WeekendRouletteCatalog.Shared.Pools[0];
        foreach (var (key, operation) in data.Operations)
        {
            if (operation.WeekendRouletteDraw is not { } fact) continue;
            var prize = pool.Select(fact.Roll);
            var response = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
            if (fact.WeightBound != pool.TotalWeight || fact.Slot != prize.Slot || !response.Grant.Rewards.Single().Equals(prize.Reward.Summary()))
                throw new InvalidDataException($"Weekend roulette receipt {key} differs from its exact sampled source slot.");
            var after = prize.Reward.RewardType == 4
                ? response.Grant.ItemStacks.Single(stack => stack.ItemId == prize.Reward.DefinitionId).Quantity
                : response.Grant.CurrencyBalances.Single(balance => balance.CurrencyId == prize.Reward.CurrencyId).Balance;
            if (after != checked(fact.AwardBalanceBefore + prize.Reward.Quantity))
                throw new InvalidDataException($"Weekend roulette receipt {key} differs from its exact free prize balance delta.");
        }
    }

    private static IEnumerable<(string Key, ulong Owner, long At, WeekendRouletteDraw Fact)> WeekendHistory(SaveData data)
    {
        var activation = data.WeekendRouletteActivation!;
        var signed = data.FormationReceiptAudit!.CurrentReceipts;
        for (var index = activation.BeforeAuditCount; index < signed.Length; index++)
        {
            var row = signed[index];
            if (row.Command != (ushort)CommandId.ExecuteActivityAction) continue;
            var operation = data.Operations[row.OperationKey];
            if (operation.WeekendRouletteDraw is { } fact) yield return (row.OperationKey, row.AccountId, operation.CommittedAtMs, fact);
        }
    }

    private static RouletteWeek RequireWeekendOpen(SaveData data, uint requested, DateTimeOffset now)
    {
        if (data.WeekendRouletteActivation is not { } activation) throw Reject(ResultCode.ActivityUnavailable, "周末免费转盘规则尚未启用。");
        if (now.ToUnixTimeMilliseconds() < activation.AtMs) throw new InvalidDataException("Weekend roulette clock predates explicit activation.");
        if (!IsWeekend(now)) throw Reject(ResultCode.ActivityUnavailable, "周末免费转盘仅在周六和周日开放。");
        var window = WeekendWindow(now);
        if (requested != window.Id) throw Reject(ResultCode.RequestConflict, "周末转盘活动周已更新，请重新打开页面。");
        return window;
    }

    private static ExecuteActivityActionRequest WeekendRequest(ByteString id, uint window) => new()
    {
        OpId = id, ActivityId = ActivityId, WindowId = window, ActionKind = ActivityActionKind.DrawPremiumRoulette,
        ActionId = 100, RuleId = WeekendRule, Quantity = 1
    };
    private static bool IsWeekend(DateTimeOffset now) => now.ToOffset(TimeSpan.FromHours(8)).DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
    private static DateTimeOffset LocalDay(DateTimeOffset now) { var local = now.ToOffset(TimeSpan.FromHours(8)); return new(local.Year, local.Month, local.Day, 0, 0, 0, local.Offset); }
    private static uint DayId(DateTimeOffset now) { var local = LocalDay(now); return checked((uint)(local.Year * 10000 + local.Month * 100 + local.Day)); }
    private static RouletteWeek WeekendWindow(DateTimeOffset now) { var week = Week(now); return new(week.Id, week.End, week.End.AddDays(2)); }
}
