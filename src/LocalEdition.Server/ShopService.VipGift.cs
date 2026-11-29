using System.Security.Cryptography;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.ItemUse.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

// B06: original storeUI VIP super-value gift. Prices and gift items are the Banxia viptimes.lua rows 0..18
// (priceoff = paid price, price = struck-through original, vipenc = gift item), read from the verified
// forbidden-land source tables; the Huanghun ShopCatalog.vip_gifts prices/contents are NOT used.
// Displayed contents are the gift item's own published open rule, so display == what the bag opens.
// VIP >= tier, diamonds >= price, each tier once for life, grants one gift item opened from the bag.
public sealed record ShopVipGiftClaimReceipt(uint VipLevel, uint DisplayItemId, ulong Price);
public sealed record VipGiftTier(uint VipLevel, ulong Price, ulong OriginalPrice, uint DisplayItemId, IReadOnlyList<ItemReward>? Rewards);

public sealed partial class OperationRecord
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ShopVipGiftClaimReceipt? ShopVipGiftClaim { get; set; }
}

public sealed partial class InventoryService
{
    internal string CatalogRoot => _catalogRoot;

    // Same lookup order as OpenFixed; null when the item has no published grant-all rule.
    public IReadOnlyList<ItemReward>? GrantAllRewards(uint itemId) =>
        (_catalog.Boxes.TryGetValue(itemId, out var box) || _growth.SoulBones.Boxes.TryGetValue(itemId, out box) ||
         _fragmentBoxes.ChoiceBoxes.TryGetValue(itemId, out box) || _remainingBoxes.Boxes.TryGetValue(itemId, out box)) &&
        box.Mode == ItemUseMode.GrantAll ? box.Rewards : null;
}

public sealed partial class ShopService
{
    public const string VipGiftReceiptFormat = "shop-vip-gift-v1";
    private const uint DiamondCurrencyId = 3;
    public const uint MaximumVipGiftLevel = 18;
    private VipGiftTier[]? _vipTiers;

    public IReadOnlyList<VipGiftTier> VipGiftTiers => _vipTiers ??= LoadVipGiftTiers();

    private VipGiftTier[] LoadVipGiftTiers()
    {
        var table = new ForbiddenCatalog(Inventory.CatalogRoot).Table("viptimes");
        var tiers = table.Values
            .Select(row => (Level: ForbiddenCatalog.U(row, "viplvl"), Row: row))
            .Where(x => x.Level <= MaximumVipGiftLevel).OrderBy(x => x.Level)
            .Select(x =>
            {
                var item = ForbiddenCatalog.U(x.Row, "vipenc");
                return new VipGiftTier(x.Level, ForbiddenCatalog.U(x.Row, "priceoff"), ForbiddenCatalog.U(x.Row, "price"), item,
                    Inventory.GrantAllRewards(item));
            }).ToArray();
        if (tiers.Length != MaximumVipGiftLevel + 1 || !tiers.Select(x => x.VipLevel).SequenceEqual(Enumerable.Range(0, (int)MaximumVipGiftLevel + 1).Select(x => (uint)x)) ||
            tiers.Any(x => x.Price == 0 || x.OriginalPrice <= x.Price || x.DisplayItemId == 0) || tiers.Select(x => x.DisplayItemId).Distinct().Count() != tiers.Length)
            throw new InvalidDataException("Banxia viptimes rows 0..18 do not form a complete VIP gift table.");
        return tiers;
    }

    internal IEnumerable<ShopRuntimeVipGift> RuntimeVipGifts() => VipGiftTiers.Select(row =>
    {
        var gift = new ShopRuntimeVipGift { VipLevel = row.VipLevel, OriginalPrice = row.OriginalPrice, Price = row.Price };
        if (row.Rewards is not null)
            gift.Rewards.Add(row.Rewards.Select(reward => new ShopRewardDefinition
                { RewardType = reward.RewardType, DefinitionId = reward.DefinitionId, Quantity = reward.Quantity }));
        return gift;
    });

    // The receipt must agree with its own committed response: one display gift item, the tier marked claimed.
    internal static void ValidateVipGiftReceipt(OperationRecord operation)
    {
        var fact = operation.ShopVipGiftClaim ?? throw new InvalidDataException("VIP gift receipt has no claim fact.");
        var mutation = ClaimShopVipGiftResponse.Parser.ParseFrom(operation.Response).Mutation
            ?? throw new InvalidDataException("VIP gift receipt has no mutation.");
        if (fact.Price == 0 || fact.DisplayItemId == 0 || mutation.Replayed ||
            mutation.Rewards.Count != 1 || mutation.Rewards[0] is not { RewardType: 4, Quantity: 1 } reward || reward.DefinitionId != fact.DisplayItemId ||
            mutation.Shop?.Baseline?.ClaimedVipGifts.Contains(fact.VipLevel) != true)
            throw new InvalidDataException("VIP gift receipt differs from its committed response.");
    }

    public ClaimShopVipGiftResponse ClaimVipGift(ulong accountId, ClaimShopVipGiftRequest request)
    {
        if (request.OpId.Length != 16)
            throw new CommandRejectedException(ResultCode.BadPayload, "VIP gift claim requires a 16-byte operation ID.");
        var key = $"{accountId}/{(uint)CommandId.ClaimShopVipGift}/{Convert.ToHexString(request.OpId.Span)}";
        var requestHash = Convert.ToHexString(SHA256.HashData(request.ToByteArray()));
        return _store.Commit(data =>
        {
            var account = RequireRole(data, accountId);
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            var now = _clock.GetUtcNow();
            ResourceRecovery.Settle(world, now);
            if (data.Operations.TryGetValue(key, out var committed))
            {
                ResourceMigration.ValidateOperationResources(committed);
                if (committed.RequestSha256 != requestHash)
                    throw new CommandRejectedException(ResultCode.RequestConflict, "VIP gift operation ID was committed with different parameters.");
                if (committed.ReceiptFormat != VipGiftReceiptFormat || committed.ShopVipGiftClaim is null)
                    throw new InvalidDataException("A VIP gift receipt is missing its source identity.");
                ResetBusinessDay(world.Shop.Baseline, now);
                account.World = world.ToByteArray();
                var replay = ClaimShopVipGiftResponse.Parser.ParseFrom(committed.Response);
                Reconcile(replay.Mutation, world);
                replay.Mutation.Replayed = true;
                return replay;
            }
            var gift = VipGiftTiers.SingleOrDefault(row => row.VipLevel == request.VipLevel)
                ?? throw new CommandRejectedException(ResultCode.ShopVipLevelNotEnough, $"VIP gift tier {request.VipLevel} does not exist.");
            if (world.Profile.Baseline.VipLevel < gift.VipLevel)
                throw new CommandRejectedException(ResultCode.ShopVipLevelNotEnough, "VIP level is below this gift tier.");
            if (gift.Rewards is null)
                throw new CommandRejectedException(ResultCode.UnsupportedCommand,
                    $"VIP gift item {gift.DisplayItemId} has no published open rule yet; nothing was charged.");
            ResetBusinessDay(world.Shop.Baseline, now);
            if (world.Shop.Baseline.ClaimedVipGifts.Contains(gift.VipLevel))
                throw new CommandRejectedException(ResultCode.ShopPurchaseLimit, "This VIP gift tier was already purchased.");
            var diamonds = world.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == DiamondCurrencyId);
            if (diamonds is null || diamonds.Balance < gift.Price)
                throw new CommandRejectedException(ResultCode.ShopCurrencyNotEnough, "VIP gift requires more diamonds.");
            diamonds.Balance -= gift.Price;
            var reward = new ResourceRewardSummary { RewardType = 4, DefinitionId = gift.DisplayItemId, Quantity = 1 };
            var grant = _rewards.Grant(account, world, now, [reward]);
            world.Shop.Baseline.ClaimedVipGifts.Add(gift.VipLevel);
            var response = new ClaimShopVipGiftResponse
            {
                Mutation = new ShopMutation
                {
                    Shop = world.Shop.Clone(),
                    HeroUpserts = { grant.HeroUpserts },
                    Rewards = { new ShopRewardSummary { RewardType = 4, DefinitionId = gift.DisplayItemId, Quantity = 1 } }
                }
            };
            response.Mutation.Currencies.Add(new ShopCurrencyState { CurrencyId = DiamondCurrencyId, Balance = diamonds.Balance });
            response.Mutation.Items.Add(grant.ItemStacks.Where(row => row.ItemId == gift.DisplayItemId)
                .Select(row => new ShopItemState { ItemId = row.ItemId, Quantity = row.Quantity }));
            account.World = world.ToByteArray();
            data.Operations.Add(key, new OperationRecord
            {
                RequestSha256 = requestHash, Response = response.ToByteArray(), CommittedAtMs = now.ToUnixTimeMilliseconds(),
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = _resources.SourceSha256,
                ReceiptFormat = VipGiftReceiptFormat,
                ShopVipGiftClaim = new ShopVipGiftClaimReceipt(gift.VipLevel, gift.DisplayItemId, gift.Price)
            });
            return response;
        });
    }
}
