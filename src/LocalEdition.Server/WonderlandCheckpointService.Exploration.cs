using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class WonderlandCheckpointService
{
    public const string ExplorationFeature = "wonderland-exploration";
    public const string ExplorationVersion = WonderlandExplorationCatalog.Version;
    public const string ExplorationSourceSha256 = WonderlandExplorationCatalog.SourceSha256;
    private static readonly Lazy<WonderlandExplorationCatalog> ExplorationRules = new(() => new());
    private sealed record ExplorationAction(string Action, uint RegionId, string? ExpeditionId);
    private sealed record ExplorationStep(WonderlandCheckpointRole After, ResourceRewardSummary[] Rewards,
        string? ExpeditionId, WonderlandExplorationDraw[] Draws);

    private GetFeatureViewResponse GetLegacyExploration(ulong owner, GetFeatureViewRequest request)
    {
        var selected = ExplorationView(request);
        return store.ReadActivityProjection(data =>
        {
            var (account, world) = RequireActive(data, owner);
            var now = ReadClock(data, account, world, clock.GetUtcNow());
            return new GetFeatureViewResponse { ProjectionJson = Bytes(ExplorationProjection(Role(data, owner), world, now, request.View, selected)) };
        });
    }

    public static void ValidateExplorationViewWire(GetFeatureViewRequest request, byte[] wire)
    {
        _ = ExplorationView(request);
        if (!wire.AsSpan().SequenceEqual(request.ToByteArray())) throw Reject(ResultCode.BadPayload, "探索视图必须使用canonical protobuf。");
    }

    public static void ValidateExplorationWire(ExecuteFeatureActionRequest request, byte[] wire)
    {
        _ = ParseExplorationRequest(request);
        if (!wire.AsSpan().SequenceEqual(request.ToByteArray())) throw Reject(ResultCode.BadPayload, "探索动作必须使用canonical protobuf。");
    }

    private ExecuteFeatureActionResponse ExecuteLegacyExploration(ulong owner, ExecuteFeatureActionRequest request)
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
            reply.ResultJson = ExplorationResult(action.Action, true, Role(data, owner), world, now, expedition);
            return reply;
        }, data =>
        {
            var (account, world) = RequireActive(data, owner);
            var now = ReadClock(data, account, world, clock.GetUtcNow());
            ResourceRecovery.Settle(world, now);
            var progress = Role(data, owner); var before = Clone(account); before.World = world.ToByteArray();
            var prefix = data.FormationReceiptAudit!;
            var (reply, after, evidence) = ApplyExplorationStep(account, world, progress, action, request.OperationId, now, null);
            account.World = world.ToByteArray();
            var fact = new WonderlandCheckpointTransaction(owner, ExplorationSourceSha256, raw,
                JsonSerializer.SerializeToUtf8Bytes(before), progress, prefix.CurrentReceipts.Length,
                FormationReceiptPolicy.RegistryHash(prefix.CurrentReceipts), null, AccountHash(account), evidence);
            var record = new OperationRecord { ReceiptFormat = ExplorationVersion, RequestSha256 = hash,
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
        ApplyExplorationStep(AccountRecord account, EnterWorldResponse world, WonderlandCheckpointRole progress,
            ExplorationAction action, ByteString operationId, DateTimeOffset now, WonderlandExplorationFact? original)
    {
        ExplorationStep step;
        if (original is null) step = ComputeExploration(action, world, progress, operationId, now, draw);
        else step = ReplayExploration(action, world, progress, operationId, now, original);
        var grant = rewards.Grant(account, world, now, step.Rewards);
        return (new ExecuteFeatureActionResponse { Grant = grant,
            ResultJson = ExplorationResult(action.Action, false, step.After, world, now, step.ExpeditionId) },
            step.After, new(action.Action, step.Draws));
    }

    private static ExplorationStep ComputeExploration(ExplorationAction action, EnterWorldResponse world,
        WonderlandCheckpointRole role, ByteString operationId, DateTimeOffset now, Func<int, int> sample)
    {
        if (world.Profile.Baseline.Role.Level < 60) throw Reject(ResultCode.ActivityUnavailable, "奇境探索60级开放。");
        var rules = ExplorationRules.Value; var at = now.ToUnixTimeMilliseconds();
        var progress = role.Exploration ?? NewExploration(at);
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
            if (action.RegionId != 1) throw Reject(ResultCode.UnsupportedCommand, "后续地区关卡尚未实现，不能假定已通关出发。");
            if (!RegionUnlocked(progress, action.RegionId) || !RegionCleared(role, action.RegionId))
                throw Reject(ResultCode.ActivityUnavailable, "探索须真实清理本区十关并领完四箱。");
            var region = progress.Regions.Single(row => row.RegionId == action.RegionId); var source = rules.Explore[action.RegionId];
            if (region.Job is not null) throw Reject(ResultCode.RequestConflict, "本区上一探索仍在进行或待领取。");
            var experts = WonderlandExplorationCatalog.U(source, "Explorer");
            if (ExpertCapacity(progress) - ReservedExperts(progress, at) < experts)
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

    private static void PayExplorationCosts(EnterWorldResponse world, ResourceRewardSummary[] costs)
    {
        foreach (var cost in costs)
        {
            var enough = cost.RewardType == 4
                ? world.Inventory.Baseline.Items.Any(row => row.ItemId == cost.DefinitionId && row.Quantity >= cost.Quantity)
                : world.Wallet.Baseline.Currencies.Any(row => row.CurrencyId == cost.RewardType && row.Balance >= cost.Quantity);
            if (!enough) throw Reject(ResultCode.ItemNotEnough, $"探索真实费用不足：{cost.RewardType}/{cost.DefinitionId}/{cost.Quantity}。");
        }
        foreach (var cost in costs)
            if (cost.RewardType == 4)
            {
                var stack = world.Inventory.Baseline.Items.Single(row => row.ItemId == cost.DefinitionId); stack.Quantity -= cost.Quantity;
                if (stack.Quantity == 0) world.Inventory.Baseline.Items.Remove(stack);
            }
            else world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == cost.RewardType).Balance -= cost.Quantity;
    }

    private static WonderlandExplorationProgress NewExploration(long at) => new(ExplorationVersion, ExplorationSourceSha256, at, 1,
        Enumerable.Range(1, 4).Select(id => new WonderlandExplorationRegion((uint)id, 0, [], null)).ToArray(), null);
    private static WonderlandExplorationProgress ReplaceRegion(WonderlandExplorationProgress progress, WonderlandExplorationRegion region) =>
        progress with { Regions = progress.Regions.Select(row => row.RegionId == region.RegionId ? region : row).ToArray() };
    private static uint ExpertCapacity(WonderlandExplorationProgress progress) => checked(5 + (progress.CampLevel - 1) * 3);
    private static uint ReservedExperts(WonderlandExplorationProgress progress, long at) => checked((uint)progress.Regions.Where(row => row.Job is not null && row.Job.EndsAtMs > at).Sum(row => (long)row.Job!.Experts));
    private static bool RegionUnlocked(WonderlandExplorationProgress progress, uint region) => region <= HighestUnlocked(progress);
    private static uint HighestUnlocked(WonderlandExplorationProgress progress)
    {
        var level = 1u;
        while (level < 4 && progress.Regions[checked((int)level - 1)].Process == 500) level++;
        return level;
    }
    private static bool RegionCleared(WonderlandCheckpointRole role, uint id) => id == 1 && role.Completed == 10 && role.Box2Claimed && role.Box4Claimed && role.Box8Claimed && role.Box10Claimed;
    private static WonderlandExplorationAltar MatureAltar(WonderlandExplorationAltar altar, long at)
    {
        var units = altar.UnitLevels.ToList(); var next = altar.NextUnitAtMs;
        while (units.Count < 4 && next <= at) { units.Add(altar.Level); next = checked(next + WonderlandExplorationCatalog.AltarUnitMs); }
        return altar with { UnitLevels = units.ToArray(), NextUnitAtMs = next };
    }

    private static ByteString ExplorationResult(string action, bool replayed, WonderlandCheckpointRole role, EnterWorldResponse world,
        DateTimeOffset now, string? expedition) => Bytes(new { feature = ExplorationFeature, action, replayed,
            projection = ExplorationProjection(role, world, now, "main", 0), expedition_id = expedition });

    private static object ExplorationProjection(WonderlandCheckpointRole role, EnterWorldResponse world, DateTimeOffset now, string view, uint selected)
    {
        var rules = ExplorationRules.Value; var at = now.ToUnixTimeMilliseconds(); var progress = role.Exploration ?? NewExploration(at);
        var capacity = ExpertCapacity(progress); var reserved = ReservedExperts(progress, at); var level = world.Profile.Baseline.Role.Level;
        object Reward(ResourceRewardSummary reward) => new { reward_type = reward.RewardType, definition_id = reward.DefinitionId, quantity = reward.Quantity };
        var altar = progress.Altar is null ? null : MatureAltar(progress.Altar, at);
        return new
        {
            feature = ExplorationFeature, version = ExplorationVersion, source_sha256 = ExplorationSourceSha256, initialized = role.Exploration is not null,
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
                    checkpoints_implemented = region.RegionId == 1, checkpoints_completed = region.RegionId == 1 ? role.Completed : 0,
                    region_completed = RegionCleared(role, region.RegionId), process = region.Process, process_target = 500,
                    exploration_available = level >= 60 && RegionUnlocked(progress, region.RegionId) && RegionCleared(role, region.RegionId),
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

    private static uint ExplorationView(GetFeatureViewRequest request)
    {
        if (request.Feature != ExplorationFeature || !request.Equals(new GetFeatureViewRequest { Feature = ExplorationFeature, View = request.View }))
            throw Reject(ResultCode.BadPayload, "探索视图字段不完整或含未知字段。");
        return request.View switch { "main" or "camp" or "altar" => 0u, "region:1" => 1u, "region:2" => 2u, "region:3" => 3u, "region:4" => 4u,
            _ => throw Reject(ResultCode.BadPayload, "探索只接受具名main/camp/altar/region:1..4视图。") };
    }

    private static ExplorationAction ParseExplorationRequest(ExecuteFeatureActionRequest request)
    {
        if (request.Feature != ExplorationFeature || request.OperationId.Length != 16 ||
            request.Action is not ("depart" or "claim-expedition" or "upgrade-camp" or "altar-open" or "claim-altar") ||
            !request.Equals(new ExecuteFeatureActionRequest { Feature = ExplorationFeature, OperationId = request.OperationId, Action = request.Action, PayloadJson = request.PayloadJson }))
            throw Reject(ResultCode.BadPayload, "探索动作、操作编号或字段无效。");
        try
        {
            using var document = JsonDocument.Parse(request.PayloadJson.ToByteArray()); var root = document.RootElement;
            var fields = request.Action == "depart" ? new[] { "region_id" } : request.Action == "claim-expedition" ? new[] { "region_id", "expedition_id" } : [];
            if (root.ValueKind != JsonValueKind.Object || !root.EnumerateObject().Select(row => row.Name).Order(StringComparer.Ordinal).SequenceEqual(fields.Order(StringComparer.Ordinal)))
                throw Reject(ResultCode.BadPayload, "探索payload必须使用精确字段，无额外或重复字段。");
            var region = fields.Length == 0 ? 0u : root.GetProperty("region_id").GetUInt32();
            if (fields.Length != 0 && region is < 1 or > 4) throw Reject(ResultCode.BadPayload, "探索地区必须是1..4。");
            var expedition = request.Action == "claim-expedition" ? root.GetProperty("expedition_id").GetString() : null;
            if (request.Action == "claim-expedition" && string.IsNullOrEmpty(expedition)) throw Reject(ResultCode.BadPayload, "领取须携带唯一真实探索编号。");
            return new(request.Action, region, expedition);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        { throw new CommandRejectedException(ResultCode.BadPayload, "探索payload类型或JSON无效：" + error.Message); }
    }
}
