using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Profile.V1;
using DLHH.Protocol.World.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class WonderlandCheckpointService
{
    public const string Feature = "wonderland-checkpoints";
    public const string Version = "WCP-local-v1";
    public const string ExpansionVersion = "WCP-local-v2";
    public const string ContinuationVersion = "WCP-local-v3";
    public const string RegionCompletionVersion = "WCP-local-v4";
    private readonly LocalStore store;
    private readonly TimeProvider clock;
    private readonly DungeonService dungeon;
    private readonly Func<int, int> draw;
    private readonly WonderlandCheckpointCatalog catalog;
    private readonly AcquisitionRewards rewards;

    public WonderlandCheckpointService(LocalStore store, TimeProvider clock, string catalogRoot,
        DungeonService dungeon, Func<int, int> draw)
    {
        this.store = store; this.clock = clock; this.dungeon = dungeon; this.draw = draw;
        catalog = new(catalogRoot); rewards = new(catalogRoot);
        rewards.Validate(catalog.BoxRewards);
        rewards.Validate(catalog.Box4Rewards);
        rewards.Validate(catalog.Box8Rewards);
        rewards.Validate(catalog.Box10Rewards);
        foreach(var region in new uint[]{2,3,4})foreach(var box in new uint[]{2,4,8,10})rewards.Validate(catalog.RewardsForRegionBox(region,box));
    }

    private GetFeatureViewResponse GetLegacyCheckpoints(ulong owner, GetFeatureViewRequest request)
    {
        if (!request.Equals(new GetFeatureViewRequest { Feature = Feature, View = "main" }))
            throw Reject(ResultCode.BadPayload, "奇境只接受具名main视图。");
        return store.ReadActivityProjection(data =>
        {
            var (account, world) = RequireActive(data, owner);
            ReadClock(data, account, world, clock.GetUtcNow());
            return new GetFeatureViewResponse { ProjectionJson = Bytes(Projection(Role(data, owner), world)) };
        });
    }

    private ExecuteFeatureActionResponse ExecuteLegacyCheckpoints(ulong owner, ExecuteFeatureActionRequest request)
    {
        var action = ParseRequest(request);
        var key = Key(owner, request.OperationId);
        var raw = request.ToByteArray();
        var hash = FormationReceiptPolicy.Hash(raw);
        return store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var prior)) return null;
            if (!IsReceipt(prior) || prior.RequestSha256 != hash)
                throw Reject(ResultCode.RequestConflict, "操作编号已用于另一项真实请求。");
            ValidateOperation(prior, key, 259);
            var (account, world) = RequireActive(data, owner);
            var now = ReadClock(data, account, world, clock.GetUtcNow());
            ResourceRecovery.Settle(world, now);
            var reply = ExecuteFeatureActionResponse.Parser.ParseFrom(prior.Response);
            rewards.Reconcile(reply.Grant, world);
            reply.ResultJson = Result(action.Action, true, Role(data, owner), world, prior.WonderlandCheckpointTransaction!.Battle,
                VersionForSource(prior.WonderlandCheckpointTransaction.SourceSha256));
            return reply;
        }, data =>
        {
            var (account, world) = RequireActive(data, owner);
            var now = ReadClock(data, account, world, clock.GetUtcNow());
            var progress = Role(data, owner);
            RequireAction(progress, world, action);
            ResourceRecovery.Settle(world, now);
            world = GuildResearchEffects.Bind(world, GuildResearchEffects.Capture(data, owner));
            var before = Clone(account);
            before.World = world.ToByteArray();
            var prefix = data.FormationReceiptAudit!;
            var (reply, after, battle) = ApplyStep(data, account, world, progress, action, request.OperationId, now, null);
            account.World = world.ToByteArray();
            var fact = new WonderlandCheckpointTransaction(owner, WonderlandCheckpointCatalog.RegionCompletionSourceSha256, raw,
                JsonSerializer.SerializeToUtf8Bytes(before), progress, prefix.CurrentReceipts.Length,
                FormationReceiptPolicy.RegistryHash(prefix.CurrentReceipts), battle, AccountHash(account));
            var record = new OperationRecord { ReceiptFormat = RegionCompletionVersion, RequestSha256 = hash,
                CommittedAtMs = now.ToUnixTimeMilliseconds(), Response = reply.ToByteArray(), WonderlandCheckpointTransaction = fact,
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256 };
            ValidateOperation(record, key, 259);
            var state = data.WonderlandCheckpoints!;
            data.WonderlandCheckpoints = Seal(data, state with
                { Roles = state.Roles.Select(row => row.AccountId == owner ? after : row).ToArray() });
            data.Operations.Add(key, record);
            FormationReceiptPolicy.AddCurrent(data, key, record);
            return reply;
        });
    }

    private (ExecuteFeatureActionResponse Reply, WonderlandCheckpointRole After, WonderlandCheckpointBattleFact? Battle)
        ApplyStep(SaveData data, AccountRecord account, EnterWorldResponse world, WonderlandCheckpointRole progress,
            ActionRequest action, ByteString operationId, DateTimeOffset now, WonderlandCheckpointTransaction? original)
    {
        var version = original is null ? RegionCompletionVersion : VersionForSource(original.SourceSha256);
        WonderlandCheckpointBattleFact? battle = null;
        var after = progress;
        if (action.Action == "challenge")
        {
            var history = original is null ? null : SoulCoreBattleRoleInputs.HistorySelection.BeforeCompleteSnapshot(
                data, account, Key(account.AccountId, operationId), data.Operations[Key(account.AccountId, operationId)]);
            battle = Play(data, account, world, action.CheckpointId, now, operationId, original?.Battle, history, version);
            if (BattleWon(battle)) after = progress with { Completed = action.CheckpointId };
        }
        else after = ClaimBoxProgress(progress, action.BoxId);
        var grant = rewards.Grant(account, world, now,
            action.Action == "claim-box" ? catalog.RewardsForBox(action.BoxId) : Array.Empty<DLHH.Protocol.Resource.V1.ResourceRewardSummary>(),
            publishMediumResourcePackZeroColumn: version == RegionCompletionVersion);
        return (new ExecuteFeatureActionResponse { Grant = grant,
            ResultJson = Result(action.Action, false, after, world, battle, version) }, after, battle);
    }

    // Retained byte-for-byte v1 property order/shape for original source receipt replay.
    private object LegacyProjection(WonderlandCheckpointRole role, EnterWorldResponse world) => new
    {
        feature = Feature, version = Version, source_sha256 = WonderlandCheckpointCatalog.SourceSha256,
        region_id = 1, required_level = 60, level = world.Profile.Baseline.Role.Level,
        unlocked = world.Profile.Baseline.Role.Level >= 60, completed = role.Completed, box2_claimed = role.Box2Claimed,
        next_checkpoint_id = role.Completed < 2 ? role.Completed + 1 : 0,
        region_completed = false, exploration_available = false,
        checkpoints = new[] { 1u, 2u }.Select(id => new { checkpoint_id = id, cleared = role.Completed >= id,
            challengeable = world.Profile.Baseline.Role.Level >= 60 && id == role.Completed + 1 }),
        box = new { box_id = 2, claimable = role.Completed == 2 && !role.Box2Claimed && world.Profile.Baseline.Role.Level >= 60,
            rewards = catalog.BoxRewards.Select(row => new { reward_type = row.RewardType, definition_id = row.DefinitionId, quantity = row.Quantity }) }
    };

    private object LegacyExpandedProjection(WonderlandCheckpointRole role, EnterWorldResponse world) => new
    {
        feature = Feature, version = ExpansionVersion, source_sha256 = WonderlandCheckpointCatalog.ExpansionSourceSha256,
        region_id = 1, required_level = 60, level = world.Profile.Baseline.Role.Level,
        unlocked = world.Profile.Baseline.Role.Level >= 60, completed = role.Completed, box2_claimed = role.Box2Claimed,
        next_checkpoint_id = role.Completed < 4 ? role.Completed + 1 : 0,
        region_completed = false, exploration_available = false,
        checkpoints = new[] { 1u, 2u, 3u, 4u }.Select(id => new { checkpoint_id = id, cleared = role.Completed >= id,
            challengeable = world.Profile.Baseline.Role.Level >= 60 && id == role.Completed + 1 }),
        box = new { box_id = 2, claimable = role.Completed >= 2 && !role.Box2Claimed && world.Profile.Baseline.Role.Level >= 60,
            rewards = catalog.BoxRewards.Select(row => new { reward_type = row.RewardType, definition_id = row.DefinitionId, quantity = row.Quantity }) },
        box4_claimed = role.Box4Claimed,
        box4 = new { box_id = 4, claimable = role.Completed >= 4 && !role.Box4Claimed && world.Profile.Baseline.Role.Level >= 60,
            rewards = catalog.Box4Rewards.Select(row => new { reward_type = row.RewardType, definition_id = row.DefinitionId, quantity = row.Quantity }) }
    };


    private object LegacyContinuedProjection(WonderlandCheckpointRole role, EnterWorldResponse world) => new
    {
        feature = Feature, version = ContinuationVersion, source_sha256 = WonderlandCheckpointCatalog.ContinuationSourceSha256,
        region_id = 1, required_level = 60, level = world.Profile.Baseline.Role.Level,
        unlocked = world.Profile.Baseline.Role.Level >= 60, completed = role.Completed, box2_claimed = role.Box2Claimed,
        next_checkpoint_id = role.Completed < 6 ? role.Completed + 1 : 0,
        region_completed = false, exploration_available = false,
        checkpoints = new[] { 1u, 2u, 3u, 4u, 5u, 6u }.Select(id => new { checkpoint_id = id, cleared = role.Completed >= id,
            challengeable = world.Profile.Baseline.Role.Level >= 60 && id == role.Completed + 1 }),
        box = new { box_id = 2, claimable = role.Completed >= 2 && !role.Box2Claimed && world.Profile.Baseline.Role.Level >= 60,
            rewards = catalog.BoxRewards.Select(row => new { reward_type = row.RewardType, definition_id = row.DefinitionId, quantity = row.Quantity }) },
        box4_claimed = role.Box4Claimed,
        box4 = new { box_id = 4, claimable = role.Completed >= 4 && !role.Box4Claimed && world.Profile.Baseline.Role.Level >= 60,
            rewards = catalog.Box4Rewards.Select(row => new { reward_type = row.RewardType, definition_id = row.DefinitionId, quantity = row.Quantity }) }
    };


    private object Projection(WonderlandCheckpointRole role, EnterWorldResponse world) => new
    {
        feature = Feature, version = RegionCompletionVersion, source_sha256 = WonderlandCheckpointCatalog.RegionCompletionSourceSha256,
        region_id = 1, required_level = 60, level = world.Profile.Baseline.Role.Level,
        unlocked = world.Profile.Baseline.Role.Level >= 60, completed = role.Completed, box2_claimed = role.Box2Claimed,
        next_checkpoint_id = role.Completed < 10 ? role.Completed + 1 : 0,
        region_completed = role.Completed == 10 && role.Box2Claimed && role.Box4Claimed && role.Box8Claimed && role.Box10Claimed, exploration_available = false,
        checkpoints = new[] { 1u, 2u, 3u, 4u, 5u, 6u, 7u, 8u, 9u, 10u }.Select(id => new { checkpoint_id = id, cleared = role.Completed >= id,
            challengeable = world.Profile.Baseline.Role.Level >= 60 && id == role.Completed + 1 }),
        box = new { box_id = 2, claimable = role.Completed >= 2 && !role.Box2Claimed && world.Profile.Baseline.Role.Level >= 60,
            rewards = catalog.BoxRewards.Select(row => new { reward_type = row.RewardType, definition_id = row.DefinitionId, quantity = row.Quantity }) },
        box4_claimed = role.Box4Claimed,
        box4 = new { box_id = 4, claimable = role.Completed >= 4 && !role.Box4Claimed && world.Profile.Baseline.Role.Level >= 60,
            rewards = catalog.Box4Rewards.Select(row => new { reward_type = row.RewardType, definition_id = row.DefinitionId, quantity = row.Quantity }) },
        box8_claimed = role.Box8Claimed,
        box8 = new { box_id = 8, claimable = role.Completed >= 8 && !role.Box8Claimed && world.Profile.Baseline.Role.Level >= 60,
            rewards = catalog.Box8Rewards.Select(row => new { reward_type = row.RewardType, definition_id = row.DefinitionId, quantity = row.Quantity }) },
        box10_claimed = role.Box10Claimed,
        box10 = new { box_id = 10, claimable = role.Completed >= 10 && !role.Box10Claimed && world.Profile.Baseline.Role.Level >= 60,
            rewards = catalog.Box10Rewards.Select(row => new { reward_type = row.RewardType, definition_id = row.DefinitionId, quantity = row.Quantity }) }
    };

    private ByteString Result(string action, bool replayed, WonderlandCheckpointRole role,
        EnterWorldResponse world, WonderlandCheckpointBattleFact? battle, string version = RegionCompletionVersion) => Bytes(new
    {
        feature = Feature, action, replayed, projection = version switch
        {
            Version => LegacyProjection(role, world),
            ExpansionVersion => LegacyExpandedProjection(role, world),
            ContinuationVersion => LegacyContinuedProjection(role, world),
            RegionCompletionVersion => Projection(role, world),
            _ => throw new InvalidDataException("Unknown Wonderland projection rule version.")
        },
        battle_result_base64 = battle is null ? null : Convert.ToBase64String(battle.Result)
    });

    private static string VersionForSource(string source) => source switch
    {
        WonderlandCheckpointCatalog.SourceSha256 => Version,
        WonderlandCheckpointCatalog.ExpansionSourceSha256 => ExpansionVersion,
        WonderlandCheckpointCatalog.ContinuationSourceSha256 => ContinuationVersion,
        WonderlandCheckpointCatalog.RegionCompletionSourceSha256 => RegionCompletionVersion,
        _ => throw new InvalidDataException("Unknown Wonderland receipt source SHA256.")
    };

    private static uint MaximumCheckpoint(string version) => version switch
    {
        Version => 2u,
        ExpansionVersion => 4u,
        ContinuationVersion => 6u,
        RegionCompletionVersion => 10u,
        _ => throw new InvalidDataException("Unknown Wonderland checkpoint rule version.")
    };

    private static void ValidateLegacyCheckpointWire(ExecuteFeatureActionRequest request, byte[] wire)
    {
        _ = ParseRequest(request);
        if (!wire.AsSpan().SequenceEqual(request.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "奇境请求必须使用canonical protobuf。");
    }

    private sealed record ActionRequest(string Action, uint CheckpointId, uint BoxId, uint RegionId = 1);
    private static ActionRequest ParseRequest(ExecuteFeatureActionRequest request, string version = RegionCompletionVersion)
    {
        var legacy = version == Version;
        var maximum = MaximumCheckpoint(version);
        if (request.Feature != Feature || request.OperationId.Length != 16 || request.Action is not ("challenge" or "claim-box") ||
            !request.Equals(new ExecuteFeatureActionRequest { Feature = Feature, OperationId = request.OperationId,
                Action = request.Action, PayloadJson = request.PayloadJson }))
            throw Reject(ResultCode.BadPayload, "奇境请求的feature、action或操作编号无效。");
        try
        {
            using var doc = JsonDocument.Parse(request.PayloadJson.ToByteArray());
            var root = doc.RootElement;
            var field = request.Action == "challenge" ? "checkpoint_id" : "box_id";
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2 ||
                root.EnumerateObject().Select(row => row.Name).Distinct(StringComparer.Ordinal).Count() != 2 ||
                !root.TryGetProperty("region_id", out var region) || !region.TryGetUInt32(out var regionId) || regionId != 1 ||
                !root.TryGetProperty(field, out var value) || !value.TryGetUInt32(out var id) ||
                (request.Action == "challenge" ? id < 1 || id > maximum : version == RegionCompletionVersion ? id is not (2 or 4 or 8 or 10) : legacy ? id != 2 : id is not (2 or 4)))
                throw Reject(ResultCode.BadPayload, "奇境仅接受区域1的已实现关卡和永久箱，字段必须完整且不重复。");
            return new(request.Action, request.Action == "challenge" ? id : 0, request.Action == "claim-box" ? id : 0);
        }
        catch (JsonException error) { throw new CommandRejectedException(ResultCode.BadPayload, "奇境payload不是有效JSON：" + error.Message); }
        catch (InvalidOperationException error) { throw new CommandRejectedException(ResultCode.BadPayload, "奇境payload字段类型无效：" + error.Message); }
    }

    private static void RequireAction(WonderlandCheckpointRole role, EnterWorldResponse world, ActionRequest action, string version = RegionCompletionVersion)
    {
        var legacy = version == Version;
        var maximum = MaximumCheckpoint(version);
        if (world.Profile.Baseline.Role.Level < 60) throw Reject(ResultCode.ActivityUnavailable, "奇境探险60级开放。");
        if (action.Action == "challenge" && (role.Completed >= maximum || action.CheckpointId != role.Completed + 1))
            throw Reject(ResultCode.RequestConflict, "只能挑战当前尚未通过的下一关。");
        if (action.Action == "claim-box" && ((legacy ? role.Completed != 2 : role.Completed < action.BoxId) ||
                (action.BoxId switch { 2 => role.Box2Claimed, 4 => role.Box4Claimed, 8 => role.Box8Claimed, 10 => role.Box10Claimed,
                    _ => throw new InvalidDataException("Unknown Wonderland permanent box progress.") })))
            throw Reject(ResultCode.ActivityUnavailable, "永久箱须通过对应关卡且终身只能领取一次。");
    }

    private static WonderlandCheckpointRole ClaimBoxProgress(WonderlandCheckpointRole role, uint id) => id switch
    {
        2 => role with { Box2Claimed = true },
        4 => role with { Box4Claimed = true },
        8 => role with { Box8Claimed = true },
        10 => role with { Box10Claimed = true },
        _ => throw new InvalidDataException("Unknown Wonderland permanent box claim.")
    };

    private static (AccountRecord Account, EnterWorldResponse World) RequireActive(SaveData data, ulong owner)
    {
        var account = WorldService.RequireAccount(data, owner);
        var world = WorldService.ReadSavedWorld(account);
        if (data.WonderlandCheckpoints is null) throw Reject(ResultCode.ActivityUnavailable, "奇境首段尚未显式启用。");
        _ = Role(data, owner);
        return (account, world);
    }
    private static WonderlandCheckpointRole Role(SaveData data, ulong owner) => data.WonderlandCheckpoints!.Roles.Single(row => row.AccountId == owner);
    private static DateTimeOffset ReadClock(SaveData data, AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        var at = now.ToUnixTimeMilliseconds();
        if (at < data.WonderlandCheckpoints!.ActivatedAtMs || at < 0 || (ulong)at < account.ObservedWorldInteractionAtMs ||
            (ulong)at < world.Ready.ServerTimeMs || data.Operations.Any(row => row.Key.StartsWith(account.AccountId + "/", StringComparison.Ordinal) && row.Value.CommittedAtMs > at))
            throw new InvalidDataException("Wonderland clock moved behind its real activation, role or accepted operation.");
        return now;
    }
    internal static void InitializeNewRole(SaveData data, AccountRecord account, CreateRoleRequest request, DateTimeOffset now)
    {
        if (data.WonderlandCheckpoints is not { } state) return;
        if (now.ToUnixTimeMilliseconds() < state.ActivatedAtMs || account.CreationRequestHash != FormationReceiptPolicy.Hash(request.ToByteArray()) ||
            state.Roles.Any(row => row.AccountId == account.AccountId))
            throw new InvalidDataException("Wonderland initialization is not the unique actual CreateRole transaction.");
        data.WonderlandCheckpoints = Seal(data, state with { Roles = [.. state.Roles,
            new(account.AccountId, account.CreationRequestHash!, false, 0, false)] });
    }
    private static string Key(ulong owner, ByteString operationId) => owner.ToString(CultureInfo.InvariantCulture) + "/259/" + Convert.ToHexString(operationId.Span);
    private static ByteString Bytes(object value) => ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(value));
    private static AccountRecord Clone(AccountRecord value) => JsonSerializer.Deserialize<AccountRecord>(JsonSerializer.SerializeToUtf8Bytes(value))!;
    private static string AccountHash(AccountRecord value) => FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(value));
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
