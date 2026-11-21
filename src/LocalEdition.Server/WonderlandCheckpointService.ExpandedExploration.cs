using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class WonderlandCheckpointService
{
    public GetFeatureViewResponse GetExploration(ulong owner, GetFeatureViewRequest request)
    {
        var selected = ExplorationView(request);
        return store.ReadActivityProjection(data =>
        {
            var (account, world) = RequireActive(data, owner);
            var now = ReadClock(data, account, world, clock.GetUtcNow());
            return new GetFeatureViewResponse { ProjectionJson = Bytes(ExpandedExplorationProjection(Role(data, owner), world, now, request.View, selected, data.WonderlandCheckpoints!.Gathering)) };
        });
    }

    public ExecuteFeatureActionResponse ExecuteExploration(ulong owner, ExecuteFeatureActionRequest request)
    {
        var action = ParseExplorationRequest(request); var key = Key(owner, request.OperationId);
        var raw = request.ToByteArray(); var hash = FormationReceiptPolicy.Hash(raw);
        return store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var prior)) return null;
            if (!IsExplorationReceipt(prior) || prior.RequestSha256 != hash)
                throw Reject(ResultCode.RequestConflict, "探索操作编号已用于另一请求。");
            ValidateOperation(prior, key, 259);
            var (account, world) = RequireActive(data, owner);
            var now = ReadClock(data, account, world, clock.GetUtcNow());
            ResourceRecovery.Settle(world, now);
            var reply = ExecuteFeatureActionResponse.Parser.ParseFrom(prior.Response);
            rewards.Reconcile(reply.Grant, world);
            using var original = JsonDocument.Parse(reply.ResultJson.ToByteArray());
            var expedition = original.RootElement.GetProperty("expedition_id").GetString();
            reply.ResultJson = prior.ReceiptFormat == ExplorationVersion ? ExplorationResult(action.Action, true, Role(data, owner), world, now, expedition)
                : ExpandedExplorationResult(action.Action, true, Role(data, owner), world, now, expedition, data.WonderlandCheckpoints!.Gathering);
            return reply;
        }, data =>
        {
            var (account, world) = RequireActive(data, owner);
            var now = ReadClock(data, account, world, clock.GetUtcNow());
            ResourceRecovery.Settle(world, now);
            var progress = Role(data, owner); var before = Clone(account); before.World = world.ToByteArray();
            var prefix = data.FormationReceiptAudit!;
            var (reply, after, evidence) = ApplyExpandedExplorationStep(account, world, progress, action, request.OperationId, now, null, data.WonderlandCheckpoints!.Gathering);
            account.World = world.ToByteArray();
            var fact = new WonderlandCheckpointTransaction(owner, WonderlandCheckpointCatalog.RegionsSourceSha256, raw,
                JsonSerializer.SerializeToUtf8Bytes(before), progress, prefix.CurrentReceipts.Length,
                FormationReceiptPolicy.RegistryHash(prefix.CurrentReceipts), null, AccountHash(account), evidence);
            var record = new OperationRecord { ReceiptFormat = ExpandedExplorationVersion, RequestSha256 = hash,
                CommittedAtMs = now.ToUnixTimeMilliseconds(), Response = reply.ToByteArray(), WonderlandCheckpointTransaction = fact,
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256 };
            ValidateOperation(record, key, 259);
            var state = data.WonderlandCheckpoints!;
            data.WonderlandCheckpoints = Seal(data, state with { Roles = state.Roles.Select(row => row.AccountId == owner ? after : row).ToArray() });
            data.Operations.Add(key, record); FormationReceiptPolicy.AddCurrent(data, key, record);
            return reply;
        });
    }

    private (ExecuteFeatureActionResponse Reply, WonderlandCheckpointRole After, WonderlandExplorationFact Evidence)
        ApplyExpandedExplorationStep(AccountRecord account, EnterWorldResponse world, WonderlandCheckpointRole progress,
            ExplorationAction action, ByteString operationId, DateTimeOffset now, WonderlandExplorationFact? original, WonderlandGatheringState? gathering = null)
    {
        gathering = original is null ? gathering : original.GatheringBefore;
        ExplorationStep step;
        if (original is null) step = ComputeExpandedExploration(action, world, progress, operationId, now, draw, gathering);
        else step = ReplayExpandedExploration(action, world, progress, operationId, now, original);
        var grant = rewards.Grant(account, world, now, step.Rewards);
        return (new ExecuteFeatureActionResponse { Grant = grant,
            ResultJson = ExpandedExplorationResult(action.Action, false, step.After, world, now, step.ExpeditionId, gathering) },
            step.After, new(action.Action, step.Draws, gathering));
    }

    private static ExplorationStep ComputeExpandedExploration(ExplorationAction action, EnterWorldResponse world,
        WonderlandCheckpointRole role, ByteString operationId, DateTimeOffset now, Func<int, int> sample, WonderlandGatheringState? gathering = null)
    {
        if (world.Profile.Baseline.Role.Level < 60) throw Reject(ResultCode.ActivityUnavailable, "奇境探索60级开放。");
        var rules = ExplorationRules.Value; var at = now.ToUnixTimeMilliseconds();
        if (gathering is not null && at < gathering.LastAtMs) throw new InvalidDataException("Exploration clock predates its exact gathering reservation prefix.");
        var progress = ExpandedProgress(role.Exploration, at);
        var altar = progress.Altar is null ? null : MatureAltar(progress.Altar, at);
        progress = progress with { Altar = altar };
        var draws = new List<WonderlandExplorationDraw>(); var grants = Array.Empty<ResourceRewardSummary>(); string? expedition = null;
        int Draw(int upper)
        {
            var value = sample(upper);
            if (upper <= 0 || value < 0 || value >= upper) throw new InvalidDataException("Exploration random draw is outside its exact source bound.");
            draws.Add(new(upper, value)); return value;
        }
        if (action.Action == "depart")
        {
            if (!RegionUnlocked(progress, action.RegionId) || !RegionalCleared(role, action.RegionId))
                throw Reject(ResultCode.ActivityUnavailable, "探索须真实清理本区十关并领完四箱。");
            var region = progress.Regions.Single(row => row.RegionId == action.RegionId); var source = rules.Explore[action.RegionId];
            if (region.Job is not null) throw Reject(ResultCode.RequestConflict, "本区上一探索仍在进行或待领取。");
            var experts = WonderlandExplorationCatalog.U(source, "Explorer");
            if (ExpertCapacity(progress) - ReservedExpandedExperts(progress, at, gathering, role.AccountId) < experts)
                throw Reject(ResultCode.ActivityUnavailable, "空闲探险专家不足。");
            PayExplorationCosts(world, WonderlandExplorationCatalog.Rewards(source, "Consume"));
            var minimum = WonderlandExplorationCatalog.U(source, "Scheduleadd_min");
            var maximum = WonderlandExplorationCatalog.U(source, "Scheduleadd_max");
            var delta = checked(minimum + (uint)Draw(checked((int)(maximum - minimum + 1))));
            var rewardPool = new List<uint> { 1, 2, 3, 4 }; var selectedRewards = new List<uint>();
            for (var i = 0u; i < WonderlandExplorationCatalog.U(source, "RewardNum"); i++)
            { var index = Draw(rewardPool.Count); selectedRewards.Add(rewardPool[index]); rewardPool.RemoveAt(index); }
            var remaining = Enumerable.Range(1, rules.GatherSlots(action.RegionId).Length).Select(i => (uint)i).Except(region.DiscoveredSlots).ToList();
            var discoveries = new List<uint>();
            if (remaining.Count > 0 && Draw(2) == 0)
            {
                var low = WonderlandExplorationCatalog.U(source, "Gathernum_min"); var high = WonderlandExplorationCatalog.U(source, "Gathernum_max");
                var count = checked(low + (uint)Draw(checked((int)(high - low + 1))));
                for (var i = 0u; i < count && remaining.Count > 0; i++)
                { var index = Draw(remaining.Count); discoveries.Add(remaining[index]); remaining.RemoveAt(index); }
            }
            expedition = Key(role.AccountId, operationId);
            var job = new WonderlandExpedition(expedition, at, checked(at + WonderlandExplorationCatalog.DurationMs), experts,
                delta, selectedRewards.ToArray(), discoveries.ToArray());
            progress = ReplaceRegion(progress, region with { Job = job });
        }
        else if (action.Action == "claim-expedition")
        {
            var region = progress.Regions.Single(row => row.RegionId == action.RegionId);
            var job = region.Job ?? throw Reject(ResultCode.ActivityUnavailable, "本区没有待领取的真实探索。");
            if (job.ExpeditionId != action.ExpeditionId) throw Reject(ResultCode.RequestConflict, "探索编号不属于本次待领取记录。");
            if (at < job.EndsAtMs) throw Reject(ResultCode.ActivityUnavailable, "探索两小时尚未结束。");
            var pool = WonderlandExplorationCatalog.Rewards(rules.Explore[action.RegionId], "Reward");
            grants = job.RewardIndices.Select(i => pool[checked((int)i - 1)].Clone()).ToArray(); expedition = job.ExpeditionId;
            progress = ReplaceRegion(progress, region with { Process = Math.Min(500u, checked(region.Process + job.ProgressDelta)),
                DiscoveredSlots = region.DiscoveredSlots.Concat(job.DiscoverySlots).Order().ToArray(), Job = null });
        }
        else if (action.Action == "upgrade-camp")
        {
            if (progress.CampLevel == 6) throw Reject(ResultCode.ActivityUnavailable, "营地已达到六级上限。");
            PayExplorationCosts(world, WonderlandExplorationCatalog.Rewards(rules.Camp[progress.CampLevel + 1], "Consume"));
            progress = progress with { CampLevel = progress.CampLevel + 1 };
        }
        else if (action.Action == "altar-open")
        {
            if (progress.Altar is not null) throw Reject(ResultCode.RequestConflict, "祭坛起算已冻结，后续查看使用纯读视图。");
            progress = progress with { Altar = new(at, checked(at + WonderlandExplorationCatalog.AltarUnitMs), HighestUnlocked(progress), []) };
        }
        else if (action.Action == "claim-altar")
        {
            var current = progress.Altar ?? throw Reject(ResultCode.ActivityUnavailable, "祭坛须首次真实打开后开始计时。");
            if (current.UnitLevels.Length == 0) throw Reject(ResultCode.ActivityUnavailable, "祭坛尚未产生完整半小时单位。");
            grants = rules.AltarRewards(current.UnitLevels);
            progress = progress with { Altar = new(at, checked(at + WonderlandExplorationCatalog.AltarUnitMs), HighestUnlocked(progress), []) };
        }
        else throw new InvalidDataException("Unknown approved exploration transition.");
        if (progress.Altar is not null) progress = progress with { Altar = progress.Altar with { Level = HighestUnlocked(progress) } };
        return new(role with { Exploration = progress }, grants, expedition, draws.ToArray());
    }

    private static ByteString ExpandedExplorationResult(string action, bool replayed, WonderlandCheckpointRole role, EnterWorldResponse world,
        DateTimeOffset now, string? expedition, WonderlandGatheringState? gathering = null) => Bytes(new { feature = ExplorationFeature, action, replayed,
            projection = ExpandedExplorationProjection(role, world, now, "main", 0, gathering), expedition_id = expedition });

    private static object ExpandedExplorationProjection(WonderlandCheckpointRole role, EnterWorldResponse world, DateTimeOffset now, string view, uint selected, WonderlandGatheringState? gathering = null)
    {
        var rules = ExplorationRules.Value; var at = now.ToUnixTimeMilliseconds(); var progress = ExpandedProgress(role.Exploration, at);
        var capacity = ExpertCapacity(progress); var reserved = ReservedExpandedExperts(progress, at, gathering, role.AccountId); var level = world.Profile.Baseline.Role.Level;
        object Reward(ResourceRewardSummary reward) => new { reward_type = reward.RewardType, definition_id = reward.DefinitionId, quantity = reward.Quantity };
        var altar = progress.Altar is null ? null : MatureAltar(progress.Altar, at);
        return new
        {
            feature = ExplorationFeature, version = ExpandedExplorationVersion, source_sha256 = WonderlandCheckpointCatalog.RegionsSourceSha256, initialized = role.Exploration is not null,
            view, selected_region_id = selected, required_level = 60, level, unlocked = level >= 60,
            experts = new { capacity, reserved, free = capacity - reserved },
            camp = new { level = progress.CampLevel, max_level = 6, upgrade_available = level >= 60 && progress.CampLevel < 6,
                upgrade_costs = (progress.CampLevel < 6 ? WonderlandExplorationCatalog.Rewards(rules.Camp[progress.CampLevel + 1], "Consume") : []).Select(Reward) },
            regions = progress.Regions.Select(region =>
            {
                var raw = rules.Explore[region.RegionId]; var job = region.Job;
                var pool = WonderlandExplorationCatalog.Rewards(raw, "Reward");
                object? jobView = job is null ? null : new { expedition_id = job.ExpeditionId, started_at_ms = job.StartedAtMs, ends_at_ms = job.EndsAtMs,
                    matured = at >= job.EndsAtMs, claimable = at >= job.EndsAtMs, reserved_experts = at < job.EndsAtMs ? job.Experts : 0,
                    progress_delta = job.ProgressDelta, rewards = job.RewardIndices.Select(i => Reward(pool[checked((int)i - 1)])) };
                var gather = rules.GatherSlots(region.RegionId);
                return new { region_id = region.RegionId, name = raw.GetProperty("Name").GetString(), unlocked = RegionUnlocked(progress, region.RegionId),
                    checkpoints_implemented = true, checkpoints_completed = RegionalProgress(role, region.RegionId).Completed,
                    region_completed = RegionalCleared(role, region.RegionId), process = region.Process, process_target = 500,
                    exploration_available = level >= 60 && RegionUnlocked(progress, region.RegionId) && RegionalCleared(role, region.RegionId),
                    depart_costs = WonderlandExplorationCatalog.Rewards(raw, "Consume").Select(Reward), experts_required = WonderlandExplorationCatalog.U(raw, "Explorer"),
                    reward_count = WonderlandExplorationCatalog.U(raw, "RewardNum"), reward_pool = pool.Select(Reward), job = jobView,
                    discovered_slots = region.DiscoveredSlots.Select(slot => new { slot, configuration_id = gather[checked((int)slot - 1)], point_id = slot + "-" + gather[checked((int)slot - 1)] }) };
            }),
            altar = new { initialized = altar is not null, level = HighestUnlocked(progress),
                elapsed_seconds = altar is null ? 0 : Math.Min(7200L, (at - altar.StartedAtMs) / 1000),
                complete_units = altar?.UnitLevels.Length ?? 0, maximum_units = 4, claimable = altar is not null && altar.UnitLevels.Length > 0,
                rewards = rules.AltarRewards(altar?.UnitLevels ?? []).Select(Reward) }
        };
    }

    private static WonderlandExplorationProgress ExpandedProgress(WonderlandExplorationProgress? progress, long at)
    {
        if(progress is null)return NewExploration(at) with {Version=ExpandedExplorationVersion,SourceSha256=WonderlandCheckpointCatalog.RegionsSourceSha256};
        if(progress.Version==ExplorationVersion && progress.SourceSha256==ExplorationSourceSha256)
            return progress with {Version=ExpandedExplorationVersion,SourceSha256=WonderlandCheckpointCatalog.RegionsSourceSha256};
        if(progress.Version==ExpandedExplorationVersion && progress.SourceSha256==WonderlandCheckpointCatalog.RegionsSourceSha256)return progress;
        throw new InvalidDataException("Unknown exact exploration state version/source.");
    }

    // i7 adds authenticated gathering reservations here, with its frozen before-shared snapshot.
    private static uint ReservedExpandedExperts(WonderlandExplorationProgress progress, long at, WonderlandGatheringState? gathering, ulong owner) =>
        checked(ReservedExperts(progress, at) + GatheringReserved(gathering, owner, at));
}
