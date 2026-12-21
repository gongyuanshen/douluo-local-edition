using System.Security.Cryptography;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.ItemUse.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class InventoryService
{
    private readonly InventoryCatalog _catalog;
    private readonly ClientGameCatalog _game;
    private readonly HeroGrowth _growth;
    private readonly Func<int, int> _draw;

    public ItemUseMutation OpenFixed(ulong accountId, OpenFixedItemBoxRequest request) =>
        OpenBox(accountId, CommandId.OpenFixedItemBox, request, request.OperationId, request.ItemId, request.Quantity, 0, ItemUseMode.GrantAll);

    public ItemUseMutation OpenChoice(ulong accountId, OpenChoiceItemBoxRequest request) =>
        OpenBox(accountId, CommandId.OpenChoiceItemBox, request, request.OperationId, request.ItemId, request.Quantity, request.OptionId, ItemUseMode.ChoiceOne);

    private ItemUseMutation OpenBox(ulong accountId, CommandId command, IMessage request, ByteString operationId,
        uint itemId, uint quantity, uint optionId, ItemUseMode mode)
    {
        if (itemId == 0 || quantity == 0 || (mode == ItemUseMode.ChoiceOne ? optionId == 0 : optionId != 0))
            throw Reject(ResultCode.BadPayload, "Box use requires an item, positive quantity and the corresponding choice selector.");
        var hasOverride = DropComplianceInventoryCatalog.OverrideBoxes.TryGetValue(itemId, out var overrideBox);
        var isRemainingOrCompliance = hasOverride || _remainingBoxes.Boxes.ContainsKey(itemId);
        var sourceVersion = isRemainingOrCompliance ? RemainingInventoryCatalog.VersionFor(itemId) :
            itemId == 40236 ? SoulBoneFragmentBoxCatalog.Version :
            _growth.SoulBones.Boxes.ContainsKey(itemId) ? SoulBoneCatalog.Version : InventoryCatalog.Version;
        var sourceHash = isRemainingOrCompliance ? RemainingInventoryCatalog.HashFor(itemId) :
            itemId == 40236 ? SoulBoneFragmentBoxCatalog.ManifestSha256 :
            _growth.SoulBones.Boxes.ContainsKey(itemId) ? SoulBoneCatalog.ManifestSha256 : InventoryCatalog.ManifestSha256;
        return Mutate(accountId, command, request, operationId, (account, world, partners) =>
        {
            if (!_items.TryGetValue(itemId, out var item))
                throw Reject(ResultCode.ItemNotFound, $"Item {itemId} is absent from the verified catalog.");
            InventoryBoxRule? box = overrideBox;
            if (box is null && !_catalog.Boxes.TryGetValue(itemId, out box) && !_growth.SoulBones.Boxes.TryGetValue(itemId, out box) &&
                !_fragmentBoxes.ChoiceBoxes.TryGetValue(itemId, out box) && !_remainingBoxes.Boxes.TryGetValue(itemId,out box))
                throw Reject(ResultCode.UnsupportedCommand, $"Item {itemId} has no published complete box rule; no inventory was consumed.");
            if (box.Mode != mode || (command == CommandId.UseDirectItem) != (item.QuickUseType == 1))
                throw Reject(ResultCode.ItemNotUsable, "The command does not match the item's published use mode.");
            var rewards = box.Rewards;
            if (mode == ItemUseMode.ChoiceOne)
            {
                var choice = rewards.SingleOrDefault(row => row.OptionId == optionId)
                    ?? throw Reject(ResultCode.ItemChoiceInvalid, "The selected option does not belong to this box.");
                rewards = new[] { choice };
            }
            // Approved dual-resource batch contract: each affected resource must be below its
            // item-use cap, and the last permitted item grants its entire amount on both currencies.
            foreach (var resource in rewards.Where(row => row.RewardType is 5 or 8).GroupBy(row => row.RewardType))
            {
                var limit = resource.Key == 5 ? 500uL : 200uL;
                var balance = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == resource.Key).Balance;
                if (balance >= limit) throw Reject(ResultCode.ItemResourceAtLimit, "A box resource has reached its source-defined item-use limit.");
                var amount = resource.Aggregate(0uL, (total, row) => checked(total + row.Quantity));
                var remaining = limit - balance;
                var maximum = remaining / amount + (remaining % amount == 0 ? 0uL : 1uL);
                if (quantity > maximum) throw Reject(ResultCode.ItemResourceAtLimit, "The batch exceeds an affected resource's approved final-item allowance.");
            }
            DebitItem(world, itemId, quantity);
            var result = new ItemUseMutation { ConsumedQuantity = quantity };
            foreach (var reward in rewards)
                Grant(account, world, partners, result, reward.RewardType, reward.DefinitionId, checked(reward.Quantity * quantity));
            return result;
        }, sourceVersion, sourceHash, itemId);
    }

    private ItemUseMutation Mutate(ulong accountId, CommandId command, IMessage request, ByteString operationId,
        Func<AccountRecord, EnterWorldResponse, GetPartnerDevelopmentStateResponse, ItemUseMutation> action,
        string sourceVersion = InventoryCatalog.Version, string sourceHash = InventoryCatalog.ManifestSha256, uint replayItemId = 0)
    {
        if (operationId.Length != 16) throw Reject(ResultCode.BadPayload, "Inventory mutation requires a 16-byte operation ID.");
        var key = $"{accountId}/{(uint)command}/{Convert.ToHexString(operationId.Span)}";
        var hash = Convert.ToHexString(SHA256.HashData(request.ToByteArray()));
        return _store.Commit(data =>
        {
            var account = RequireAccount(data, accountId);
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            var now = _clock.GetUtcNow();
            ResourceRecovery.Settle(world, now);
            if (data.Operations.TryGetValue(key, out var saved))
            {
                ResourceMigration.ValidateOperationResources(saved);
                ValidateOperationSource(saved,(ushort)command,key);
                if (saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "Inventory operation ID was committed with different parameters.");
                if ((saved.InventoryRuleVersion != sourceVersion || saved.InventorySourceSha256 != sourceHash) &&
                    !RemainingInventoryCatalog.IsRetiredTitleReplay(saved,sourceVersion,sourceHash) &&
                    !RemainingInventoryCatalog.IsRetiredDropComplianceBoxReplay(saved,replayItemId,sourceVersion,sourceHash) &&
                    !RemainingInventoryCatalog.IsRetiredDivineWingManifestReplay(saved,sourceVersion,sourceHash) &&
                    !RemainingInventoryCatalog.IsLegacyDressBoxReplay(saved,sourceVersion,sourceHash))
                    throw new InvalidDataException("The committed inventory operation differs from this request's published source receipt.");
                var replay = RemainingInventoryCatalog.Mutation(saved);
                ReconcileInstances(replay, world);
                Reconcile(replay, world);
                replay.Replayed = true;
                account.World = world.ToByteArray();
                return PublishSourceItem(data, accountId, replay, (uint)command, now);
            }
            var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState);
            var result = action(account, world, partners);
            if (result.HeroUpserts.Count != 0) _growth.ApplyFormation(world, partners, HeartMethodService.Context(account, now));
            ResourceRecovery.AfterMutation(world);
            Reconcile(result, world);
            account.World = world.ToByteArray();
            account.PartnerState = partners.ToByteArray();
            data.Operations.Add(key, new OperationRecord
            {
                RequestSha256 = hash, Response = RemainingInventoryCatalog.IsVersion(sourceVersion)
                    ? RemainingInventoryCatalog.Encode((uint)command,request,result) : result.ToByteArray(),
                ReceiptFormat = RemainingInventoryCatalog.IsVersion(sourceVersion) ? RemainingInventoryCatalog.ReceiptFormat : null,
                CommittedAtMs = now.ToUnixTimeMilliseconds(),
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = _resources.SourceSha256,
                InventoryRuleVersion = sourceVersion,
                InventorySourceSha256 = sourceHash
            });
            return PublishSourceItem(data, accountId, result, (uint)command, now);
        });
    }

    private void Grant(AccountRecord account, EnterWorldResponse world, GetPartnerDevelopmentStateResponse partners,
        ItemUseMutation result, uint type, uint definitionId, ulong quantity)
    {
        switch (type)
        {
            case 1:
                result.HeroUpserts.Add(InventoryRewards.GrantPartners(account, world, partners, _growth, definitionId, checked((uint)quantity)));
                break;
            case 2:
                result.EquipmentUpserts.Add(InventoryRewards.GrantEquipment(account, world, _game, definitionId, checked((uint)quantity)));
                break;
            case 3:
                result.SoulBoneUpserts.Add(InventoryRewards.GrantSoulBones(account, world, _growth.SoulBones, definitionId, checked((uint)quantity)));
                break;
            case 4:
                var item = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == definitionId);
                if (item is null) { item = new ItemStack { ItemId = definitionId }; world.Inventory.Baseline.Items.Add(item); }
                item.Quantity = checked(item.Quantity + quantity);
                break;
            case 36:
                result.SoulToolUpserts.Add(SoulToolService.GrantSoulTools(account,world,definitionId,quantity));
                break;
            case 5 or 8 or 52 or 57 or 58 or 59 or 60 or 61 or 62 or 65 or 84 or 85 or 95 or 1095 or 1096 or 1097:
                var currencyId = CurrencyId(type);
                var currency = world.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == currencyId);
                if (currency is null) { currency = new CurrencyBalance { CurrencyId = currencyId }; world.Wallet.Baseline.Currencies.Add(currency); }
                currency.Balance = checked(currency.Balance + quantity);
                break;
            default:
                throw new InvalidDataException($"Inventory source contains unpublished reward type {type}.");
        }
        var summary = result.Rewards.SingleOrDefault(row => row.RewardType == type && row.DefinitionId == definitionId);
        if (summary is null) { summary = new ItemUseRewardSummary { RewardType = type, DefinitionId = definitionId }; result.Rewards.Add(summary); }
        summary.Quantity = checked(summary.Quantity + quantity);
    }

    private static void ReconcileInstances(ItemUseMutation result, EnterWorldResponse world)
    {
        var heroes = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToDictionary(row => row.HeroInstanceId);
        for (var index = 0; index < result.HeroUpserts.Count; index++)
        {
            var granted = result.HeroUpserts[index];
            if (!heroes.TryGetValue(granted.HeroInstanceId, out var current) || current.HeroDefinitionId != granted.HeroDefinitionId)
                throw Reject(ResultCode.RequestConflict, "操作已完成，奖励伙伴已消耗或改变，请重新登录同步；不会再次扣发。");
            result.HeroUpserts[index] = current.Clone();
        }
        var equipment = world.Equipment.SelectMany(block => block.BaselineChunk.Equipment).ToDictionary(row => row.EquipmentInstanceId);
        for (var index = 0; index < result.EquipmentUpserts.Count; index++)
        {
            var granted = result.EquipmentUpserts[index];
            if (!equipment.TryGetValue(granted.EquipmentInstanceId, out var current) || current.EquipmentDefinitionId != granted.EquipmentDefinitionId)
                throw Reject(ResultCode.RequestConflict, "操作已完成，奖励装备已消耗或改变，请重新登录同步；不会再次扣发。");
            result.EquipmentUpserts[index] = current.Clone();
        }
        var bones = world.SoulBones.SelectMany(block => block.BaselineChunk.SoulBones).ToDictionary(row => row.SoulBoneInstanceId);
        for (var index = 0; index < result.SoulBoneUpserts.Count; index++)
        {
            var granted = result.SoulBoneUpserts[index];
            if (!bones.TryGetValue(granted.SoulBoneInstanceId, out var current) || current.SoulBoneDefinitionId != granted.SoulBoneDefinitionId)
                throw Reject(ResultCode.RequestConflict, "操作已完成，奖励神骨已消耗或改变，请重新登录同步；不会再次扣发。");
            result.SoulBoneUpserts[index] = current.Clone();
        }
        var tools=world.SoulTools.SelectMany(block=>block.BaselineChunk.SoulTools).ToDictionary(row=>row.SoulToolInstanceId);
        for(var index=0;index<result.SoulToolUpserts.Count;index++)
        {
            var granted=result.SoulToolUpserts[index];
            if(!tools.TryGetValue(granted.SoulToolInstanceId,out var current)||current.SoulToolDefinitionId!=granted.SoulToolDefinitionId)
                throw Reject(ResultCode.RequestConflict,"操作已完成，奖励魂器已消耗或改变，请重新同步；不会再次扣发。");
            result.SoulToolUpserts[index]=current.Clone();
        }
    }

    public static void ValidateOperationSource(OperationRecord operation,ushort? command=null,string? key=null)
    {
        if (LuckyDrawService.IsBoxUseReceipt(operation))
        {
            if (operation.InventoryRuleVersion != RandomBoxCatalog.Version || operation.InventorySourceSha256 != RandomBoxCatalog.ManifestSha256 || operation.RandomBoxDraw is not null)
                throw new InvalidDataException("LuckyDraw 40305 direct-use receipt has conflicting inventory markers.");
            return;
        }
        if(RemainingInventoryCatalog.HasReceipt(operation))
        {
            RemainingInventoryCatalog.Validate(operation,command,key);
            return;
        }
        // Historical native54/55 receipts are raw protobuf. A JSON envelope with
        // all source markers removed cannot masquerade as an old source-free use.
        if(command is 54 or 55 && operation.Response[0]=='{')
            throw new InvalidDataException("A native fixed/choice JSON receipt lost its complete source envelope identity.");
        if (operation.InventoryRuleVersion is HistoricalInventoryBoxCatalog.AwakeningVersion or HistoricalInventoryBoxCatalog.SupplyVersion or
            HistoricalRewardBoxCatalog.CurrencyVersion or HistoricalRewardBoxCatalog.PartnerVersion &&
            (operation.TaskRuleVersion is not null || operation.TaskSourceSha256 is not null))
            throw new InvalidDataException("The published historical inventory-box sources do not record daily-task events or carry task provenance.");
        if (operation.InventoryRuleVersion is null && operation.InventorySourceSha256 is null && operation.RandomBoxDraw is null) return;
        if (operation.InventoryRuleVersion == InventoryCatalog.Version && operation.InventorySourceSha256 == InventoryCatalog.ManifestSha256 &&
            operation.RandomBoxDraw is null)
        {
            var prior = ItemUseMutation.Parser.ParseFrom(operation.Response);
            if (prior.SoulBoneUpserts.Count != 0 || prior.Rewards.Any(row => row.RewardType == 3))
                throw new InvalidDataException("The historical inventory source never published soul-bone rewards.");
            return;
        }
        if (operation.InventoryRuleVersion == SoulBoneCatalog.Version && operation.InventorySourceSha256 == SoulBoneCatalog.ManifestSha256 &&
            operation.RandomBoxDraw is null)
        {
            var bones = ItemUseMutation.Parser.ParseFrom(operation.Response);
            if (bones.ConsumedQuantity == 0 || bones.Replayed || bones.Rewards.Count == 0 ||
                bones.Rewards.Any(row => row.RewardType != 3 || row.DefinitionId == 0 || row.Quantity == 0) ||
                bones.HeroUpserts.Count != 0 || bones.EquipmentUpserts.Count != 0 || bones.SoulToolUpserts.Count != 0 ||
                bones.SoulBoneUpserts.Any(row => row.SoulBoneInstanceId == 0 || row.SoulBoneDefinitionId == 0) ||
                bones.SoulBoneUpserts.Select(row => row.SoulBoneInstanceId).Distinct().Count() != bones.SoulBoneUpserts.Count ||
                bones.Rewards.Sum(row => checked((decimal)row.Quantity)) != bones.SoulBoneUpserts.Count ||
                bones.Rewards.GroupBy(row => row.DefinitionId).Any(group =>
                    group.Sum(row => checked((decimal)row.Quantity)) != bones.SoulBoneUpserts.Count(row => row.SoulBoneDefinitionId == group.Key)) ||
                bones.VipExperience != 0 || bones.TotalRechargeFen != 0 || bones.LastRechargeFen != 0 || bones.VipLevel != 0)
                throw new InvalidDataException("Soul-bone box provenance does not match its actual reward instances.");
            return;
        }
        if (operation.InventoryRuleVersion == BeastCatalog.Version && operation.InventorySourceSha256 == BeastCatalog.ManifestSha256 && operation.RandomBoxDraw is null)
        {
            var token = ItemUseMutation.Parser.ParseFrom(operation.Response);
            if (token.ConsumedQuantity == 0 || token.Replayed || token.Rewards.Count != 1 || token.Rewards[0].RewardType != 9 ||
                token.Rewards[0].DefinitionId != 0 || token.Rewards[0].Quantity != token.ConsumedQuantity ||
                token.CurrencyBalances.Count(row => row.CurrencyId == 9) != 1 || token.CurrencyBalances.Single(row => row.CurrencyId == 9).Balance > int.MaxValue ||
                token.ItemStacks.Count(row => row.ItemId == 40013) != 1 || token.HeroUpserts.Count != 0 || token.EquipmentUpserts.Count != 0 ||
                token.SoulBoneUpserts.Count != 0 || token.SoulToolUpserts.Count != 0 || token.VipExperience != 0 ||
                token.TotalRechargeFen != 0 || token.LastRechargeFen != 0 || token.VipLevel != 0)
                throw new InvalidDataException("Beast-token source provenance does not match its actual item/currency mutation.");
            return;
        }
        if (operation.InventoryRuleVersion == SoulBoneFragmentBoxCatalog.Version && operation.InventorySourceSha256 == SoulBoneFragmentBoxCatalog.ManifestSha256 &&
            operation.RandomBoxDraw is null)
        {
            var choice = ItemUseMutation.Parser.ParseFrom(operation.Response);
            if (choice.ConsumedQuantity == 0 || choice.Replayed || choice.Rewards.Count != 1 || choice.Rewards[0].RewardType != 4 ||
                choice.Rewards[0].DefinitionId is not (48055 or 48049 or 48076 or 48082) || choice.Rewards[0].Quantity != choice.ConsumedQuantity ||
                choice.ItemStacks.Count(row => row.ItemId == 40236) != 1 || choice.HeroUpserts.Count != 0 || choice.EquipmentUpserts.Count != 0 ||
                choice.SoulBoneUpserts.Count != 0 || choice.SoulToolUpserts.Count != 0 || choice.VipExperience != 0 ||
                choice.TotalRechargeFen != 0 || choice.LastRechargeFen != 0 || choice.VipLevel != 0)
                throw new InvalidDataException("Soul-bone fragment choice provenance differs from its original complete box rule.");
            return;
        }
        var randomSource = operation.InventoryRuleVersion == RandomBoxCatalog.Version && operation.InventorySourceSha256 == RandomBoxCatalog.ManifestSha256;
        var fragmentSource = operation.InventoryRuleVersion == SoulBoneFragmentBoxCatalog.Version && operation.InventorySourceSha256 == SoulBoneFragmentBoxCatalog.ManifestSha256 &&
            operation.RandomBoxDraw?.ItemId == 40019;
        var awakeningSource = operation.InventoryRuleVersion == HistoricalInventoryBoxCatalog.AwakeningVersion &&
            operation.InventorySourceSha256 == HistoricalInventoryBoxCatalog.AwakeningManifestSha256 && operation.RandomBoxDraw?.ItemId is 40053 or 40054;
        var supplySource = operation.InventoryRuleVersion == HistoricalInventoryBoxCatalog.SupplyVersion &&
            operation.InventorySourceSha256 == HistoricalInventoryBoxCatalog.SupplyManifestSha256 && operation.RandomBoxDraw?.ItemId is 40020 or 40021 or 40022 or 40077;
        var currencySource = operation.InventoryRuleVersion == HistoricalRewardBoxCatalog.CurrencyVersion &&
            operation.InventorySourceSha256 == HistoricalRewardBoxCatalog.CurrencyManifestSha256 && operation.RandomBoxDraw?.ItemId is 40090 or 40127;
        var partnerSource = operation.InventoryRuleVersion == HistoricalRewardBoxCatalog.PartnerVersion &&
            operation.InventorySourceSha256 == HistoricalRewardBoxCatalog.PartnerManifestSha256 && operation.RandomBoxDraw?.ItemId is 40036 or 40037;
        var rewardSource=currencySource || partnerSource;
        if (!(randomSource || fragmentSource || awakeningSource || supplySource || rewardSource) ||
            operation.RandomBoxDraw is not { } draw)
            throw new InvalidDataException("Inventory operation has an unknown, incomplete or mismatched source receipt.");
        if(randomSource)RandomBoxCatalog.ValidateDraw(draw);
        if(rewardSource)HistoricalRewardBoxCatalog.ValidateDraw(draw);
        if (awakeningSource && (draw.UpperBound != 9999 || draw.Sample < 0 || draw.Sample >= 9999 ||
            draw.SourceOptionId != draw.Sample / 1111 + 1 || draw.RewardType != 4 || draw.Quantity != 1 ||
            draw.DefinitionId != (draw.ItemId == 40053 ? 49400u : 49500u) + draw.SourceOptionId))
            throw new InvalidDataException("Historical awakening-box receipt differs from its exact nine-option source interval.");
        if (supplySource && (draw.UpperBound != 10000 || draw.SourceOptionId > (draw.ItemId switch {40020=>50,40077=>20,_=>60}) ||
            draw.RewardType is not (2 or 4)))
            throw new InvalidDataException("Historical supply-box receipt differs from its complete published source domain.");
        var mutation = ItemUseMutation.Parser.ParseFrom(operation.Response);
        if (draw.ItemId == 0 || draw.UpperBound <= 0 || draw.Sample < 0 || draw.Sample >= draw.UpperBound ||
            draw.SourceOptionId == 0 || draw.Quantity == 0 || mutation.ConsumedQuantity != 1 || mutation.Replayed ||
            mutation.Rewards.Count != 1 || mutation.Rewards[0].RewardType != draw.RewardType ||
            mutation.Rewards[0].DefinitionId != draw.DefinitionId || mutation.Rewards[0].Quantity != draw.Quantity)
            throw new InvalidDataException("Random-box receipt has inconsistent sampling or committed outcome evidence.");
        if ((rewardSource ? draw.RewardType is not (1 or 4 or 52 or 58 or 61) : draw.RewardType is not (2 or 4 or 52 or 61 or 62 or 95)) ||
            (draw.RewardType is 1 or 2 or 4 ? draw.DefinitionId == 0 : draw.DefinitionId != 0) ||
            mutation.HeroUpserts.Count != (draw.RewardType == 1 ? (long)draw.Quantity : 0) ||
            mutation.HeroUpserts.Any(row=>row.HeroInstanceId==0 || row.HeroDefinitionId!=draw.DefinitionId) ||
            mutation.HeroUpserts.Select(row=>row.HeroInstanceId).Distinct().Count()!=mutation.HeroUpserts.Count ||
            mutation.SoulBoneUpserts.Count != 0 || mutation.SoulToolUpserts.Count != 0 ||
            mutation.VipExperience != 0 || mutation.TotalRechargeFen != 0 || mutation.LastRechargeFen != 0 || mutation.VipLevel != 0 ||
            mutation.EquipmentUpserts.Count != (draw.RewardType == 2 ? (long)draw.Quantity : 0) ||
            mutation.EquipmentUpserts.Any(row => row.EquipmentInstanceId == 0 || row.EquipmentDefinitionId != draw.DefinitionId) ||
            mutation.EquipmentUpserts.Select(row => row.EquipmentInstanceId).Distinct().Count() != mutation.EquipmentUpserts.Count ||
            mutation.ItemStacks.Count(row => row.ItemId == draw.ItemId) != 1 || mutation.ItemStacks.Any(row => row.ItemId == 0) ||
            mutation.ItemStacks.Select(row => row.ItemId).Distinct().Count() != mutation.ItemStacks.Count)
            throw new InvalidDataException("Random-box receipt has missing, duplicate or incompatible instance, item or recharge evidence.");
        if(rewardSource && (mutation.CurrencyBalances.Any(row=>row.CurrencyId==0) ||
            mutation.CurrencyBalances.Select(row=>row.CurrencyId).Distinct().Count()!=mutation.CurrencyBalances.Count ||
            draw.RewardType is 52 or 58 or 61 && mutation.CurrencyBalances.Count(row=>row.CurrencyId==CurrencyId(draw.RewardType))!=1))
            throw new InvalidDataException("Historical reward-box receipt is missing its unique selected wallet absolute.");
    }

    private static void DebitItem(EnterWorldResponse world, uint id, ulong quantity)
    {
        var item = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == id);
        if (item is null || item.Quantity < quantity) throw Reject(ResultCode.ItemNotEnough, $"Inventory item {id} is insufficient.");
        item.Quantity -= quantity;
        if (item.Quantity == 0) world.Inventory.Baseline.Items.Remove(item);
    }

    private static AccountRecord RequireAccount(SaveData data, ulong accountId)
    {
        var account = data.Accounts.SingleOrDefault(row => row.AccountId == accountId)
            ?? throw Reject(ResultCode.InvalidCredentials, "Account is absent from the save.");
        if (account.World is null) throw Reject(ResultCode.RoleRequired, "Inventory operation requires an existing role.");
        return account;
    }

    private static uint CurrencyId(uint rewardType) => rewardType switch
    {
        52 => 2, 95 => 3, 5 or 8 or 57 or 58 or 59 or 60 or 61 or 62 or 65 or 84 or 85 or 1095 or 1096 or 1097 => rewardType,
        _ => throw new InvalidDataException($"Inventory source contains unpublished currency reward type {rewardType}.")
    };
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
