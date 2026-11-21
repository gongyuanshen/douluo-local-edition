using System.Globalization;
using System.Security.Cryptography;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record PremiumRouletteDraw(string SourceSha256, uint WindowId, uint Level, int WeightBound, int Roll, uint Slot,
    ulong TicketsBefore, ulong AwardBalanceBefore, string PlayerName, uint PlayerColor);

public sealed partial class PremiumRouletteService(LocalStore store, TimeProvider clock, string catalogRoot, Func<int, int>? draw = null)
{
    public const string Version = "PR-weekday-ticket-v1";
    public const uint DefinitionId = 16;
    public const ulong ActivityId = 8000000000000016;
    private const string TicketRule = "weekday-ticket";
    private static readonly SignInReward Ticket = new(4, PremiumRouletteCatalog.TicketId, PremiumRouletteCatalog.TicketCost, 0);
    private readonly Lazy<AcquisitionRewards> _rewards = new(() => CreateRewards(catalogRoot));
    private readonly Func<int, int> _draw = draw ?? RandomNumberGenerator.GetInt32;

    public GetHomeActivityDetailResponse GetDetail(ulong accountId, GetHomeActivityDetailRequest request)
    {
        if (request.ActivityId != ActivityId || request.WindowId == 0 || !request.Equals(new GetHomeActivityDetailRequest
            { ActivityId = ActivityId, WindowId = request.WindowId }))
            throw Reject(ResultCode.BadPayload, "豪华转盘详情需要原活动和周窗口。");
        if (IsWeekend(clock.GetUtcNow())) return GetWeekendDetail(accountId, request);
        return store.ReadActivityProjection(data =>
        {
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            var window = RequireOpen(data, request.WindowId, clock.GetUtcNow());
            var pool = PremiumRouletteCatalog.Shared.ForLevel(world.Profile.Baseline.Role.Level);
            var detail = new PremiumRouletteDetail
            {
                ActivityId = ActivityId, WindowId = window.Id, Phase = "weekday", StartsAtMs = Stamp(window.Start),
                EndsAtMs = Stamp(window.End), RefreshAtMs = Stamp(window.End), DailyRechargeRequiredFen = 1,
                TicketCost = Ticket.Configured(), TicketBalance = TicketBalance(world)
            };
            detail.WeekdayPool.Add(pool.Slots.Select(prize => new PremiumRoulettePoolEntry { Slot = prize.Slot, Reward = prize.Reward.Configured() }));
            var records = History(data).Where(row => row.Fact.WindowId == window.Id)
                .OrderByDescending(row => row.At).ThenByDescending(row => row.Key, StringComparer.Ordinal);
            foreach (var record in records)
            {
                var prize = PremiumRouletteCatalog.Shared.ForLevel(record.Fact.Level).Slots[(int)record.Fact.Slot - 1];
                if (record.Owner != accountId && (!prize.Announce || detail.ServerRecords.Count == 50)) continue;
                var projection = new PremiumRouletteRecord { PlayerName = record.Fact.PlayerName, Color = record.Fact.PlayerColor,
                    CreatedAtMs = checked((ulong)record.At), Reward = prize.Reward.Configured() };
                if (record.Owner == accountId) detail.MyRecords.Add(projection);
                if (prize.Announce && detail.ServerRecords.Count < 50) detail.ServerRecords.Add(projection.Clone());
            }
            return new GetHomeActivityDetailResponse { PremiumRoulette = detail };
        });
    }

    public ExecuteActivityActionResponse Execute(ulong accountId, ExecuteActivityActionRequest request)
    {
        if (request.ActivityId == ActivityId && request.ActionKind == ActivityActionKind.DrawPremiumRoulette && request.ActionId is >= 101 and <= 103)
            return ExecuteWeekendDiamond(accountId, request);
        if (request.ActivityId == ActivityId && request.ActionKind == ActivityActionKind.DrawPremiumRoulette && request.ActionId == 100)
            return ExecuteWeekend(accountId, request);
        if (request.ActivityId != ActivityId || request.ActionKind != ActivityActionKind.DrawPremiumRoulette || request.ActionId != 2)
            throw Reject(ResultCode.UnsupportedCommand, "当前豪华转盘仅支持平日奖券抽奖。");
        if (request.OpId.Length != 16 || request.WindowId == 0 || !request.Equals(Request(request.OpId, request.WindowId)))
            throw Reject(ResultCode.BadPayload, "豪华转盘奖券请求的窗口或参数无效。");
        var key = $"{accountId}/{(uint)CommandId.ExecuteActivityAction}/{Convert.ToHexString(request.OpId.Span)}";
        var hash = FormationReceiptPolicy.Hash(request.ToByteArray());
        return store.Commit(data =>
        {
            if (data.PremiumRouletteActivation is null)
                throw Reject(ResultCode.UnsupportedCommand, "豪华转盘奖券规则尚未启用。");
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            var now = clock.GetUtcNow();
            ResourceRecovery.Settle(world, now);
            if (data.Operations.TryGetValue(key, out var saved))
            {
                if (saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "操作编号已用于其他活动参数。");
                if (saved.ReceiptFormat != Version) throw new InvalidDataException("Premium roulette replay has no signed ticket draw receipt.");
                var replay = ExecuteActivityActionResponse.Parser.ParseFrom(saved.Response);
                _rewards.Value.Reconcile(replay.Grant, world);
                replay.Replayed = true;
                RefreshHome(data, world, now);
                account.World = world.ToByteArray();
                return replay;
            }
            var window = RequireOpen(data, request.WindowId, now);
            var committedAt = now.ToUnixTimeMilliseconds();
            if (History(data).Any(row => row.Owner == accountId && row.At > committedAt))
                throw new InvalidDataException("Premium roulette commit clock predates the role's latest signed draw.");
            var tickets = world.Inventory.Baseline.Items.SingleOrDefault(stack => stack.ItemId == Ticket.DefinitionId);
            if (tickets is null || tickets.Quantity < Ticket.Quantity)
                throw Reject(ResultCode.ActivityUnavailable, "豪华转盘奖券不足。");
            var role = world.Profile.Baseline.Role;
            var pool = PremiumRouletteCatalog.Shared.ForLevel(role.Level);
            var roll = _draw(pool.TotalWeight);
            var prize = pool.Select(roll);
            var awardBefore = prize.Reward.RewardType == 4
                ? world.Inventory.Baseline.Items.SingleOrDefault(stack => stack.ItemId == prize.Reward.DefinitionId)?.Quantity ?? 0
                : world.Wallet.Baseline.Currencies.SingleOrDefault(balance => balance.CurrencyId == prize.Reward.CurrencyId)?.Balance ?? 0;
            var protagonist = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Single(hero => hero.HeroInstanceId == 1);
            var color = _rewards.Value.Growth.PartnerBattle.Appearance(protagonist.HeroDefinitionId, protagonist.BreakthroughLevel, protagonist.AscensionLevel).DisplayQuality;
            var fact = new PremiumRouletteDraw(PremiumRouletteCatalog.SourceSha256, window.Id, role.Level, pool.TotalWeight,
                roll, prize.Slot, tickets.Quantity, awardBefore, role.Name, color);
            tickets.Quantity -= Ticket.Quantity;
            if (tickets.Quantity == 0) world.Inventory.Baseline.Items.Remove(tickets);
            var grant = _rewards.Value.Grant(account, world, now, [prize.Reward.Summary()]);
            var response = new ExecuteActivityActionResponse
            {
                OpId = request.OpId, ActivityId = ActivityId, WindowId = request.WindowId, ActionKind = request.ActionKind,
                ActionId = request.ActionId, ActionCount = 1, RuleId = TicketRule, DrawSlot = prize.Slot, Grant = grant
            };
            RefreshHome(data, world, now);
            account.World = world.ToByteArray();
            var operation = new OperationRecord
            {
                RequestSha256 = hash, Response = response.ToByteArray(), CommittedAtMs = committedAt, ReceiptFormat = Version,
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256,
                PremiumRouletteDraw = fact
            };
            data.Operations.Add(key, operation);
            FormationReceiptPolicy.AddCurrent(data, key, operation);
            return response;
        });
    }

    internal static void RefreshHome(SaveData data, EnterWorldResponse world, DateTimeOffset now)
    {
        if (IsWeekend(now)) { RefreshWeekendHome(data, world, now); return; }
        if (data.PremiumRouletteActivation is null)
        {
            if (data.WeekendRouletteActivation is not null)
            {
                var weekendEntry = world.Home.Baseline.Activities.SingleOrDefault(row => row.DefinitionId == DefinitionId);
                if (weekendEntry is not null) world.Home.Baseline.Activities.Remove(weekendEntry);
            }
            return;
        }
        var entries = world.Home.Baseline.Activities;
        var existing = entries.SingleOrDefault(row => row.DefinitionId == DefinitionId);
        if (existing is not null && existing.ActivityId != ActivityId)
            throw new InvalidDataException("Original Home definition16 is owned by another activity.");
        var window = Week(now);
        if (now >= window.End)
        {
            if (existing is not null) entries.Remove(existing);
            return;
        }
        if (existing is null)
        {
            existing = new ActivityEntry { DefinitionId = DefinitionId, ActivityId = ActivityId };
            entries.Add(existing);
        }
        existing.WindowId = window.Id;
        existing.RedDot = TicketBalance(world) >= Ticket.Quantity;
    }

    internal static void ValidateWire(ExecuteActivityActionRequest request, ReadOnlySpan<byte> wire)
    {
        if (request.ActivityId == ActivityId && request.ActionKind == ActivityActionKind.DrawPremiumRoulette && request.ActionId is >= 101 and <= 103 &&
            !wire.SequenceEqual(WeekendDiamondRequest(request.OpId, request.WindowId, request.ActionId - 99).ToByteArray()))
            throw Reject(ResultCode.BadPayload, "周末钻石转盘请求需要原始规范档位参数。");
        if (request.ActivityId == ActivityId && request.ActionKind == ActivityActionKind.DrawPremiumRoulette && request.ActionId == 100 &&
            !wire.SequenceEqual(WeekendRequest(request.OpId, request.WindowId).ToByteArray()))
            throw Reject(ResultCode.BadPayload, "周末免费转盘请求需要原始规范参数。");
        if (request.ActivityId == ActivityId && request.ActionKind == ActivityActionKind.DrawPremiumRoulette && request.ActionId == 2 &&
            !wire.SequenceEqual(Request(request.OpId, request.WindowId).ToByteArray()))
            throw Reject(ResultCode.BadPayload, "豪华转盘奖券请求需要原始规范参数。");
    }

    internal static bool IsReceipt(OperationRecord operation) => operation.ReceiptFormat == Version || operation.PremiumRouletteDraw is not null;

    internal static void ValidateOperation(OperationRecord operation, string key, ushort command)
    {
        if (!IsReceipt(operation)) return;
        if (operation.ReceiptFormat != Version || command != (ushort)CommandId.ExecuteActivityAction ||
            operation.PremiumRouletteDraw is not { Level: >= 1 and <= 180, Slot: >= 1 and <= 8, TicketsBefore: >= 1 } fact ||
            fact.SourceSha256 != PremiumRouletteCatalog.SourceSha256 || string.IsNullOrWhiteSpace(fact.PlayerName) || fact.PlayerColor == 0 ||
            operation.ResourceRuleVersion != BanxiaResourceCatalog.Version || operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
            throw new InvalidDataException("Premium roulette receipt has an invalid protected format, source or draw fact.");
        var committedAt = DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs);
        var window = Week(committedAt);
        var response = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
        var request = Request(response.OpId, window.Id);
        if (committedAt >= window.End || window.Id != fact.WindowId || response.OpId.Length != 16 ||
            !key.EndsWith("/" + Convert.ToHexString(response.OpId.Span), StringComparison.Ordinal) || response.ActivityId != ActivityId ||
            response.WindowId != window.Id || response.ActionKind != ActivityActionKind.DrawPremiumRoulette || response.ActionId != 2 ||
            response.ActionCount != 1 || response.TargetType != 0 || response.RuleId != TicketRule || response.DrawSlot != fact.Slot ||
            response.Replayed || response.Grant is not { Rewards.Count: 1 } ||
            operation.RequestSha256 != FormationReceiptPolicy.Hash(request.ToByteArray()))
            throw new InvalidDataException("Premium roulette receipt does not match the committed weekday window, request or result.");
    }

    public void ValidateSourceReceipts(SaveData data)
    {
        ValidateWeekendSourceReceipts(data);
        ValidateWeekendDiamondSourceReceipts(data);
        if (data.PremiumRouletteActivation is null) return;
        _ = _rewards.Value;
        foreach (var (key, operation) in data.Operations)
        {
            if (operation.PremiumRouletteDraw is not { } fact) continue;
            var pool = PremiumRouletteCatalog.Shared.ForLevel(fact.Level);
            var prize = pool.Select(fact.Roll);
            var response = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
            if (fact.WeightBound != pool.TotalWeight || fact.Slot != prize.Slot || !response.Grant.Rewards.Single().Equals(prize.Reward.Summary()) ||
                response.Grant.ItemStacks.Single(stack => stack.ItemId == Ticket.DefinitionId).Quantity != fact.TicketsBefore - Ticket.Quantity)
                throw new InvalidDataException($"Premium roulette receipt {key} differs from its exact sampled row and one-ticket debit.");
            var after = prize.Reward.RewardType == 4
                ? response.Grant.ItemStacks.Single(stack => stack.ItemId == prize.Reward.DefinitionId).Quantity
                : response.Grant.CurrencyBalances.Single(balance => balance.CurrencyId == prize.Reward.CurrencyId).Balance;
            if (after != checked(fact.AwardBalanceBefore + prize.Reward.Quantity))
                throw new InvalidDataException($"Premium roulette receipt {key} differs from its exact prize balance delta.");
        }
    }

    private static IEnumerable<(string Key, ulong Owner, long At, PremiumRouletteDraw Fact)> History(SaveData data)
    {
        var activation = data.PremiumRouletteActivation!;
        var signed = data.FormationReceiptAudit!.CurrentReceipts;
        for (var index = activation.BeforeAuditCount; index < signed.Length; index++)
        {
            var row = signed[index];
            if (row.Command != (ushort)CommandId.ExecuteActivityAction) continue;
            var operation = data.Operations[row.OperationKey];
            if (operation.PremiumRouletteDraw is { } fact) yield return (row.OperationKey, row.AccountId, operation.CommittedAtMs, fact);
        }
    }

    private static RouletteWeek RequireOpen(SaveData data, uint requested, DateTimeOffset now)
    {
        if (data.PremiumRouletteActivation is not { } activation)
            throw Reject(ResultCode.ActivityUnavailable, "豪华转盘奖券规则尚未启用。");
        if (now.ToUnixTimeMilliseconds() < activation.AtMs)
            throw new InvalidDataException("Premium roulette clock predates explicit activation.");
        var window = Week(now);
        if (now >= window.End) throw Reject(ResultCode.ActivityUnavailable, "平日豪华转盘仅在周一至周五开放。");
        if (window.Id != requested) throw Reject(ResultCode.RequestConflict, "豪华转盘活动周已更新，请重新打开页面。");
        return window;
    }

    private static RouletteWeek Week(DateTimeOffset now)
    {
        var local = now.ToOffset(TimeSpan.FromHours(8));
        var monday = new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, local.Offset)
            .AddDays(-(((int)local.DayOfWeek + 6) % 7));
        var id = checked((uint)(ISOWeek.GetYear(monday.Date) * 100 + ISOWeek.GetWeekOfYear(monday.Date)));
        return new(id, monday, monday.AddDays(5));
    }

    private static ExecuteActivityActionRequest Request(ByteString id, uint window) => new()
    {
        OpId = id, ActivityId = ActivityId, WindowId = window, ActionKind = ActivityActionKind.DrawPremiumRoulette,
        ActionId = 2, RuleId = TicketRule, Quantity = 1
    };

    private static ulong TicketBalance(EnterWorldResponse world) =>
        world.Inventory.Baseline.Items.SingleOrDefault(stack => stack.ItemId == Ticket.DefinitionId)?.Quantity ?? 0;

    private static ulong Stamp(DateTimeOffset at) => checked((ulong)at.ToUnixTimeMilliseconds());

    private static AcquisitionRewards CreateRewards(string catalogRoot)
    {
        var result = new AcquisitionRewards(catalogRoot);
        result.Validate(PremiumRouletteCatalog.Shared.Pools.Concat(WeekendRouletteCatalog.Shared.Pools).SelectMany(pool => pool.Slots).Select(prize => prize.Reward.Summary()).Append(Ticket.Summary()));
        return result;
    }

    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);

    private readonly record struct RouletteWeek(uint Id, DateTimeOffset Start, DateTimeOffset End);
}
