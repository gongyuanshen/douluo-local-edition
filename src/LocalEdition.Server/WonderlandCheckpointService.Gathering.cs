using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class WonderlandCheckpointService
{
    public const string GatheringFeature = "wonderland-gathering";
    public const string GatheringVersion = WonderlandGatheringCatalog.Version;
    private static readonly Lazy<WonderlandGatheringCatalog> GatheringRules = new(() => new());
    private sealed record GatheringAction(string Action, uint RegionId, uint Slot, uint ConfigurationId,
        ulong NodeVersion, uint Units, uint ProtectionId, string? TokenId);
    private sealed record GatheringTransition(WonderlandGatheringState State, ResourceRewardSummary[] Rewards,
        ResourceRewardSummary[] OtherRewards, bool SettleOther, string? TokenId, long ExpiresAtMs);

    public GetFeatureViewResponse GetGathering(ulong owner, GetFeatureViewRequest request)
    {
        var selected = GatheringView(request);
        return store.ReadActivityProjection(data =>
        {
            var (account, world) = RequireActive(data, owner);
            var now = ReadClock(data, account, world, clock.GetUtcNow());
            if (data.WonderlandCheckpoints!.Gathering is { } shared && now.ToUnixTimeMilliseconds() < shared.LastAtMs)
                throw new InvalidDataException("Gathering read clock moved before the last authenticated shared transition.");
            return new GetFeatureViewResponse { ProjectionJson = Bytes(GatheringProjection(Role(data, owner), world,
                data.WonderlandCheckpoints!.Gathering, now.ToUnixTimeMilliseconds(), request.View, selected.Region, selected.Point)) };
        });
    }

    public static void ValidateGatheringViewWire(GetFeatureViewRequest request, byte[] wire)
    {
        _ = GatheringView(request);
        if (!wire.AsSpan().SequenceEqual(request.ToByteArray())) throw Reject(ResultCode.BadPayload, "采集视图须canonical protobuf。");
    }

    public static void ValidateGatheringWire(ExecuteFeatureActionRequest request, byte[] wire)
    {
        _ = ParseGatheringRequest(request);
        if (!wire.AsSpan().SequenceEqual(request.ToByteArray())) throw Reject(ResultCode.BadPayload, "采集动作须canonical protobuf。");
    }

    public ExecuteFeatureActionResponse ExecuteGathering(ulong owner, ExecuteFeatureActionRequest request)
    {
        var action = ParseGatheringRequest(request); var key = Key(owner, request.OperationId);
        var source = GatheringRules.Value;
        rewards.Validate(source.Gather.Keys.Select(source.Output).Concat(source.Gather.Keys.Select(source.Cost)).Concat(source.Defend.Keys.Select(id =>
            new ResourceRewardSummary { RewardType = 4, DefinitionId = source.ProtectionItem(id), Quantity = 1 })));
        var raw = request.ToByteArray(); var hash = FormationReceiptPolicy.Hash(raw);
        return store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var prior)) return null;
            if (!IsGatheringReceipt(prior) || prior.RequestSha256 != hash)
                throw Reject(ResultCode.RequestConflict, "采集操作编号已属于另一真实请求。");
            ValidateOperation(prior, key, 259);
            var (account, world) = RequireActive(data, owner);
            var now = ReadClock(data, account, world, clock.GetUtcNow()); ResourceRecovery.Settle(world, now);
            var reply = ExecuteFeatureActionResponse.Parser.ParseFrom(prior.Response);
            rewards.Reconcile(reply.Grant, world);
            using var old = JsonDocument.Parse(reply.ResultJson.ToByteArray());
            var originalToken = old.RootElement.GetProperty("token_id").GetString();
            var currentToken = data.WonderlandCheckpoints!.Gathering!.Tokens.SingleOrDefault(row => row.TokenId == originalToken && row.ChallengerId == owner);
            reply.ResultJson = GatheringResult(action.Action, true, Role(data, owner), world, data.WonderlandCheckpoints!.Gathering!,
                now.ToUnixTimeMilliseconds(), currentToken?.TokenId, currentToken?.ExpiresAtMs ?? 0,
                prior.WonderlandCheckpointTransaction!.Gathering!.Battle);
            return reply;
        }, data =>
        {
            var (account, world) = RequireActive(data, owner);
            var now = ReadClock(data, account, world, clock.GetUtcNow()); ResourceRecovery.Settle(world, now);
            var state = data.WonderlandCheckpoints!; var progress = Role(data, owner);
            var shared = state.Gathering;
            var otherId = GatheringOther(shared, action, owner);
            AccountRecord? other = null; WonderlandCheckpointRole? otherProgress = null;
            if (otherId != 0)
            {
                other = WorldService.RequireAccount(data, otherId); otherProgress = Role(data, otherId);
                var otherWorld = WorldService.ReadSavedWorld(other);
                _ = ReadClock(data, other, otherWorld, now);
            }
            var before = Clone(account); before.World = world.ToByteArray();
            var beforeOther = other is null ? null : Clone(other);
            var prefix = data.FormationReceiptAudit!;
            var (reply, transition, battle) = ApplyGatheringStep(data, account, world, progress, shared, other,
                action, request.OperationId, now, null);
            account.World = world.ToByteArray();
            var evidence = new WonderlandGatheringFact(shared, beforeOther is null ? null : JsonSerializer.SerializeToUtf8Bytes(beforeOther),
                otherProgress, other is null ? null : AccountHash(other), battle, GatheringHash(transition.State));
            var fact = new WonderlandCheckpointTransaction(owner, WonderlandGatheringCatalog.SourceSha256, raw,
                JsonSerializer.SerializeToUtf8Bytes(before), progress, prefix.CurrentReceipts.Length,
                FormationReceiptPolicy.RegistryHash(prefix.CurrentReceipts), null, AccountHash(account), Gathering: evidence);
            var record = new OperationRecord { ReceiptFormat = GatheringVersion, RequestSha256 = hash,
                CommittedAtMs = now.ToUnixTimeMilliseconds(), Response = reply.ToByteArray(), WonderlandCheckpointTransaction = fact,
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256 };
            ValidateOperation(record, key, 259);
            data.WonderlandCheckpoints = Seal(data, state with { Gathering = transition.State });
            data.Operations.Add(key, record); FormationReceiptPolicy.AddCurrent(data, key, record);
            return reply;
        });
    }

    private (ExecuteFeatureActionResponse Reply, GatheringTransition Transition, WonderlandGatheringBattle? Battle)
        ApplyGatheringStep(SaveData data, AccountRecord account, EnterWorldResponse world, WonderlandCheckpointRole role,
            WonderlandGatheringState? before, AccountRecord? other, GatheringAction action, ByteString operationId,
            DateTimeOffset now, WonderlandGatheringBattle? original)
    {
        var otherWorld = other is null ? null : WorldService.ReadSavedWorld(other);
        WonderlandGatheringBattle? battle = null;
        if (action.Action == "challenge")
        {
            RequireGatheringTarget(role, world, before, action, account.AccountId, now.ToUnixTimeMilliseconds());
            battle = PlayGathering(data, account, world, other!, otherWorld!, action.ConfigurationId, now, operationId, original);
        }
        var transition = ComputeGathering(role, world, before, otherWorld, action, operationId, now.ToUnixTimeMilliseconds(), battle);
        var grant = rewards.Grant(account, world, now, transition.Rewards);
        if (action.Action == "protect")
        {
            // The source protection SKU is an extension: publish its last-item deletion explicitly, without adding unrelated legacy zero columns.
            var item = GatheringRules.Value.ProtectionItem(action.ProtectionId);
            if (!grant.ItemStacks.Any(row => row.ItemId == item)) grant.ItemStacks.Add(new ItemStack { ItemId = item, Quantity = 0 });
            rewards.Reconcile(grant, world);
        }
        if (transition.SettleOther)
        {
            // Settlement belongs to the same pending root as the new owner's payment, never a second commit.
            ResourceRecovery.Settle(otherWorld!, now);
            _ = rewards.Grant(other!, otherWorld!, now, transition.OtherRewards);
            other!.World = otherWorld!.ToByteArray();
        }
        return (new ExecuteFeatureActionResponse { Grant = grant, ResultJson = GatheringResult(action.Action, false, role, world,
            transition.State, now.ToUnixTimeMilliseconds(), transition.TokenId, transition.ExpiresAtMs, battle) }, transition, battle);
    }

    private static GatheringTransition ComputeGathering(WonderlandCheckpointRole role, EnterWorldResponse world,
        WonderlandGatheringState? before, EnterWorldResponse? otherWorld, GatheringAction action, ByteString operationId,
        long at, WonderlandGatheringBattle? battle)
    {
        if (world.Profile.Baseline.Role.Level < 60) throw Reject(ResultCode.ActivityUnavailable, "公共采集60级开放。");
        var state = before ?? NewGathering(); var rules = GatheringRules.Value;
        if (at < state.LastAtMs) throw new InvalidDataException("Gathering action clock moved before the last authenticated shared transition.");
        var nodes = state.Nodes.ToList(); var tokens = state.Tokens.ToList();
        var grants = Array.Empty<ResourceRewardSummary>(); var otherGrants = Array.Empty<ResourceRewardSummary>();
        var settleOther = false; string? tokenId = null; long expires = 0;
        if (action.Action == "confirm")
        {
            var token = tokens.SingleOrDefault(row => row.TokenId == action.TokenId && row.ChallengerId == role.AccountId)
                ?? throw Reject(ResultCode.RequestConflict, "本次真实胜方确认令牌不存在或已消耗。");
            if (action.Units == 0)
            {
                tokens.Remove(token);
                return new(state with { LastAtMs = at, Tokens = OrderTokens(tokens) }, [], [], false, null, 0);
            }
            if (at >= token.ExpiresAtMs) throw Reject(ResultCode.RequestConflict, "真实胜方确认已超过60秒。");
            var config = ExplorationRules.Value.GatherSlots(token.RegionId)[checked((int)token.Slot - 1)];
            action = action with { RegionId = token.RegionId, Slot = token.Slot, ConfigurationId = config, NodeVersion = token.NodeVersion };
            var current = RequireGatheringPoint(role, state, action);
            if (current.OwnerId != token.DefenderId || current.OwnerId == role.AccountId || current.ProtectUntilMs > at)
                throw Reject(ResultCode.RequestConflict, "点已变更归属或新增保护，本次令牌不能转占。");
            RequireGatheringCapacity(role, state, at); RequireGatheringUnits(config, action.Units);
            PayGathering(world, rules.Cost(config), action.Units);
            otherGrants = GatheringSettlement(current, at); settleOther = true;
            nodes.RemoveAll(row => row.RegionId == current.RegionId && row.Slot == current.Slot);
            nodes.Add(StartGathering(role, world, current, action.Units, operationId, at)); tokens.Remove(token);
        }
        else
        {
            var current = RequireGatheringPoint(role, state, action);
            if (action.Action == "start")
            {
                if (current.OwnerId != 0 && (current.EndsAtMs > at || current.OwnerId == role.AccountId))
                    throw Reject(ResultCode.RequestConflict, "点仍由实际角色采集，或本人上一采集尚未领取。");
                RequireGatheringCapacity(role, state, at); RequireGatheringUnits(action.ConfigurationId, action.Units);
                PayGathering(world, rules.Cost(action.ConfigurationId), action.Units);
                if (current.OwnerId != 0) { otherGrants = GatheringSettlement(current, at); settleOther = true; }
                nodes.RemoveAll(row => row.RegionId == current.RegionId && row.Slot == current.Slot);
                nodes.Add(StartGathering(role, world, current, action.Units, operationId, at));
            }
            else if (action.Action == "harvest")
            {
                if (current.OwnerId != role.AccountId) throw Reject(ResultCode.RequestConflict, "原采集已结清/转占，当前角色无待领采集。");
                grants = GatheringSettlement(current, at);
                nodes.Remove(current);
                nodes.Add(current with { Version = checked(current.Version + 1), OwnerId = 0, OwnerName = "", JobId = "", StartedAtMs = 0,
                    EndsAtMs = 0, PlannedUnits = 0, ProtectUntilMs = 0 });
            }
            else if (action.Action == "protect")
            {
                if (current.OwnerId != role.AccountId || current.EndsAtMs <= at)
                    throw Reject(ResultCode.RequestConflict, "仅本人仍在采集中的真实节点可使用保护。");
                var item = rules.ProtectionItem(action.ProtectionId);
                PayGathering(world, new ResourceRewardSummary { RewardType = 4, DefinitionId = item, Quantity = 1 }, 1);
                nodes.Remove(current); nodes.Add(current with { Version = checked(current.Version + 1),
                    ProtectUntilMs = Math.Min(current.EndsAtMs, checked(Math.Max(at, current.ProtectUntilMs) + rules.ProtectionMs(action.ProtectionId))) });
            }
            else if (action.Action == "challenge")
            {
                RequireGatheringTarget(role, world, state, action, role.AccountId, at);
                if (battle is null) throw new InvalidDataException("Gathering challenge lost its actual two-player battle.");
                if (GatheringWon(battle))
                {
                    if (tokens.Any(row => row.ChallengerId == role.AccountId && row.ExpiresAtMs > at))
                        throw Reject(ResultCode.RequestConflict, "已有真实胜方确认待处理，须先确认/取消。");
                    tokens.RemoveAll(row => row.ChallengerId == role.AccountId);
                    tokenId = Key(role.AccountId, operationId); expires = checked(at + WonderlandGatheringCatalog.ConfirmationMs);
                    tokens.Add(new(tokenId, role.AccountId, current.OwnerId, current.RegionId, current.Slot, current.Version,
                        battle.BattleId, at, expires));
                }
            }
            else throw new InvalidDataException("Unknown approved gathering transition.");
        }
        if (settleOther && otherWorld is null) throw new InvalidDataException("Atomic gathering settlement lost the actual previous owner's complete world.");
        return new(state with { LastAtMs = at, Nodes = nodes.OrderBy(row => row.RegionId).ThenBy(row => row.Slot).ToArray(), Tokens = OrderTokens(tokens) },
            grants, otherGrants, settleOther, tokenId, expires);
    }

    private static WonderlandGatheringState NewGathering() => new(GatheringVersion, WonderlandGatheringCatalog.SourceSha256, 0, [], []);
    private static WonderlandGatheringToken[] OrderTokens(IEnumerable<WonderlandGatheringToken> tokens) => tokens.OrderBy(row => row.TokenId, StringComparer.Ordinal).ToArray();
    private static string GatheringHash(WonderlandGatheringState? state) => FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(state));
    private static bool GatheringEqual(WonderlandGatheringState? left, WonderlandGatheringState? right) => GatheringHash(left) == GatheringHash(right);
    private static uint GatheringReserved(WonderlandGatheringState? state, ulong owner, long at) => checked((uint)(state?.Nodes.Count(row => row.OwnerId == owner && row.EndsAtMs > at) ?? 0));
    private static uint CompletedGatheringUnits(WonderlandGatheringNode node, long at) => checked((uint)Math.Min(node.PlannedUnits, Math.Max(0, (at - node.StartedAtMs) / WonderlandGatheringCatalog.UnitMs)));

    private static WonderlandGatheringNode RequireGatheringPoint(WonderlandCheckpointRole role, WonderlandGatheringState state, GatheringAction action)
    {
        var exploration = role.Exploration;
        if (exploration is null || !RegionUnlocked(exploration, action.RegionId) ||
            !exploration.Regions.Single(row => row.RegionId == action.RegionId).DiscoveredSlots.Contains(action.Slot))
            throw Reject(ResultCode.ActivityUnavailable, "当前角色须真实探索发现该公共点，不能猜ID操作。");
        var node = state.Nodes.SingleOrDefault(row => row.RegionId == action.RegionId && row.Slot == action.Slot)
            ?? new(action.RegionId, action.Slot, action.ConfigurationId, 0, 0, "", "", 0, 0, 0, 0);
        if (node.ConfigurationId != action.ConfigurationId || node.Version != action.NodeVersion)
            throw Reject(ResultCode.RequestConflict, "公共点版本或源配置已变更，请刷新。");
        return node;
    }

    private static void RequireGatheringTarget(WonderlandCheckpointRole role, EnterWorldResponse world, WonderlandGatheringState? state,
        GatheringAction action, ulong owner, long at)
    {
        if (world.Profile.Baseline.Role.Level < 60) throw Reject(ResultCode.ActivityUnavailable, "公共采集60级开放。");
        var node = RequireGatheringPoint(role, state ?? NewGathering(), action);
        if (node.OwnerId == 0 || node.OwnerId == owner || node.EndsAtMs <= at || node.ProtectUntilMs > at)
            throw Reject(ResultCode.RequestConflict, "仅可挑战仍采集且未保护的同服真实他人。");
        if (state?.Tokens.Any(row => row.ChallengerId == owner && row.ExpiresAtMs > at) == true)
            throw Reject(ResultCode.RequestConflict, "已有真实胜方确认待处理。");
    }

    private static void RequireGatheringCapacity(WonderlandCheckpointRole role, WonderlandGatheringState state, long at)
    {
        var progress = role.Exploration!;
        if (checked(ReservedExperts(progress, at) + GatheringReserved(state, role.AccountId, at)) >= ExpertCapacity(progress))
            throw Reject(ResultCode.ActivityUnavailable, "共享探索/采集空闲专家不足。");
    }

    private static void RequireGatheringUnits(uint configuration, uint units)
    {
        if (units < 1 || units > GatheringRules.Value.MaxUnits(configuration))
            throw Reject(ResultCode.BadPayload, "采集时间须在该源配置完整半小时单位上限内。");
    }

    private static void PayGathering(EnterWorldResponse world, ResourceRewardSummary cost, uint units)
    {
        var amount = cost.Clone(); amount.Quantity = checked(amount.Quantity * units); PayExplorationCosts(world, [amount]);
    }

    private static ResourceRewardSummary[] GatheringSettlement(WonderlandGatheringNode node, long at)
    {
        if (at < node.StartedAtMs) throw new InvalidDataException("Gathering settlement predates its actual signed start.");
        var units = CompletedGatheringUnits(node, at); var rewards = new List<ResourceRewardSummary>();
        if (units > 0) { var output = GatheringRules.Value.Output(node.ConfigurationId); output.Quantity = checked(output.Quantity * units); rewards.Add(output); }
        if (units < node.PlannedUnits) { var refund = GatheringRules.Value.Cost(node.ConfigurationId); refund.Quantity = checked(refund.Quantity * (node.PlannedUnits - units)); rewards.Add(refund); }
        return rewards.ToArray();
    }

    private static WonderlandGatheringNode StartGathering(WonderlandCheckpointRole role, EnterWorldResponse world, WonderlandGatheringNode before,
        uint units, ByteString operationId, long at) => before with { Version = checked(before.Version + 1), OwnerId = role.AccountId,
        OwnerName = world.Profile.Baseline.Role.Name, JobId = Key(role.AccountId, operationId), StartedAtMs = at,
        EndsAtMs = checked(at + units * WonderlandGatheringCatalog.UnitMs), PlannedUnits = units, ProtectUntilMs = 0 };

    private static ulong GatheringOther(WonderlandGatheringState? state, GatheringAction action, ulong owner)
    {
        if (action.Action == "confirm")
        {
            if (action.Units == 0) return 0;
            return state?.Tokens.SingleOrDefault(row => row.TokenId == action.TokenId && row.ChallengerId == owner)?.DefenderId ?? 0;
        }
        var id = state?.Nodes.SingleOrDefault(row => row.RegionId == action.RegionId && row.Slot == action.Slot)?.OwnerId ?? 0;
        return id != owner && action.Action is "start" or "challenge" ? id : 0;
    }
}
