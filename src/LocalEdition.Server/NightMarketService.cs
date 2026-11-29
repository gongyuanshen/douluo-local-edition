using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record NightMarketTransaction(uint WindowId, uint Quantity, uint BoughtBefore, byte[] BeforeWorld);

public sealed class NightMarketService(LocalStore store, TimeProvider clock, string catalogRoot)
{
    public const string Version = "NM-local-food-v1";
    public const string SourceSha256 = "4D25905DC28B70489E2F3B5388B1C239D5C8187814A7BB2AF7FD916C6173D818";
    public const ulong ActivityId = 8000000000000022;
    private static readonly Lazy<Source> Catalog = new(Load);
    private static readonly Lazy<FrozenDictionary<(uint, uint), Good>> GoodsByPosition =
        new(() => Catalog.Value.Goods.ToFrozenDictionary(row => (row.FairType, row.Position)));
    private readonly Lazy<AcquisitionRewards> _rewards = new(() => new(catalogRoot));

    public GetHomeActivityDetailResponse GetDetail(ulong owner, GetHomeActivityDetailRequest request)
    {
        if (request.ActivityId != ActivityId || request.WindowId == 0 ||
            !request.Equals(new GetHomeActivityDetailRequest { ActivityId = ActivityId, WindowId = request.WindowId }))
            throw Reject(ResultCode.BadPayload, "夜市详情需要原活动及业务日。");
        return store.ReadActivityProjection(data =>
        {
            var now = clock.GetUtcNow();
            var counts = ReadActiveCounts(data, owner, now, request.WindowId);
            var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, owner));
            ResourceRecovery.SettleCurrent(world, now);
            return new GetHomeActivityDetailResponse { NightMarket = new NightMarketDetail
                { State = Project(data, world, now, counts) } };
        });
    }

    public ExecuteActivityActionResponse Execute(ulong owner, ExecuteActivityActionRequest request)
    {
        if (NightMarketVoucherService.Owns(request)) return new NightMarketVoucherService(store, clock, catalogRoot).Execute(owner, request);
        if (NightMarketBuffService.Owns(request)) return new NightMarketBuffService(store, clock, catalogRoot).Execute(owner, request);
        ValidateRequest(request);
        var key = FormattableString.Invariant($"{owner}/179/{Convert.ToHexString(request.OpId.Span)}");
        var hash = FormationReceiptPolicy.Hash(request.ToByteArray());
        return store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var saved)) return null;
            if (saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "操作编号已用于其他参数。");
            if (!IsReceipt(saved)) throw new InvalidDataException("Night market replay requires the original signed receipt.");
            var now = clock.GetUtcNow();
            var counts = ReadActiveCounts(data, owner, now, Day(now).Id);
            var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, owner));
            ResourceRecovery.SettleCurrent(world, now);
            var replay = ExecuteActivityActionResponse.Parser.ParseFrom(saved.Response);
            _rewards.Value.Reconcile(replay.Grant, world);
            replay.NightMarket = Project(data, world, now, counts);
            replay.Replayed = true;
            return replay;
        }, data =>
        {
            var now = clock.GetUtcNow();
            var counts = ReadActiveCounts(data, owner, now, request.WindowId);
            var account = WorldService.RequireAccount(data, owner);
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.SettleCurrent(world, now);
            var bought = request.ActionKind == ActivityActionKind.NightMarketBuy
                ? counts.GetValueOrDefault((request.TargetType, request.ActionId)) : 0;
            var fact = new NightMarketTransaction(request.WindowId, request.Quantity, bought, world.ToByteArray());
            Spend(world, request, bought);
            var reward = Award(request);
            _rewards.Value.Validate([reward]);
            var grant = _rewards.Value.Grant(account, world, now, [reward]);
            if (request.ActionKind == ActivityActionKind.NightMarketBuy)
                counts[(request.TargetType, request.ActionId)] = checked(bought + request.Quantity);
            var response = new ExecuteActivityActionResponse
            {
                OpId = request.OpId, ActivityId = ActivityId, WindowId = request.WindowId, ActionKind = request.ActionKind,
                ActionId = request.ActionId, TargetType = request.TargetType,
                ActionCount = request.ActionKind == ActivityActionKind.NightMarketBuy ? checked(bought + request.Quantity) : request.Quantity,
                Grant = grant, DisplayReward = Configured(reward.DefinitionId, reward.Quantity), NightMarket = Project(data, world, now, counts)
            };
            var operation = new OperationRecord
            {
                RequestSha256 = hash, Response = response.ToByteArray(), CommittedAtMs = now.ToUnixTimeMilliseconds(),
                ReceiptFormat = Version, ResourceRuleVersion = BanxiaResourceCatalog.Version,
                ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256, NightMarketTransaction = fact
            };
            ValidateOperation(operation, key, 179);
            data.Operations.Add(key, operation);
            FormationReceiptPolicy.AddCurrent(data, key, operation);
            PublishHome(world, now);
            account.World = world.ToByteArray();
            return response;
        });
    }

    public void ValidateSourceReceipts(SaveData data)
    {
        foreach (var (key, operation) in data.Operations.Where(pair => IsReceipt(pair.Value)))
        {
            ValidateOperation(operation, key, 179);
            var fact = operation.NightMarketTransaction!;
            var response = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
            var request = Request(response, fact.Quantity);
            var world = EnterWorldResponse.Parser.ParseFrom(fact.BeforeWorld);
            Spend(world, request, fact.BoughtBefore);
            var account = JsonSerializer.Deserialize<AccountRecord>(JsonSerializer.SerializeToUtf8Bytes(WorldService.RequireAccount(data,
                ulong.Parse(key.Split('/')[0], CultureInfo.InvariantCulture))))!;
            var expected = _rewards.Value.Grant(account, world, DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs), [Award(request)]);
            if (!expected.Equals(response.Grant))
                throw new InvalidDataException($"Night market receipt {key} cannot reconstruct its real cost and grant.");
        }
    }

    internal static void ValidateWire(ExecuteActivityActionRequest request, ReadOnlySpan<byte> wire)
    {
        if (request.ActivityId != ActivityId) return;
        if (NightMarketVoucherService.Owns(request)) { NightMarketVoucherService.ValidateWire(request, wire); return; }
        if (NightMarketBuffService.Owns(request)) { NightMarketBuffService.ValidateWire(request, wire); return; }
        ValidateRequest(request);
        if (!wire.SequenceEqual(Canonical(request).ToByteArray()))
            throw Reject(ResultCode.BadPayload, "夜市请求包含非规范字段。");
    }

    internal static bool IsReceipt(OperationRecord operation) => operation.ReceiptFormat == Version || operation.NightMarketTransaction is not null;

    internal static void ValidateOperation(OperationRecord operation, string key, ushort command)
    {
        if (!IsReceipt(operation)) return;
        if (command != 179 || operation.ReceiptFormat != Version || operation.NightMarketTransaction is not { } fact ||
            fact.BeforeWorld.Length == 0 || operation.ResourceRuleVersion != BanxiaResourceCatalog.Version ||
            operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
            throw new InvalidDataException($"Night market receipt {key} lost its signed format or before-world.");
        var response = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
        var request = Request(response, fact.Quantity);
        try { ValidateRequest(request); }
        catch (CommandRejectedException error) { throw new InvalidDataException($"Night market receipt {key} has invalid request fields.", error); }
        var before = EnterWorldResponse.Parser.ParseFrom(fact.BeforeWorld);
        var at = DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs);
        var award = Award(request);
        if (response.Replayed || response.Grant is not { Rewards.Count: 1 } || !response.Grant.Rewards[0].Equals(award) ||
            response.Grant.GrantedHeroes.Count != 0 || response.Grant.HeroUpserts.Count != 0 || response.Grant.EquipmentUpserts.Count != 0 ||
            response.Grant.GrantedEquipment.Count != 0 || response.Grant.SoulBoneUpserts.Count != 0 ||
            response.ActivityId != ActivityId || fact.WindowId != request.WindowId || fact.WindowId != Day(at).Id ||
            response.RuleId.Length != 0 || response.DrawSlot != 0 || response.TargetType != request.TargetType ||
            !key.EndsWith("/" + Convert.ToHexString(response.OpId.Span), StringComparison.Ordinal) ||
            operation.RequestSha256 != FormationReceiptPolicy.Hash(request.ToByteArray()) ||
            response.ActionCount != (request.ActionKind == ActivityActionKind.NightMarketBuy ? checked(fact.BoughtBefore + fact.Quantity) : fact.Quantity) ||
            request.ActionKind == ActivityActionKind.NightMarketMix && fact.BoughtBefore != 0 ||
            !response.DisplayReward.Equals(Configured(award.DefinitionId, award.Quantity)))
            throw new InvalidDataException($"Night market receipt {key} differs from its canonical request and real reward.");
        try { Spend(before, request, fact.BoughtBefore); }
        catch (CommandRejectedException error) { throw new InvalidDataException($"Night market receipt {key} could not afford its cost.", error); }
        var targetBefore = Owned(before, award.DefinitionId);
        if (response.Grant.ItemStacks.Single(row => row.ItemId == award.DefinitionId).Quantity != checked(targetBefore + award.Quantity) ||
            response.Grant.CurrencyBalances.Single(row => row.CurrencyId == 3).Balance != Diamonds(before).Balance ||
            Costs(request).Any(cost => response.Grant.ItemStacks.Single(row => row.ItemId == cost.Key).Quantity != Owned(before, cost.Key)))
            throw new InvalidDataException($"Night market receipt {key} omits actual ingredient deductions or balances.");
    }

    internal static void RefreshHome(SaveData data, EnterWorldResponse world, DateTimeOffset now)
    {
        if (data.FormationReceiptAudit?.NightMarket is null) return;
        _ = RequireActivation(data, now);
        var at = now.ToUnixTimeMilliseconds();
        foreach (var (operation, _) in History(data, world.Profile.Baseline.Role.PlayerId))
            DurableClockBehindException.ThrowIfBehind("Night market history", at, operation.CommittedAtMs);
        PublishHome(world, now);
    }

    private static void PublishHome(EnterWorldResponse world, DateTimeOffset now)
    {
        var day = Day(now);
        var home = world.Home.Baseline;
        var entry = home.Activities.SingleOrDefault(row => row.DefinitionId == 22);
        if (entry is not null && entry.ActivityId != ActivityId) throw new InvalidDataException("Definition22 is owned by another activity.");
        if (entry is null) { entry = new ActivityEntry { DefinitionId = 22, ActivityId = ActivityId }; home.Activities.Add(entry); }
        entry.WindowId = day.Id;
        entry.RedDot = false;
        var next = Stamp(day.Start.AddDays(1));
        if (home.NextBoundaryMs <= Stamp(now) || home.NextBoundaryMs > next) home.NextBoundaryMs = next;
    }

    internal static void RequireSource() => _ = Catalog.Value;
    internal static (uint Id, DateTimeOffset Start) Day(DateTimeOffset at)
    {
        var local = at.ToOffset(TimeSpan.FromHours(8));
        return (checked((uint)(local.Year * 10000 + local.Month * 100 + local.Day)), new DateTimeOffset(local.Date, local.Offset));
    }
    private static Dictionary<(uint, uint), uint> ReadActiveCounts(SaveData data, ulong owner, DateTimeOffset now, uint window)
    {
        _ = RequireActivation(data, now);
        if (Day(now).Id != window) throw Reject(ResultCode.RequestConflict, "夜市业务日已变化，请重新打开。");
        return Counts(data, owner, window, now.ToUnixTimeMilliseconds());
    }
    private static NightMarketActivation RequireActivation(SaveData data, DateTimeOffset now)
    {
        var value = data.FormationReceiptAudit?.NightMarket ?? throw Reject(ResultCode.ActivityUnavailable, "夜市尚未启用。");
        DurableClockBehindException.ThrowIfBehind("Night market activation", now.ToUnixTimeMilliseconds(), value.AtMs);
        return value;
    }
    private static IEnumerable<(OperationRecord Operation, NightMarketTransaction Fact)> History(SaveData data, ulong owner) =>
        data.FormationReceiptAudit!.CurrentReceipts.Where(row => row.AccountId == owner && row.Command == 179)
            .Select(row => data.Operations[row.OperationKey]).Where(IsReceipt).Select(row => (row, row.NightMarketTransaction!));

    private static Dictionary<(uint, uint), uint> Counts(SaveData data, ulong owner, uint day, long? activeClock = null)
    {
        var counts = new Dictionary<(uint, uint), uint>();
        foreach (var (operation, fact) in History(data, owner))
        {
            if (activeClock is { } at)
                DurableClockBehindException.ThrowIfBehind("Night market history", at, operation.CommittedAtMs);
            if (fact.WindowId != day) continue;
            var response = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
            if (response.ActionKind == ActivityActionKind.NightMarketBuy)
                counts[(response.TargetType, response.ActionId)] = checked(counts.GetValueOrDefault((response.TargetType, response.ActionId)) + fact.Quantity);
        }
        return counts;
    }
    internal static NightMarketState Project(SaveData data, EnterWorldResponse world, DateTimeOffset now) =>
        Project(data, world, now, Counts(data, world.Profile.Baseline.Role.PlayerId, Day(now).Id));

    private static NightMarketState Project(SaveData data, EnterWorldResponse world, DateTimeOffset now,
        Dictionary<(uint, uint), uint> counts)
    {
        var state=State(world,now,counts);
        NightMarketBuffService.ExtendState(data,world,now,state);
        NightMarketVoucherService.ExtendState(data,world,now,state);
        return state;
    }
    private static NightMarketState State(EnterWorldResponse world, DateTimeOffset now, Dictionary<(uint, uint), uint> counts)
    {
        var day = Day(now);
        var state = new NightMarketState { ActivityId = ActivityId, WindowId = day.Id, StartsAtMs = Stamp(day.Start),
            EndsAtMs = Stamp(day.Start.AddDays(1)), ServerTimeMs = Stamp(now), DiamondBalance = Diamonds(world).Balance };
        state.Goods.Add(Catalog.Value.Goods.Where(row => row.Enabled).Select(row => new NightMarketGood
        {
            FairType = row.FairType, Position = row.Position, DiamondCost = row.DiamondCost, Stock = row.MaxBuy,
            Bought = counts.GetValueOrDefault((row.FairType, row.Position)), Owned = Owned(world, row.ItemId), Reward = Configured(row.ItemId, row.Quantity)
        }));
        foreach (var row in Catalog.Value.Recipes.Where(row => row.Enabled))
        {
            var first = Owned(world, row.First.ItemId);
            var second = Owned(world, row.Second.ItemId);
            if (row.First.ItemId == row.Second.ItemId)
            {
                var total = row.First.Quantity + row.Second.Quantity;
                var split = first / total * row.First.Quantity + Math.Min(first % total, row.First.Quantity);
                second = first - split;
                first = split;
            }
            state.Recipes.Add(new NightMarketRecipe { DefinitionId = row.DefinitionId,
                First = Configured(row.First.ItemId, row.First.Quantity), Second = Configured(row.Second.ItemId, row.Second.Quantity),
                Target = Configured(row.Target.ItemId, row.Target.Quantity), OwnedFirst = first, OwnedSecond = second });
        }
        return state;
    }
    private static void ValidateRequest(ExecuteActivityActionRequest request)
    {
        if (request.ActivityId != ActivityId || request.OpId.Length != 16 || request.WindowId == 0 || request.Quantity == 0 ||
            !request.Equals(Canonical(request))) throw Reject(ResultCode.BadPayload, "夜市操作参数无效。");
        if (request.ActionKind == ActivityActionKind.NightMarketBuy)
        {
            if (!Catalog.Value.Goods.Any(row => row.Enabled && row.FairType == request.TargetType && row.Position == request.ActionId))
                throw Reject(ResultCode.BadPayload, "本批夜市未开放该食材。");
        }
        else if (request.ActionKind != ActivityActionKind.NightMarketMix || request.TargetType != 0 ||
            !Catalog.Value.Recipes.Any(row => row.Enabled && row.DefinitionId == request.ActionId))
            throw Reject(ResultCode.BadPayload, "本批夜市未开放该配方。");
    }
    private static ExecuteActivityActionRequest Canonical(ExecuteActivityActionRequest request) => new()
    { OpId = request.OpId, ActivityId = ActivityId, WindowId = request.WindowId, ActionKind = request.ActionKind,
        ActionId = request.ActionId, TargetType = request.TargetType, Quantity = request.Quantity };
    private static ExecuteActivityActionRequest Request(ExecuteActivityActionResponse response, uint quantity) => new()
    { OpId = response.OpId, ActivityId = response.ActivityId, WindowId = response.WindowId, ActionKind = response.ActionKind,
        ActionId = response.ActionId, TargetType = response.TargetType, Quantity = quantity };
    private static Good RequireGood(ExecuteActivityActionRequest request) => GoodsByPosition.Value[(request.TargetType, request.ActionId)];
    internal static ulong PurchaseDiamondCost(uint fairType, uint position) => GoodsByPosition.Value[(fairType, position)].DiamondCost;
    private static Recipe RequireRecipe(ExecuteActivityActionRequest request) => Catalog.Value.Recipes.Single(row => row.DefinitionId == request.ActionId);
    private static ResourceRewardSummary Award(ExecuteActivityActionRequest request) => request.ActionKind == ActivityActionKind.NightMarketBuy
        ? new() { RewardType = 4, DefinitionId = RequireGood(request).ItemId, Quantity = checked(RequireGood(request).Quantity * request.Quantity) }
        : new() { RewardType = 4, DefinitionId = RequireRecipe(request).Target.ItemId, Quantity = checked(RequireRecipe(request).Target.Quantity * request.Quantity) };
    private static Dictionary<uint, ulong> Costs(ExecuteActivityActionRequest request) => request.ActionKind == ActivityActionKind.NightMarketBuy ? [] :
        new[] { RequireRecipe(request).First, RequireRecipe(request).Second }.GroupBy(row => row.ItemId)
            .ToDictionary(group => group.Key, group => checked(group.Aggregate(0UL, (sum, row) => checked(sum + row.Quantity)) * request.Quantity));
    private static void Spend(EnterWorldResponse world, ExecuteActivityActionRequest request, uint bought)
    {
        if (request.ActionKind == ActivityActionKind.NightMarketBuy)
        {
            var good = RequireGood(request);
            if ((ulong)bought + request.Quantity > good.MaxBuy) throw Reject(ResultCode.ActivityUnavailable, "今日该食材已售罄。");
            var cost = checked(good.DiamondCost * request.Quantity);
            if (Diamonds(world).Balance < cost) throw Reject(ResultCode.ActivityUnavailable, "钻石不足。");
            Diamonds(world).Balance -= cost;
            return;
        }
        var costs = Costs(request);
        if (costs.Any(cost => Owned(world, cost.Key) < cost.Value)) throw Reject(ResultCode.ActivityUnavailable, "合成所需食材不足。");
        foreach (var cost in costs)
        {
            var stack = world.Inventory.Baseline.Items.Single(row => row.ItemId == cost.Key);
            stack.Quantity -= cost.Value;
            if (stack.Quantity == 0) world.Inventory.Baseline.Items.Remove(stack);
        }
    }
    private static DLHH.Protocol.Wallet.V1.CurrencyBalance Diamonds(EnterWorldResponse world) => world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3);
    private static ulong Owned(EnterWorldResponse world, uint id) => world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == id)?.Quantity ?? 0;
    private static ActivityConfiguredReward Configured(uint id, ulong quantity) => new() { RewardType = 4, DefinitionId = id, Quantity = quantity };
    private static ulong Stamp(DateTimeOffset value) => checked((ulong)value.ToUnixTimeMilliseconds());
    private static CommandRejectedException Reject(ResultCode code, string text) => new(code, text);
    private static Source Load()
    {
        using var stream = typeof(NightMarketService).Assembly.GetManifestResourceStream("NightMarket.source.json") ?? throw new InvalidDataException("Night market source missing.");
        using var copy = new MemoryStream(); stream.CopyTo(copy); var bytes = copy.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != SourceSha256) throw new InvalidDataException("Night market source hash differs.");
        var source = JsonSerializer.Deserialize<Source>(bytes, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? throw new InvalidDataException("Night market source malformed.");
        if (source.RuleVersion != Version || source.Goods.Length != 24 || source.Recipes.Length != 12 || source.Goods.Count(row => row.Enabled) != 9 ||
            !source.Recipes.Where(row => row.Enabled).Select(row => row.DefinitionId).SequenceEqual([1u, 2u, 3u, 4u, 5u]))
            throw new InvalidDataException("Night market enabled source closure differs.");
        foreach (var recipe in source.Recipes)
        {
            var (first, second) = (recipe.First, recipe.Second);
            if (first.Quantity == 0 || second.Quantity == 0 ||
                first.ItemId == second.ItemId && first.Quantity > ulong.MaxValue - second.Quantity)
                throw new InvalidDataException($"Night market recipe {recipe.DefinitionId} has invalid ingredient quantities.");
        }
        return source;
    }
    private sealed record Source(string RuleVersion, Good[] Goods, Recipe[] Recipes);
    private sealed record Good(uint FairType, uint Position, uint ItemId, ulong Quantity, ulong DiamondCost, uint MaxBuy, bool Enabled);
    private sealed record Item(uint ItemId, ulong Quantity);
    private sealed record Recipe(uint DefinitionId, Item First, Item Second, Item Target, bool Enabled);
}
