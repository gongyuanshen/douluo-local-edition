using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Community.V1;
using DLHH.Protocol.World.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class FieldFightService(LocalStore store, TimeProvider clock, DungeonService dungeon, Func<int, int> draw)
{
    public const string Feature = "field-fight", Version = FieldFightCatalog.Version;
    public const string EventNamespace = "field-fight.event", EventFormat = "FF-event-v1";
    public const string CrossEventNamespace = "field-fight-event", CrossEventFormat = "FF-cross15d-event-v1";
    private static readonly Lazy<FieldFightCatalog> Rules = new(() => new());
    private sealed record ActionData(string Action, uint Area, uint Index, ulong ExpectedOwner, ulong ExpectedRevision);
    public GetFeatureViewResponse Get(ulong owner, GetFeatureViewRequest request) =>
        TryCrossService() is { } cross ? cross.Get(_zoneId, owner, request, this) : GetLocal(owner, request);

    internal GetFeatureViewResponse GetLocal(ulong owner, GetFeatureViewRequest request)
    {
        ValidateViewWire(request, request.ToByteArray());
        return store.ResolveOrCommit<GetFeatureViewResponse>(data =>
        {
            _ = Require(data, owner); var now = clock.GetUtcNow(); RequireClock(data, now);
            return HasDue(data, now) ? null : new() { ProjectionJson = Bytes(Projection(data.FieldFight!, owner, now.ToUnixTimeMilliseconds())) };
        }, data =>
        {
            _ = Require(data, owner); var now = clock.GetUtcNow(); RequireClock(data, now); SettleDue(data, now);
            return new() { ProjectionJson = Bytes(Projection(data.FieldFight!, owner, now.ToUnixTimeMilliseconds())) };
        });
    }
    public ExecuteFeatureActionResponse Execute(ulong owner, ExecuteFeatureActionRequest request) =>
        TryCrossService() is { } cross ? cross.Execute(_zoneId, owner, request, this) : ExecuteLocal(owner, request);

    internal ExecuteFeatureActionResponse ExecuteLocal(ulong owner, ExecuteFeatureActionRequest request, long? switchCutoff = null)
    {
        var raw = request.ToByteArray();
        var action = Parse(request); var hash = FormationReceiptPolicy.Hash(raw); var key = Key(owner, request.OperationId);
        return store.ResolveOrCommit<ExecuteFeatureActionResponse>(data =>
        {
            _ = Require(data, owner); var now = clock.GetUtcNow(); RequireClock(data, now);
            if (!data.Operations.TryGetValue(key, out var prior)) return null;
            RequirePrior(prior, key, hash);
            return HasDue(data, now) ? null : Replay(data, owner, action, prior, now);
        }, data =>
        {
            var (account, world) = Require(data, owner); var now = clock.GetUtcNow(); RequireClock(data, now); SettleDue(data, now);
            if (data.Operations.TryGetValue(key, out var prior)) { RequirePrior(prior, key, hash); return Replay(data, owner, action, prior, now); }
            RequireBeforeSwitch(now);
            var beforeState = data.FieldFight!; RequireAction(beforeState, owner, action, now.ToUnixTimeMilliseconds());
            var node = Node(beforeState, action); AccountRecord? defender = null; FieldFightBattle? battle = null;
            if (action.Action == "challenge")
            {
                defender = WorldService.RequireAccount(data, node.OwnerId);
                battle = Play(data, account, world, defender, WorldService.ReadSavedWorld(defender), Rules.Value.Get(action.Area, action.Index),
                    now, request.OperationId, null);
                now = clock.GetUtcNow(); RequireClock(data, now);
                RequireBeforeSwitch(now);
                RequireAction(beforeState, owner, action, now.ToUnixTimeMilliseconds());
            }
            var before = JsonSerializer.SerializeToUtf8Bytes(account);
            var beforeOther = defender is null ? null : JsonSerializer.SerializeToUtf8Bytes(defender);
            var after = Compute(beforeState, account, action, key, now.ToUnixTimeMilliseconds(), battle);
            var reply = Result(action.Action, false, action.Action == "occupy" || Won(battle!), battle, after, owner, now.ToUnixTimeMilliseconds());
            var prefix = data.FormationReceiptAudit!;
            var fact = new FieldFightTransaction(FieldFightCatalog.SourceSha256, owner, raw, before, beforeOther, beforeState,
                prefix.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(prefix.CurrentReceipts), battle, StateHash(after));
            var record = new OperationRecord { ReceiptFormat = Version, RequestSha256 = hash, CommittedAtMs = now.ToUnixTimeMilliseconds(),
                Response = reply.ToByteArray(), FieldFightTransaction = fact };
            data.FieldFight = Seal(data, after);
            data.Operations.Add(key, record);
            if (action.Action == "challenge" && Won(battle!))
                store.RegisterFinalFieldFightTransfer(data, key, record,
                    () => PrepareSettlement(data, node, "displaced", now.ToUnixTimeMilliseconds(), key, now));
            else store.RegisterFinalReceipt(data, key, record);
            return reply;
        });

        void RequireBeforeSwitch(DateTimeOffset now)
        {
            if (switchCutoff is { } cutoff && now.ToUnixTimeMilliseconds() >= cutoff)
                throw Reject(ResultCode.RequestConflict, "领域已切换为跨服，请刷新。");
        }
    }
    private static void RequirePrior(OperationRecord record, string key, string hash)
    {
        if (record.ReceiptFormat != Version || record.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "领域操作编号已属于另一请求。");
        ValidateOperation(record, key, 259);
    }
    private static ExecuteFeatureActionResponse Replay(SaveData data, ulong owner, ActionData action, OperationRecord prior, DateTimeOffset now)
    {
        var fact = prior.FieldFightTransaction!;
        return Result(action.Action, true, action.Action == "occupy" || Won(fact.Battle!), fact.Battle, data.FieldFight!, owner, now.ToUnixTimeMilliseconds());
    }
    private static FieldFightState Compute(FieldFightState before, AccountRecord account, ActionData action, string key, long at, FieldFightBattle? battle)
    {
        RequireAction(before, account.AccountId, action, at);
        if (action.Action == "challenge" && battle is null) throw new InvalidDataException("Field challenge lost its real PVP.");
        var won = action.Action == "occupy" || Won(battle!);
        var nodes = before.Slots.ToArray(); var uses = before.DailyUses.ToList();
        if (won)
        {
            var old = Node(before, action); var world = WorldService.ReadSavedWorld(account);
            nodes[Array.IndexOf(nodes, old)] = old with { Revision = checked(old.Revision + 1), OwnerId = account.AccountId,
                OwnerName = world.Profile.Baseline.Role.Name, OccupationKey = key, StartedAtMs = at,
                EndsAtMs = checked(at + FieldFightCatalog.HoldMs), ProtectUntilMs = checked(at + FieldFightCatalog.ProtectionMs) };
            var used = 3 - Remaining(before, account.AccountId, at);
            uses.RemoveAll(row => row.Owner == account.AccountId); uses.Add(new(account.AccountId, Day(at), checked(used + 1)));
        }
        return before with { LastAtMs = at, Slots = nodes, DailyUses = uses.OrderBy(row => row.Owner).ToArray(), Signature = "" };
    }
    private static void RequireAction(FieldFightState state, ulong owner, ActionData action, long at)
    {
        if (Closed(at)) throw Reject(ResultCode.ActivityUnavailable, "领域周二休息，周三重新开放。");
        if (Remaining(state, owner, at) == 0) throw Reject(ResultCode.ActivityUnavailable, "今日领域成功占领次数已用完。");
        if (state.Slots.Any(row => row.OwnerId == owner)) throw Reject(ResultCode.ActivityUnavailable, "当前已有领域占领。");
        var node = Node(state, action);
        if (node.Revision != action.ExpectedRevision || node.OwnerId != action.ExpectedOwner)
            throw Reject(ResultCode.RequestConflict, "领域归属或版本已变更，请刷新。");
        if (action.Action == "occupy" ? node.OwnerId != 0 : node.OwnerId == 0 || node.OwnerId == owner ||
            Terminal(node) <= at || node.ProtectUntilMs > at)
            throw Reject(ResultCode.RequestConflict, "领域非空位、目标已到期／保护中或不是实际他人。");
    }
    private static (AccountRecord, EnterWorldResponse) Require(SaveData data, ulong owner)
    {
        var account = WorldService.RequireAccount(data, owner); var world = WorldService.ReadSavedWorld(account);
        if (data.FieldFight is null || world.Profile.Baseline.Role.Level < 50) throw Reject(ResultCode.ActivityUnavailable, "领域须显式启用且主角达到50级。");
        return (account, world);
    }
    private static FieldFightSlot Node(FieldFightState state, ActionData action) => state.Slots.Single(row => row.AreaType == action.Area && row.Index == action.Index);
    private static uint Remaining(FieldFightState state, ulong owner, long at)
    {
        var use = state.DailyUses.SingleOrDefault(row => row.Owner == owner);
        return use is not null && use.Day == Day(at) ? checked(3u - use.Used) : 3u;
    }
    private static long Day(long at) => checked(at + 28_800_000L) / 86_400_000L;
    private static bool Closed(long at) => DateTimeOffset.FromUnixTimeMilliseconds(at).ToOffset(TimeSpan.FromHours(8)).DayOfWeek == DayOfWeek.Tuesday;
    private static long TuesdayAfter(long at)
    {
        var date = DateTimeOffset.FromUnixTimeMilliseconds(at).ToOffset(TimeSpan.FromHours(8));
        var next = new DateTimeOffset(date.Date, TimeSpan.FromHours(8)).AddDays(((int)DayOfWeek.Tuesday - (int)date.DayOfWeek + 7) % 7);
        return (next.ToUnixTimeMilliseconds() <= at ? next.AddDays(7) : next).ToUnixTimeMilliseconds();
    }
    private static long Terminal(FieldFightSlot node) => Math.Min(node.EndsAtMs, TuesdayAfter(node.StartedAtMs));
    private static uint Units(FieldFightSlot node, long at) => node.OwnerId == 0 ? 0u : checked((uint)(Math.Min(Math.Max(0, at - node.StartedAtMs), FieldFightCatalog.HoldMs) / FieldFightCatalog.TickMs));
    private static object Projection(FieldFightState state, ulong owner, long at) => new
    {
        schema = "field-fight-v1", rule_version = Version, server_time_ms = at, closed = Closed(at), remaining = Remaining(state, owner, at),
        owner_id = Decimal(owner), slots = state.Slots.Select(node =>
        {
            var cfg = Rules.Value.Get(node.AreaType, node.Index); var units = Units(node, at);
            return new { area_type = node.AreaType, index = node.Index, name = cfg.Name, revision = Decimal(node.Revision),
                owner_id = Decimal(node.OwnerId), owner_name = node.OwnerName, started_at_ms = node.StartedAtMs, ends_at_ms = node.EndsAtMs,
                protect_until_ms = node.ProtectUntilMs, soul_coin_per_tick = cfg.SoulCoins, diamonds_per_tick = cfg.Diamonds,
                current_units = units, total_soul_coins = checked(cfg.SoulCoins * units), total_diamonds = checked(cfg.Diamonds * units) };
        }).ToArray()
    };
    private static ExecuteFeatureActionResponse Result(string action, bool replayed, bool occupied, FieldFightBattle? battle, FieldFightState state, ulong owner, long at) => new()
    {
        ResultJson = Bytes(new { schema = "field-fight-action-v1", rule_version = Version, action, replayed, occupied,
            battle_result_base64 = battle is null ? "" : Convert.ToBase64String(battle.Result), view = Projection(state, owner, at) })
    };
    private static void RequireClock(SaveData data, DateTimeOffset now)
    {
        var state = data.FieldFight ?? throw Reject(ResultCode.ActivityUnavailable, "领域尚未显式启用。");
        var at = now.ToUnixTimeMilliseconds();
        if (at < state.LastAtMs || at < state.ActivatedAtMs) throw new InvalidDataException("Field-fight clock moved behind its authenticated history.");
    }
    public static void ValidateViewWire(GetFeatureViewRequest request, byte[] wire)
    {
        var canonical = new GetFeatureViewRequest { Feature = Feature, View = "main" };
        if (!request.Equals(canonical) || !wire.AsSpan().SequenceEqual(canonical.ToByteArray())) throw Reject(ResultCode.BadPayload, "领域视图须canonical main请求。");
    }
    public static void ValidateWire(ExecuteFeatureActionRequest request, byte[] wire)
    {
        _ = CrossFieldFightService.ParseAction(request, wire);
        if (!wire.AsSpan().SequenceEqual(request.ToByteArray())) throw Reject(ResultCode.BadPayload, "领域动作须canonical protobuf。");
    }
    private static ActionData Parse(ExecuteFeatureActionRequest request)
    {
        if (request.Feature != Feature || request.Action is not ("occupy" or "challenge") || request.OperationId.Length != 16)
            throw Reject(ResultCode.BadPayload, "领域身份、动作或16字节操作号无效。");
        try
        {
            using var document = JsonDocument.Parse(request.PayloadJson.ToByteArray()); var root = document.RootElement;
            var area = root.GetProperty("area_type").GetUInt32(); var index = root.GetProperty("index").GetUInt32();
            var ownerText = root.GetProperty("expected_owner_id").GetString(); var revisionText = root.GetProperty("expected_revision").GetString();
            if (!ulong.TryParse(ownerText, NumberStyles.None, CultureInfo.InvariantCulture, out var owner) || ownerText != Decimal(owner) ||
                !ulong.TryParse(revisionText, NumberStyles.None, CultureInfo.InvariantCulture, out var revision) || revisionText != Decimal(revision) ||
                area is < 1 or > 3 || index < 1 || index > new uint[] { 5, 10, 15 }[area - 1] ||
                (request.Action == "occupy" ? owner != 0 : owner == 0))
                throw Reject(ResultCode.BadPayload, "领域坑位或精确归属／版本无效。");
            var payload = Bytes(new { area_type = area, index, expected_owner_id = ownerText, expected_revision = revisionText });
            var canonical = new ExecuteFeatureActionRequest { Feature = Feature, Action = request.Action, OperationId = request.OperationId, PayloadJson = payload };
            if (!request.ToByteArray().AsSpan().SequenceEqual(canonical.ToByteArray())) throw Reject(ResultCode.BadPayload, "领域请求含未知、重复或非canonical字段。");
            return new(request.Action, area, index, owner, revision);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        { throw new CommandRejectedException(ResultCode.BadPayload, "领域Payload须完整精确JSON：" + error.Message); }
    }
    private static string Decimal(ulong value) => value.ToString(CultureInfo.InvariantCulture);
    private static string Key(ulong owner, ByteString id) => Decimal(owner) + "/259/" + Convert.ToHexString(id.Span);
    private static ByteString Bytes(object value) => ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(value));
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
