using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

// Shared by source-audited task, sign-in and mail grants. The caller owns the transaction and receipt.
public sealed class AcquisitionRewards
{
    private readonly ClientGameCatalog _game;
    private readonly HeroGrowth _growth;
    internal HeroGrowth Growth=>_growth;
    private readonly uint[] _items;
    private readonly uint[] _extensionItems;
    private readonly uint[] _divineWingItems;
    private readonly HashSet<uint> _grantableItems;

    public AcquisitionRewards(string catalogRoot)
    {
        _game = ClientGameCatalog.Parser.ParseFrom(new BanxiaResourceCatalog(catalogRoot).ReadCatalog("GameCatalog.bytes"));
        _growth = new HeroGrowth(Path.Combine(catalogRoot, "formation-catalog.json"), Path.Combine(catalogRoot, "partner-development-catalog.json"));
        var inventory = new InventoryCatalog(catalogRoot);
        var items = inventory.Items.Definitions;
        _items = inventory.LegacyProjectionItemIds.ToArray();
        _extensionItems = items.Select(row => row.DefinitionId).Except(_items).ToArray();
        _divineWingItems = DivineWingSourceCatalog.Shared.ExtraDefinitions.Select(row => row.DefinitionId).ToArray();
        _grantableItems = items.Where(row => row.Category != ItemCategory.AutoUse).Select(row => row.DefinitionId).Concat(_divineWingItems).ToHashSet();
    }

    public void Validate(IEnumerable<ResourceRewardSummary> rewards)
    {
        foreach (var reward in rewards)
        {
            var known = reward.RewardType switch
            {
                1 => _growth.Partners.CanGrant(reward.DefinitionId),
                2 => _game.EquipmentDefinitions.Any(row => row.DefinitionId == reward.DefinitionId),
                3 => _growth.SoulBones.Definitions.ContainsKey(reward.DefinitionId),
                4 => _grantableItems.Contains(reward.DefinitionId),
                _ => WalletCurrencyId(reward.RewardType) != 0 && reward.DefinitionId == 0
            };
            if (!known || reward.Quantity == 0)
                throw new InvalidDataException($"Acquisition reward {reward.RewardType}/{reward.DefinitionId}/{reward.Quantity} has no complete supported source mapping.");
        }
    }

    public ResourceGrantCommit Grant(AccountRecord account, EnterWorldResponse world, DateTimeOffset now, IEnumerable<ResourceRewardSummary> rewards, bool publishMediumResourcePackZeroColumn = false)
    {
        var result = new ResourceGrantCommit();
        var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState);
        foreach (var reward in rewards)
        {
            switch (reward.RewardType)
            {
                case 1:
                    var heroes = InventoryRewards.GrantPartners(account, world, partners, _growth, reward.DefinitionId, checked((uint)reward.Quantity));
                    result.HeroUpserts.Add(heroes);
                    result.GrantedHeroes.Add(heroes.Select(hero => new ResourceGrantedHero
                        { HeroInstanceId = hero.HeroInstanceId, HeroDefinitionId = hero.HeroDefinitionId, Level = hero.Level }));
                    break;
                case 2:
                    var equipment = InventoryRewards.GrantEquipment(account, world, _game, reward.DefinitionId, checked((uint)reward.Quantity));
                    result.EquipmentUpserts.Add(equipment);
                    result.GrantedEquipment.Add(equipment.Select(item => new ResourceGrantedEquipment
                        { EquipmentInstanceId = item.EquipmentInstanceId, EquipmentDefinitionId = item.EquipmentDefinitionId, Level = item.Level }));
                    break;
                case 4:
                    var stack = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == reward.DefinitionId);
                    if (stack is null) { stack = new ItemStack { ItemId = reward.DefinitionId }; world.Inventory.Baseline.Items.Add(stack); }
                    stack.Quantity = checked(stack.Quantity + reward.Quantity);
                    break;
                case 3:
                    result.SoulBoneUpserts.Add(InventoryRewards.GrantSoulBones(account, world, _growth.SoulBones,
                        reward.DefinitionId, checked((uint)reward.Quantity)));
                    break;
                default:
                    var id = WalletCurrencyId(reward.RewardType);
                    if (id == 0) throw new InvalidDataException($"Unpublished acquisition reward type {reward.RewardType} reached the grant path.");
                    var balance = world.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == id);
                    if (balance is null) { balance = new CurrencyBalance { CurrencyId = id }; world.Wallet.Baseline.Currencies.Add(balance); }
                    balance.Balance = checked(balance.Balance + reward.Quantity);
                    break;
            }
            result.Rewards.Add(reward.Clone());
        }
        if (result.HeroUpserts.Count != 0) _growth.ApplyFormation(world, partners, HeartMethodService.Context(account, now));
        account.PartnerState = partners.ToByteArray();
        ResourceRecovery.AfterMutation(world);
        Reconcile(result, world, publishMediumResourcePackZeroColumn);
        return result;
    }

    internal static uint WalletCurrencyId(uint rewardType) => rewardType switch
    {
        52 => 2,
        95 => 3,
        5 or 8 or 57 or 58 or 59 or 60 or 61 or 62 or 65 or 72 or 75 or 83 or 84 or 85 or 86 or 87 or 89 or 91 or 93 or 94 or 1095 or 1096 or 1097 => rewardType,
        _ => 0
    };

    public void Reconcile(ResourceGrantCommit result, EnterWorldResponse world, bool publishMediumResourcePackZeroColumn = false)
    {
        var heroes = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToDictionary(row => row.HeroInstanceId);
        for (var index = 0; index < result.HeroUpserts.Count; index++)
        {
            var prior = result.HeroUpserts[index];
            if (!heroes.TryGetValue(prior.HeroInstanceId, out var current) || current.HeroDefinitionId != prior.HeroDefinitionId)
                throw new CommandRejectedException(ResultCode.RequestConflict, "奖励已领取，伙伴已消耗或改变，请重新登录同步；不会再次发放。");
            result.HeroUpserts[index] = current.Clone();
        }
        foreach (var summary in result.GrantedHeroes) summary.Level = heroes[summary.HeroInstanceId].Level;
        var equipment = world.Equipment.SelectMany(block => block.BaselineChunk.Equipment).ToDictionary(row => row.EquipmentInstanceId);
        for (var index = 0; index < result.EquipmentUpserts.Count; index++)
        {
            var prior = result.EquipmentUpserts[index];
            if (!equipment.TryGetValue(prior.EquipmentInstanceId, out var current) || current.EquipmentDefinitionId != prior.EquipmentDefinitionId)
                throw new CommandRejectedException(ResultCode.RequestConflict, "奖励已领取，装备已消耗或改变，请重新登录同步；不会再次发放。");
            result.EquipmentUpserts[index] = current.Clone();
        }
        foreach (var summary in result.GrantedEquipment) summary.Level = equipment[summary.EquipmentInstanceId].Level;
        var bones = world.SoulBones.SelectMany(block => block.BaselineChunk.SoulBones).ToDictionary(row => row.SoulBoneInstanceId);
        for (var index = 0; index < result.SoulBoneUpserts.Count; index++)
        {
            var prior = result.SoulBoneUpserts[index];
            if (!bones.TryGetValue(prior.SoulBoneInstanceId, out var current) || current.SoulBoneDefinitionId != prior.SoulBoneDefinitionId)
                throw new CommandRejectedException(ResultCode.RequestConflict, "奖励已领取，神骨已消耗或改变，请重新登录同步；不会再次发放。");
            result.SoulBoneUpserts[index] = current.Clone();
        }
        result.CurrencyBalances.Clear();
        result.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(row => new ResourceCurrencyBalanceSet { CurrencyId = row.CurrencyId, Balance = row.Balance }));
        var quantities = world.Inventory.Baseline.Items.ToDictionary(row => row.ItemId, row => row.Quantity);
        var publishedWingItems = result.ItemStacks.Where(row => _divineWingItems.Contains(row.ItemId)).Select(row => row.ItemId).ToHashSet();
        var publishedExtensionItems = result.ItemStacks.Where(row => _extensionItems.Contains(row.ItemId)).Select(row => row.ItemId).ToHashSet();
        result.ItemStacks.Clear();
        // Defining a new SKU does not revise the frozen legacy protocol zero columns.
        result.ItemStacks.Add(_items.Select(id => new ItemStack { ItemId = id, Quantity = quantities.GetValueOrDefault(id) }));
        result.ItemStacks.Add(_extensionItems.Where(id => quantities.ContainsKey(id) || publishedExtensionItems.Contains(id) ||
                publishMediumResourcePackZeroColumn && id == WonderlandMediumResourcePackCatalog.ItemId)
            .Select(id => new ItemStack { ItemId = id, Quantity = quantities.GetValueOrDefault(id) }));
        result.ItemStacks.Add(_divineWingItems.Where(id => quantities.ContainsKey(id) || publishedWingItems.Contains(id))
            .Select(id => new ItemStack { ItemId = id, Quantity = quantities.GetValueOrDefault(id) }));
    }
}
