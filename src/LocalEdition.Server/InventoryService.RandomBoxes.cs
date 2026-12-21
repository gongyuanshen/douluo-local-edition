using System.Security.Cryptography;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.ItemUse.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record RandomBoxDrawAudit(uint ItemId, int UpperBound, int Sample, uint SourceOptionId,
    uint RewardType, uint DefinitionId, ulong Quantity);

public sealed partial class InventoryService
{
    public RandomItemBoxCommitted OpenRandom(ulong accountId, AdvanceRandomItemBoxRequest request)
    {
        if (request.ActionId.Length != 16 || request.ItemId == 0)
            throw Reject(ResultCode.BadPayload, "A random-box step requires a 16-byte action ID and item ID.");
        var hasOverride = DropComplianceInventoryCatalog.OverrideRandomBoxes.TryGetValue(request.ItemId, out var overrideRule);
        RandomBoxRule? rule = overrideRule;
        if (rule is null && !_randomBoxes.Boxes.TryGetValue(request.ItemId, out rule) && !_fragmentBoxes.RandomBoxes.TryGetValue(request.ItemId, out rule) &&
            !_historicalBoxes.Boxes.TryGetValue(request.ItemId, out rule) && !_historicalRewardBoxes.Boxes.TryGetValue(request.ItemId,out rule) &&
            !_remainingBoxes.RandomBoxes.TryGetValue(request.ItemId,out rule))
            throw Reject(ResultCode.UnsupportedCommand, "This random box has no complete reviewed source rule.");
        var remainingSource = hasOverride || _remainingBoxes.RandomBoxes.ContainsKey(request.ItemId);
        var sourceVersion = remainingSource ? RemainingInventoryCatalog.VersionFor(request.ItemId) :
            _historicalRewardBoxes.Boxes.ContainsKey(request.ItemId) ? HistoricalRewardBoxCatalog.SourceVersion(request.ItemId) :
            _historicalBoxes.Boxes.ContainsKey(request.ItemId) ? HistoricalInventoryBoxCatalog.SourceVersion(request.ItemId) :
            request.ItemId == 40019 ? SoulBoneFragmentBoxCatalog.Version : RandomBoxCatalog.Version;
        var sourceHash = remainingSource ? RemainingInventoryCatalog.HashFor(request.ItemId) :
            _historicalRewardBoxes.Boxes.ContainsKey(request.ItemId) ? HistoricalRewardBoxCatalog.SourceSha256(request.ItemId) :
            _historicalBoxes.Boxes.ContainsKey(request.ItemId) ? HistoricalInventoryBoxCatalog.SourceSha256(request.ItemId) :
            request.ItemId == 40019 ? SoulBoneFragmentBoxCatalog.ManifestSha256 : RandomBoxCatalog.ManifestSha256;
        var key = $"{accountId}/{(uint)CommandId.AdvanceRandomItemBox}/{Convert.ToHexString(request.ActionId.Span)}";
        var hash = Convert.ToHexString(SHA256.HashData(request.ToByteArray()));
        return _store.Commit(data =>
        {
            var account = RequireAccount(data, accountId);
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            var now = _clock.GetUtcNow();
            ResourceRecovery.Settle(world, now);
            ItemUseMutation mutation;
            if (data.Operations.TryGetValue(key, out var saved))
            {
                ResourceMigration.ValidateOperationResources(saved);
                ValidateOperationSource(saved,(ushort)CommandId.AdvanceRandomItemBox,key);
                RandomBoxRule? replayRule = null;
                if (saved.InventoryRuleVersion == sourceVersion && saved.InventorySourceSha256 == sourceHash)
                    replayRule = rule;
                else if (hasOverride)
                {
                    if (saved.InventoryRuleVersion == RandomBoxCatalog.Version && saved.InventorySourceSha256 == RandomBoxCatalog.ManifestSha256 &&
                        _randomBoxes.Boxes.TryGetValue(request.ItemId, out var legacyRandom))
                        replayRule = legacyRandom;
                    else if (_remainingBoxes.RandomBoxes.TryGetValue(request.ItemId, out var legacyRemaining) &&
                        saved.InventoryRuleVersion == RemainingInventoryCatalog.LegacyVersionFor(request.ItemId) &&
                        saved.InventorySourceSha256 == RemainingInventoryCatalog.LegacyHashFor(request.ItemId))
                        replayRule = legacyRemaining;
                }
                if (replayRule is null || saved.RequestSha256 != hash)
                    throw Reject(ResultCode.RequestConflict, "Random-box action was committed with another request or rules source.");
                var audit = saved.RandomBoxDraw!;
                var selected = replayRule.Select(audit.Sample);
                if (audit.ItemId != request.ItemId || audit.UpperBound != replayRule.TotalWeight ||
                    audit.SourceOptionId != selected.SourceOptionId || audit.RewardType != selected.RewardType ||
                    audit.DefinitionId != selected.DefinitionId || audit.Quantity != selected.Quantity)
                    throw new InvalidDataException("Committed random-box draw does not match its complete frozen source rule.");
                mutation = RemainingInventoryCatalog.Mutation(saved);
                ReconcileInstances(mutation, world);
                Reconcile(mutation, world);
                mutation.Replayed = true;
            }
            else
            {
                if (request.ItemId == BanxiaRetirement.BoxId && data.FormationReceiptAudit?.BanxiaRetirement is not null)
                    throw Reject(ResultCode.ItemNotFound, "半夏大陆礼盒已退役。");
                // Source InventoryData checks every possible stamina/energy outcome before
                // opening. One permitted box then grants its complete selected amount.
                if(remainingSource)
                    foreach(var type in rule.Rewards.Where(row=>row.RewardType is 5 or 8).Select(row=>row.RewardType).Distinct())
                        if(world.Wallet.Baseline.Currencies.Single(row=>row.CurrencyId==type).Balance >= (type==5?500uL:200uL))
                            throw Reject(ResultCode.ItemResourceAtLimit,"A possible box resource has reached its source item-use limit.");
                // The original modal sends one native command per box; each step is atomic.
                DebitItem(world, request.ItemId, 1);
                var sample = _draw(rule.TotalWeight);
                var reward = rule.Select(sample);
                var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState);
                mutation = new ItemUseMutation { ConsumedQuantity = 1 };
                Grant(account, world, partners, mutation, reward.RewardType, reward.DefinitionId, reward.Quantity);
                if (mutation.HeroUpserts.Count != 0) _growth.ApplyFormation(world, partners, HeartMethodService.Context(account, now));
                ResourceRecovery.AfterMutation(world);
                Reconcile(mutation, world);
                if (LuckyDrawMigration.IsActivated(data))
                    LuckyDrawService.RefreshHome(data, world, now);
                account.PartnerState = partners.ToByteArray();
                var draw = new RandomBoxDrawAudit(request.ItemId,rule.TotalWeight,sample,reward.SourceOptionId,
                    reward.RewardType,reward.DefinitionId,reward.Quantity);
                data.Operations.Add(key, new OperationRecord
                {
                    RequestSha256 = hash, Response = remainingSource ? RemainingInventoryCatalog.Encode(56,request,mutation,draw) : mutation.ToByteArray(),
                    ReceiptFormat = remainingSource ? RemainingInventoryCatalog.ReceiptFormat : null, CommittedAtMs = now.ToUnixTimeMilliseconds(),
                    ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = _resources.SourceSha256,
                    InventoryRuleVersion = sourceVersion, InventorySourceSha256 = sourceHash,
                    RandomBoxDraw = draw
                });
            }
            account.World = world.ToByteArray();
            var outcome = new RandomItemBoxOutcome { Ordinal = 1 };
            outcome.Rewards.Add(mutation.Rewards.Select(row => row.Clone()));
            var response = new RandomItemBoxCommitted
            {
                ActionId = request.ActionId, ItemId = request.ItemId,
                ProcessedTotal = 1, AppliedTotal = 1, SealedTotal = 1,
                Status = RandomItemBoxActionStatus.Sealed, NewOutcomes = { outcome }, Mutation = mutation
            };
            return PublishSourceItem(data, accountId, response, 56, now);
        });
    }
}
