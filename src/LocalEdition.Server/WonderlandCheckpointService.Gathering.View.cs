using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class WonderlandCheckpointService
{
    private static ByteString GatheringResult(string action, bool replayed, WonderlandCheckpointRole role, EnterWorldResponse world,
        WonderlandGatheringState state, long at, string? token, long expires, WonderlandGatheringBattle? battle) => Bytes(new
        {
            feature = GatheringFeature, action, replayed,
            projection = GatheringProjection(role, world, state, at, "main", 0, ""),
            token_id = token, expires_at_ms = expires, battle_result_base64 = battle is null ? null : Convert.ToBase64String(battle.Result)
        });

    private static object GatheringProjection(WonderlandCheckpointRole role, EnterWorldResponse world, WonderlandGatheringState? shared,
        long at, string view, uint selectedRegion, string selectedPoint)
    {
        var rules = GatheringRules.Value; var state = shared ?? NewGathering(); var progress = role.Exploration;
        var capacity = progress is null ? 5u : ExpertCapacity(progress);
        var reserved = checked((progress is null ? 0u : ReservedExperts(progress, at)) + GatheringReserved(state, role.AccountId, at));
        var level = world.Profile.Baseline.Role.Level; var canUse = level >= 60 && progress is not null;
        object Reward(ResourceRewardSummary reward) => new { reward_type = reward.RewardType, definition_id = reward.DefinitionId, quantity = reward.Quantity };
        var points = (progress?.Regions ?? []).SelectMany(region => region.DiscoveredSlots.Select(slot =>
        {
            var config = ExplorationRules.Value.GatherSlots(region.RegionId)[checked((int)slot - 1)]; var point = slot + "-" + config;
            var node = state.Nodes.SingleOrDefault(row => row.RegionId == region.RegionId && row.Slot == slot)
                ?? new(region.RegionId, slot, config, 0, 0, "", "", 0, 0, 0, 0);
            var active = node.OwnerId != 0 && node.EndsAtMs > at; var mine = node.OwnerId == role.AccountId;
            var units = node.OwnerId == 0 ? 0 : CompletedGatheringUnits(node, at);
            return new
            {
                region_id = region.RegionId, slot, point_id = point, configuration_id = config, name = rules.Name(config),
                node_version = node.Version, discovered = true, owner_id = node.OwnerId == 0 ? "" : node.OwnerId.ToString(CultureInfo.InvariantCulture),
                owner_name = node.OwnerName, owned_by_self = mine, started_at_ms = node.StartedAtMs, ends_at_ms = node.EndsAtMs,
                planned_units = node.PlannedUnits, completed_units = units, remaining_units = node.PlannedUnits - units,
                protect_until_ms = node.ProtectUntilMs, @protected = active && node.ProtectUntilMs > at,
                max_units = rules.MaxUnits(config), cost_per_unit = Reward(rules.Cost(config)), output_per_unit = Reward(rules.Output(config)),
                start_available = canUse && !mine && !active && reserved < capacity,
                harvest_available = canUse && mine,
                challenge_available = canUse && active && !mine && node.ProtectUntilMs <= at && !state.Tokens.Any(row => row.ChallengerId == role.AccountId && row.ExpiresAtMs > at),
                protect_available = canUse && mine && active
            };
        })).Where(point => (selectedRegion == 0 || point.region_id == selectedRegion) && (selectedPoint == "" || point.point_id == selectedPoint)).ToArray();
        return new
        {
            feature = GatheringFeature, version = GatheringVersion, source_sha256 = WonderlandGatheringCatalog.SourceSha256,
            server_time_ms = at, view, selected_region_id = selectedRegion, selected_point_id = selectedPoint,
            required_level = 60, level, experts = new { capacity, reserved, free = checked(capacity - reserved) }, points,
            tokens = state.Tokens.Where(row => row.ChallengerId == role.AccountId).Select(token =>
            {
                var node = state.Nodes.Single(row => row.RegionId == token.RegionId && row.Slot == token.Slot);
                return new { token_id = token.TokenId, region_id = token.RegionId, point_id = token.Slot + "-" + node.ConfigurationId,
                    node_version = token.NodeVersion, defender_id = token.DefenderId.ToString(CultureInfo.InvariantCulture),
                    battle_id = token.BattleId.ToString(CultureInfo.InvariantCulture), created_at_ms = token.CreatedAtMs, expires_at_ms = token.ExpiresAtMs,
                    expired = at >= token.ExpiresAtMs, confirm_available = canUse && at < token.ExpiresAtMs && node.Version == token.NodeVersion &&
                        node.OwnerId == token.DefenderId && node.ProtectUntilMs <= at && reserved < capacity };
            })
        };
    }

    private static (uint Region, string Point) GatheringView(GetFeatureViewRequest request)
    {
        if (request.Feature != GatheringFeature || !request.Equals(new GetFeatureViewRequest { Feature = GatheringFeature, View = request.View }))
            throw Reject(ResultCode.BadPayload, "采集视图字段不完整或包含未知字段。");
        if (request.View == "main") return (0, "");
        var parts = request.View.Split(':');
        if (parts is ["region", var regionText] && uint.TryParse(regionText, NumberStyles.None, CultureInfo.InvariantCulture, out var region) &&
            region is >= 1 and <= 4 && regionText == region.ToString(CultureInfo.InvariantCulture)) return (region, "");
        if (parts is ["point", var pointRegion, var point] && uint.TryParse(pointRegion, NumberStyles.None, CultureInfo.InvariantCulture, out var pr) &&
            pr is >= 1 and <= 4 && pointRegion == pr.ToString(CultureInfo.InvariantCulture))
        { _ = GatheringPoint(pr, point); return (pr, point); }
        throw Reject(ResultCode.BadPayload, "采集只接受main/region:1..4/point:region:slot-config视图。");
    }

    private static (uint Slot, uint Configuration) GatheringPoint(uint region, string point)
    {
        var fields = point.Split('-');
        if (region is < 1 or > 4 || fields.Length != 2 ||
            !uint.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var slot) ||
            !uint.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var config) ||
            point != slot.ToString(CultureInfo.InvariantCulture) + "-" + config.ToString(CultureInfo.InvariantCulture))
            throw Reject(ResultCode.BadPayload, "公共点必须使用原source槽号-配置号。");
        var slots = ExplorationRules.Value.GatherSlots(region);
        if (slot < 1 || slot > slots.Length || slots[checked((int)slot - 1)] != config)
            throw Reject(ResultCode.BadPayload, "公共点槽/配置不匹配冻结source。");
        return (slot, config);
    }

    private static GatheringAction ParseGatheringRequest(ExecuteFeatureActionRequest request)
    {
        if (request.Feature != GatheringFeature || request.OperationId.Length != 16 ||
            request.Action is not ("start" or "harvest" or "challenge" or "confirm" or "protect") ||
            !request.Equals(new ExecuteFeatureActionRequest { Feature = GatheringFeature, OperationId = request.OperationId, Action = request.Action, PayloadJson = request.PayloadJson }))
            throw Reject(ResultCode.BadPayload, "采集须精确动作、16字节操作编号和canonical protobuf。");
        try
        {
            using var document = JsonDocument.Parse(request.PayloadJson.ToByteArray()); var root = document.RootElement;
            var fields = request.Action == "confirm" ? new[] { "token_id", "units" } : request.Action == "start" ?
                new[] { "region_id", "point_id", "node_version", "units" } : request.Action == "protect" ?
                new[] { "region_id", "point_id", "node_version", "protection_id" } : new[] { "region_id", "point_id", "node_version" };
            if (root.ValueKind != JsonValueKind.Object || !root.EnumerateObject().Select(row => row.Name).Order(StringComparer.Ordinal).SequenceEqual(fields.Order(StringComparer.Ordinal)))
                throw Reject(ResultCode.BadPayload, "采集payload字段须精确且无额外/重复项。");
            if (request.Action == "confirm")
            {
                var token = root.GetProperty("token_id").GetString(); var units = root.GetProperty("units").GetUInt32();
                if (token is null || token.Length > 57 || token.Length < 38 || units > 8)
                    throw Reject(ResultCode.BadPayload, "确认须真实token且units=0取消或1..8。");
                return new(request.Action, 0, 0, 0, 0, units, 0, token);
            }
            var region = root.GetProperty("region_id").GetUInt32();
            var point = root.GetProperty("point_id").GetString() ?? throw new JsonException("point_id is null");
            var (slot, config) = GatheringPoint(region, point); var version = root.GetProperty("node_version").GetUInt64();
            var count = request.Action == "start" ? root.GetProperty("units").GetUInt32() : 0;
            var protection = request.Action == "protect" ? root.GetProperty("protection_id").GetUInt32() : 0;
            if (request.Action == "start") RequireGatheringUnits(config, count);
            if (request.Action == "protect" && protection is < 1 or > 3) throw Reject(ResultCode.BadPayload, "保护配置必须为source1..3。");
            return new(request.Action, region, slot, config, version, count, protection, null);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or OverflowException)
        { throw Reject(ResultCode.BadPayload, "采集payload字段类型/JSON错误：" + error.Message); }
    }
}
