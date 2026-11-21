using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record SausageFeastClaim(uint WindowId, uint MealId, uint DiamondCost, ulong DiamondsBefore,
    ulong StaminaBefore, ulong StaminaAnchorBefore);

public sealed class SausageFeastService(LocalStore store, TimeProvider clock, string catalogRoot)
{
    public const string Version = "SF-copper-pavilion-v1";
    public const string SourceSha256 = "602CF3C04FBC643C1F565AB8606DCAAAFE0C7778CCBB35055FF568035676D110";
    public const ulong ActivityId = 8000000000000025;
    private const uint DefinitionId = 25;
    private const uint StaminaCap = 450;
    private const uint StaminaWallet = 5;
    private const uint DiamondWallet = 3;
    private const uint Sound = 298;
    private static readonly Lazy<Meal[]> Catalog = new(LoadCatalog);
    private readonly Lazy<AcquisitionRewards> _rewards = new(() => new AcquisitionRewards(catalogRoot));

    public GetHomeActivityDetailResponse GetDetail(ulong accountId, GetHomeActivityDetailRequest request)
    {
        if (request.ActivityId != ActivityId || request.WindowId == 0 || !request.Equals(new GetHomeActivityDetailRequest
            { ActivityId = ActivityId, WindowId = request.WindowId }))
            throw Reject(ResultCode.BadPayload, "吃香肠详情需要原活动和业务日。");
        return store.ReadActivityProjection(data =>
        {
            var now = clock.GetUtcNow();
            var day = RequireDay(data, now, request.WindowId);
            var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, accountId));
            ResourceRecovery.Settle(world, now);
            var meals = Meals(data, accountId, day, now);
            var detail = new SausageFeastDetail
            {
                ActivityId = ActivityId, WindowId = day.Id, StartsAtMs = Stamp(day.Start), EndsAtMs = Stamp(day.Start.AddDays(1)),
                ServerTimeMs = Stamp(now), BusinessDay = day.Id, Stamina = Wallet(world, StaminaWallet).Balance,
                StaminaClaimCap = StaminaCap, DiamondBalance = Wallet(world, DiamondWallet).Balance,
                SuccessSoundId = Sound, RedDot = meals.Any(row => row.Claimable)
            };
            detail.Meals.Add(meals);
            return new GetHomeActivityDetailResponse { SausageFeast = detail };
        });
    }

    public ExecuteActivityActionResponse Execute(ulong accountId, ExecuteActivityActionRequest request)
    {
        if (request.ActivityId != ActivityId || request.ActionKind != ActivityActionKind.SausageFeastClaim)
            throw Reject(ResultCode.UnsupportedCommand, "活动动作与吃香肠不符。");
        if (request.OpId.Length != 16 || request.WindowId == 0 || request.ActionId is < 1 or > 3 ||
            !request.Equals(Request(request.OpId, request.WindowId, request.ActionId, request.Choice)))
            throw Reject(ResultCode.BadPayload, "吃香肠餐次、操作编号或报价参数无效。");
        var meal = Catalog.Value[(int)request.ActionId - 1];
        if (request.Choice != 0 && request.Choice != meal.Cost)
            throw Reject(ResultCode.BadPayload, "吃香肠报价必须是免费或原餐次补领价。");

        var key = FormattableString.Invariant($"{accountId}/{(uint)CommandId.ExecuteActivityAction}/{Convert.ToHexString(request.OpId.Span)}");
        var hash = FormationReceiptPolicy.Hash(request.ToByteArray());
        return store.Commit(data =>
        {
            var now = clock.GetUtcNow();
            var activation = RequireActivation(data, now);
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.Settle(world, now);
            if (data.Operations.TryGetValue(key, out var saved))
            {
                if (saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "操作编号已用于其他活动参数。");
                if (saved.ReceiptFormat != Version) throw new InvalidDataException("Meal replay requires its signed copper pavilion claim.");
                var replay = ExecuteActivityActionResponse.Parser.ParseFrom(saved.Response);
                _rewards.Value.Reconcile(replay.Grant, world);
                replay.Replayed = true;
                return replay;
            }

            var day = RequireDay(data, now, request.WindowId);
            var history = History(data, activation, accountId).ToArray();
            var at = now.ToUnixTimeMilliseconds();
            if (history.Any(row => row.At > at))
                throw new InvalidDataException("Meal commit clock predates the latest signed meal.");
            if (history.Any(row => row.Fact.WindowId == day.Id && row.Fact.MealId == meal.Id))
                throw Reject(ResultCode.ActivityUnavailable, "今日该餐已领取。");
            if (now < day.Start.AddHours(meal.Start))
                throw Reject(ResultCode.ActivityUnavailable, "该餐尚未开始。");
            var cost = Price(meal, day, now);
            if (request.Choice != cost)
                throw Reject(ResultCode.RequestConflict, "该餐报价已变化，请重新打开页面确认。");
            var stamina = Wallet(world, StaminaWallet);
            var diamonds = Wallet(world, DiamondWallet);
            if (stamina.Balance >= StaminaCap)
                throw Reject(ResultCode.ActivityUnavailable, "体力达到450，暂时无法领取。");
            if (diamonds.Balance < cost)
                throw Reject(ResultCode.ActivityUnavailable, "钻石不足，无法补领。");

            var fact = new SausageFeastClaim(day.Id, meal.Id, cost, diamonds.Balance, stamina.Balance, stamina.RecoveryAnchorMs);
            diamonds.Balance -= cost;
            var response = new ExecuteActivityActionResponse
            {
                OpId = request.OpId, ActivityId = ActivityId, WindowId = day.Id, ActionKind = request.ActionKind,
                ActionId = meal.Id, ActionCount = 1, RuleId = request.RuleId,
                Grant = _rewards.Value.Grant(account, world, now, [Reward(meal)])
            };
            var operation = new OperationRecord
            {
                RequestSha256 = hash, Response = response.ToByteArray(), CommittedAtMs = at, ReceiptFormat = Version,
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256,
                SausageFeastClaim = fact
            };
            ValidateOperation(operation, key, (ushort)CommandId.ExecuteActivityAction);
            data.Operations.Add(key, operation);
            FormationReceiptPolicy.AddCurrent(data, key, operation);
            RefreshHome(data, world, now);
            account.World = world.ToByteArray();
            return response;
        });
    }

    internal static void RefreshHome(SaveData data, EnterWorldResponse world, DateTimeOffset now)
    {
        if (data.FormationReceiptAudit?.SausageFeast is null) return;
        var day = RequireDay(data, now);
        var home = world.Home.Baseline;
        var entry = home.Activities.SingleOrDefault(row => row.DefinitionId == DefinitionId);
        if (entry is not null && entry.ActivityId != ActivityId)
            throw new InvalidDataException("Original Home definition25 is owned by another activity.");
        if (entry is null)
        {
            entry = new ActivityEntry { DefinitionId = DefinitionId, ActivityId = ActivityId };
            home.Activities.Add(entry);
        }
        entry.WindowId = day.Id;
        entry.RedDot = Meals(data, world.Profile.Baseline.Role.PlayerId, day, now).Any(row => row.Claimable);
        var next = Stamp(Catalog.Value.Select(row => day.Start.AddHours(row.Start)).Append(day.Start.AddDays(1)).First(at => at > now));
        if (home.NextBoundaryMs <= Stamp(now) || home.NextBoundaryMs > next) home.NextBoundaryMs = next;
    }

    internal static void ValidateWire(ExecuteActivityActionRequest request, ReadOnlySpan<byte> wire)
    {
        if (request.ActivityId == ActivityId && request.ActionKind == ActivityActionKind.SausageFeastClaim &&
            !wire.SequenceEqual(Request(request.OpId, request.WindowId, request.ActionId, request.Choice).ToByteArray()))
            throw Reject(ResultCode.BadPayload, "吃香肠请求需要原始规范参数。");
    }

    internal static bool IsReceipt(OperationRecord operation) => operation.ReceiptFormat == Version || operation.SausageFeastClaim is not null;

    internal static void ValidateOperation(OperationRecord operation, string key, ushort command)
    {
        if (!IsReceipt(operation)) return;
        if (operation.ReceiptFormat != Version || command != (ushort)CommandId.ExecuteActivityAction ||
            operation.SausageFeastClaim is not { MealId: >= 1 and <= 3, StaminaBefore: < StaminaCap } fact ||
            fact.DiamondsBefore < fact.DiamondCost || operation.ResourceRuleVersion != BanxiaResourceCatalog.Version ||
            operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
            throw new InvalidDataException($"Meal receipt {key} has an invalid signed format or asset premise.");
        var at = DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs);
        var day = BusinessDay(at);
        var meal = Catalog.Value[(int)fact.MealId - 1];
        var response = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
        var request = Request(response.OpId, day.Id, meal.Id, Price(meal, day, at));
        if (fact.WindowId != day.Id || at < day.Start.AddHours(meal.Start) || fact.DiamondCost != request.Choice ||
            response.OpId.Length != 16 || !key.EndsWith("/" + Convert.ToHexString(response.OpId.Span), StringComparison.Ordinal) ||
            response.ActivityId != ActivityId || response.WindowId != day.Id || response.ActionKind != request.ActionKind ||
            response.ActionId != meal.Id || response.ActionCount != 1 || response.RuleId != request.RuleId ||
            response.TargetType != 0 || response.DrawSlot != 0 || response.Replayed ||
            operation.RequestSha256 != FormationReceiptPolicy.Hash(request.ToByteArray()) ||
            response.Grant is not { Rewards.Count: 1 } grant || !grant.Rewards[0].Equals(Reward(meal)) ||
            grant.CurrencyBalances.Single(row => row.CurrencyId == StaminaWallet).Balance != fact.StaminaBefore + meal.Stamina ||
            grant.CurrencyBalances.Single(row => row.CurrencyId == DiamondWallet).Balance != fact.DiamondsBefore - fact.DiamondCost)
            throw new InvalidDataException($"Meal receipt {key} differs from its signed request, price or award.");
        ResourceRecovery.ValidateCursor(StaminaWallet, fact.StaminaBefore, fact.StaminaAnchorBefore, Stamp(at));
    }

    internal static void RequireSource() => _ = Catalog.Value;

    private static SausageFeastMeal[] Meals(SaveData data, ulong accountId, Day day, DateTimeOffset now)
    {
        var claimed = History(data, RequireActivation(data, now), accountId)
            .Where(row => row.Fact.WindowId == day.Id).Select(row => row.Fact.MealId).ToHashSet();
        return Catalog.Value.Select(meal =>
        {
            var state = claimed.Contains(meal.Id) ? "claimed" : now < day.Start.AddHours(meal.Start) ? "not_started" :
                Price(meal, day, now) == 0 ? "claimable" : "late";
            return new SausageFeastMeal
            {
                MealId = meal.Id, Name = meal.Description, StartHour = meal.Start, EndHour = meal.End,
                Stamina = meal.Stamina, LateClaimDiamondCost = meal.Cost, State = state, Claimed = state == "claimed",
                Claimable = state is "claimable" or "late"
            };
        }).ToArray();
    }

    private static IEnumerable<(long At, SausageFeastClaim Fact)> History(SaveData data, SausageFeastActivation activation, ulong owner)
    {
        var signed = data.FormationReceiptAudit!.CurrentReceipts;
        for (var index = activation.BeforeAuditCount; index < signed.Length; index++)
        {
            var entry = signed[index];
            if (entry.AccountId != owner || entry.Command != (ushort)CommandId.ExecuteActivityAction) continue;
            var operation = data.Operations[entry.OperationKey];
            if (operation.SausageFeastClaim is { } fact) yield return (operation.CommittedAtMs, fact);
        }
    }

    private static Day RequireDay(SaveData data, DateTimeOffset now, uint? requested = null)
    {
        RequireActivation(data, now);
        var day = BusinessDay(now);
        if (requested is not null && day.Id != requested)
            throw Reject(ResultCode.RequestConflict, "吃香肠业务日已更新，请重新打开页面。");
        return day;
    }

    private static SausageFeastActivation RequireActivation(SaveData data, DateTimeOffset now)
    {
        var activation = data.FormationReceiptAudit?.SausageFeast ??
            throw Reject(ResultCode.ActivityUnavailable, "吃香肠尚未启用。");
        if (now.ToUnixTimeMilliseconds() < activation.AtMs)
            throw new InvalidDataException("Meal clock predates explicit activation.");
        return activation;
    }

    private static Day BusinessDay(DateTimeOffset now)
    {
        var local = now.ToOffset(TimeSpan.FromHours(8));
        return new(checked((uint)(local.Year * 10000 + local.Month * 100 + local.Day)),
            new DateTimeOffset(local.Date, local.Offset));
    }

    private static uint Price(Meal meal, Day day, DateTimeOffset now) => now < day.Start.AddHours(meal.End) ? 0 : meal.Cost;
    private static DLHH.Protocol.Wallet.V1.CurrencyBalance Wallet(EnterWorldResponse world, uint id) =>
        world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == id);
    private static ulong Stamp(DateTimeOffset at) => checked((ulong)at.ToUnixTimeMilliseconds());
    private static ResourceRewardSummary Reward(Meal meal) => new() { RewardType = StaminaWallet, Quantity = meal.Stamina };
    private static ExecuteActivityActionRequest Request(ByteString id, uint window, uint meal, uint price) => new()
    {
        OpId = id, ActivityId = ActivityId, WindowId = window, ActionKind = ActivityActionKind.SausageFeastClaim,
        ActionId = meal, RuleId = meal.ToString(CultureInfo.InvariantCulture), Quantity = 1, Choice = price
    };

    private static Meal[] LoadCatalog()
    {
        using var source = typeof(SausageFeastService).Assembly.GetManifestResourceStream("SausageFeast.source.json")
            ?? throw new InvalidDataException("Embedded copper pavilion source is missing.");
        using var copy = new MemoryStream();
        source.CopyTo(copy);
        var bytes = copy.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != SourceSha256) throw new InvalidDataException("Copper pavilion source hash changed.");
        var rows = JsonSerializer.Deserialize<Source>(bytes)?.Meals;
        if (rows is not { Length: 3 } || !rows.Select(row => row.Id).SequenceEqual([1u, 2u, 3u]) ||
            rows.Any(row => row.Start != row.Id * 6 || row.End != row.Start + 6 || row.Cost != 50 || row.Stamina != 50))
            throw new InvalidDataException("Copper pavilion source must contain the three original meal rows.");
        return rows;
    }

    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
    private readonly record struct Day(uint Id, DateTimeOffset Start);
    private sealed record Source([property: JsonPropertyName("meals")] Meal[] Meals);
    private sealed record Meal([property: JsonPropertyName("defineid")] uint Id, string Description,
        [property: JsonPropertyName("StartHour")] uint Start, [property: JsonPropertyName("EndHour")] uint End,
        uint Cost, uint Stamina);
}
