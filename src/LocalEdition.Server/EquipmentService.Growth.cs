using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Equipment.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class EquipmentService
{
    public AdvanceEquipmentGrowthResponse Grow(ulong accountId, AdvanceEquipmentGrowthRequest request)
    {
        if(request.GrowthType is EquipmentGrowthType.Star or EquipmentGrowthType.Quench or EquipmentGrowthType.Advance or EquipmentGrowthType.GodQuench)
            return GrowLate(accountId,request);
        RequireOperation(request.ActionId);
        if (request.EquipmentInstanceId == 0 || request.DesiredTotal == 0 || request.Option != 0)
            throw Reject(ResultCode.BadPayload, "Equipment strengthening requires an instance, positive attempt count and source option zero.");
        if (request.GrowthType != EquipmentGrowthType.Strengthen)
            throw Reject(ResultCode.UnsupportedCommand, "This growth command implements strengthening; native single/batch refinement uses command 120.");
        var key = Key(accountId, CommandId.AdvanceEquipmentGrowth, request.ActionId);
        var hash = Hash(request);
        return store.Commit(data =>
        {
            var (account, world, _, partners, _) = heroes.ReadRole(data, accountId);
            if (data.Operations.TryGetValue(key, out var saved)) return ReplayGrowth(saved, hash, world);
            var paidBefore=CapturePaid(account,world);
            var equipment = RequireEquipment(AllEquipment(world), request.EquipmentInstanceId);
            var maximum = Math.Min(checked(world.Profile.Baseline.Role.Level * 2), growth.Equipment.MaximumStrengthenLevel);
            if (equipment.Level >= maximum) throw Reject(ResultCode.EquipmentMaxed, "Equipment has reached the player/table strengthening limit.");
            var coins = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 2);
            DailyTaskService.EnsureDay(account, world, clock.GetUtcNow());
            var investment = BeginInvestment(account, equipment);
            uint applied = 0;
            // Approved local rule: one level per paid attempt, no inferred critical probability.
            // A batch stops at its real resource/level limit; zero applied attempts is a rejection.
            while (applied < request.DesiredTotal && equipment.Level < maximum)
            {
                var cost = growth.Equipment.StrengthenCost(equipment.Level + 1, equipment.Quality);
                if (coins.Balance < cost) break;
                coins.Balance -= cost;
                investment.SoulCoins = checked(investment.SoulCoins + cost);
                equipment.RecycleSoulCoins = investment.SoulCoins;
                equipment.Level++;
                applied++;
            }
            if (applied == 0) throw Reject(ResultCode.EquipmentCurrencyNotEnough, "Soul coins cannot pay the next source strengthening cost.");
            growth.ApplyFormation(world, partners, HeartMethodService.Context(account, clock.GetUtcNow()));
            var result = new AdvanceEquipmentGrowthResponse
            {
                ActionId = request.ActionId, ProcessedTotal = applied, AppliedTotal = applied,
                CumulativeLevelGain = applied, Equipment = equipment.Clone()
            };
            ReconcileGrowth(result, world);
            DailyTaskService.Record(account, DailyTaskService.EquipmentStrengthenCounter, applied);
            account.World = world.ToByteArray();
            MarkPaid(account,equipment.EquipmentInstanceId);
            SavePaid(data,account,key,hash,request,result,paidBefore,EquipmentCatalog.Version,EquipmentCatalog.CatalogSha256,clock.GetUtcNow().ToUnixTimeMilliseconds());
            data.Operations[key].TaskRuleVersion = TaskCatalog.Version;
            data.Operations[key].TaskSourceSha256 = TaskCatalog.ManifestSha256;
            return result;
        });
    }

    public AdvanceEquipmentGrowthResponse RefineBatch(ulong accountId, RefineEquipmentBatchRequest request)
    {
        RequireOperation(request.OperationId);
        var quantity = request.MaterialCounts.Aggregate(0uL, (sum, count) => checked(sum + count));
        // Four fixed slots are the explicit original protocol; five fixed slots add the source crystal.
        if (request.EquipmentInstanceId == 0 || request.MaterialCounts.Count is not (4 or 5) || quantity is 0 or > uint.MaxValue)
            throw Reject(ResultCode.BadPayload, "Refinement requires the original four or extended five fixed material counts and a positive total representable by its response cursor.");
        var key = Key(accountId, CommandId.RefineEquipmentBatch, request.OperationId);
        var hash = Hash(request);
        return store.Commit(data =>
        {
            var (account, world, _, partners, _) = heroes.ReadRole(data, accountId);
            if (data.Operations.TryGetValue(key, out var saved)) return ReplayGrowth(saved, hash, world);
            var paidBefore=CapturePaid(account,world);
            if (world.Profile.Baseline.Role.Level < 30)
                throw Reject(ResultCode.EquipmentFeatureLocked, "The original refinement entry requires player level 30.");
            var equipment = RequireEquipment(AllEquipment(world), request.EquipmentInstanceId);
            if (equipment.RefineLevel == growth.Equipment.MaximumRefineLevel)
                throw Reject(ResultCode.EquipmentMaxed, "Maximum refinement cannot accept additional materials.");
            var selected = growth.Equipment.RefineMaterials.Take(request.MaterialCounts.Count).Select((material, index) =>
                (material.ItemId, Quantity: request.MaterialCounts[index], material.Experience)).Where(row => row.Quantity > 0).ToArray();
            foreach (var material in selected)
            {
                var stack = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == material.ItemId);
                if (stack is null || stack.Quantity < material.Quantity)
                    throw Reject(ResultCode.EquipmentMaterialNotEnough, $"Refinement material {material.ItemId} is insufficient; the whole selection was rejected.");
            }
            DailyTaskService.EnsureDay(account, world, clock.GetUtcNow());
            var investment = BeginInvestment(account, equipment);
            var previousLevel = equipment.RefineLevel;
            foreach (var material in selected)
            {
                var stack = world.Inventory.Baseline.Items.Single(row => row.ItemId == material.ItemId);
                stack.Quantity -= material.Quantity;
                if (stack.Quantity == 0) world.Inventory.Baseline.Items.Remove(stack);
                investment.RefineMaterials.TryGetValue(material.ItemId, out var previouslySpent);
                investment.RefineMaterials[material.ItemId] = checked(previouslySpent + material.Quantity);
                equipment.RefineExperience = checked(equipment.RefineExperience + checked(material.Experience * material.Quantity));
            }
            while (equipment.RefineLevel < growth.Equipment.MaximumRefineLevel)
            {
                var needed = growth.Equipment.RefineRequiredExperience(equipment.RefineLevel + 1, equipment.Quality);
                if (equipment.RefineExperience < needed) break;
                equipment.RefineExperience -= needed;
                equipment.RefineLevel++;
            }
            // The approved local contract preserves paid overflow at level 80 and the exact material ledger.
            growth.ApplyFormation(world, partners, HeartMethodService.Context(account, clock.GetUtcNow()));
            var result = new AdvanceEquipmentGrowthResponse
            {
                ActionId = request.OperationId, ProcessedTotal = checked((uint)quantity), AppliedTotal = checked((uint)quantity),
                CumulativeLevelGain = equipment.RefineLevel - previousLevel, Equipment = equipment.Clone()
            };
            ReconcileGrowth(result, world);
            DailyTaskService.Record(account, DailyTaskService.EquipmentRefineCounter, quantity);
            account.World = world.ToByteArray();
            MarkPaid(account,equipment.EquipmentInstanceId);
            SavePaid(data,account,key,hash,request,result,paidBefore,
                request.MaterialCounts.Count==5?EquipmentRefinementSource.Version:EquipmentCatalog.Version,
                request.MaterialCounts.Count==5?EquipmentRefinementSource.ManifestSha256:EquipmentCatalog.CatalogSha256,
                clock.GetUtcNow().ToUnixTimeMilliseconds());
            data.Operations[key].TaskRuleVersion = TaskCatalog.Version;
            data.Operations[key].TaskSourceSha256 = TaskCatalog.ManifestSha256;
            return result;
        });
    }

    private AdvanceEquipmentGrowthResponse ReplayGrowth(OperationRecord saved, string hash, EnterWorldResponse world)
    {
        RequireReplay(saved, hash);
        var result = AdvanceEquipmentGrowthResponse.Parser.ParseFrom(PaidResponse(saved));
        result.Equipment = RequireCurrent(AllEquipment(world), result.Equipment).Clone();
        ReconcileGrowth(result, world);
        result.Replayed = true;
        return result;
    }
    private void ReconcileGrowth(AdvanceEquipmentGrowthResponse result, EnterWorldResponse world)
    {
        result.CurrencyBalances.Clear(); result.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(row => row.Clone()));
        result.ItemStacks.Clear();
        foreach (var materialId in growth.Equipment.GrowthMaterialIds)
            result.ItemStacks.Add(new ItemStack { ItemId = materialId,
                Quantity = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == materialId)?.Quantity ?? 0 });
        FillHeroes(result.AffectedHeroes, world);
        result.FormationCombatPower = world.Formation.Baseline.CombatPower;
    }
}
