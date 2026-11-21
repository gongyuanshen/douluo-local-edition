using System.Text;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record WeekendDiamondRouletteDraw(string SourceSha256, uint WindowId, uint DayId, uint TierId,
    ulong DiamondCost, ulong DiamondsBefore, int WeightBound, int Roll, uint Slot, ulong AwardBalanceBefore,
    string PlayerName, uint PlayerColor);

public sealed partial class PremiumRouletteService
{
    public const string WeekendDiamondVersion = "WD-local-v1";
    // Local paid prices are not Banxia's cumulative cash thresholds. Bind both origins explicitly.
    public const string WeekendDiamondRules = "WD-local-v1\nUTC+8;Saturday,Sunday;each-tier-once-per-day;independent-order\n" +
        "pool-source=" + WeekendRouletteCatalog.SourceSha256 + "\ncurrency=3;tiers=2:600,3:3600,4:8600\n";
    public static readonly string WeekendDiamondSourceSha256 = FormationReceiptPolicy.Hash(Encoding.UTF8.GetBytes(WeekendDiamondRules));

    internal static ulong WeekendDiamondCost(uint tier) => tier switch
    {
        2 => 600, 3 => 3600, 4 => 8600,
        _ => throw new InvalidDataException("Weekend diamond roulette tier must be an original paid tier2..4.")
    };

    private ExecuteActivityActionResponse ExecuteWeekendDiamond(ulong accountId, ExecuteActivityActionRequest request)
    {
        var tier = request.ActionId - 99;
        if (request.OpId.Length != 16 || request.WindowId == 0 ||
            !request.Equals(WeekendDiamondRequest(request.OpId, request.WindowId, tier)))
            throw Reject(ResultCode.BadPayload, "周末钻石转盘请求的窗口或档位参数无效。");
        var key = $"{accountId}/{(uint)CommandId.ExecuteActivityAction}/{Convert.ToHexString(request.OpId.Span)}";
        var hash = FormationReceiptPolicy.Hash(request.ToByteArray());
        store.BindTemporaryVipClock(clock);
        return store.Commit(data =>
        {
            if (data.WeekendDiamondRouletteActivation is not { } activation)
                throw Reject(ResultCode.ActivityUnavailable, "周末钻石转盘规则尚未启用。");
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            var now = data.TemporaryVipActivation is null ? clock.GetUtcNow() : store.TemporaryVipMutationTime();
            var at = now.ToUnixTimeMilliseconds();
            if (at < activation.AtMs || account.ObservedWorldInteractionAtMs > checked((ulong)at) ||
                WeekendDiamondHistory(data).Any(row => row.Owner == accountId && row.At > at))
                throw new InvalidDataException("Weekend diamond roulette clock predates activation or a saved role observation.");
            ResourceRecovery.Settle(world, now);
            // A prior paid request replays across day/week boundaries without spending, drawing or appending again.
            if (data.Operations.TryGetValue(key, out var saved))
            {
                if (saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "操作编号已用于其他活动参数。");
                if (saved.ReceiptFormat != WeekendDiamondVersion) throw new InvalidDataException("Weekend diamond replay lacks its signed paid draw receipt.");
                var replay = ExecuteActivityActionResponse.Parser.ParseFrom(saved.Response);
                _rewards.Value.Reconcile(replay.Grant, world);
                replay.Replayed = true;
                RefreshHome(data, world, now);
                account.World = world.ToByteArray();
                return replay;
            }
            var window = RequireWeekendOpen(data, request.WindowId, now);
            if (WeekendDiamondHistory(data).Any(row => row.Owner == accountId && row.Fact.DayId == DayId(now) && row.Fact.TierId == tier))
                throw Reject(ResultCode.ActivityUnavailable, "今日该档周末钻石抽奖已购买。");
            var cost = WeekendDiamondCost(tier);
            var diamonds = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3);
            if (diamonds.Balance < cost) throw Reject(ResultCode.ShopCurrencyNotEnough, "钻石不足以购买该档周末抽奖。");
            var pool = WeekendRouletteCatalog.Shared.Pools[checked((int)tier - 1)];
            var roll = _draw(pool.TotalWeight);
            var prize = pool.Select(roll);
            var diamondsBefore = diamonds.Balance;
            diamonds.Balance -= cost;
            var awardBefore = prize.Reward.RewardType == 4
                ? world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == prize.Reward.DefinitionId)?.Quantity ?? 0
                : world.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == prize.Reward.CurrencyId)?.Balance ?? 0;
            var role = world.Profile.Baseline.Role;
            var protagonist = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Single(hero => hero.HeroInstanceId == 1);
            var color = _rewards.Value.Growth.PartnerBattle.Appearance(protagonist.HeroDefinitionId, protagonist.BreakthroughLevel, protagonist.AscensionLevel).DisplayQuality;
            var fact = new WeekendDiamondRouletteDraw(WeekendDiamondSourceSha256, window.Id, DayId(now), tier,
                cost, diamondsBefore, pool.TotalWeight, roll, prize.Slot, awardBefore, role.Name, color);
            var response = new ExecuteActivityActionResponse
            {
                OpId = request.OpId, ActivityId = ActivityId, WindowId = window.Id, ActionKind = request.ActionKind,
                ActionId = request.ActionId, ActionCount = 1, RuleId = request.RuleId, DrawSlot = prize.Slot,
                Grant = _rewards.Value.Grant(account, world, now, [prize.Reward.Summary()])
            };
            var operation = new OperationRecord
            {
                RequestSha256 = hash, Response = response.ToByteArray(), CommittedAtMs = at, ReceiptFormat = WeekendDiamondVersion,
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256,
                WeekendDiamondRouletteDraw = fact
            };
            ValidateWeekendDiamondOperation(operation, key, (ushort)CommandId.ExecuteActivityAction);
            data.Operations.Add(key, operation);
            FormationReceiptPolicy.AddCurrent(data, key, operation);
            RefreshHome(data, world, now);
            account.World = world.ToByteArray();
            return response;
        });
    }

    internal static bool IsWeekendDiamondReceipt(OperationRecord operation) =>
        operation.ReceiptFormat == WeekendDiamondVersion || operation.WeekendDiamondRouletteDraw is not null;

    internal static void ValidateWeekendDiamondOperation(OperationRecord operation, string key, ushort command)
    {
        if (!IsWeekendDiamondReceipt(operation)) return;
        if (operation.ReceiptFormat != WeekendDiamondVersion || command != (ushort)CommandId.ExecuteActivityAction ||
            operation.WeekendDiamondRouletteDraw is not { TierId: >= 2 and <= 4, Slot: >= 1 and <= 8 } fact ||
            operation.PremiumRouletteDraw is not null || operation.WeekendRouletteDraw is not null ||
            fact.SourceSha256 != WeekendDiamondSourceSha256 || fact.DiamondCost != WeekendDiamondCost(fact.TierId) ||
            fact.DiamondsBefore < fact.DiamondCost || string.IsNullOrWhiteSpace(fact.PlayerName) || fact.PlayerColor == 0 ||
            operation.ResourceRuleVersion != BanxiaResourceCatalog.Version || operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
            throw new InvalidDataException("Weekend diamond receipt has an invalid paid rule, tier, cost or original prize source.");
        var at = DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs);
        var window = WeekendWindow(at);
        ExecuteActivityActionResponse response;
        try { response = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response); }
        catch (InvalidProtocolBufferException error) { throw new InvalidDataException("Weekend diamond receipt has invalid179 response protobuf.", error); }
        if (!IsWeekend(at) || fact.DayId != DayId(at) || fact.WindowId != window.Id || response.OpId.Length != 16 ||
            !key.EndsWith("/" + Convert.ToHexString(response.OpId.Span), StringComparison.Ordinal) || response.ActivityId != ActivityId ||
            response.WindowId != window.Id || response.ActionKind != ActivityActionKind.DrawPremiumRoulette || response.ActionId != 99 + fact.TierId ||
            response.ActionCount != 1 || response.TargetType != 0 || response.RuleId != $"weekend-diamond-{fact.TierId}" || response.DrawSlot != fact.Slot ||
            response.Replayed || response.Grant is not { Rewards.Count: 1 } ||
            operation.RequestSha256 != FormationReceiptPolicy.Hash(WeekendDiamondRequest(response.OpId, window.Id, fact.TierId).ToByteArray()))
            throw new InvalidDataException("Weekend diamond receipt differs from its canonical paid request or UTC+8 weekend day.");
        var pool = WeekendRouletteCatalog.Shared.Pools[checked((int)fact.TierId - 1)];
        var prize = pool.Select(fact.Roll);
        if (fact.WeightBound != pool.TotalWeight || fact.Slot != prize.Slot || !response.Grant.Rewards.Single().Equals(prize.Reward.Summary()))
            throw new InvalidDataException("Weekend diamond receipt differs from its exact unnormalized sampled source slot.");
        var diamondAfter = response.Grant.CurrencyBalances.Single(row => row.CurrencyId == 3).Balance;
        var diamondPrize = prize.Reward.CurrencyId == 3 ? prize.Reward.Quantity : 0UL;
        if (diamondAfter != checked(fact.DiamondsBefore - fact.DiamondCost + diamondPrize) ||
            prize.Reward.CurrencyId == 3 && fact.AwardBalanceBefore != fact.DiamondsBefore - fact.DiamondCost)
            throw new InvalidDataException("Weekend diamond receipt differs from its exact gross diamond debit and prize credit.");
        var awardAfter = prize.Reward.RewardType == 4
            ? response.Grant.ItemStacks.Single(row => row.ItemId == prize.Reward.DefinitionId).Quantity
            : response.Grant.CurrencyBalances.Single(row => row.CurrencyId == prize.Reward.CurrencyId).Balance;
        if (awardAfter != checked(fact.AwardBalanceBefore + prize.Reward.Quantity))
            throw new InvalidDataException("Weekend diamond receipt differs from its exact awarded resource delta.");
    }

    private void ValidateWeekendDiamondSourceReceipts(SaveData data)
    {
        if (data.WeekendDiamondRouletteActivation is null) return;
        _ = _rewards.Value;
        foreach (var (key, operation) in data.Operations)
            if (IsWeekendDiamondReceipt(operation)) ValidateWeekendDiamondOperation(operation, key, (ushort)CommandId.ExecuteActivityAction);
    }

    private static IEnumerable<(string Key, ulong Owner, long At, WeekendDiamondRouletteDraw Fact)> WeekendDiamondHistory(SaveData data)
    {
        if (data.WeekendDiamondRouletteActivation is not { } activation) yield break;
        var signed = data.FormationReceiptAudit!.CurrentReceipts;
        for (var index = activation.BeforeAuditCount; index < signed.Length; index++)
        {
            var row = signed[index];
            if (row.Command != (ushort)CommandId.ExecuteActivityAction) continue;
            var operation = data.Operations[row.OperationKey];
            if (operation.WeekendDiamondRouletteDraw is { } fact) yield return (row.OperationKey, row.AccountId, operation.CommittedAtMs, fact);
        }
    }

    private static ExecuteActivityActionRequest WeekendDiamondRequest(ByteString id, uint window, uint tier) => new()
    {
        OpId = id, ActivityId = ActivityId, WindowId = window, ActionKind = ActivityActionKind.DrawPremiumRoulette,
        ActionId = 99 + tier, RuleId = $"weekend-diamond-{tier}", Quantity = 1
    };
}
