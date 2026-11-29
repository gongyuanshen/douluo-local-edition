using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ShopService
{
    private readonly LocalStore _store;
    private readonly TimeProvider _clock;
    private readonly ShopCatalog _catalog;
    private readonly Dictionary<uint, ShopRuntimeOffer> _offers;
    private readonly ShopRuntimeOffer[] _ancientOffers;
    private readonly ClientItemDefinition[] _items;
    private readonly HashSet<uint> _itemIds;
    private readonly ShopRuntimeConfig _config;
    private readonly ShopRuntimeConfig _beforeTemporaryVipSupplyConfig;
    private readonly ShopRuntimeConfig _beforePermanentDressSupplyConfig;
    private readonly ShopRuntimeConfig _beforeTimedDressSupplyConfig;
    private readonly ShopRuntimeConfig _beforeLuckyDrawSupplyConfig;
    private readonly ShopRuntimeConfig _beforeFestivalSendSupplyConfig;
    private readonly BanxiaResourceCatalog _resources;
    private readonly BanxiaShopCatalog _energyShop;
    private readonly NormalShopCatalog _normalShops;
    private readonly AcquisitionRewards _rewards;
    private readonly Lazy<ArenaService> _arena;
    private readonly Lazy<SoulCoreService> _cores;
    private readonly Lazy<ForbiddenService> _forbidden;
    public InventoryService Inventory { get; }
    public RecruitService Recruitment { get; }
    public Func<bool>? IsPeakArenaShopEnabled { get; set; }
    public Func<bool>? IsCrossHegemonyShopEnabled { get; set; }

    public ShopService(LocalStore store, TimeProvider clock, string shopCatalogPath, string itemCatalogPath)
    {
        _store = store;
        _clock = clock;
        _resources = new BanxiaResourceCatalog(Path.GetDirectoryName(Path.GetFullPath(shopCatalogPath))!);
        var shopBytes = _resources.ReadCatalog("ShopCatalog.bytes");
        var itemBytes = File.ReadAllBytes(itemCatalogPath);
        if (!Convert.ToHexString(SHA256.HashData(itemBytes)).Equals("B3781DFC29DACDE1F9D2429D7D8DE9301633D2CBE1E76221F3635B6FA22B1D88", StringComparison.Ordinal))
            throw new InvalidDataException("Item catalog does not match the verified APK catalog.");
        _catalog = ShopCatalog.Parser.ParseFrom(shopBytes);
        _energyShop = new BanxiaShopCatalog(Path.GetDirectoryName(Path.GetFullPath(shopCatalogPath))!);
        _items = ClientItemCatalog.Parser.ParseFrom(itemBytes).Definitions
            .Concat(new SixBoxDependencyCatalog(Path.GetDirectoryName(Path.GetFullPath(shopCatalogPath))!).Definitions)
            .Concat(new TitleSourceGiftCatalog(Path.GetDirectoryName(Path.GetFullPath(shopCatalogPath))!).Definitions)
            .OrderBy(item => item.DefinitionId).ToArray();
        _itemIds = _items.Select(item => item.DefinitionId).ToHashSet();
        Inventory = new InventoryService(store, clock, Path.GetDirectoryName(Path.GetFullPath(shopCatalogPath))!);
        var catalogRoot = Path.GetDirectoryName(Path.GetFullPath(shopCatalogPath))!;
        _arena = new(() => new(_store, _clock, catalogRoot));
        _cores=new(()=>new(_store,_clock,catalogRoot));
        _forbidden = new(() => new(_store, _clock, catalogRoot));
        _normalShops = new NormalShopCatalog(catalogRoot);
        _rewards = new AcquisitionRewards(catalogRoot);
        _offers = new Dictionary<uint, ShopRuntimeOffer>();
        Recruitment = new RecruitService(store, clock, catalogRoot,
            new HeroGrowth(Path.Combine(catalogRoot, "formation-catalog.json"), Path.Combine(catalogRoot, "partner-development-catalog.json")));
        _config = new ShopRuntimeConfig();
        _config.RecruitPools.Add(new RecruitCatalog(Path.GetDirectoryName(Path.GetFullPath(shopCatalogPath))!).Pools.Values.Select(pool => pool.Runtime()));
        foreach (var id in new[] { 40003u, 40002u })
        {
            var offer = _catalog.Offers.Single(row => row.OfferId == id);
            var runtimeOffer = new ShopRuntimeOffer
            {
                OfferId = offer.OfferId, Reward = offer.Reward.Clone(), Enabled = true,
                ShopKey = offer.ShopKey, OriginalShopType = offer.OriginalShopType,
                Tab = offer.Tab, SortWeight = offer.SortWeight, MinimumPlayerLevel = offer.MinimumPlayerLevel,
                Condition = offer.Condition, DailyLimit = offer.DailyLimit, TotalLimit = offer.TotalLimit
            };
            runtimeOffer.Costs.Add(offer.Costs.Select(cost => cost.Clone()));
            runtimeOffer.PriceSchedule.Add(id == 40002 ? _energyShop.Prices : offer.PriceSchedule);
            _offers.Add(id, runtimeOffer);
        }
        foreach (var row in _normalShops.Offers.Values)
        {
            var offer = row.Runtime.Clone();
            offer.PriceSchedule.Add(row.Prices);
            _rewards.Validate([new ResourceRewardSummary { RewardType = offer.Reward.RewardType,
                DefinitionId = offer.Reward.DefinitionId, Quantity = offer.Reward.Quantity }]);
            _offers.Add(offer.OfferId, offer);
        }
        _config.Offers.Add(_offers.Values
            .Where(offer => !PeakArenaCatalog.IsShopOffer(offer.OfferId) && !CrossServerHegemonyCatalog.IsShopOffer(offer.OfferId))
            .Select(offer => offer.Clone()));
        // Historical SoulCore201 receipts signed the complete pre-supply composition, not today's catalog.
        _beforeFestivalSendSupplyConfig = _config.Clone();
        foreach (var source in FestivalSendSupplyCatalog.Offers) _beforeFestivalSendSupplyConfig.Offers.Remove(_beforeFestivalSendSupplyConfig.Offers.Single(x => x.OfferId == source.Runtime.OfferId));
        _beforeLuckyDrawSupplyConfig = _beforeFestivalSendSupplyConfig.Clone();
        foreach (var source in LuckyDrawSupplyCatalog.Offers) _beforeLuckyDrawSupplyConfig.Offers.Remove(_beforeLuckyDrawSupplyConfig.Offers.Single(x => x.OfferId == source.Runtime.OfferId));
        _beforeTimedDressSupplyConfig = _beforeLuckyDrawSupplyConfig.Clone();
        foreach (var source in TimedDressSupplyCatalog.Offers) _beforeTimedDressSupplyConfig.Offers.Remove(_beforeTimedDressSupplyConfig.Offers.Single(x => x.OfferId == source.Runtime.OfferId));
        _beforePermanentDressSupplyConfig = _beforeTimedDressSupplyConfig.Clone();
        foreach (var source in PermanentDressSupplyCatalog.Shared.Offers)
            _beforePermanentDressSupplyConfig.Offers.Remove(_beforePermanentDressSupplyConfig.Offers.Single(offer => offer.OfferId == source.Runtime.OfferId));
        _beforeTemporaryVipSupplyConfig = _beforePermanentDressSupplyConfig.Clone();
        foreach (var source in TemporaryVipSupplyCatalog.Shared.Offers)
            _beforeTemporaryVipSupplyConfig.Offers.Remove(_beforeTemporaryVipSupplyConfig.Offers.Single(offer => offer.OfferId == source.Runtime.OfferId));
        _ancientOffers = AncientDragonShopCatalog.Load(shopCatalogPath);
        foreach (var offer in _ancientOffers)
        {
            _rewards.Validate([new ResourceRewardSummary { RewardType = offer.Reward.RewardType,
                DefinitionId = offer.Reward.DefinitionId, Quantity = offer.Reward.Quantity }]);
            _offers.Add(offer.OfferId, offer);
        }
    }

    public GetShopConfigResponse GetConfig(ulong accountId)
    {
        // Feature rows are a wire-only overlay. Keep signed SoulCore201
        // publication inputs identical on replay, and never take the cross lock
        // inside a home-store transaction (the settlement order is cross -> home).
        bool peak = IsPeakArenaShopEnabled?.Invoke() == true;
        bool hegemony = IsCrossHegemonyShopEnabled?.Invoke() == true;
        if (_store.ReadUnsettledProjection(data => RequireRole(data, accountId).SoulCore is not null))
            return _cores.Value.ReadShop(accountId, this, AddLiveOffers);

        DateTimeOffset? captured = null;
        return _store.ResolveShopRead(data =>
        {
            var account = RequireRole(data, accountId);
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            var now = captured ?? throw new InvalidOperationException("Stable shop projection has no captured business time.");
            if (!PrepareUnchangedProjection(account, world, now)) return null;
            var projected = ProjectConfig(account, world);
            AddLiveOffers(projected, world, now);
            return projected;
        }, data =>
        {
            var account = RequireRole(data, accountId);
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            var now = captured ?? _clock.GetUtcNow();
            var recruitDay = account.RecruitU06?.BusinessDay;
            ResourceRecovery.Settle(world, now);
            ResetBusinessDay(world.Shop.Baseline, now);
            RecruitU06Service.Settle(account, world, now);
            var wire = world.ToByteArray();
            var changed = recruitDay != account.RecruitU06?.BusinessDay || !wire.AsSpan().SequenceEqual(account.World);
            account.World = wire;
            var projected = ProjectConfig(account, world);
            AddLiveOffers(projected, world, now);
            return (projected, changed);
        }, data => TryCaptureStableRead(data, accountId, _clock, out captured));

        void AddLiveOffers(GetShopConfigResponse projected, EnterWorldResponse world, DateTimeOffset now)
        {
            // B06: VIP gift tiers are a wire-only overlay so signed SoulCore201 publication inputs stay unchanged.
            projected.Config.VipGifts.Add(RuntimeVipGifts());
            if (peak)
                projected.Config.Offers.Add(PeakArenaCatalog.OfferIds.Select(id => _offers[id].Clone()));
            if (hegemony)
                projected.Config.Offers.Add(CrossServerHegemonyCatalog.NewOfferIds.Select(id => _offers[id].Clone()));
            bool enabled = AncientDragonShopCatalog.IsOpen(world, now);
            foreach (var source in _ancientOffers)
            {
                var offer = source.Clone();
                offer.Enabled = enabled;
                projected.Config.Offers.Add(offer);
            }
        }
    }
    internal static bool TryCaptureStableRead(SaveData data, ulong accountId, TimeProvider clock, out DateTimeOffset? captured)
    {
        captured = null;
        if (data.Accounts.SingleOrDefault(row => row.AccountId == accountId)?.World is not { } wire) return false;
        var now = clock.GetUtcNow();
        captured = now;
        var at = now.ToUnixTimeMilliseconds();
        return at >= 0 && WorldService.ReadSavedWorldDomains(wire, [EnterWorldResponse.ReadyFieldNumber]).Ready?.ServerTimeMs == (ulong)at;
    }

    internal static bool PrepareUnchangedProjection(AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        // Resource observation is durable even when no balance tick is due.
        if (world.Ready.ServerTimeMs != checked((ulong)now.ToUnixTimeMilliseconds()) ||
            account.RecruitU06 is { } u06 && u06.BusinessDay != RecruitU06Service.Day(now)) return false;
        ResourceRecovery.Settle(world, now);
        ResetBusinessDay(world.Shop.Baseline, now);
        RecruitU06Service.Settle(account, world, now);
        return world.ToByteArray().AsSpan().SequenceEqual(account.World);
    }

    internal GetShopConfigResponse ProjectConfig(AccountRecord account,EnterWorldResponse world) => ProjectSourceConfig(account, world, _config);
    internal GetShopConfigResponse ProjectConfigBeforeFestivalSendSupply(AccountRecord account, EnterWorldResponse world) => ProjectSourceConfig(account, world, _beforeFestivalSendSupplyConfig);
    internal GetShopConfigResponse ProjectConfigBeforeLuckyDrawSupply(AccountRecord account, EnterWorldResponse world) => ProjectSourceConfig(account, world, _beforeLuckyDrawSupplyConfig);
    internal GetShopConfigResponse ProjectConfigBeforeTimedDressSupply(AccountRecord account, EnterWorldResponse world) => ProjectSourceConfig(account, world, _beforeTimedDressSupplyConfig);
    internal GetShopConfigResponse ProjectConfigBeforePermanentDressSupply(AccountRecord account, EnterWorldResponse world) => ProjectSourceConfig(account, world, _beforePermanentDressSupplyConfig);
    internal GetShopConfigResponse ProjectConfigBeforeTemporaryVipSupply(AccountRecord account,EnterWorldResponse world) =>
        ProjectSourceConfig(account, world, _beforeTemporaryVipSupplyConfig);
    private GetShopConfigResponse ProjectSourceConfig(AccountRecord account,EnterWorldResponse world,ShopRuntimeConfig source)
    {
        var config = source.Clone();
        if(world.Shop.Baseline.RecruitPools.Any(row=>row.PoolId==3)){config.RecruitPools.Add(Recruitment.U06.Catalog.Runtime());}
        foreach (var offer in config.Offers.Where(row => row.PriceSchedule.Count != 0))
        {
            if (PermanentDressSupplyCatalog.IsOffer(offer.OfferId) || TimedDressSupplyCatalog.IsOffer(offer.OfferId)) continue;
            offer.DailyLimit = MaximumPurchases(offer.OfferId, world.Profile.Baseline.VipLevel);
            // The original shop store derives its displayed quota from this array's length.
            offer.PriceSchedule.Clear();
            offer.PriceSchedule.Add(_offers[offer.OfferId].PriceSchedule.Take(checked((int)offer.DailyLimit)));
        }
        foreach (var existing in config.Offers.Where(row => ArenaService.IsArenaOffer(row.OfferId)).ToArray()) config.Offers.Remove(existing);
        config.Offers.Add(_arena.Value.Catalog.RuntimeOffers());
        foreach(var offer in config.Offers.Where(x=>SoulCoreCatalog.IsScoreOffer(x.OfferId)))offer.Enabled=account.SoulCore is not null;
        return new GetShopConfigResponse { Config = config, Shop = world.Shop.Clone() };
    }

    public PurchaseShopItemResponse Purchase(ulong accountId, PurchaseShopItemRequest request)
    {
        if (request.OpId.Length != 16 || request.OfferId == 0 || request.Quantity == 0)
            throw new CommandRejectedException(ResultCode.BadPayload, "Purchase requires a 16-byte operation ID, offer ID and positive quantity.");
        if (TimedDressSupplyCatalog.IsOffer(request.OfferId) && (request.Quantity != 1 || !request.Equals(new PurchaseShopItemRequest { OpId = request.OpId, OfferId = request.OfferId, Quantity = 1 })))
            throw new CommandRejectedException(ResultCode.BadPayload, "Timed dress supply requires one card and canonical request.");
        if (LuckyDrawSupplyCatalog.IsOffer(request.OfferId) && (request.Quantity > LuckyDrawSupplyCatalog.Offer(request.OfferId).Runtime.DailyLimit || !request.Equals(new PurchaseShopItemRequest { OpId = request.OpId, OfferId = request.OfferId, Quantity = request.Quantity })))
            throw new CommandRejectedException(ResultCode.BadPayload, "LuckyDraw supply requires a positive quantity within daily limit and canonical request.");
        if (FestivalSendSupplyCatalog.IsOffer(request.OfferId) && (request.Quantity > FestivalSendSupplyCatalog.Offer(request.OfferId).Runtime.DailyLimit || !request.Equals(new PurchaseShopItemRequest { OpId = request.OpId, OfferId = request.OfferId, Quantity = request.Quantity })))
            throw new CommandRejectedException(ResultCode.BadPayload, "Festival-send supply requires a positive quantity within daily limit and canonical request.");
        if (PermanentDressSupplyCatalog.IsOffer(request.OfferId) && (request.Quantity != 1 || !request.Equals(new PurchaseShopItemRequest { OpId = request.OpId, OfferId = request.OfferId, Quantity = 1 })))
            throw new CommandRejectedException(ResultCode.BadPayload, "Permanent dress supply requires exactly one item and canonical request.");
        if (TemporaryVipSupplyCatalog.IsOffer(request.OfferId) && (request.Quantity != 1 ||
            !request.Equals(new PurchaseShopItemRequest { OpId = request.OpId, OfferId = request.OfferId, Quantity = 1 })))
            throw new CommandRejectedException(ResultCode.BadPayload, "临时VIP卡商品每次购买一张，并使用完整规范请求。");
        if(request.OfferId==62040712 && request.Quantity!=1)
            throw new CommandRejectedException(ResultCode.BadPayload,"The approved god-quench stone offer accepts one stone per purchase.");
        if (ArenaService.IsArenaOffer(request.OfferId)) return _arena.Value.PurchaseViaShop(accountId, request);
        if (SoulCoreCatalog.IsScoreOffer(request.OfferId))return _cores.Value.PurchaseScore(accountId,request,this);
        if (PeakArenaCatalog.IsShopOffer(request.OfferId) && IsPeakArenaShopEnabled?.Invoke() != true)
            throw new CommandRejectedException(ResultCode.ActivityUnavailable, "巅峰斗魂场荣誉商店尚未启用。");
        if (CrossServerHegemonyCatalog.IsShopOffer(request.OfferId) && IsCrossHegemonyShopEnabled?.Invoke() != true)
            throw new CommandRejectedException(ResultCode.ActivityUnavailable, "跨服争霸商店新增兑换尚未启用。");
        var key = $"{accountId}/{(uint)CommandId.PurchaseShopItem}/{Convert.ToHexString(request.OpId.Span)}";
        var requestHash = Convert.ToHexString(SHA256.HashData(request.ToByteArray()));
        bool ancient = AncientDragonShopCatalog.IsOffer(request.OfferId);
        var forbidden = ForbiddenShopCatalog.IsOffer(request.OfferId);
        return forbidden
            ? _store.CommitWithForbiddenShopKeys(accountId, (data, published, keys) => Purchase(data, published, keys))
            : _store.Commit(data => Purchase(data, null, []));

        PurchaseShopItemResponse Purchase(SaveData data, SaveData? published, IReadOnlyList<string> ownerKeys)
        {
            var account = RequireRole(data, accountId);
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            if (published is not null) _forbidden.Value.ValidateShopPurchaseEntrance(published, data, account, world, ownerKeys);
            var now = _clock.GetUtcNow();
            ResourceRecovery.Settle(world, now);
            if (data.Operations.TryGetValue(key, out var committed))
            {
                ResourceMigration.ValidateOperationResources(committed);
                BanxiaShopCatalog.ValidateOperationSource(committed.ShopRuleVersion, committed.ShopSourceSha256);
                NormalShopCatalog.ValidateOperationSource(committed.NormalShopRuleVersion, committed.NormalShopSourceSha256);
                if (committed.RequestSha256 != requestHash)
                    throw new CommandRejectedException(ResultCode.RequestConflict, "Purchase operation ID was committed with different parameters.");
                ResetBusinessDay(world.Shop.Baseline, now);
                account.World = world.ToByteArray();
                var replay = PurchaseShopItemResponse.Parser.ParseFrom(committed.Response);
                if ((_normalShops.Offers.ContainsKey(request.OfferId) || request.OfferId == HeartMethodShopCatalog.OfferId) && committed.NormalShopRuleVersion is null)
                    throw new InvalidDataException("A normal-shop receipt is missing its required source identity.");
                if (ancient && (committed.NormalShopRuleVersion != AncientDragonShopCatalog.Version ||
                    committed.NormalShopSourceSha256 != AncientDragonShopCatalog.SourceSha256))
                    throw new InvalidDataException("An ancient-dragon shop receipt does not match its frozen source.");
                if (committed.ForbiddenReceipt?.Command == 68)
                    _forbidden.Value.ReconcileShopPurchase(account, world, committed, replay);
                else
                {
                    if (committed.NormalShopRuleVersion == ForbiddenShopCatalog.Version)
                        throw new InvalidDataException("A full forbidden-shop purchase is missing its complete canonical receipt.");
                    Reconcile(replay.Mutation, world);
                }
                if (published is not null) _forbidden.Value.ValidateAndRecordShopPurchase(data, account, world, ownerKeys, null);
                replay.Mutation.Replayed = true;
                return replay;
            }
            if (!_offers.TryGetValue(request.OfferId, out var offer))
                throw new CommandRejectedException(ResultCode.UnsupportedCommand, $"Offer {request.OfferId} is not implemented by the local server.");
            if (ancient)
            {
                if (!AncientDragonShopCatalog.IsOpen(world, now))
                    throw new CommandRejectedException(ResultCode.ActivityUnavailable, "古龙商店仅在达到100级并处于龙王秘宝抽取期或结算期时开放。");
                if (request.Quantity > offer.DailyLimit)
                    throw new CommandRejectedException(ResultCode.ShopPurchaseLimit, "兑换数量超过此商品的每日限额。");
            }

            ResetBusinessDay(world.Shop.Baseline, now);
            AccountRecord? forbiddenBefore = null;
            if (ForbiddenShopCatalog.IsOffer(offer.OfferId))
                forbiddenBefore = _forbidden.Value.PrepareShopPurchase(data, account, world, offer);
            byte[]? timedBefore = null;
            if (TimedDressSupplyCatalog.IsOffer(offer.OfferId)) { account.World = world.ToByteArray(); timedBefore = JsonSerializer.SerializeToUtf8Bytes(account); }
            byte[]? luckyDrawBefore = null;
            if (LuckyDrawSupplyCatalog.IsOffer(offer.OfferId)) { account.World = world.ToByteArray(); luckyDrawBefore = JsonSerializer.SerializeToUtf8Bytes(account); }
            byte[]? festivalSendBefore = null;
            if (FestivalSendSupplyCatalog.IsOffer(offer.OfferId)) { account.World = world.ToByteArray(); festivalSendBefore = JsonSerializer.SerializeToUtf8Bytes(account); }
            byte[]? dressBefore = null;
            if (PermanentDressSupplyCatalog.IsOffer(offer.OfferId)) { account.World = world.ToByteArray(); dressBefore = JsonSerializer.SerializeToUtf8Bytes(account); }
            byte[]? supplyBefore = null;
            if (TemporaryVipSupplyCatalog.IsOffer(offer.OfferId))
            {
                account.World = world.ToByteArray();
                supplyBefore = JsonSerializer.SerializeToUtf8Bytes(account);
            }
            var (response, grant) = ApplySourcePurchase(account,world,request,offer,now);
            if (luckyDrawBefore is not null && LuckyDrawMigration.IsActivated(data))
                LuckyDrawService.RefreshHome(data, world, now);
            var taskCounter = PurchaseCounter(offer.OfferId);
            account.World = world.ToByteArray();
            var operation = new OperationRecord
            {
                RequestSha256 = requestHash, Response = response.ToByteArray(), CommittedAtMs = now.ToUnixTimeMilliseconds(),
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = _resources.SourceSha256,
                TaskRuleVersion = taskCounter is null ? null : TaskCatalog.Version,
                TaskSourceSha256 = taskCounter is null ? null : TaskCatalog.ManifestSha256,
                NormalShopRuleVersion = ancient ? AncientDragonShopCatalog.Version : offer.OfferId == HeartMethodShopCatalog.OfferId ? HeartMethodShopCatalog.Version : _normalShops.Offers.TryGetValue(offer.OfferId, out var normal) ? normal.RuleVersion : null,
                NormalShopSourceSha256 = ancient ? AncientDragonShopCatalog.SourceSha256 : offer.OfferId == HeartMethodShopCatalog.OfferId ? HeartMethodShopCatalog.SourceSha256 : _normalShops.Offers.TryGetValue(offer.OfferId, out var normalSource) ? normalSource.SourceSha256 : null,
                ShopRuleVersion = offer.OfferId == 40002 ? BanxiaShopCatalog.Version : null,
                ShopSourceSha256 = offer.OfferId == 40002 ? BanxiaShopCatalog.ManifestSha256 : null
            };
            if (festivalSendBefore is not null)
            {
                operation.ReceiptFormat = FestivalSendSupplyCatalog.Version;
                operation.FestivalSendSupplyPurchase = new(request.OfferId, request.Quantity, festivalSendBefore, FormationReceiptPolicy.Hash(account.World), FormationReceiptPolicy.Hash(account.PartnerState!));
                FestivalSendSupplyCatalog.ValidateOperation(operation, key, 68);
            }
            if (luckyDrawBefore is not null)
            {
                operation.ReceiptFormat = LuckyDrawSupplyCatalog.Version;
                operation.LuckyDrawSupplyPurchase = new(request.OfferId, request.Quantity, luckyDrawBefore, FormationReceiptPolicy.Hash(account.World), FormationReceiptPolicy.Hash(account.PartnerState!));
                LuckyDrawSupplyCatalog.ValidateOperation(operation, key, 68);
            }
            if (timedBefore is not null)
            {
                operation.ReceiptFormat = TimedDressSupplyCatalog.Version;
                operation.TimedDressSupplyPurchase = new(request.OfferId, timedBefore, FormationReceiptPolicy.Hash(account.World), FormationReceiptPolicy.Hash(account.PartnerState!));
                TimedDressSupplyCatalog.ValidateOperation(operation, key, 68);
            }
            if (dressBefore is not null)
            {
                operation.ReceiptFormat = PermanentDressSupplyCatalog.Version;
                operation.PermanentDressSupplyPurchase = new(request.OfferId, dressBefore, FormationReceiptPolicy.Hash(account.World), FormationReceiptPolicy.Hash(account.PartnerState!));
                PermanentDressSupplyCatalog.ValidateOperation(operation, key, 68);
            }
            if (supplyBefore is not null)
            {
                operation.ReceiptFormat = TemporaryVipSupplyCatalog.Version;
                operation.TemporaryVipSupplyPurchase = new(request.OfferId, supplyBefore, FormationReceiptPolicy.Hash(account.World), FormationReceiptPolicy.Hash(account.PartnerState!));
                TemporaryVipSupplyCatalog.ValidateOperation(operation, key, 68);
            }
            if (forbiddenBefore is not null)
                _forbidden.Value.CompleteShopPurchase(data, account, world, forbiddenBefore, request, response, grant, operation);
            data.Operations.Add(key, operation);
            if (forbiddenBefore is not null)
            {
                _store.RegisterFinalReceipt(data, key, operation);
                _forbidden.Value.ValidateAndRecordShopPurchase(data, account, world, ownerKeys, (key, operation));
            }
            else if (supplyBefore is not null || dressBefore is not null || timedBefore is not null || luckyDrawBefore is not null || festivalSendBefore is not null)
                _store.RegisterFinalReceipt(data, key, operation);
            return response;
        }
    }

    internal (PurchaseShopItemResponse Response, ResourceGrantCommit Grant) ApplySourcePurchase(AccountRecord account,EnterWorldResponse world,PurchaseShopItemRequest request,ShopRuntimeOffer offer,DateTimeOffset now)
    {
        ResetBusinessDay(world.Shop.Baseline, now);
        if (world.Profile.Baseline.Role.Level < offer.MinimumPlayerLevel)
            throw new CommandRejectedException(ResultCode.ActivityUnavailable, "The player has not reached this offer's source level requirement.");
        var purchase = world.Shop.Baseline.Purchases.SingleOrDefault(row => row.OfferId == offer.OfferId);
        var purchased = purchase?.Purchased ?? 0;
        var dailyLimit = PermanentDressSupplyCatalog.IsOffer(offer.OfferId) ? 0 : offer.PriceSchedule.Count == 0 ? offer.DailyLimit : MaximumPurchases(offer.OfferId, world.Profile.Baseline.VipLevel);
        var newPurchased = checked(purchased + request.Quantity);
        var newTotal = checked((purchase?.TotalPurchased ?? 0) + request.Quantity);
        if (dailyLimit != 0 && newPurchased > dailyLimit || offer.TotalLimit != 0 && newTotal > offer.TotalLimit)
            throw new CommandRejectedException(ResultCode.ShopPurchaseLimit, "Purchase exceeds the source daily or lifetime quota.");
        var costs = new List<ShopCostDefinition>();
        if (offer.PriceSchedule.Count != 0)
        {
            ulong price = 0;
            for (var index = purchased; index < newPurchased; index++) price = checked(price + offer.PriceSchedule[(int)index]);
            costs.Add(new ShopCostDefinition { RewardType = 95, Quantity = price });
        }
        else costs.AddRange(offer.Costs.Select(cost => new ShopCostDefinition
            { RewardType = cost.RewardType, DefinitionId = cost.DefinitionId, Quantity = checked(cost.Quantity * request.Quantity) }));
        foreach (var cost in costs)
        {
            var balance = cost.RewardType == 4
                ? world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == cost.DefinitionId)?.Quantity ?? 0
                : world.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == ShopCurrency(cost.RewardType))?.Balance ?? 0;
            if (balance < cost.Quantity)
                throw new CommandRejectedException(ResultCode.ShopCurrencyNotEnough, "Purchase has insufficient source currency or materials.");
        }
        var rewardQuantity = checked(offer.Reward.Quantity * request.Quantity);
        var taskCounter = PurchaseCounter(offer.OfferId);
        if (taskCounter is not null) DailyTaskService.EnsureDay(account, world, now);
        foreach (var cost in costs)
            if (cost.RewardType == 4)
            {
                var item = world.Inventory.Baseline.Items.Single(row => row.ItemId == cost.DefinitionId);
                item.Quantity -= cost.Quantity;
                if (item.Quantity == 0) world.Inventory.Baseline.Items.Remove(item);
            }
            else world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == ShopCurrency(cost.RewardType)).Balance -= cost.Quantity;
        var grant = _rewards.Grant(account, world, now, [new ResourceRewardSummary
            { RewardType = offer.Reward.RewardType, DefinitionId = offer.Reward.DefinitionId, Quantity = rewardQuantity }]);
        if (purchase is null)
        {
            purchase = new ShopPurchaseState { OfferId = offer.OfferId };
            world.Shop.Baseline.Purchases.Add(purchase);
        }
        purchase.Purchased = newPurchased;
        purchase.TotalPurchased = newTotal;
        var response = new PurchaseShopItemResponse
        {
            Mutation = new ShopMutation
            {
                Shop = world.Shop.Clone(),
                HeroUpserts = { grant.HeroUpserts },
                Rewards = { new ShopRewardSummary { RewardType = offer.Reward.RewardType, DefinitionId = offer.Reward.DefinitionId, Quantity = rewardQuantity } }
            }
        };
        var currencyIds = costs.Where(row => row.RewardType != 4).Select(row => ShopCurrency(row.RewardType)).ToHashSet();
        if (offer.Reward.RewardType is 52 or 95 or 59 or 62 or 65 or 85 or 86 or 93) currencyIds.Add(ShopCurrency(offer.Reward.RewardType));
        response.Mutation.Currencies.Add(grant.CurrencyBalances.Where(row => currencyIds.Contains(row.CurrencyId))
            .Select(row => new ShopCurrencyState { CurrencyId = row.CurrencyId, Balance = row.Balance }));
        var itemIds = costs.Where(row => row.RewardType == 4).Select(row => row.DefinitionId).ToHashSet();
        if (offer.Reward.RewardType == 4) itemIds.Add(offer.Reward.DefinitionId);
        response.Mutation.Items.Add(grant.ItemStacks.Where(row => itemIds.Contains(row.ItemId))
            .Select(row => new ShopItemState { ItemId = row.ItemId, Quantity = row.Quantity }));
        if (taskCounter is not null) DailyTaskService.Record(account, taskCounter, rewardQuantity);
        return (response,grant);
    }
    private static string? PurchaseCounter(uint offerId)=>offerId switch{40003=>DailyTaskService.StaminaPurchaseCounter,40002=>DailyTaskService.EnergyPurchaseCounter,_=>null};

    internal ShopRuntimeOffer SourceOffer(uint id)=>_offers[id].Clone();
    private uint MaximumPurchases(uint offerId, uint vip) => offerId switch
    {
        40002 => _energyShop.MaximumPurchases(vip),
        40003 => _resources.StaminaMaximumPurchases(vip),
        _ => _normalShops.Offers[offerId].MaximumByVip[vip]
    };

    private static uint ShopCurrency(uint rewardType) => rewardType switch
    {
        52 => 2, 95 => 3, 59 => 59, 62 => 62, 65 => 65, 83 => 83, 85 => 85, 86 => 86, 89 => 89, 93 => 93,
        DragonTreasureCatalog.AncientDragonCoinRewardType => DragonTreasureCatalog.AncientDragonCoinWalletId,
        _ => throw new InvalidDataException($"Unpublished shop cost reward type {rewardType}.")
    };

    internal static void ValidateCosts(EnterWorldResponse world, IReadOnlyList<ShopCostDefinition> costs)
    {
        foreach (var cost in costs)
        {
            var balance = cost.RewardType == 4
                ? world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == cost.DefinitionId)?.Quantity ?? 0
                : world.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == ShopCurrency(cost.RewardType))?.Balance ?? 0;
            if (balance < cost.Quantity)
                throw new CommandRejectedException(ResultCode.ShopCurrencyNotEnough, "Purchase has insufficient source currency or materials.");
        }
    }

    internal static void DebitCosts(EnterWorldResponse world, IReadOnlyList<ShopCostDefinition> costs)
    {
        foreach (var cost in costs)
            if (cost.RewardType == 4)
            {
                var item = world.Inventory.Baseline.Items.Single(row => row.ItemId == cost.DefinitionId);
                item.Quantity -= cost.Quantity;
                if (item.Quantity == 0) world.Inventory.Baseline.Items.Remove(item);
            }
            else world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == ShopCurrency(cost.RewardType)).Balance -= cost.Quantity;
    }

    private static AccountRecord RequireRole(SaveData data, ulong accountId)
    {
        var account = data.Accounts.SingleOrDefault(row => row.AccountId == accountId)
            ?? throw new CommandRejectedException(ResultCode.InvalidCredentials, "Account is absent from the save.");
        if (account.World is null)
            throw new CommandRejectedException(ResultCode.RoleRequired, "Resource operations require an existing role.");
        return account;
    }

    private static void ResetBusinessDay(ShopBaseline shop, DateTimeOffset now)
    {
        RecruitService.Settle(shop, now);
    }

    internal void Reconcile(ShopMutation mutation, EnterWorldResponse world)
    {
        var heroes = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToDictionary(row => row.HeroInstanceId);
        for (var index = 0; index < mutation.HeroUpserts.Count; index++)
        {
            var prior = mutation.HeroUpserts[index];
            if (!heroes.TryGetValue(prior.HeroInstanceId, out var current) || current.HeroDefinitionId != prior.HeroDefinitionId)
                throw new CommandRejectedException(ResultCode.RequestConflict, "购买已完成，伙伴已消耗或改变，请重新登录同步；不会再次扣发。");
            mutation.HeroUpserts[index] = current.Clone();
        }
        var quantities = world.Inventory.Baseline.Items.ToDictionary(item => item.ItemId, item => item.Quantity);
        mutation.Shop = world.Shop.Clone();
        mutation.Currencies.Clear();
        mutation.Currencies.Add(world.Wallet.Baseline.Currencies.Select(currency =>
            new ShopCurrencyState { CurrencyId = currency.CurrencyId, Balance = currency.Balance }));
        mutation.Items.Clear();
        // The client merges item patches. Every catalog item needs an absolute value,
        // including zero, so admin removals of unrelated stacks are also reconciled.
        mutation.Items.Add(_items.Select(item => new ShopItemState
            { ItemId = item.DefinitionId, Quantity = quantities.GetValueOrDefault(item.DefinitionId) }));
    }
}
