using System.Security.Cryptography;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Equipment.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class InventoryService
{
    private readonly Dictionary<uint, (uint DefinitionId, uint RequiredCount)> _equipmentFragments;

    private Dictionary<uint, (uint DefinitionId, uint RequiredCount)> ReadEquipmentFragments()
    {
        var counts = _game.EquipmentFragmentCompose.ToDictionary(row => row.Quality, row => row.RequiredCount);
        var result = new Dictionary<uint, (uint DefinitionId, uint RequiredCount)>();
        // The original GatewayEquipmentViewStore groups shared red/gold/higher fragments,
        // orders ordinary colors before 7/8 and then by definition ID. All 36 selections
        // match Banxia commoditys.sp_target; no high-tier item is composed from red fragments.
        foreach (var group in _game.EquipmentDefinitions.Where(row => row.FragmentItemId > 0).GroupBy(row => row.FragmentItemId))
        {
            var equipment = group.OrderBy(row => row.Quality >= 7).ThenBy(row => row.DefinitionId).First();
            var fragment = _items[group.Key];
            if ((uint)fragment.Category != 6 || fragment.Quality != equipment.Quality || counts[equipment.Quality] == 0)
                throw new InvalidDataException($"Equipment fragment {group.Key} has an inconsistent source category, quality or composition count.");
            result.Add(group.Key, (equipment.DefinitionId, counts[equipment.Quality]));
        }
        if (result.Count != 36 || !_items.Values.Where(row => (uint)row.Category == 6).Select(row => row.DefinitionId).Order().SequenceEqual(result.Keys.Order()))
            throw new InvalidDataException("Equipment fragment composition no longer covers the complete 36-item source set.");
        return result;
    }

    public ComposeEquipmentResponse ComposeEquipment(ulong accountId, ComposeEquipmentRequest request)
    {
        if (request.OperationId.Length != 16 || request.FragmentItemId == 0 || request.ComposeCount == 0)
            throw Reject(ResultCode.BadPayload, "Equipment composition requires a 16-byte operation ID, fragment ID and positive count.");
        var key = $"{accountId}/{(uint)CommandId.ComposeEquipment}/{Convert.ToHexString(request.OperationId.Span)}";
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
                ValidateOperationSource(saved);
                if (saved.InventoryRuleVersion is null)
                    throw new InvalidDataException("Equipment composition has no published inventory source receipt.");
                if (saved.RequestSha256 != hash)
                    throw Reject(ResultCode.RequestConflict, "Equipment composition operation ID was committed with different parameters.");
                var replay = ComposeEquipmentResponse.Parser.ParseFrom(saved.Response);
                if (replay.Replayed || replay.FragmentStack is null || replay.FragmentStack.ItemId != request.FragmentItemId || replay.CreatedEquipment.Count != request.ComposeCount)
                    throw new InvalidDataException("Saved cmd38 receipt does not contain the original native fragment and instance result.");
                var current = world.Equipment.SelectMany(block => block.BaselineChunk.Equipment).ToDictionary(row => row.EquipmentInstanceId);
                for (var index = 0; index < replay.CreatedEquipment.Count; index++)
                {
                    var granted = replay.CreatedEquipment[index];
                    if (!current.TryGetValue(granted.EquipmentInstanceId, out var instance) || instance.EquipmentDefinitionId != granted.EquipmentDefinitionId)
                        throw Reject(ResultCode.RequestConflict, "操作已完成，合成装备已消耗或改变，请重新登录同步；不会再次扣发。");
                    replay.CreatedEquipment[index] = instance.Clone();
                }
                replay.FragmentStack.Quantity = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == request.FragmentItemId)?.Quantity ?? 0;
                replay.Replayed = true;
                account.World = world.ToByteArray();
                return replay;
            }
            if (!_items.ContainsKey(request.FragmentItemId))
                throw Reject(ResultCode.ItemNotFound, "The requested fragment is absent from the verified item catalog.");
            if (!_equipmentFragments.TryGetValue(request.FragmentItemId, out var recipe))
                throw Reject(ResultCode.ItemNotUsable, "This item has no published equipment-fragment composition rule.");
            var cost = checked((ulong)recipe.RequiredCount * request.ComposeCount);
            DebitItem(world, request.FragmentItemId, cost);
            var created = InventoryRewards.GrantEquipment(account, world, _game, recipe.DefinitionId, request.ComposeCount);
            var result = new ComposeEquipmentResponse
            {
                FragmentStack = new ItemStack { ItemId = request.FragmentItemId,
                    Quantity = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == request.FragmentItemId)?.Quantity ?? 0 },
                CreatedEquipment = { created }
            };
            account.World = world.ToByteArray();
            data.Operations.Add(key, new OperationRecord
            {
                RequestSha256 = hash, Response = result.ToByteArray(), CommittedAtMs = now.ToUnixTimeMilliseconds(),
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = _resources.SourceSha256,
                InventoryRuleVersion = InventoryCatalog.Version, InventorySourceSha256 = InventoryCatalog.ManifestSha256
            });
            return result;
        });
    }
}
