using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.HorseRacing.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
using LocalEdition.PlayerActions;

namespace LocalEdition.Server;

public sealed partial class HorseRacingService(LocalStore store, TimeProvider clock, string catalogRoot)
{
    public const ulong ActivityId = 8000000000000017;
    private const uint DefinitionId = 17;
    private const ushort BetCommand = 219;
    private const uint DiamondWallet = 3;
    private const int NativeTrack = 78;
    private const int NativeSprint = HorseRacingRules.SprintDistance * NativeTrack / HorseRacingRules.FinishDistance;
    private static readonly Lazy<(Horse[] Horses, string Help)> Source = new(LoadSource);
    private readonly Lazy<AcquisitionRewards> rewards = new(() => new(catalogRoot));
    private readonly object pushGate = new();
    private long changeSequence;
    private ChangeEvent? lastChange;
    private readonly Dictionary<ulong, long> lastActorChangeSequence = [];

    public sealed record HorseRacingPushCursor(long ChangeSequence, uint WindowId, string Phase, long Revision);
    private sealed record ChangeEvent(long Sequence, uint WindowId, HorseRacingActionKind ActionKind, ulong ActorAccountId, string PayloadJson);

    public GetHorseRacingStateResponse GetState(ulong accountId, GetHorseRacingStateRequest request)
    {
        CheckView(request.ActivityId, request.WindowId,
            request.Equals(new GetHorseRacingStateRequest { ActivityId = request.ActivityId, WindowId = request.WindowId }));
        SettleNow();
        return store.ReadActivityProjection(data =>
        {
            var now = clock.GetUtcNow();
            var state = RequireActive(data, now);
            _ = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, accountId));
            return new GetHorseRacingStateResponse { ActivityId = ActivityId, WindowId = request.WindowId,
                StateJson = Project(data, state, accountId, HorseRacingRules.ViewWindow(now), now) };
        });
    }

    public GetHorseRacingHistoryResponse GetHistory(ulong accountId, GetHorseRacingHistoryRequest request)
    {
        CheckView(request.ActivityId, request.WindowId,
            request.Equals(new GetHorseRacingHistoryRequest { ActivityId = request.ActivityId, WindowId = request.WindowId }));
        SettleNow();
        return store.ReadActivityProjection(data =>
        {
            var now = clock.GetUtcNow();
            var state = RequireActive(data, now);
            _ = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, accountId));
            var rounds = state.Settlements.OrderByDescending(row => row.WindowId).Take(20).Select(row =>
            {
                var window = HorseRacingRules.ParseWindow(row.WindowId);
                return new { round_id = WindowText(window), starts_at = window.StartAt.ToUnixTimeSeconds(),
                    ranking = RaceRanking(data, window, now) };
            });
            return new GetHorseRacingHistoryResponse { ActivityId = ActivityId, WindowId = request.WindowId,
                HistoryJson = JsonSerializer.Serialize(new { rounds }) };
        });
    }

    public ExecuteHorseRacingActionResponse Execute(ulong accountId, ExecuteHorseRacingActionRequest request, ReadOnlySpan<byte> wire)
    {
        var wireBytes = wire.ToArray();
        var expectedValid = HorseRacingWire.TryReadExpectedRoundId(wireBytes, out var expectedRoundId);
        CheckView(request.ActivityId, request.WindowId, expectedValid && wire.SequenceEqual(request.ToByteArray()));
        if (!string.IsNullOrEmpty(expectedRoundId) && !HorseRacingRules.TryParseWindowId(expectedRoundId, out _))
            throw Reject(ResultCode.BadPayload, "赛马预期期次格式无效。");
        if (request.ActionKind != HorseRacingActionKind.Bet) return ExecuteExtra(accountId, request, wireBytes, expectedRoundId);
        if (request.OpId.Length != 16 || request.HorseId is < 101 or > 104 || request.ItemId != 0 || request.Content.Length != 0 ||
            request.Amount is < HorseRacingRules.MinimumBet or > HorseRacingRules.MaximumBet || request.Amount % 10 != 0)
            throw Reject(ResultCode.BadPayload, "助威需要原操作号、一匹赛马和十钻的整数倍金额。");
        var key = Key(accountId, request.OpId);
        var hash = FormationReceiptPolicy.Hash(wireBytes);
        var committed = false;
        uint committedWindow = 0;
        var committedPayload = "";
        var result = store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var prior)) return null;
            if (!IsReceipt(prior) || prior.RequestSha256 != hash)
                throw Reject(ResultCode.RequestConflict, "该操作号已用于不同助威参数。");
            var now = clock.GetUtcNow();
            var state = RequireActive(data, now);
            var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, accountId));
            var reply = ExecuteHorseRacingActionResponse.Parser.ParseFrom(prior.Response);
            reply.Replayed = true;
            reply.StateJson = Project(data, state, accountId, HorseRacingRules.ViewWindow(now), now);
            rewards.Value.Reconcile(reply.Grant, world);
            return reply;
        }, data =>
        {
            var now = clock.GetUtcNow();
            var state = RequireActive(data, now);
            var window = HorseRacingRules.ViewWindow(now);
            if (request.WindowId != window.Id ||
                (!string.IsNullOrEmpty(expectedRoundId) && !string.Equals(expectedRoundId, WindowText(window), StringComparison.Ordinal)))
                throw Reject(ResultCode.RequestConflict, "赛马期次已更新，请重新选择。");
            if (window.Phase(now) != "ready") throw Reject(ResultCode.ActivityUnavailable, "本期不在助威准备时间。");
            var bets = Bets(data, state).Where(row => row.Fact.WindowId == window.Id).ToArray();
            var at = now.ToUnixTimeMilliseconds();
            if (bets.Any(row => row.AtMs > at)) throw new InvalidDataException("Race clock precedes a signed bet.");
            if (bets.Any(row => row.AccountId == accountId)) throw Reject(ResultCode.ActivityUnavailable, "本期已助威一次。");

            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.Settle(world, now);
            var diamonds = Diamonds(world);
            if (diamonds.Balance < request.Amount) throw Reject(ResultCode.ActivityUnavailable, "钻石不足，无法助威。");
            var beforeWorld = world.ToByteArray();
            diamonds.Balance -= request.Amount;
            account.World = world.ToByteArray();
            var grant = new ResourceGrantCommit();
            rewards.Value.Reconcile(grant, world);
            var reply = new ExecuteHorseRacingActionResponse { OpId = request.OpId, ActivityId = ActivityId,
                WindowId = window.Id, ActionKind = HorseRacingActionKind.Bet, Grant = grant,
                PayloadJson = JsonSerializer.Serialize(new { supporters = bets.Count(row => row.Fact.HorseId == request.HorseId) + 1 }) };
            var fact = new HorseRacingBet(window.Id, request.HorseId, checked((uint)request.Amount), beforeWorld, FormationReceiptPolicy.Hash(account.World));
            reply.StateJson = Project(data, state, accountId, window, now, (accountId, fact));
            var operation = new OperationRecord { ReceiptFormat = HorseRacingRules.Version, CommittedAtMs = at, Response = reply.ToByteArray(),
                RequestSha256 = hash, ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256,
                HorseRacingBet = fact };
            data.Operations.Add(key, operation);
            store.RegisterFinalReceipt(data, key, operation);
            committed = true;
            committedWindow = window.Id;
            committedPayload = reply.PayloadJson;
            return reply;
        });
        if (committed) RecordChange(committedWindow, HorseRacingActionKind.Bet, accountId, committedPayload);
        return result;
    }

    public HorseRacingPushCursor? ObserveCursor(ulong accountId, bool useOwnActionSequence = false) =>
        store.ReadActivityProjection<HorseRacingPushCursor?>(data =>
        {
            if (data.HorseRacing is not { } state) return null;
            var now = clock.GetUtcNow();
            _ = RequireActive(data, now, currentSettlement: true);
            _ = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, accountId));
            var window = HorseRacingRules.ViewWindow(now);
            var (phase, revision) = StateMeta(data, state, window, now);
            long seq;
            lock (pushGate)
                seq = useOwnActionSequence && lastActorChangeSequence.TryGetValue(accountId, out var ownSeq) ? ownSeq : changeSequence;
            return new HorseRacingPushCursor(seq, window.Id, phase, revision);
        });

    public (byte[]? Payload, HorseRacingPushCursor? NextCursor) PollPush(ulong accountId, HorseRacingPushCursor? last, bool watched)
    {
        if (!watched) return (null, last);
        return store.ReadActivityProjection<(byte[]? Payload, HorseRacingPushCursor? NextCursor)>(data =>
        {
            if (data.HorseRacing is not { } state) return (null, last);
            var now = clock.GetUtcNow();
            _ = RequireActive(data, now, currentSettlement: true);
            _ = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, accountId));
            var window = HorseRacingRules.ViewWindow(now);
            var (phase, revision) = StateMeta(data, state, window, now);
            long currentSeq;
            ChangeEvent? change;
            lock (pushGate)
            {
                currentSeq = changeSequence;
                change = lastChange;
            }
            var next = new HorseRacingPushCursor(currentSeq, window.Id, phase, revision);
            if (last is null) return (null, next);
            var hasAction = change is not null && change.Sequence > last.ChangeSequence;
            var hasStateAdvance = window.Id != last.WindowId || !string.Equals(phase, last.Phase, StringComparison.Ordinal);
            if (!hasAction && !hasStateAdvance) return (null, last);
            var actionKind = hasAction ? change!.ActionKind : HorseRacingActionKind.Unspecified;
            var payloadJson = hasAction && change!.WindowId == window.Id ? change.PayloadJson : "";
            var stateJson = Project(data, state, accountId, window, now);
            var body = HorseRacingWire.EncodeChangedPush(new HorseRacingChangedPushData
            {
                ActivityId = ActivityId,
                WindowId = window.Id,
                RoundId = WindowText(window),
                ActionKind = actionKind,
                StateJson = stateJson,
                PayloadJson = payloadJson
            });
            return (body, next);
        });
    }

    private void RecordChange(uint windowId, HorseRacingActionKind actionKind, ulong actorAccountId, string payloadJson)
    {
        lock (pushGate)
        {
            var seq = ++changeSequence;
            lastChange = new ChangeEvent(seq, windowId, actionKind, actorAccountId, payloadJson);
            lastActorChangeSequence[actorAccountId] = seq;
        }
    }

    private static (string Phase, long Revision) StateMeta(SaveData data, HorseRacingState state, HorseRacingWindow window, DateTimeOffset now)
    {
        var betsCount = Bets(data, state).Count(row => row.Fact.WindowId == window.Id);
        var extrasCount = Extras(data).Count(row => row.Fact.WindowId == window.Id);
        var phase = now < window.PrepareAt ? "upcoming" : window.Phase(now);
        var revision = checked((long)(betsCount + extrasCount) * 8L + HorseRacingRules.PhaseOrdinal(phase));
        return (phase, revision);
    }

    internal static void RefreshHome(SaveData data, EnterWorldResponse world, DateTimeOffset now)
    {
        if (data.HorseRacing is null) return;
        var window = HorseRacingRules.ViewWindow(now);
        var home = world.Home.Baseline;
        var entry = home.Activities.SingleOrDefault(row => row.DefinitionId == DefinitionId);
        if (entry is not null && entry.ActivityId != ActivityId) throw new InvalidDataException("Original Home definition17 belongs to a different activity.");
        if (entry is null)
        {
            entry = new ActivityEntry { DefinitionId = DefinitionId, ActivityId = ActivityId };
            home.Activities.Add(entry);
        }
        entry.WindowId = window.Id;
    }

    private static string Project(SaveData data, HorseRacingState state, ulong accountId, HorseRacingWindow window, DateTimeOffset now,
        (ulong Account, HorseRacingBet Bet)? pending = null, ExtraAction? pendingExtra = null)
    {
        var bets = Bets(data, state).Where(row => row.Fact.WindowId == window.Id).Select(row => (row.AccountId, row.Fact)).ToList();
        if (pending is { } bet) bets.Add(bet);
        var phase = now < window.PrepareAt ? "upcoming" : window.Phase(now);
        var cutoff = phase switch { "upcoming" => window.PrepareAt, "ready" => window.StartAt, "running" => window.FinishAt, _ => window.CloseAt };
        var extras = Extras(data).Where(row => row.Fact.WindowId == window.Id).ToList();
        if (pendingExtra is not null) extras.Add(pendingExtra);
        var phase2 = HorseRacingPhase2Migration.Enabled(data, window);
        var track = Track(data, window, now, extras);
        var ranking = phase == "settled" ? Ordered(track) : [];
        var finished = track.Where(row => row.Distance == HorseRacingRules.FinishDistance).OrderBy(row => row.FinishMilliseconds)
            .ThenBy(row => row.HorseId).Select(row => row.HorseId).ToArray();
        var horses = Source.Value.Horses.Select(horse => new
        {
            horse_id = horse.Id, name = horse.Name, effect = horse.Effect,
            distance = NativeDistance(track.Single(row => row.HorseId == horse.Id).Distance),
            supporters = bets.Count(row => row.Fact.HorseId == horse.Id), rank = Array.IndexOf(finished, horse.Id) + 1,
            bet = bets.Any(row => row.AccountId == accountId && row.Fact.HorseId == horse.Id)
        });
        var rankRewards = Enumerable.Range(1, 4).Select(rank =>
        {
            var (diamonds, tickets) = HorseRacingRules.Rates(rank);
            return new { rank, return_basis_points = diamonds, bonus_diamond_basis_points = tickets };
        });
        var revision = checked((long)(bets.Count + extras.Count) * 8L + HorseRacingRules.PhaseOrdinal(phase));
        return JsonSerializer.Serialize(new { open = true, reason = "", server_time = now.ToUnixTimeSeconds(), window_id = WindowText(window),
            round_id = WindowText(window), revision, phase, countdown = Math.Max(0L, (long)Math.Ceiling((cutoff - now).TotalSeconds)),
            minimum_bet = HorseRacingRules.MinimumBet, maximum_bet = HorseRacingRules.MaximumBet, refresh_seconds = 3,
            sprint_distance = NativeSprint, finish_distance = NativeTrack,
            horses, items = phase2 ? HorseRacingPhase2Catalog.Items.Value.Select(item => item.Native()).ToArray() : [],
            rank_rewards = rankRewards, ranking, messages = phase2 ? Messages(data, accountId, extras) : [], help_text = Source.Value.Help });
    }

    private static HorseRacingState RequireActive(SaveData data, DateTimeOffset now, bool currentSettlement = false)
    {
        var state = data.HorseRacing ?? throw Reject(ResultCode.ActivityUnavailable, "赛马尚未开放。");
        var at = now.ToUnixTimeMilliseconds();
        if (at < state.ActivatedAtMs || state.Settlements.Any(row => row.AtMs > at))
        {
            if (!currentSettlement)
                throw new InvalidDataException("Horse racing clock precedes its signed observation.");

            // A malformed signed chronology is a hard failure, not a clock hold.
            ValidateSourceReceipts(data);
            var durableAt = state.Settlements.Length == 0 ? state.ActivatedAtMs
                : Math.Max(state.ActivatedAtMs, state.Settlements[^1].AtMs);
            throw new DurableClockBehindException("Horse racing settlement", at, durableAt);
        }
        return state;
    }

    private static (Horse[] Horses, string Help) LoadSource()
    {
        using var stream = typeof(HorseRacingService).Assembly.GetManifestResourceStream("HorseRacing.source.json")
            ?? throw new InvalidDataException("Exact horse racing source resource missing.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != HorseRacingMigration.SourceSha256) throw new InvalidDataException("Exact horse racing source hash changed.");
        using var source = JsonDocument.Parse(bytes);
        var horses = source.RootElement.GetProperty("horses").EnumerateObject().Select(row => new Horse(
            row.Value.GetProperty("defineid").GetUInt32(), row.Value.GetProperty("horsename").GetString()!, row.Value.GetProperty("horseEffect").GetString()!))
            .OrderBy(row => row.Id).ToArray();
        if (!horses.Select(row => row.Id).SequenceEqual(new uint[] { 101, 102, 103, 104 }) ||
            horses.Any(row => string.IsNullOrWhiteSpace(row.Name) || string.IsNullOrWhiteSpace(row.Effect)))
            throw new InvalidDataException("Exact horse racing definitions changed.");
        var diamondFields = new[] { "first", "second", "third", "fourth" };
        var schedules = source.RootElement.GetProperty("schedules").EnumerateObject().Select(row => row.Value).ToArray();
        if (schedules.Length != 231 || schedules.Any(row => row.GetProperty("readytime").GetInt32() != 1800 ||
            row.GetProperty("endtime").GetInt32() != 1200 || row.GetProperty("rewardtime").GetInt32() != 600 ||
            row.GetProperty("uplimit").GetUInt32() != HorseRacingRules.MaximumBet ||
            row.GetProperty("starttime").GetInt64() % 1000000 is not (120000 or 200000) ||
            Enumerable.Range(1, 4).Any(rank =>
            {
                var (diamonds, tickets) = HorseRacingRules.Rates(rank);
                return Rate(row.GetProperty(diamondFields[rank - 1])) != diamonds || Rate(row.GetProperty($"integral{rank}")) != tickets;
            })))
            throw new InvalidDataException("The 231 original races differ from the implemented phase, stake or payout contract.");
        var help = source.RootElement.GetProperty("help").GetProperty("56").GetProperty("1").GetProperty("desc").GetString();
        return (horses, help ?? throw new InvalidDataException("Original horse racing help 56 is missing."));
    }

    private static decimal Rate(JsonElement value) => 10000 * (value.ValueKind == JsonValueKind.Number ? value.GetDecimal() :
        decimal.Parse(value.GetString()!, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture));

    private static void CheckView(ulong activity, uint window, bool canonical)
    {
        if (activity != ActivityId || !canonical || window % 100 is not (12 or 20) ||
            !DateOnly.TryParseExact((window / 100).ToString(CultureInfo.InvariantCulture), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw Reject(ResultCode.BadPayload, "赛马请求需要原活动和有效期次。");
    }

    private static DLHH.Protocol.Wallet.V1.CurrencyBalance Diamonds(EnterWorldResponse world) =>
        world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == DiamondWallet);
    private static int NativeDistance(int distance)
    {
        var projected = distance * NativeTrack / HorseRacingRules.FinishDistance;
        return distance < HorseRacingRules.SprintDistance ? Math.Min(projected, NativeSprint - 1) : projected;
    }
    private static string Key(ulong owner, ByteString op) => FormattableString.Invariant($"{owner}/{BetCommand}/{Convert.ToHexString(op.Span)}");
    private static string WindowText(HorseRacingWindow window) => window.Id.ToString(CultureInfo.InvariantCulture);
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
    private sealed record Horse(uint Id, string Name, string Effect);
}
