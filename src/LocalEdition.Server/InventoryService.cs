using System.Security.Cryptography;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.ItemUse.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class InventoryService
{
    private readonly LocalStore _store;
    private readonly TimeProvider _clock;
    private readonly string _catalogRoot;
    private readonly Dictionary<uint, ClientItemDefinition> _items;
    private readonly BanxiaResourceCatalog _resources;
    private readonly RandomBoxCatalog _randomBoxes;
    private readonly SoulBoneFragmentBoxCatalog _fragmentBoxes;
    private readonly HistoricalInventoryBoxCatalog _historicalBoxes;
    private readonly HistoricalRewardBoxCatalog _historicalRewardBoxes;
    private readonly RemainingInventoryCatalog _remainingBoxes;
    private readonly Lazy<TitleService> _titlePublication;

    public InventoryService(LocalStore store, TimeProvider clock, string catalogRoot, Func<int, int>? draw = null)
    {
        _store = store; _clock = clock; _catalogRoot = catalogRoot; _resources = new BanxiaResourceCatalog(catalogRoot);
        _titlePublication = new(() => new TitleService(store, clock, catalogRoot));
        _catalog = new InventoryCatalog(catalogRoot);
        _randomBoxes = new RandomBoxCatalog(catalogRoot);
        _fragmentBoxes = new SoulBoneFragmentBoxCatalog(catalogRoot);
        _historicalBoxes = new HistoricalInventoryBoxCatalog(catalogRoot);
        _historicalRewardBoxes = new HistoricalRewardBoxCatalog(catalogRoot);
        _remainingBoxes = new RemainingInventoryCatalog(catalogRoot);
        _items = _randomBoxes.Items.Definitions.ToDictionary(item => item.DefinitionId);
        foreach(var definition in new SixBoxDependencyCatalog(catalogRoot).Definitions) _items.Add(definition.DefinitionId,definition.Clone());
        foreach(var definition in new TitleSourceGiftCatalog(catalogRoot).Definitions) _items.Add(definition.DefinitionId,definition.Clone());
        foreach(var definition in new Hh6SelectedItemCatalog(catalogRoot).Definitions) _items.Add(definition.DefinitionId,definition.Clone());
        foreach(var definition in DivineWingSourceCatalog.Shared.ExtraDefinitions) _items.Add(definition.DefinitionId,definition.Clone());
        _items.Add(WonderlandMediumResourcePackCatalog.ItemId,WonderlandMediumResourcePackCatalog.Definition());
        _game = ClientGameCatalog.Parser.ParseFrom(_resources.ReadCatalog("GameCatalog.bytes"));
        _equipmentFragments = ReadEquipmentFragments();
        _growth = new HeroGrowth(Path.Combine(catalogRoot, "formation-catalog.json"), Path.Combine(catalogRoot, "partner-development-catalog.json"));
        _draw = draw ?? RandomNumberGenerator.GetInt32;
        foreach (var (id, currency) in new[] { (40002u, 8u), (40003u, 5u) })
        {
            var item = _items[id];
            var rule = item.DirectResourceUse;
            if (item.UseMode != ItemUseMode.GrantAll || item.QuickUseType != 1 || rule is null ||
                rule.CurrencyId != currency || rule.AmountPerItem == 0 || rule.UseLimit == 0 || !rule.AllowLastItemOverflow)
                throw new InvalidDataException($"Verified sausage {id} has an unsupported direct-resource rule.");
        }
    }

    public ItemUseMutation Use(ulong accountId, UseDirectItemRequest request)
    {
        if (request.OperationId.Length != 16 || request.ItemId == 0 || request.Quantity == 0)
            throw new CommandRejectedException(ResultCode.BadPayload, "Item use requires a 16-byte operation ID, item ID and positive quantity.");
        if (FestivalPlayerSendCatalog.IsHandledItem(request.ItemId))
            return new FestivalPlayerSendService(_store, _clock, _catalogRoot, _draw).Use(accountId, request);
        var key = $"{accountId}/{(uint)CommandId.UseDirectItem}/{Convert.ToHexString(request.OperationId.Span)}";
        var hash = Convert.ToHexString(SHA256.HashData(request.ToByteArray()));
        return _store.Commit(data =>
        {
            var account = data.Accounts.SingleOrDefault(row => row.AccountId == accountId)
                ?? throw new CommandRejectedException(ResultCode.InvalidCredentials, "Account is absent from the save.");
            if (account.World is null)
                throw new CommandRejectedException(ResultCode.RoleRequired, "Item use requires an existing role.");
            if (request.ItemId == 40013) BeastMigration.RequireCurrent(data);
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            var now = _clock.GetUtcNow();
            ResourceRecovery.Settle(world, now);
            if (data.Operations.TryGetValue(key, out var committed))
            {
                ResourceMigration.ValidateOperationResources(committed);
                ValidateOperationSource(committed);
                if (request.ItemId == 40013 && committed.InventoryRuleVersion != BeastCatalog.Version)
                    throw new InvalidDataException("The committed beast-token use lacks its approved source receipt.");
                if (request.ItemId == LuckyDrawCatalog.HolidayBoxItemId && !LuckyDrawService.IsBoxUseReceipt(committed))
                    throw new InvalidDataException("The committed 40305 holiday-box direct use lacks its approved source receipt.");
                if (committed.RequestSha256 != hash)
                    throw new CommandRejectedException(ResultCode.RequestConflict, "Item-use operation ID was committed with different parameters.");
                if (LuckyDrawService.IsBoxUseReceipt(committed))
                    LuckyDrawService.ValidateBoxUseOperation(committed, key, 53, _randomBoxes);
                var replay = ItemUseMutation.Parser.ParseFrom(committed.Response);
                if (LuckyDrawService.IsBoxUseReceipt(committed)) ReconcileInstances(replay, world);
                Reconcile(replay, world);
                replay.Replayed = true;
                account.World = world.ToByteArray();
                return replay;
            }
            if (!_items.TryGetValue(request.ItemId, out var definition))
                throw new CommandRejectedException(ResultCode.ItemNotFound, $"Item {request.ItemId} is absent from the verified catalog.");
            if (request.ItemId == LuckyDrawCatalog.HolidayBoxItemId)
            {
                FormationReceiptPolicy.RequireCurrent(data);
                var publishLuckyDraw = LuckyDrawMigration.IsActivated(data);
                var wire = request.ToByteArray();
                var canonical = new UseDirectItemRequest
                {
                    OperationId = request.OperationId,
                    ItemId = LuckyDrawCatalog.HolidayBoxItemId,
                    Quantity = request.Quantity
                };
                if (!wire.AsSpan().SequenceEqual(canonical.ToByteArray()))
                    throw new CommandRejectedException(ResultCode.BadPayload, "40305 direct use requires canonical protobuf bytes.");
                account.World = world.ToByteArray();
                var beforeAccount = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(account);
                var (boxMutation, draws) = ExecuteHolidayBoxDirectUse(data, account, world, request.Quantity, now, publishLuckyDraw);
                var boxReceipt = new LuckyDrawBoxUseReceipt(
                    RandomBoxCatalog.ManifestSha256,
                    account.AccountId,
                    LuckyDrawCatalog.HolidayBoxItemId,
                    request.Quantity,
                    draws,
                    wire,
                    beforeAccount,
                    FormationReceiptPolicy.Hash(account.World!),
                    FormationReceiptPolicy.Hash(account.PartnerState!),
                    HomePublicationRetired: publishLuckyDraw ? null : true);
                var boxOperation = new OperationRecord
                {
                    ReceiptFormat = LuckyDrawService.BoxUseReceiptFormat,
                    LuckyDrawBoxUseReceipt = boxReceipt,
                    RequestSha256 = hash,
                    Response = boxMutation.ToByteArray(),
                    CommittedAtMs = now.ToUnixTimeMilliseconds(),
                    ResourceRuleVersion = BanxiaResourceCatalog.Version,
                    ResourceSourceSha256 = _resources.SourceSha256,
                    InventoryRuleVersion = RandomBoxCatalog.Version,
                    InventorySourceSha256 = RandomBoxCatalog.ManifestSha256
                };
                LuckyDrawService.ValidateBoxUseOperation(boxOperation, key, 53, _randomBoxes);
                data.Operations.Add(key, boxOperation);
                _store.RegisterFinalReceipt(data, key, boxOperation);
                return boxMutation;
            }
            if (request.ItemId is not (40002 or 40003 or 40013))
                throw new CommandRejectedException(ResultCode.UnsupportedCommand, $"Direct use of item {request.ItemId} is not implemented.");
            var item = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == request.ItemId);
            if (item is null || item.Quantity < request.Quantity)
                throw new CommandRejectedException(ResultCode.ItemNotEnough, "Inventory has fewer items than the requested quantity.");
            var rule = definition.DirectResourceUse;
            var currency = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == rule.CurrencyId);
            // Approved beast tokens may exceed the natural cap10, within the real client's signed-int cursor.
            var useLimit = request.ItemId == 40013 ? (ulong)int.MaxValue : rule.UseLimit;
            if (currency.Balance >= useLimit)
                throw new CommandRejectedException(ResultCode.ItemResourceAtLimit, "Resource balance has reached this item's published use limit.");
            var remaining = useLimit - currency.Balance;
            // Both original consumers use ceil: the final item grants its full amount across the limit.
            var maximum = remaining / rule.AmountPerItem + (remaining % rule.AmountPerItem == 0 ? 0uL : 1uL);
            if (request.Quantity > maximum)
                throw new CommandRejectedException(ResultCode.ItemResourceAtLimit, "Requested batch exceeds the source-defined final-item overflow allowance.");
            var granted = checked(rule.AmountPerItem * request.Quantity);
            currency.Balance = checked(currency.Balance + granted);
            ResourceRecovery.AfterMutation(world);
            item.Quantity -= request.Quantity;
            if (item.Quantity == 0) world.Inventory.Baseline.Items.Remove(item);
            var result = new ItemUseMutation
            {
                ConsumedQuantity = request.Quantity,
                Rewards = { new ItemUseRewardSummary { RewardType = rule.CurrencyId, Quantity = granted } }
            };
            Reconcile(result, world);
            account.World = world.ToByteArray();
            data.Operations.Add(key, new OperationRecord
            {
                RequestSha256 = hash, Response = result.ToByteArray(), CommittedAtMs = _clock.GetUtcNow().ToUnixTimeMilliseconds(),
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = _resources.SourceSha256,
                InventoryRuleVersion = request.ItemId == 40013 ? BeastCatalog.Version : null,
                InventorySourceSha256 = request.ItemId == 40013 ? BeastCatalog.ManifestSha256 : null
            });
            return result;
        });
    }

    internal (ItemUseMutation Mutation, RandomBoxDrawAudit[] Draws) ExecuteHolidayBoxDirectUse(
        SaveData data,
        AccountRecord account,
        EnterWorldResponse world,
        uint quantity,
        DateTimeOffset now,
        bool publishLuckyDraw)
    {
        var rule = _randomBoxes.Boxes[LuckyDrawCatalog.HolidayBoxItemId];
        DebitItem(world, LuckyDrawCatalog.HolidayBoxItemId, quantity);
        var partners = DLHH.Protocol.PartnerDevelopment.V1.GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState);
        var mutation = new ItemUseMutation { ConsumedQuantity = quantity };
        var draws = new RandomBoxDrawAudit[quantity];
        var aggregated = new List<(uint RewardType, uint DefinitionId, ulong Quantity)>(checked((int)quantity));

        for (var i = 0; i < quantity; i++)
        {
            var sample = _draw(rule.TotalWeight);
            var reward = rule.Select(sample);
            draws[i] = new RandomBoxDrawAudit(
                LuckyDrawCatalog.HolidayBoxItemId,
                rule.TotalWeight,
                sample,
                reward.SourceOptionId,
                reward.RewardType,
                reward.DefinitionId,
                reward.Quantity);
            aggregated.Add((reward.RewardType, reward.DefinitionId, reward.Quantity));
        }

        foreach (var group in aggregated.GroupBy(x => (x.RewardType, x.DefinitionId)))
        {
            var sum = group.Aggregate(0uL, (acc, x) => checked(acc + x.Quantity));
            Grant(account, world, partners, mutation, group.Key.RewardType, group.Key.DefinitionId, sum);
        }

        if (mutation.HeroUpserts.Count != 0)
            _growth.ApplyFormation(world, partners, HeartMethodService.Context(account, now));
        ResourceRecovery.AfterMutation(world);
        Reconcile(mutation, world);
        // A signed 53 from the isolated withdrawal still needs the then-suppressed Home projection.
        if (publishLuckyDraw)
            LuckyDrawService.RefreshHome(data, world, now);
        else
            LuckyDrawService.RemoveHome(world);
        account.PartnerState = partners.ToByteArray();
        account.World = world.ToByteArray();
        return (mutation, draws);
    }

    private void Reconcile(ItemUseMutation result, EnterWorldResponse world)
    {
        var quantities = world.Inventory.Baseline.Items.ToDictionary(item => item.ItemId, item => item.Quantity);
        result.ItemStacks.Clear();
        // The original client merges patches; explicit zeros also reconcile unrelated removed stacks on replay.
        result.ItemStacks.Add(_items.Keys.Select(id => new ItemStack { ItemId = id, Quantity = quantities.GetValueOrDefault(id) }));
        result.CurrencyBalances.Clear();
        result.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(currency => currency.Clone()));
    }
}
