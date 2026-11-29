using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    public const string PeakRoadFeature = "peak-road";
    internal const string PeakRoadEventNamespace = "peakroad.event";
    private const string PeakRoadReceiptFormat = "peak-road-receipt-v1";
    private const string PeakRoadEventFormat = "peak-road-event-v1";
    private const ushort PeakRoadCommand = 259;
    public const int PeakRoadEntryField = 19029;
    private PeakRoadRules? _peakRules;
    private PeakRoadRules PeakRules => LazyInitializer.EnsureInitialized(ref _peakRules, () => new PeakRoadRules());

    public GetFeatureViewResponse GetPeakRoad(ulong accountId, GetFeatureViewRequest request)
    {
        if (request.Feature != PeakRoadFeature || !request.Equals(new GetFeatureViewRequest { Feature = PeakRoadFeature, View = request.View }))
            throw Reject(ResultCode.BadPayload, "巅峰之路读取请求不完整。");
        var route = PeakRoute(request.View);
        _store.ResolveOrCommit(data =>
        {
            _ = PeakOwner(data, accountId);
            return !PeakRoadDue(data, _clock.GetUtcNow()) ? new object() : null;
        }, data =>
        {
            AdvancePeakRoad(data, _clock.GetUtcNow());
            return new object();
        });
        return _store.ReadActivityProjection(data =>
        {
            var (_, world) = PeakOwner(data, accountId);
            var now = _clock.GetUtcNow();
            return new GetFeatureViewResponse
            {
                ProjectionJson = ByteString.CopyFrom(PeakBytes(PeakProjection(data, accountId, world, route, now, CurrentPeak(data, now))))
            };
        });
    }

    public ExecuteFeatureActionResponse ExecutePeakRoad(ulong accountId, ExecuteFeatureActionRequest request)
    {
        var quote = PeakRequest(request);
        var raw = request.ToByteArray();
        var key = Key(accountId, PeakRoadCommand, request.OperationId);
        var hash = Hash(raw);
        Func<ulong, IReadOnlyList<string>>? equipmentForOwner = null;
        return _store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var prior))
            {
                // The published root remains held by ResolveOrCommit until this fresh battle uses its keys.
                if (request.Action == "challenge") equipmentForOwner = owner => ActivityReceiptReadIndex.PublishedEquipmentKeys(data, owner);
                return null;
            }
            if (!IsPeakRoadReceipt(prior) || prior.RequestSha256 != hash)
                throw Reject(ResultCode.RequestConflict, "巅峰之路操作号已属于另一份真实请求。");
            var (_, world) = PeakOwner(data, accountId);
            var now = _clock.GetUtcNow();
            var result = ExecuteFeatureActionResponse.Parser.ParseFrom(prior.Response);
            var body = JsonNode.Parse(result.ResultJson.Span)!.AsObject();
            body["replayed"] = true;
            body["projection"] = JsonSerializer.SerializeToNode(PeakProjection(data, accountId, world, ActionView(quote), now, CurrentPeak(data, now)));
            result.ResultJson = ByteString.CopyFrom(PeakBytes(body));
            _rewards.Reconcile(result.Grant, world);
            return result;
        }, data =>
        {
            var (owner, world) = PeakOwner(data, accountId);
            var now = _clock.GetUtcNow();
            AdvancePeakRoad(data, now);
            var state = CurrentPeak(data, now);
            if (request.Action == "claim-reward")
            {
                ResourceRecovery.Settle(world, now);
                var claim = PeakClaim(data, owner, world, state, quote.Threshold, now);
                owner.World = world.ToByteArray();
                SavePeak(data, key, hash, claim.Response.ToByteArray(), new(request.Action, "", accountId,
                    now.ToUnixTimeMilliseconds(), raw, Achievement: claim.Fact));
                return claim.Response;
            }
            if (state is null || !state.Players.TryGetValue(accountId, out var player))
                throw Reject(ResultCode.ActivityUnavailable, "本期巅峰之路未开放或角色未进入开场资格名单。");
            if (quote.Period != state.Opening.Period.Id)
                throw Reject(ResultCode.RequestConflict, "巅峰之路期次已变更，请刷新。");
            var at = now.ToUnixTimeMilliseconds();
            if (at < state.LastAtMs) throw new InvalidDataException("PeakRoad action clock moved before the last committed operation.");
            ResourceRecovery.Settle(world, now);
            if (request.Action == "challenge")
            {
                world = GuildResearchEffects.Bind(world, GuildResearchEffects.Capture(data, owner.AccountId));
                TitleService.RefreshWorld(data, owner, world, now);
            }
            var result = request.Action == "challenge" ?
                PeakFight(data, owner, world, state, player, request, quote, now,
                    equipmentForOwner ?? throw new InvalidOperationException("Fresh Peak Road battle has no published equipment source.")) :
                PeakBuy(data, owner, world, state, player, quote, now);
            owner.World = world.ToByteArray();
            var receipt = new PeakRoadReceipt(request.Action, quote.Period, accountId, at, raw, Challenge: result.Challenge, Purchase: result.Purchase);
            SavePeak(data, key, hash, result.Response.ToByteArray(), receipt);
            return result.Response;
        });
    }

    private (ExecuteFeatureActionResponse Response, PeakRoadChallenge? Challenge, PeakRoadPurchase? Purchase) PeakFight(SaveData data,
        AccountRecord owner, EnterWorldResponse world, PeakRoadPeriodState state, PeakRoadParticipant player, ExecuteFeatureActionRequest request,
        PeakQuote quote, DateTimeOffset now, Func<ulong, IReadOnlyList<string>> equipmentForOwner)
    {
        if (quote.Target == owner.AccountId || !state.Players.TryGetValue(quote.Target, out var target))
            throw Reject(ResultCode.RequestConflict, "巅峰之路只能挑战本期同服真实对手。");
        var loss = RequirePeakLoss(state, owner.AccountId, quote);
        _ = player.Times.Spend(now, quote.Revenge);
        var opponent = Account(data, quote.Target);
        var defenderWorld = World(opponent);
        var defenseWorld = GuildResearchEffects.Bind(defenderWorld, GuildResearchEffects.Capture(data, opponent.AccountId));
        TitleService.RefreshWorld(data, opponent, defenseWorld, now);
        var before = FreezePeak(data, owner, world);
        var enemyBefore = FreezePeak(data, opponent, defenseWorld);
        var run = PlayPeak(data, owner, world, opponent, defenseWorld, now, request.OperationId, _battleDraw,
            equipmentKeys: equipmentForOwner(owner.AccountId), defenderEquipmentKeys: equipmentForOwner(opponent.AccountId));
        var win = run.Script.Completion == BattleCompletionReason.Victory;
        var transferred = win ? loss is null ? PeakRoadRules.Risk(target.Mobile) : Math.Min(target.Mobile, loss.Lost) : 0;
        var battleId = run.Script.BattleId.ToString(CultureInfo.InvariantCulture);
        var recordId = PeakRecordId(owner.AccountId, request.OperationId);
        var rewards = PeakBattleRewards(win);
        var grant = _rewards.Grant(owner, world, now, rewards);
        var fact = new PeakRoadChallenge(quote.Target, quote.Revenge, quote.Record, win, transferred, win ? PeakRoadRules.WinFixed : 0,
            battleId, recordId, run.RandomDraws.ToArray(), Hash(PeakBytes(run.Actors)), before, enemyBefore,
            Hash(world.ToByteArray()), Hash(owner.PartnerState!));
        ApplyPeakChallenge(state, owner.AccountId, fact, now);
        return (PeakBattleReply(data, owner.AccountId, world, state, target.Role, fact, run, rewards, grant, now), fact, null);
    }

    private ExecuteFeatureActionResponse PeakBattleReply(SaveData data, ulong owner, EnterWorldResponse world, PeakRoadPeriodState state,
        PeakRoadRole target, PeakRoadChallenge fact, DungeonBattleRun run, ResourceRewardSummary[] rewards, ResourceGrantCommit grant, DateTimeOffset now, int? sourcePrefix = null)
    {
        var envelope = Envelope(run, new ArenaCommit { BattleCompletion = run.Script.Completion });
        envelope.Settlement.Rewards.Add(rewards.Select(row => new BattleSettlementReward
        { RewardType = row.RewardType, DefinitionId = row.DefinitionId, Quantity = row.Quantity }));
        var record = new
        {
            id = fact.RecordId, mode = PeakRoadFeature, target_id = PeakId(fact.Target), target_name = target.Name,
            outcome = fact.Won ? "win" : "lose", fixed_bounty_change = fact.FixedAdded, mobile_bounty_change = fact.Transferred,
            extra_fixed_bounty_change = 0, rewards = rewards.Select(PeakReward), created_at = now.ToUnixTimeSeconds(),
            player_two = PeakPlayer(target, 0, 0)
        };
        return new ExecuteFeatureActionResponse
        {
            Grant = grant,
            ResultJson = ByteString.CopyFrom(PeakBytes(new
            {
                activity_state = "active", server_time = now.ToUnixTimeSeconds(), mode = PeakRoadFeature, action = "challenge",
                result_id = fact.RecordId, battle_id = fact.BattleId, outcome = fact.Won ? "win" : "lose", record, records = new[] { record },
                projection = PeakProjection(data, owner, world, new(fact.Revenge ? "my-score" : "state"), now, state, sourcePrefix),
                battle_result_base64 = Convert.ToBase64String(envelope.ToByteArray())
            }))
        };
    }

    private (ExecuteFeatureActionResponse Response, PeakRoadChallenge? Challenge, PeakRoadPurchase? Purchase) PeakBuy(SaveData data,
        AccountRecord owner, EnterWorldResponse world, PeakRoadPeriodState state, PeakRoadParticipant player, PeakQuote quote, DateTimeOffset now, int? sourcePrefix = null)
    {
        var vip = world.Profile.Baseline.VipLevel;
        var already = quote.Revenge ? player.Times.RevengeBought : player.Times.AttackBought;
        if (quote.AlreadyBought != already) throw Reject(ResultCode.RequestConflict, "巅峰之路购次阶数已变更，请刷新报价。");
        if (checked(already + quote.Count) > PeakRules.PurchaseLimit(vip, quote.Revenge))
            throw Reject(ResultCode.ShopPurchaseLimit, "巅峰之路购次达到实际VIP上限。");
        var price = PeakRules.Price(already, quote.Count, quote.Revenge);
        var wallet = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3);
        if (wallet.Balance < price) throw Reject(ResultCode.ShopCurrencyNotEnough, "巅峰之路购次钻石不足。");
        var before = world.ToByteArray();
        var balance = wallet.Balance;
        wallet.Balance -= price;
        var grant = _rewards.Grant(owner, world, now, []);
        var fact = new PeakRoadPurchase(quote.Revenge, already, quote.Count, price, vip, balance, wallet.Balance,
            before, Hash(world.ToByteArray()));
        ApplyPeakPurchase(state, owner.AccountId, fact, now);
        var reply = new ExecuteFeatureActionResponse
        {
            Grant = grant,
            ResultJson = ByteString.CopyFrom(PeakBytes(new
            {
                activity_state = "active", server_time = now.ToUnixTimeSeconds(), mode = PeakRoadFeature, action = "buy-count",
                projection = PeakProjection(data, owner.AccountId, world, ActionView(quote), now, state, sourcePrefix)
            }))
        };
        return (reply, null, fact);
    }

    private DungeonBattleRun PlayPeak(SaveData data, AccountRecord attacker, EnterWorldResponse world, AccountRecord defender,
        EnterWorldResponse opponent, DateTimeOffset now, ByteString operation, Func<int, int> draw,
        SoulCoreBattleRoleInputs.HistorySelection? history = null, SoulCoreBattleRoleInputs.HistorySelection? defenderHistory = null,
        IReadOnlyList<string>? equipmentKeys = null, IReadOnlyList<string>? defenderEquipmentKeys = null)
    {
        var allies = Prepare(data, attacker, world, now, history, equipmentKeys: equipmentKeys);
        var enemies = Prepare(data, defender, opponent, now, defenderHistory, equipmentKeys: defenderEquipmentKeys)
            .Select(actor => actor with { Position = actor.HiddenWeapon is null ? checked(actor.Position + 6) : 14u });
        return DungeonBattleSimulation.Simulate(BattleIdentity(attacker.AccountId, PeakRoadCommand, operation, 1),
            new BattleScenario(PeakRoadRules.StageId, PeakRoadRules.Version) { BattleType = PeakRoadRules.BattleType }, allies.Concat(enemies).ToArray(), draw);
    }

    private static PeakRoadFighterInput FreezePeak(SaveData data, AccountRecord owner, EnterWorldResponse world) =>
        new(world.ToByteArray(), owner.PartnerState!.ToArray(), SoulCoreBattleRoleInputs.Capture(data, owner),
            owner.HeartMethods, owner.SoulCore, owner.Titles, owner.DressState);

    private static ResourceRewardSummary[] PeakBattleRewards(bool won) => won ?
        [new() { RewardType = 59, Quantity = PeakRoadRules.WinPrestige },
         new() { RewardType = 4, DefinitionId = 40004, Quantity = PeakRoadRules.WinCultivation }] :
        [new() { RewardType = 59, Quantity = PeakRoadRules.LossPrestige }];

    private static (AccountRecord Owner, EnterWorldResponse World) PeakOwner(SaveData data, ulong owner)
    {
        if (data.PeakRoad is null) throw Reject(ResultCode.ActivityUnavailable, "巅峰之路尚未显式启用。");
        var account = WorldService.RequireAccount(data, owner);
        var world = WorldService.ReadSavedWorld(account);
        if (world.Profile.Baseline.Role.Level < PeakRoadRules.OpenLevel) throw Reject(ResultCode.ActivityUnavailable, "巅峰之路60级开放。");
        return (account, world);
    }

    public static void ValidatePeakRoadWire(ExecuteFeatureActionRequest request, ReadOnlySpan<byte> raw)
    {
        if (request.Feature == PeakRoadFeature && !raw.SequenceEqual(request.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "巅峰之路请求含重复或非规范协议字段。");
    }

    private sealed record PeakQuote(string Period, bool Revenge, ulong Target, string Record, uint AlreadyBought, uint Count, uint Threshold = 0);
    private sealed record PeakView(string Name, uint Page = 0, ulong Target = 0);

    private static PeakQuote PeakRequest(ExecuteFeatureActionRequest request)
    {
        if (request.Feature != PeakRoadFeature || request.Action is not ("challenge" or "buy-count" or "claim-reward") || request.OperationId.Length != 16 ||
            !request.Equals(new ExecuteFeatureActionRequest { Feature = request.Feature, Action = request.Action, OperationId = request.OperationId, PayloadJson = request.PayloadJson }))
            throw Reject(ResultCode.BadPayload, "巅峰之路操作必须携带合法类型、目标及16字节操作号。");
        try
        {
            using var json = JsonDocument.Parse(request.PayloadJson.Memory);
            var fields = json.RootElement.EnumerateObject().ToDictionary(row => row.Name, row => row.Value, StringComparer.Ordinal);
            if (fields.Keys.Except(new[] { "target_id", "target_uuid", "selection", "count", "match_id", "view", "auto_use_energy", "target_server_id" }).Any() ||
                fields.TryGetValue("auto_use_energy", out var energy) && energy.GetBoolean() ||
                fields.TryGetValue("target_server_id", out var server) && server.GetUInt64() != 0)
                throw Reject(ResultCode.BadPayload, "巅峰之路不接受跨服目标或普通竞技精力。");
            var selection = Number("selection");
            var period = Text("match_id");
            var target = Text("target_id");
            var record = Text("target_uuid");
            var count = Number("count");
            var view = Text("view");
            if (request.Action == "claim-reward")
            {
                if (selection != 0 || period != "" || record != "" || count != 0 || view != "score-rewards" ||
                    !uint.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out var threshold) || PeakId(threshold) != target)
                    throw Reject(ResultCode.BadPayload, "巅峰之路成就要求精确原始档位。");
                return new("", false, 0, "", 0, 0, threshold);
            }
            if (selection > 1 || period.Length != 8 || period.Any(value => !char.IsAsciiDigit(value)) ||
                view != "" && view != (selection == 1 ? "my-score" : "state") ||
                !ulong.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || PeakId(number) != target)
                throw Reject(ResultCode.BadPayload, "巅峰之路期次、真实目标或报价无效。");
            if (request.Action == "challenge" && number > 0 && count == 0 &&
                (selection == 0 ? record.Length == 0 : record.Length == 32 && record.All(char.IsAsciiHexDigit)))
                return new(period, selection == 1, number, record, 0, 0);
            if (request.Action == "buy-count" && number <= 25 && count is > 0 and <= 25 && record.Length == 0)
                return new(period, selection == 1, 0, "", (uint)number, count);
            throw Reject(ResultCode.BadPayload, "巅峰之路挑战或购次参数不完整。");

            string Text(string key) => fields.TryGetValue(key, out var value) ? value.GetString() ?? throw new JsonException(key) : "";
            uint Number(string key) => fields.TryGetValue(key, out var value) ? value.GetUInt32() : 0;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException or FormatException)
        {
            throw Reject(ResultCode.BadPayload, "巅峰之路操作JSON包含重复字段或错误类型。");
        }
    }

    private static PeakView PeakRoute(string view)
    {
        if (view is "state" or "ranking" or "score-rewards" or "my-score" or "review") return new(view);
        var parts = view.Split('/');
        if (parts is [var name, var ordinal] && ulong.TryParse(ordinal, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && PeakId(value) == ordinal)
        {
            if (name == "state" && value <= uint.MaxValue) return new(name, (uint)value);
            if (name == "lineup" && value > 0) return new(name, Target: value);
        }
        throw Reject(ResultCode.BadPayload, "巅峰之路读取页面无效。");
    }

    private static PeakView ActionView(PeakQuote quote) => new(quote.Period == "" ? "score-rewards" : quote.Revenge ? "my-score" : "state");
    private static string PeakRecordId(ulong owner, ByteString operation) =>
        Hash(System.Text.Encoding.UTF8.GetBytes(FormattableString.Invariant($"{PeakRoadRules.Version}/{owner}/{Convert.ToHexString(operation.Span)}")))[..32];
    private static string PeakId(ulong value) => value.ToString(CultureInfo.InvariantCulture);
    private static byte[] PeakBytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value);
}
