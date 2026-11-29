using System.Globalization;
using System.Security.Cryptography;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.PrivateShop.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class PrivateShopService
{
    private readonly LocalStore _store;
    private readonly TimeProvider _clock;
    private readonly PrivateShopCatalog _catalog;
    private readonly AcquisitionRewards _rewards;
    private readonly BanxiaResourceCatalog _resources;
    private readonly Func<int, int> _draw;

    public PrivateShopService(LocalStore store, TimeProvider clock, string catalogRoot, Func<int, int>? draw = null)
    {
        _store = store; _clock = clock; _catalog = new(catalogRoot); _rewards = new(catalogRoot);
        _resources = new(catalogRoot); _draw = draw ?? RandomNumberGenerator.GetInt32;
        _rewards.Validate(_catalog.Shops.Values.SelectMany(shop => shop.Goods.Values).Select(good => new ResourceRewardSummary
            { RewardType = good.RewardType, DefinitionId = good.DefinitionId, Quantity = good.Quantity }));
    }

    public GetTianqiShopStateResponse Get(ulong accountId, GetTianqiShopStateRequest request)
    {
        DateTimeOffset? captured = null;
        return _store.ResolveShopRead(data =>
        {
            var (account, world, rule, now) = Read(data, accountId, request.ShopType, settleResources: false, at: captured);
            var at = now.ToUnixTimeMilliseconds();
            if (world.Ready.ServerTimeMs != checked((ulong)at) || account.PrivateShops is null ||
                !account.PrivateShops.TryGetValue(request.ShopType, out var state) || state.BusinessDay != Day(now) ||
                at < state.NextFreeRefreshAtMs - PrivateShopCatalog.IntervalMilliseconds || at >= state.NextFreeRefreshAtMs)
                return null;
            ResourceRecovery.SettleCurrent(world, now);
            if (!world.ToByteArray().AsSpan().SequenceEqual(account.World)) return null;
            return new GetTianqiShopStateResponse { State = View(world, rule, state, now) };
        }, data =>
        {
            var (account, world, rule, now) = Read(data, accountId, request.ShopType, at: captured);
            PrivateShopState state;
            bool shelfChanged;
            if (account.PrivateShops is null || !account.PrivateShops.TryGetValue(request.ShopType, out state!))
            {
                state = new PrivateShopState
                {
                    RuleVersion = PrivateShopCatalog.Version, SourceSha256 = PrivateShopCatalog.ManifestSha256,
                    ShelfRevision = 1, BusinessDay = Day(now), FreeTimes = PrivateShopCatalog.FreeLimit,
                    NextFreeRefreshAtMs = NextBoundary(now.ToUnixTimeMilliseconds()),
                    DailyMaterialPurchases = MaterialIds(rule.ShopType).ToDictionary(id => id, _ => 0u), Slots = []
                };
                state.Slots = DrawShelf(rule, state, world.Profile.Baseline.Role.Level);
                account.PrivateShops ??= [];
                account.PrivateShops.Add(rule.ShopType, state);
                shelfChanged = true;
            }
            else shelfChanged = Settle(state, now);
            var wire = world.ToByteArray();
            var changed = shelfChanged || !wire.AsSpan().SequenceEqual(account.World);
            account.World = wire;
            return (new GetTianqiShopStateResponse { State = View(world, rule, state, now) }, changed);
        }, data => ShopService.TryCaptureStableRead(data, accountId, _clock, out captured));
    }

    public RefreshTianqiShopResponse Refresh(ulong accountId, RefreshTianqiShopRequest request)
    {
        ValidateOperation(request.OpId);
        return new RefreshTianqiShopResponse { Mutation = Mutate(accountId, 199, request.ShopType, request.OpId, request, (world, rule, state) =>
        {
            if (state.FreeTimes != 0) state.FreeTimes--;
            else
            {
                var limit = _catalog.PaidLimitsByVip[world.Profile.Baseline.VipLevel];
                if (state.DailyPaidRefreshes >= limit) throw Reject(ResultCode.ShopPurchaseLimit, "Today's paid private-shop refresh quota is exhausted.");
                var token = world.Inventory.Baseline.Items.SingleOrDefault(item => item.ItemId == PrivateShopCatalog.TokenItemId);
                if (token is not null && token.Quantity != 0) DebitItem(world, PrivateShopCatalog.TokenItemId, 1);
                else DebitCurrency(world, rule.EssenceRewardType, PrivateShopCatalog.RefreshPrice);
                state.DailyPaidRefreshes++;
            }
            state.ShelfRevision = checked(state.ShelfRevision + 1);
            if (state.ShelfRevision > long.MaxValue) throw new OverflowException("Private-shop revision exceeds the native signed64 snapshot boundary.");
            state.Slots = DrawShelf(rule, state, world.Profile.Baseline.Role.Level);
            return null;
        }) };
    }

    public PurchaseTianqiShopItemResponse Purchase(ulong accountId, PurchaseTianqiShopItemRequest request)
    {
        ValidateOperation(request.OpId);
        if (request.Position is < 1 or > 6) throw Reject(ResultCode.BadPayload, "Private-shop purchase position must be1..6.");
        var expectedRevision = PrivateShopProtocol.ExpectedRevision(request);
        return new PurchaseTianqiShopItemResponse { Mutation = Mutate(accountId, 200, request.ShopType, request.OpId, request, (world, rule, state) =>
        {
            if (expectedRevision != state.ShelfRevision)
                throw Reject(ResultCode.RequestConflict, "The displayed private-shop shelf has expired; reload it before buying. No currency was charged.");
            var slot = state.Slots.Single(row => row.Position == request.Position);
            if (slot.Purchased) throw Reject(ResultCode.ShopPurchaseLimit, "This shelf slot was already purchased.");
            var good = rule.Goods[slot.GoodsId];
            if (world.Profile.Baseline.Role.Level < good.MinimumPlayerLevel)
                throw Reject(ResultCode.ActivityUnavailable, "This source private-shop candidate requires player level60.");
            if (good.DailyLimit != 0 && state.DailyMaterialPurchases[good.DefinitionId] >= good.DailyLimit)
                throw Reject(ResultCode.ShopPurchaseLimit, "This private-shop material's daily order was already purchased.");
            DebitCurrency(world, good.MoneyType == 2 ? 3u : rule.EssenceRewardType, good.Price);
            slot.Purchased = true;
            if (good.DailyLimit != 0) state.DailyMaterialPurchases[good.DefinitionId]++;
            return good;
        }) };
    }

    private TianqiShopMutation Mutate(ulong accountId, uint command, uint shopType, ByteString operationId, IMessage request,
        Func<EnterWorldResponse, PrivateShopRule, PrivateShopState, PrivateShopGood?> change)
    {
        var key = $"{accountId}/{command}/{Convert.ToHexString(operationId.Span)}";
        var hash = Convert.ToHexString(SHA256.HashData(request.ToByteArray()));
        return _store.Commit(data =>
        {
            var (account, world, rule, now) = Read(data, accountId, shopType);
            if (account.PrivateShops is null || !account.PrivateShops.TryGetValue(shopType, out var state))
                throw Reject(ResultCode.ActivityUnavailable, "Read the private shop before refreshing or purchasing it.");
            if (data.Operations.TryGetValue(key, out var saved))
            {
                ResourceMigration.ValidateOperationResources(saved); ValidateOperationSource(saved);
                if (saved.PrivateShopRuleVersion is null)
                    throw new InvalidDataException("A committed private-shop mutation is missing its required source receipt.");
                if (saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "Private-shop operation ID was already committed with different parameters.");
                ValidateCommitted(saved, operationId, checked((ushort)command));
                if (saved.PrivateShopAudit!.Good is { } originalGood &&
                    (!rule.Goods.TryGetValue(originalGood.GoodsId, out var sourceGood) || originalGood != sourceGood))
                    throw new InvalidDataException("Committed private-shop quote differs from the published source SKU.");
                var replay = TianqiShopMutation.Parser.ParseFrom(saved.Response);
                if (replay.State.ShopType != shopType || !replay.OpId.Equals(operationId)) throw new InvalidDataException("Private-shop receipt identity differs from its operation.");
                Settle(state, now);
                _rewards.Reconcile(replay.Grant, world);
                replay.State = View(world, rule, state, now); replay.Replayed = true;
                account.World = world.ToByteArray();
                return replay;
            }
            Settle(state, now);
            var good = change(world, rule, state);
            var grant = _rewards.Grant(account, world, _clock.GetUtcNow(), good is null ? [] : [new ResourceRewardSummary
                { RewardType = good.RewardType, DefinitionId = good.DefinitionId, Quantity = good.Quantity }]);
            var result = new TianqiShopMutation { OpId = operationId, State = View(world, rule, state, now), Grant = grant };
            if (good is not null)
            { result.GrantedRewardType = good.RewardType; result.GrantedDefinitionId = good.DefinitionId; result.GrantedQuantity = good.Quantity; }
            account.World = world.ToByteArray();
            data.Operations.Add(key, new OperationRecord
            {
                RequestSha256 = hash, Response = result.ToByteArray(), CommittedAtMs = now.ToUnixTimeMilliseconds(),
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = _resources.SourceSha256,
                PrivateShopRuleVersion = PrivateShopCatalog.Version, PrivateShopSourceSha256 = PrivateShopCatalog.ManifestSha256,
                PrivateShopAudit = new PrivateShopAudit { Command = command, Request = request.ToByteArray(), Good = good }
            });
            return result;
        });
    }

    private (AccountRecord Account, EnterWorldResponse World, PrivateShopRule Rule, DateTimeOffset Now) Read(
        SaveData data, ulong accountId, uint shopType, bool settleResources = true, DateTimeOffset? at = null)
    {
        if (!_catalog.Shops.TryGetValue(shopType, out var rule)) throw Reject(ResultCode.BadPayload, "Only private-shop types1 and2 are published.");
        var account = data.Accounts.SingleOrDefault(row => row.AccountId == accountId)
            ?? throw Reject(ResultCode.InvalidCredentials, "Private-shop account is absent from the save.");
        if (account.World is null) throw Reject(ResultCode.RoleRequired, "Private shops require a role.");
        var world = EnterWorldResponse.Parser.ParseFrom(account.World);
        if (world.Profile.Baseline.Role.Level < rule.OpenLevel) throw Reject(ResultCode.ActivityUnavailable, "The private shop's source feature level has not been reached.");
        if (!_catalog.PaidLimitsByVip.ContainsKey(world.Profile.Baseline.VipLevel)) throw Reject(ResultCode.ActivityUnavailable, "The private-shop source has no quota for this VIP level.");
        ValidateShape(account.PrivateShops);
        foreach (var pair in account.PrivateShops ?? [])
        {
            var source = _catalog.Shops[pair.Key];
            if (pair.Value.Slots.Any(slot => !source.Goods.ContainsKey(slot.GoodsId)))
                throw new InvalidDataException("Private-shop saved shelf contains an unpublished candidate.");
        }
        var now = at ?? _clock.GetUtcNow();
        if (settleResources) ResourceRecovery.SettleCurrent(world, now);
        return (account, world, rule, now);
    }

    private List<PrivateShopSlot> DrawShelf(PrivateShopRule rule, PrivateShopState state, uint level)
    {
        var remaining = rule.Goods.Values.Where(good => good.MinimumPlayerLevel <= level &&
            (good.DailyLimit == 0 || state.DailyMaterialPurchases[good.DefinitionId] < good.DailyLimit)).OrderBy(good => good.GoodsId).ToList();
        if (remaining.Count < 6) throw new InvalidDataException("Private-shop approved eligible pool cannot fill six distinct slots.");
        var slots = new List<PrivateShopSlot>();
        for (uint position = 1; position <= 6; position++)
        {
            PrivateShopGood selected;
            if (rule.ShopType == 1) selected = remaining[Sample(remaining.Count)];
            else
            {
                var weights = rule.QualityWeights.Where(row => (position != 1 || row.Key >= 2) && remaining.Any(good => good.Color == row.Key)).OrderBy(row => row.Key).ToArray();
                var sample = Sample(checked(weights.Sum(row => row.Value))); var color = 0u;
                foreach (var row in weights)
                { if (sample < row.Value) { color = row.Key; break; } sample -= row.Value; }
                var choices = remaining.Where(good => good.Color == color).ToArray();
                selected = choices[Sample(choices.Length)];
            }
            slots.Add(new PrivateShopSlot { Position = position, GoodsId = selected.GoodsId }); remaining.Remove(selected);
        }
        return slots;
    }

    private int Sample(int upper)
    {
        var sample = _draw(upper);
        if (sample < 0 || sample >= upper) throw new InvalidDataException("Private-shop random source returned a value outside its requested interval.");
        return sample;
    }

    private static bool Settle(PrivateShopState state, DateTimeOffset now)
    {
        var day = Day(now); var comparison = string.CompareOrdinal(day, state.BusinessDay);
        var at = now.ToUnixTimeMilliseconds();
        var bucket = state.NextFreeRefreshAtMs - PrivateShopCatalog.IntervalMilliseconds;
        if (comparison < 0 || at < bucket)
            throw new DurableClockBehindException("Private shop refresh bucket", at, bucket);
        if (comparison > 0)
        {
            state.BusinessDay = day; state.DailyPaidRefreshes = 0;
            foreach (var id in state.DailyMaterialPurchases.Keys) state.DailyMaterialPurchases[id] = 0;
        }
        if (at < state.NextFreeRefreshAtMs) return comparison > 0;
        var ticks = checked((at - state.NextFreeRefreshAtMs) / PrivateShopCatalog.IntervalMilliseconds + 1);
        state.FreeTimes = checked((uint)Math.Min(PrivateShopCatalog.FreeLimit, state.FreeTimes + ticks));
        state.NextFreeRefreshAtMs = NextBoundary(at);
        return true;
    }

    private TianqiShopState View(EnterWorldResponse world, PrivateShopRule rule, PrivateShopState state, DateTimeOffset now)
    {
        var limit = _catalog.PaidLimitsByVip[world.Profile.Baseline.VipLevel];
        var result = new TianqiShopState
        {
            ShopType = rule.ShopType, Name = rule.Name, OpenLevel = rule.OpenLevel,
            SelectionMode = rule.ShopType == 1 ? "approved_local_equal_sku_v1" : "approved_local_quality_guarantee_v1",
            PolicyBoundary = "本地已批准报价与抽样；商品保留到手动刷新，旧货架购买请求不会扣款。",
            TitleImagePath = rule.TitleImagePath, EssenceImagePath = rule.EssenceImagePath,
            EssenceRewardType = rule.EssenceRewardType, EssenceName = rule.EssenceName,
            EssenceBalance = Currency(world, rule.EssenceRewardType), RefreshMoney = PrivateShopCatalog.RefreshPrice,
            // The native client subtracts these fields; carry actual usage through expiry in the saved counter.
            DailyPaidRefreshes = Math.Min(state.DailyPaidRefreshes, limit), DailyPaidRefreshLimit = limit,
            FreeTimes = state.FreeTimes, FreeRefreshLimit = PrivateShopCatalog.FreeLimit,
            NextFreeRefreshAtMs = checked((ulong)state.NextFreeRefreshAtMs), RefreshTokenItemId = PrivateShopCatalog.TokenItemId,
            RefreshTokenCount = world.Inventory.Baseline.Items.SingleOrDefault(item => item.ItemId == PrivateShopCatalog.TokenItemId)?.Quantity ?? 0,
            ServerTimeMs = checked((ulong)now.ToUnixTimeMilliseconds())
        };
        foreach (var slot in state.Slots.OrderBy(row => row.Position))
        {
            var good = rule.Goods[slot.GoodsId];
            result.Items.Add(new TianqiShopItem { Position = slot.Position, GoodsId = good.GoodsId, RewardType = good.RewardType,
                DefinitionId = good.DefinitionId, Quantity = good.Quantity, MoneyType = good.MoneyType, Price = good.Price,
                Purchased = slot.Purchased, RecommendationType = good.RecommendationType, Name = good.Name, Color = good.Color, IconPath = good.IconPath });
        }
        if (rule.ShopType == 2) result.MarkedDefinitionIds.Add(world.Formation.Baseline.MarkedAwakeningItemIds);
        return PrivateShopProtocol.WithRevision(result, state.ShelfRevision);
    }

    public static void ValidateShape(IReadOnlyDictionary<uint, PrivateShopState>? shops)
    {
        if (shops is null) return;
        if (shops.Count is < 1 or > 2 || shops.Keys.Any(type => type is not (1 or 2))) throw new InvalidDataException("Private-shop state must contain only explicitly initialized shops1/2.");
        foreach (var (type, state) in shops)
        {
            if (state is null || state.RuleVersion != PrivateShopCatalog.Version || state.SourceSha256 != PrivateShopCatalog.ManifestSha256 ||
                state.ShelfRevision is 0 or > long.MaxValue || !HasValidRefreshCursor(state) ||
                state.FreeTimes > PrivateShopCatalog.FreeLimit || state.DailyPaidRefreshes > 460 || state.Slots is null || state.Slots.Count != 6 ||
                !state.Slots.Select(slot => slot.Position).Order().SequenceEqual(new uint[] { 1, 2, 3, 4, 5, 6 }) ||
                state.Slots.Any(slot => slot.GoodsId == 0) || state.Slots.Select(slot => slot.GoodsId).Distinct().Count() != 6 ||
                state.DailyMaterialPurchases is null || !state.DailyMaterialPurchases.Keys.Order().SequenceEqual(MaterialIds(type)) ||
                state.DailyMaterialPurchases.Values.Any(count => count > 1))
                throw new InvalidDataException($"Private-shop{type} source/version, quota, recovery boundary or six-slot persisted shape is invalid.");
        }
    }

    private static bool HasValidRefreshCursor(PrivateShopState state)
    {
        var next = state.NextFreeRefreshAtMs;
        if (next <= 0 || next % PrivateShopCatalog.IntervalMilliseconds != 0) return false;
        var bucket = next - PrivateShopCatalog.IntervalMilliseconds;
        // UTC+8 midnight is aligned to the two-hour UTC buckets, so both durable cursors share a local day.
        return bucket <= DateTimeOffset.MaxValue.AddHours(-8).ToUnixTimeMilliseconds() &&
            Day(DateTimeOffset.FromUnixTimeMilliseconds(bucket)) == state.BusinessDay;
    }

    public static void ValidateOperationSource(OperationRecord operation)
    {
        if (operation.PrivateShopRuleVersion is null && operation.PrivateShopSourceSha256 is null && operation.PrivateShopAudit is null) return;
        if (operation.PrivateShopRuleVersion != PrivateShopCatalog.Version || operation.PrivateShopSourceSha256 != PrivateShopCatalog.ManifestSha256 ||
            operation.PrivateShopAudit is not { Command: 199 or 200, Request.Length: > 0 } audit ||
            Convert.ToHexString(SHA256.HashData(audit.Request)) != operation.RequestSha256)
            throw new InvalidDataException("Private-shop operation has an unknown or incomplete source pair.");
        var mutation = TianqiShopMutation.Parser.ParseFrom(operation.Response);
        if (mutation.OpId.Length != 16 || mutation.State is null || mutation.Grant is null || mutation.State.ShopType is not (1 or 2) ||
            mutation.State.Items.Count != 6 || mutation.Replayed ||
            !mutation.State.Items.Select(item => item.Position).Order().SequenceEqual(new uint[] {1,2,3,4,5,6}) ||
            mutation.State.Items.Select(item => item.GoodsId).Distinct().Count() != 6 || mutation.State.Items.Any(item => item.GoodsId == 0) ||
            mutation.Grant.VipExperience != 0 || mutation.Grant.VipLevel != 0 || mutation.Grant.EquipmentUpserts.Count != 0 ||
            mutation.Grant.GrantedEquipment.Count != 0 || mutation.Grant.SoulBoneUpserts.Count != 0)
            throw new InvalidDataException("Committed private-shop receipt has an invalid original mutation shape.");
        var revision = PrivateShopProtocol.ShelfRevision(mutation.State);
        if (audit.Command == 199)
        {
            var request = RefreshTianqiShopRequest.Parser.ParseFrom(audit.Request);
            if (request.OpId != mutation.OpId || request.ShopType != mutation.State.ShopType || audit.Good is not null ||
                mutation.State.Items.Any(item => item.Purchased) || mutation.GrantedRewardType != 0 || mutation.GrantedDefinitionId != 0 ||
                mutation.GrantedQuantity != 0 || mutation.Grant.Rewards.Count != 0 || mutation.Grant.HeroUpserts.Count != 0 || mutation.Grant.GrantedHeroes.Count != 0)
                throw new InvalidDataException("Committed refresh receipt contains a purchase or mismatched original request.");
            return;
        }
        var purchase = PurchaseTianqiShopItemRequest.Parser.ParseFrom(audit.Request);
        var good = audit.Good ?? throw new InvalidDataException("Committed private purchase lacks its original source quote.");
        if (purchase.OpId != mutation.OpId || purchase.ShopType != mutation.State.ShopType || purchase.Position is < 1 or > 6 ||
            PrivateShopProtocol.ExpectedRevision(purchase) != revision || good.GoodsId == 0 || good.Price == 0 || good.Quantity == 0 ||
            good.RewardType is not (1 or 4) || good.DefinitionId == 0 || good.MoneyType is not (2 or 3))
            throw new InvalidDataException("Committed private purchase identity, revision or quote is invalid.");
        var selected = mutation.State.Items.Single(item => item.Position == purchase.Position);
        var grant = mutation.Grant;
        if (!selected.Purchased || selected.GoodsId != good.GoodsId || selected.RewardType != good.RewardType ||
            selected.DefinitionId != good.DefinitionId || selected.Quantity != good.Quantity || selected.MoneyType != good.MoneyType ||
            selected.Price != good.Price || selected.Color != good.Color || selected.Name != good.Name || selected.IconPath != good.IconPath ||
            selected.RecommendationType != good.RecommendationType || mutation.GrantedRewardType != good.RewardType ||
            mutation.GrantedDefinitionId != good.DefinitionId || mutation.GrantedQuantity != good.Quantity || grant.Rewards.Count != 1 ||
            grant.Rewards[0].RewardType != good.RewardType || grant.Rewards[0].DefinitionId != good.DefinitionId || grant.Rewards[0].Quantity != good.Quantity ||
            grant.HeroUpserts.Count != (good.RewardType == 1 ? (long)good.Quantity : 0) ||
            grant.GrantedHeroes.Count != grant.HeroUpserts.Count || grant.HeroUpserts.Any(hero => hero.HeroInstanceId <= 1 || hero.HeroDefinitionId != good.DefinitionId) ||
            grant.HeroUpserts.Select(hero => hero.HeroInstanceId).Distinct().Count() != grant.HeroUpserts.Count ||
            !grant.GrantedHeroes.Select(hero => (hero.HeroInstanceId, hero.HeroDefinitionId, hero.Level)).OrderBy(hero => hero.HeroInstanceId)
                .SequenceEqual(grant.HeroUpserts.Select(hero => (hero.HeroInstanceId, hero.HeroDefinitionId, hero.Level)).OrderBy(hero => hero.HeroInstanceId)))
            throw new InvalidDataException("Committed private-shop displayed quote, actual grant and instance evidence disagree.");
    }

    public static void ValidateCommitted(OperationRecord operation, ByteString operationId, ushort command)
    {
        ValidateOperationSource(operation);
        if (operation.PrivateShopAudit is not { } audit || audit.Command != command ||
            TianqiShopMutation.Parser.ParseFrom(operation.Response).OpId != operationId)
            throw new InvalidDataException("Private-shop receipt does not match its ledger command and operation ID.");
    }

    private static uint[] MaterialIds(uint type) => type == 1 ? [40004, 40005] : [40043];
    private static string Day(DateTimeOffset now) => now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static long NextBoundary(long now) => checked((now / PrivateShopCatalog.IntervalMilliseconds + 1) * PrivateShopCatalog.IntervalMilliseconds);
    private static ulong Currency(EnterWorldResponse world, uint id) => world.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == id)?.Balance ?? 0;
    private static void DebitCurrency(EnterWorldResponse world, uint id, ulong amount)
    {
        if (Currency(world, id) < amount) throw Reject(ResultCode.ShopCurrencyNotEnough, "The private shop's quoted currency is insufficient.");
        world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == id).Balance -= amount;
    }
    private static void DebitItem(EnterWorldResponse world, uint id, ulong amount)
    {
        var item = world.Inventory.Baseline.Items.Single(row => row.ItemId == id); item.Quantity -= amount;
        if (item.Quantity == 0) world.Inventory.Baseline.Items.Remove(item);
    }
    private static void ValidateOperation(ByteString operationId)
    { if (operationId.Length != 16) throw Reject(ResultCode.BadPayload, "Private-shop mutation requires a16-byte operation ID."); }
    private static CommandRejectedException Reject(ResultCode code, string detail) => new(code, detail);
}
