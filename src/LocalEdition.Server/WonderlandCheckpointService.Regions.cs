using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class WonderlandCheckpointService
{
    public const string RegionsVersion = "WCP-local-v5";
    public const string ExpandedExplorationVersion = "EXP-local-v2";
    public static bool IsRegionalReceipt(OperationRecord record) => record.ReceiptFormat == RegionsVersion ||
        record.WonderlandCheckpointTransaction is { SourceSha256: WonderlandCheckpointCatalog.RegionsSourceSha256, Exploration: null };

    public GetFeatureViewResponse Get(ulong owner, GetFeatureViewRequest request)
    {
        var region = RegionalView(request);
        return store.ReadActivityProjection(data =>
        {
            var (account, world) = RequireActive(data, owner); ReadClock(data, account, world, clock.GetUtcNow());
            return new GetFeatureViewResponse { ProjectionJson = Bytes(RegionalProjection(Role(data, owner), world, region)) };
        });
    }

    public static void ValidateRegionalViewWire(GetFeatureViewRequest request, byte[] wire)
    {
        _ = RegionalView(request);
        if (!wire.AsSpan().SequenceEqual(request.ToByteArray())) throw Reject(ResultCode.BadPayload, "奇境地区视图必须使用canonical protobuf。");
    }

    public static void ValidateWire(ExecuteFeatureActionRequest request, byte[] wire)
    {
        _ = ParseRegionalRequest(request);
        if (!wire.AsSpan().SequenceEqual(request.ToByteArray())) throw Reject(ResultCode.BadPayload, "奇境地区动作必须使用canonical protobuf。");
    }

    public ExecuteFeatureActionResponse Execute(ulong owner, ExecuteFeatureActionRequest request)
    {
        var action = ParseRegionalRequest(request); var key = Key(owner, request.OperationId); var raw = request.ToByteArray();
        var hash = FormationReceiptPolicy.Hash(raw);
        return store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var prior)) return null;
            if (!IsReceipt(prior) || prior.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "操作编号已用于另一真实请求。");
            ValidateOperation(prior, key, 259);
            var (account, world) = RequireActive(data, owner); var now = ReadClock(data, account, world, clock.GetUtcNow());
            ResourceRecovery.Settle(world, now);
            var reply = ExecuteFeatureActionResponse.Parser.ParseFrom(prior.Response); rewards.Reconcile(reply.Grant, world);
            var fact = prior.WonderlandCheckpointTransaction!;
            reply.ResultJson = IsRegionalReceipt(prior) ? RegionalResult(action, true, Role(data, owner), world, fact.Battle)
                : Result(action.Action, true, Role(data, owner), world, fact.Battle, VersionForSource(fact.SourceSha256));
            return reply;
        }, data =>
        {
            var (account, world) = RequireActive(data, owner); var now = ReadClock(data, account, world, clock.GetUtcNow());
            var progress = Role(data, owner); RequireRegionalAction(progress, world, action); ResourceRecovery.Settle(world, now);
            world = GuildResearchEffects.Bind(world, GuildResearchEffects.Capture(data, owner));
            var before = Clone(account); before.World = world.ToByteArray(); var prefix = data.FormationReceiptAudit!;
            var (reply, after, battle) = ApplyRegionalStep(data, account, world, progress, action, request.OperationId, now, null);
            account.World = world.ToByteArray();
            var fact = new WonderlandCheckpointTransaction(owner, WonderlandCheckpointCatalog.RegionsSourceSha256, raw,
                JsonSerializer.SerializeToUtf8Bytes(before), progress, prefix.CurrentReceipts.Length,
                FormationReceiptPolicy.RegistryHash(prefix.CurrentReceipts), battle, AccountHash(account));
            var record = new OperationRecord { ReceiptFormat = RegionsVersion, RequestSha256 = hash, CommittedAtMs = now.ToUnixTimeMilliseconds(),
                Response = reply.ToByteArray(), WonderlandCheckpointTransaction = fact,
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256 };
            ValidateOperation(record, key, 259);
            var state = data.WonderlandCheckpoints!;
            data.WonderlandCheckpoints = Seal(data, state with { Roles = state.Roles.Select(row => row.AccountId == owner ? after : row).ToArray() });
            data.Operations.Add(key, record); FormationReceiptPolicy.AddCurrent(data, key, record); return reply;
        });
    }

    private (ExecuteFeatureActionResponse Reply, WonderlandCheckpointRole After, WonderlandCheckpointBattleFact? Battle)
        ApplyRegionalStep(SaveData data, AccountRecord account, EnterWorldResponse world, WonderlandCheckpointRole progress,
            ActionRequest action, ByteString operationId, DateTimeOffset now, WonderlandCheckpointTransaction? original)
    {
        WonderlandCheckpointBattleFact? battle = null;
        if (action.Action == "challenge")
        {
            var history = original is null ? null : SoulCoreBattleRoleInputs.HistorySelection.BeforeCompleteSnapshot(data, account,
                Key(account.AccountId, operationId), data.Operations[Key(account.AccountId, operationId)]);
            battle = PlayRegional(data, account, world, action.RegionId, action.CheckpointId, now, operationId, original?.Battle, history, RegionsVersion);
        }
        var after = RegionalAfter(progress, action, battle is not null && BattleWon(battle));
        var grant = rewards.Grant(account, world, now, action.Action == "claim-box" ? catalog.RewardsForRegionBox(action.RegionId, action.BoxId) :
            Array.Empty<ResourceRewardSummary>(), publishMediumResourcePackZeroColumn: true);
        return (new ExecuteFeatureActionResponse { Grant = grant, ResultJson = RegionalResult(action, false, after, world, battle) }, after, battle);
    }

    private static WonderlandRegionProgress RegionalProgress(WonderlandCheckpointRole role, uint region)
    {
        if (region == 1) return new(1, role.Completed, new[] { (2u, role.Box2Claimed), (4u, role.Box4Claimed), (8u, role.Box8Claimed), (10u, role.Box10Claimed) }.Where(row => row.Item2).Select(row => row.Item1).ToArray());
        return role.Regions is null ? new(region, 0, []) : role.Regions.Single(row => row.RegionId == region);
    }

    private static bool RegionalUnlocked(WonderlandCheckpointRole role, uint region) => region == 1 ||
        role.Exploration is not null && role.Exploration.Regions.Single(row => row.RegionId == region - 1).Process == 500;
    private static bool RegionalCleared(WonderlandCheckpointRole role, uint region)
    {
        var progress = RegionalProgress(role, region); return progress.Completed == 10 && progress.ClaimedBoxes.SequenceEqual(new uint[] { 2, 4, 8, 10 });
    }

    private static WonderlandCheckpointRole RegionalAfter(WonderlandCheckpointRole role, ActionRequest action, bool won)
    {
        var regions = role.Regions ?? Enumerable.Range(2, 3).Select(id => new WonderlandRegionProgress((uint)id, 0, [])).ToArray();
        role = role with { Regions = regions };
        if (action.RegionId == 1)
            return action.Action == "claim-box" ? ClaimBoxProgress(role, action.BoxId) : won ? role with { Completed = action.CheckpointId } : role;
        var previous = regions.Single(row => row.RegionId == action.RegionId);
        var after = action.Action == "claim-box" ? previous with { ClaimedBoxes = previous.ClaimedBoxes.Append(action.BoxId).Order().ToArray() }
            : won ? previous with { Completed = action.CheckpointId } : previous;
        return role with { Regions = regions.Select(row => row.RegionId == action.RegionId ? after : row).ToArray() };
    }

    private static void RequireRegionalAction(WonderlandCheckpointRole role, EnterWorldResponse world, ActionRequest action)
    {
        if (world.Profile.Baseline.Role.Level < 60 || !RegionalUnlocked(role, action.RegionId))
            throw Reject(ResultCode.ActivityUnavailable, "本区须60级且前一区真实探索度达到500。");
        var progress = RegionalProgress(role, action.RegionId);
        if (action.Action == "challenge" && (progress.Completed >= 10 || action.CheckpointId != progress.Completed + 1))
            throw Reject(ResultCode.RequestConflict, "只能挑战本区真实尚未通过的下一关。");
        if (action.Action == "claim-box" && (progress.Completed < action.BoxId || progress.ClaimedBoxes.Contains(action.BoxId)))
            throw Reject(ResultCode.ActivityUnavailable, "本区永久箱须过对应关且仅领取一次，无前箱领取要求。");
    }

    private ByteString RegionalResult(ActionRequest action, bool replayed, WonderlandCheckpointRole role, EnterWorldResponse world, WonderlandCheckpointBattleFact? battle) =>
        Bytes(new { feature = Feature, action = action.Action, replayed, projection = RegionalProjection(role, world, action.RegionId),
            battle_result_base64 = battle is null ? null : Convert.ToBase64String(battle.Result) });

    private object RegionalProjection(WonderlandCheckpointRole role, EnterWorldResponse world, uint region)
    {
        var progress = RegionalProgress(role, region); var allowed = RegionalUnlocked(role, region); var level = world.Profile.Baseline.Role.Level;
        object Rewards(uint box) => catalog.RewardsForRegionBox(region, box).Select(row => new { reward_type = row.RewardType, definition_id = row.DefinitionId, quantity = row.Quantity });
        object Box(uint id) => new { box_id = id, claimable = level >= 60 && allowed && progress.Completed >= id && !progress.ClaimedBoxes.Contains(id), rewards = Rewards(id) };
        return new { feature = Feature, version = RegionsVersion, source_sha256 = WonderlandCheckpointCatalog.RegionsSourceSha256,
            region_id = region, required_level = 60, level, unlocked = level >= 60 && allowed, completed = progress.Completed,
            box2_claimed = progress.ClaimedBoxes.Contains(2u), next_checkpoint_id = progress.Completed < 10 ? progress.Completed + 1 : 0,
            region_completed = RegionalCleared(role, region), exploration_available = level >= 60 && allowed && RegionalCleared(role, region),
            checkpoints = Enumerable.Range(1, 10).Select(i => new { checkpoint_id = (uint)i, cleared = progress.Completed >= i,
                challengeable = level >= 60 && allowed && i == progress.Completed + 1 }), box = Box(2),
            box4_claimed = progress.ClaimedBoxes.Contains(4u), box4 = Box(4), box8_claimed = progress.ClaimedBoxes.Contains(8u), box8 = Box(8),
            box10_claimed = progress.ClaimedBoxes.Contains(10u), box10 = Box(10),
            region_name = ExplorationRules.Value.Explore[region].GetProperty("Name").GetString(), region_unlocked = allowed };
    }

    private static uint RegionalView(GetFeatureViewRequest request)
    {
        if (request.Feature != Feature || !request.Equals(new GetFeatureViewRequest { Feature = Feature, View = request.View }))
            throw Reject(ResultCode.BadPayload, "奇境地区视图字段无效。");
        return request.View switch { "main" or "region:1" => 1u, "region:2" => 2u, "region:3" => 3u, "region:4" => 4u,
            _ => throw Reject(ResultCode.BadPayload, "奇境只接受main或region:1..4明确视图。") };
    }

    private static ActionRequest ParseRegionalRequest(ExecuteFeatureActionRequest request)
    {
        if (request.Feature != Feature || request.OperationId.Length != 16 || request.Action is not ("challenge" or "claim-box") ||
            !request.Equals(new ExecuteFeatureActionRequest { Feature = Feature, OperationId = request.OperationId, Action = request.Action, PayloadJson = request.PayloadJson }))
            throw Reject(ResultCode.BadPayload, "奇境地区动作字段无效。");
        try
        {
            using var document = JsonDocument.Parse(request.PayloadJson.ToByteArray()); var raw = document.RootElement;
            var field = request.Action == "challenge" ? "checkpoint_id" : "box_id";
            if (raw.ValueKind != JsonValueKind.Object || !raw.EnumerateObject().Select(row => row.Name).Order(StringComparer.Ordinal)
                .SequenceEqual(new[] { "region_id", field }.Order(StringComparer.Ordinal))) throw Reject(ResultCode.BadPayload, "奇境地区payload字段必须精确且无重复。");
            var region = raw.GetProperty("region_id").GetUInt32(); var id = raw.GetProperty(field).GetUInt32();
            if (region is < 1 or > 4 || (request.Action == "challenge" ? id is < 1 or > 10 : id is not (2 or 4 or 8 or 10)))
                throw Reject(ResultCode.BadPayload, "奇境只支持四区各十关及四独立永久箱。");
            return new(request.Action, request.Action == "challenge" ? id : 0, request.Action == "claim-box" ? id : 0, region);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        { throw new CommandRejectedException(ResultCode.BadPayload, "奇境地区JSON或字段类型无效：" + error.Message); }
    }

    private static void CheckRegionalProgress(WonderlandCheckpointRole role)
    {
        if (role.Regions is null) return;
        if (role.Regions.Length != 3 || role.Regions.Any(row => row is null) || !role.Regions.Select(row => row.RegionId).SequenceEqual(new uint[] { 2, 3, 4 }) ||
            role.Regions.Any(row => row.Completed > 10 || row.ClaimedBoxes is null || !row.ClaimedBoxes.SequenceEqual(row.ClaimedBoxes.Distinct().Order()) ||
                row.ClaimedBoxes.Any(box => box is not (2 or 4 or 8 or 10) || box > row.Completed)))
            throw new InvalidDataException("Other-region permanent checkpoint/box progress shape is invalid.");
    }
}
