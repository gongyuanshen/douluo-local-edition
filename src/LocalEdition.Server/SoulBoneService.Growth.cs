using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.SoulBone.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SoulBoneService
{
    public StrengthenSoulBoneResponse Strengthen(ulong accountId, StrengthenSoulBoneRequest request)
    {
        Operation(request.ActionId);
        if (request.SoulBoneInstanceId == 0 || request.MaterialSoulBoneInstanceIds.Count == 0 || request.MaterialSoulBoneInstanceIds.Any(id => id == 0) ||
            request.MaterialSoulBoneInstanceIds.Distinct().Count() != request.MaterialSoulBoneInstanceIds.Count)
            throw Reject(ResultCode.BadPayload, "Soul-bone strengthening requires distinct positive material IDs.");
        return store.Commit(data =>
        {
            var (account, world, _, partners, _) = heroes.ReadRole(data, accountId);
            var key = Key(accountId, 43, request.ActionId);
            if (Replay(data, key, request, request.ActionId, world, StrengthenSoulBoneResponse.Parser, value => value.Mutation, out var replay)) return replay;
            var target = RequireBone(world, request.SoulBoneInstanceId);
            if (target.Level == Catalog.MaximumStrengthenLevel) throw Reject(ResultCode.SoulBoneMaxed, "Soul-bone already reached strength80.");
            var materials = request.MaterialSoulBoneInstanceIds.Select(id => RequireBone(world, id)).ToArray();
            if (materials.Any(item => item.SoulBoneInstanceId == target.SoulBoneInstanceId || item.OwnerHeroInstanceId != 0 ||
                item.RefineLevel != 0 || item.Kind == SoulBoneKind.SpiritMaterial))
                throw Reject(ResultCode.SoulBoneTargetInvalid, "Strengthening material is self, worn, refined or a spirit core.");
            var gained = materials.Aggregate(0uL, (sum, item) => checked(sum + item.TotalExperience));
            DailyTaskService.EnsureDay(account, world, clock.GetUtcNow());
            SpendCurrency(world, 2, gained);
            var mutation = new SoulBoneMutation();
            var beforeLevel = target.Level;
            foreach (var material in materials) Consume(account, world, mutation, target, material, 1, beforeLevel);
            target.Experience = checked(target.Experience + gained);
            target.TotalExperience = checked(target.TotalExperience + gained);
            while (target.Level < Catalog.MaximumStrengthenLevel && target.Experience >= Catalog.StrengthenRequiredExperience(target.Quality, target.Level + 1))
            {
                target.Experience -= Catalog.StrengthenRequiredExperience(target.Quality, target.Level + 1);
                target.Level++;
            }
            var investment = account.SoulBoneInvestments![target.SoulBoneInstanceId];
            investment.DirectSoulCoins = checked(investment.DirectSoulCoins + gained);
            investment.PaidOperationIds.Add(key);
            mutation.SoulBoneUpserts.Add(target);
            Finish(account, world, partners, mutation);
            DailyTaskService.Record(account, DailyTaskService.SoulBoneStrengthenCounter, 1);
            var response = Save(data, key, 43, request, new StrengthenSoulBoneResponse
            {
                ActionId = request.ActionId, Mutation = mutation, ProcessedMaterialCount = checked((uint)materials.Length),
                GainedExperience = gained, LevelGain = target.Level - beforeLevel, TargetMaxed = target.Level == Catalog.MaximumStrengthenLevel
            });
            data.Operations[key].TaskRuleVersion = TaskCatalog.Version;
            data.Operations[key].TaskSourceSha256 = TaskCatalog.ManifestSha256;
            return response;
        });
    }

    public AdvanceSoulBoneGrowthResponse AdvanceGrowth(ulong accountId, AdvanceSoulBoneGrowthRequest request)
    {
        Operation(request.ActionId);
        if (request.SoulBoneInstanceId == 0 || request.DesiredTotal != 1 ||
            request.GrowthType is not (SoulBoneGrowthType.Refine or SoulBoneGrowthType.Spirit or SoulBoneGrowthType.ForgeColor))
            throw Reject(ResultCode.BadPayload, "The native soul-bone growth contract requires one explicit step per action.");
        return store.Commit(data =>
        {
            var (account, world, _, partners, _) = heroes.ReadRole(data, accountId);
            var key = Key(accountId, 44, request.ActionId);
            if (Replay(data, key, request, request.ActionId, world, AdvanceSoulBoneGrowthResponse.Parser, value => value.Mutation, out var replay)) return replay;
            var target = RequireBone(world, request.SoulBoneInstanceId);
            if (target.Kind != SoulBoneKind.Equippable) throw Reject(ResultCode.SoulBoneTargetInvalid, "Only equippable soul-bones support this cultivation.");
            var investment = account.SoulBoneInvestments![target.SoulBoneInstanceId];
            var mutation = new SoulBoneMutation();
            var maxed = false;
            switch (request.GrowthType)
            {
                case SoulBoneGrowthType.Refine:
                    Gate(world, Catalog.Source.FeatureGates.RefineLevel);
                    if (target.RefineLevel == Catalog.MaximumRefineLevel) throw Reject(ResultCode.SoulBoneMaxed, "Soul-bone already reached refinement40.");
                    var next = target.RefineLevel + 1;
                    var refine = Catalog.Refine(next);
                    var index = (int)target.Quality - 1;
                    var copies = SelectPristine(account, world, target, Catalog.RefineMaterialDefinition(target), refine.SelfCountByQuality[index]);
                    SpendCurrency(world, 2, refine.SoulCoinCostByQuality[index]);
                    PayItem(investment, world, mutation, Catalog.Source.RefineStoneItemId, refine.StoneCountByQuality[index]);
                    foreach (var material in copies) Consume(account, world, mutation, target, material, 2, next);
                    investment.DirectSoulCoins = checked(investment.DirectSoulCoins + refine.SoulCoinCostByQuality[index]);
                    target.RefineLevel = next; maxed = next == Catalog.MaximumRefineLevel;
                    break;
                case SoulBoneGrowthType.Spirit:
                    Gate(world, Catalog.Source.FeatureGates.SpiritLevel);
                    if (target.Quality != 6 || target.SpiritLevel >= Catalog.MaximumSpiritLevel)
                        throw Reject(ResultCode.SoulBoneTargetInvalid, "Spirit cultivation requires a red soul-bone below step18.");
                    var step = target.SpiritLevel + 1;
                    foreach (var cost in Catalog.Spirit(step).Costs)
                    {
                        if (cost.RewardType == 4) PayItem(investment, world, mutation, cost.DefinitionId, cost.Quantity);
                        else if (cost.RewardType == 3)
                            foreach (var core in SelectPristine(account, world, target, cost.DefinitionId, cost.Quantity)) Consume(account, world, mutation, target, core, 3, step);
                        else throw new InvalidDataException("Soul-bone spirit source has an unsupported cost domain.");
                    }
                    target.SpiritLevel = step; maxed = step == Catalog.MaximumSpiritLevel;
                    if (maxed) ChangeDefinition(target, investment, Catalog.Definitions[target.SoulBoneDefinitionId].GoldDefinitionId, 4);
                    break;
                case SoulBoneGrowthType.ForgeColor:
                    Gate(world, Catalog.Source.FeatureGates.ForgeColorLevel);
                    if (target.Quality < 7 || Catalog.Definitions[target.SoulBoneDefinitionId].ForgeProfileId == 0)
                        throw Reject(ResultCode.SoulBoneTargetInvalid, "Color forging requires a source gold/rainbow profile.");
                    if (target.ForgeColorLevel == Catalog.MaximumForgeLevel) throw Reject(ResultCode.SoulBoneMaxed, "Soul-bone already reached color-forge25.");
                    foreach (var cost in Catalog.Forge(target.ForgeColorLevel + 1).Costs)
                    {
                        if (cost.RewardType != 4) throw new InvalidDataException("Soul-bone forge source has a non-item cost.");
                        PayItem(investment, world, mutation, cost.DefinitionId, cost.Quantity);
                    }
                    target.ForgeColorLevel++; maxed = target.ForgeColorLevel == Catalog.MaximumForgeLevel;
                    if (maxed && target.Quality == 7) ChangeDefinition(target, investment, Catalog.Definitions[target.SoulBoneDefinitionId].GoldDefinitionId, 5);
                    break;
            }
            investment.PaidOperationIds.Add(key);
            mutation.SoulBoneUpserts.Add(target);
            Finish(account, world, partners, mutation);
            return Save(data, key, 44, request, new AdvanceSoulBoneGrowthResponse
            {
                ActionId = request.ActionId, Mutation = mutation, ProcessedTotal = 1, AppliedTotal = 1, SealedTotal = 1,
                ActionStatus = SoulBoneActionStatus.Sealed, TargetMaxed = maxed
            });
        });
    }

    public TransformSoulBoneResponse Transform(ulong accountId, TransformSoulBoneRequest request)
    {
        Operation(request.OperationId);
        if (request.SoulBoneInstanceId == 0 || request.TransformType is not (SoulBoneTransformType.SoulUpgrade or SoulBoneTransformType.SoulConvert or SoulBoneTransformType.Fusion) ||
            request.TransformType == SoulBoneTransformType.SoulUpgrade && request.TargetSoulBoneDefinitionId != 0 ||
            request.TransformType != SoulBoneTransformType.SoulUpgrade && request.TargetSoulBoneDefinitionId == 0)
            throw Reject(ResultCode.BadPayload, "Soul-bone transform selector does not match its native branch.");
        return store.Commit(data =>
        {
            var (account, world, _, partners, _) = heroes.ReadRole(data, accountId);
            var key = Key(accountId, 45, request.OperationId);
            if (Replay(data, key, request, request.OperationId, world, TransformSoulBoneResponse.Parser, value => value.Mutation, out var replay)) return replay;
            Gate(world, Catalog.Source.FeatureGates.SoulLevel);
            var target = RequireBone(world, request.SoulBoneInstanceId);
            var sourceDefinition = target.SoulBoneDefinitionId;
            var investment = account.SoulBoneInvestments![target.SoulBoneInstanceId];
            var mutation = new SoulBoneMutation();
            uint resultDefinition;
            if (request.TransformType == SoulBoneTransformType.Fusion)
            {
                var rule = Catalog.Source.FusionRules.SingleOrDefault(rule => rule.TargetSoulBoneDefinitionId == request.TargetSoulBoneDefinitionId);
                if (rule is null || target.Kind != SoulBoneKind.Equippable || target.Quality != rule.SourceQuality || !Pristine(target, investment))
                    throw Reject(ResultCode.SoulBoneTargetInvalid, "Fusion requires an untouched unequipped orange soul-bone and a source target.");
                SpendCurrency(world, 3, rule.UnboundDiamondCost);
                Remove(account, world, mutation, target);
                ChangeItem(world, mutation, rule.TargetFragmentItemId, rule.OutputQuantity);
                resultDefinition = rule.TargetSoulBoneDefinitionId;
            }
            else
            {
                var rules = request.TransformType == SoulBoneTransformType.SoulUpgrade ? Catalog.Source.SoulUpgrades : Catalog.Source.SoulTransforms;
                var rule = rules.SingleOrDefault(rule => rule.SourceDefinitionId == sourceDefinition);
                if (rule is null || request.TransformType == SoulBoneTransformType.SoulConvert &&
                    (target.OwnerHeroInstanceId != 0 || request.TargetSoulBoneDefinitionId != rule.TargetDefinitionId))
                    throw Reject(ResultCode.SoulBoneTargetInvalid, "Soul-bone transformation is not a source pair or requires unequipping.");
                var price = Catalog.TransformDiamondCost(target, rule.UnboundDiamondCost);
                SpendCurrency(world, 3, price);
                if (request.TransformType == SoulBoneTransformType.SoulUpgrade)
                {
                    target.Level = Catalog.SoulUpgradeLevel(target, rule.TargetDefinitionId);
                    target.Experience = 0;
                }
                ChangeDefinition(target, investment, rule.TargetDefinitionId, (uint)request.TransformType);
                investment.DirectDiamonds = checked(investment.DirectDiamonds + price);
                investment.PaidOperationIds.Add(key);
                mutation.SoulBoneUpserts.Add(target);
                resultDefinition = rule.TargetDefinitionId;
            }
            Finish(account, world, partners, mutation);
            return Save(data, key, 45, request, new TransformSoulBoneResponse
            { Mutation = mutation, SourceSoulBoneDefinitionId = sourceDefinition, TargetSoulBoneDefinitionId = resultDefinition });
        });
    }

    private void ChangeDefinition(SoulBoneInstance item, SoulBoneInvestment investment, uint next, uint type)
    {
        var definition = Catalog.Definitions[next];
        investment.Transforms.Add(new SoulBoneTransformInvestment(type, item.SoulBoneDefinitionId, next, item.RefineLevel));
        item.SoulBoneDefinitionId = next; item.Quality = definition.Quality; item.Slot = (SoulBoneSlot)definition.Slot;
        // Current material EXP describes the current source body/cultivation; actual payments remain independently recorded.
        item.TotalExperience = checked(definition.BaseExperience + Catalog.CompletedStrengthenExperience(item.Quality, item.Level) + item.Experience);
    }

    private static SoulBoneInstance[] SelectPristine(AccountRecord account, EnterWorldResponse world, SoulBoneInstance target, uint definitionId, ulong count)
    {
        var selected = Bones(world).Where(item => item.SoulBoneInstanceId != target.SoulBoneInstanceId && item.SoulBoneDefinitionId == definitionId &&
            Pristine(item, account.SoulBoneInvestments![item.SoulBoneInstanceId])).Take(checked((int)count)).ToArray();
        if ((ulong)selected.Length != count) throw Reject(ResultCode.SoulBoneMaterialNotEnough, $"Source cultivation lacks pristine material{definitionId}.");
        return selected;
    }
    private static void PayItem(SoulBoneInvestment investment, EnterWorldResponse world, SoulBoneMutation mutation, uint id, ulong count)
    {
        SpendItem(world, mutation, id, count);
        investment.Items[id] = checked(investment.Items.GetValueOrDefault(id) + count);
    }
}
