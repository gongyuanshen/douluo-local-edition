using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.ItemUse.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class InventoryService
{
    public PreviewBagItemComposeResponse PreviewCompose(ulong accountId, PreviewBagItemComposeRequest request)
    {
        var recipe = Recipe(request.RecipeId, request.RequestedQuantity);
        return _store.Commit(data =>
        {
            var account = RequireAccount(data, accountId);
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            ResourceRecovery.Settle(world, _clock.GetUtcNow());
            var maximum = Math.Min((ulong)_catalog.Items.ComposeMaxQuantity,
                Math.Min(Available(world, recipe.Source) / recipe.Source.Quantity, Available(world, recipe.Cost) / recipe.Cost.Quantity));
            var result = new PreviewBagItemComposeResponse
            {
                RecipeId = request.RecipeId, RequestedQuantity = request.RequestedQuantity,
                MaximumQuantity = checked((uint)maximum), Executable = request.RequestedQuantity <= maximum,
                SourceRequired = Summary(recipe.Source, request.RequestedQuantity),
                CostRequired = Summary(recipe.Cost, request.RequestedQuantity),
                Boundary = request.RequestedQuantity <= maximum ? "" : "合成材料或货币不足。"
            };
            // Weighted previews list possible outcomes of one draw, never pretend every outcome is granted.
            var multiplier = recipe.ExecutionMode == "source_weighted_single_reward_v1" ? 1u : request.RequestedQuantity;
            result.Results.Add(recipe.Results.Select(row => Summary(row, multiplier)));
            account.World = world.ToByteArray();
            return result;
        });
    }

    public ItemUseMutation Compose(ulong accountId, ComposeBagItemRequest request)
    {
        var recipe = Recipe(request.RecipeId, request.Quantity);
        return Mutate(accountId, CommandId.ComposeBagItem, request, request.OperationId, (account, world, partners) =>
        {
            var sourceCount = checked(recipe.Source.Quantity * request.Quantity);
            var cost = checked(recipe.Cost.Quantity * request.Quantity);
            if (Available(world, recipe.Source) < sourceCount || Available(world, recipe.Cost) < cost)
                throw Reject(ResultCode.ItemNotEnough, "Composition materials or currency are insufficient.");
            DebitItem(world, recipe.Source.DefinitionId, sourceCount);
            world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == CurrencyId(recipe.Cost.RewardType)).Balance -= cost;
            var result = new ItemUseMutation { ConsumedQuantity = checked((uint)sourceCount) };
            if (recipe.ExecutionMode == "source_deterministic_v1")
            {
                foreach (var reward in recipe.Results)
                    Grant(account, world, partners, result, reward.RewardType, reward.DefinitionId, checked(reward.Quantity * request.Quantity));
            }
            else if (recipe.ExecutionMode == "source_weighted_single_reward_v1")
            {
                var totalWeight = checked((int)recipe.Results.Sum(row => (long)row.Weight));
                for (var index = 0u; index < request.Quantity; index++)
                {
                    var draw = _draw(totalWeight);
                    if (draw < 0 || draw >= totalWeight) throw new InvalidDataException("Composition random source returned a value outside its requested range.");
                    var boundary = 0L;
                    var selected = recipe.Results.First(row => (boundary += row.Weight) > draw);
                    Grant(account, world, partners, result, selected.RewardType, selected.DefinitionId, selected.Quantity);
                }
            }
            else throw new InvalidDataException($"Unpublished composition execution mode {recipe.ExecutionMode}.");
            return result;
        });
    }

    public GetFragmentSaleRulesResponse GetFragmentSaleRules(ulong accountId)
    {
        _ = RequireAccount(_store.Read(), accountId);
        return _catalog.SaleRules.Clone();
    }

    public ItemUseMutation SellFragments(ulong accountId, SellFragmentsRequest request)
    {
        if (request.ItemIds.Count == 0 || request.ItemIds.Any(id => id == 0) || request.ItemIds.Distinct().Count() != request.ItemIds.Count)
            throw Reject(ResultCode.BadPayload, "Fragment sale requires distinct positive item IDs and sells each selected stack in full.");
        return Mutate(accountId, CommandId.SellFragments, request, request.OperationId, (account, world, partners) =>
        {
            var result = new ItemUseMutation();
            foreach (var itemId in request.ItemIds)
            {
                if (!_items.TryGetValue(itemId, out var definition)) throw Reject(ResultCode.ItemNotFound, $"Item {itemId} does not exist in the verified catalog.");
                var rule = _catalog.SaleRules.Rules.SingleOrDefault(row => row.ItemCategory == (uint)definition.Category)
                    ?? throw Reject(ResultCode.ItemNotUsable, "This entry sells only published partner and equipment fragments.");
                var item = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == itemId);
                if (item is null || item.Quantity == 0) throw Reject(ResultCode.ItemNotEnough, $"Selected fragment stack {itemId} is not owned.");
                var quantity = item.Quantity;
                var reward = checked(quantity * rule.UnitPricesByQuality[checked((int)definition.Quality - 1)]);
                result.ConsumedQuantity = checked(result.ConsumedQuantity + checked((uint)quantity));
                world.Inventory.Baseline.Items.Remove(item);
                Grant(account, world, partners, result, rule.RewardType, 0, reward);
            }
            return result;
        });
    }

    private ItemComposeRecipe Recipe(uint id, uint quantity)
    {
        if (id == 0 || quantity == 0 || quantity > _catalog.Items.ComposeMaxQuantity)
            throw Reject(ResultCode.BadPayload, $"Composition requires a recipe and quantity within 1–{_catalog.Items.ComposeMaxQuantity}.");
        return _catalog.Recipes.TryGetValue(id, out var recipe) ? recipe :
            throw Reject(ResultCode.ItemNotUsable, $"Recipe {id} has no published source rule.");
    }

    private static ulong Available(EnterWorldResponse world, ItemReward resource)
    {
        // Unowned stacks and optional earned currencies are absent until their first actual grant.
        return resource.RewardType == 4
            ? world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == resource.DefinitionId)?.Quantity ?? 0
            : world.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == CurrencyId(resource.RewardType))?.Balance ?? 0;
    }

    private static ItemUseRewardSummary Summary(ItemReward source, uint quantity) => new()
    {
        RewardType = source.RewardType, DefinitionId = source.DefinitionId, Quantity = checked(source.Quantity * quantity)
    };
}
