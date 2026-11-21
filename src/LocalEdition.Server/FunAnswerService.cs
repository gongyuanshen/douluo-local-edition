using System.Globalization;
using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class FunAnswerService(LocalStore store, TimeProvider clock, string catalogRoot)
{
    public const string Feature = "fun-answer";
    public const uint DefinitionId = 5300;
    public const ulong ActivityId = 8000000000005300;
    private const ushort Command = 259;
    private const string AnswerAction = "answer";
    private readonly Lazy<AcquisitionRewards> _rewards = new(() => new AcquisitionRewards(catalogRoot));

    public GetFeatureViewResponse Get(ulong accountId, GetFeatureViewRequest request)
    {
        if (request.Feature != Feature || request.View is not ("state" or "ranking"))
            throw Reject(ResultCode.BadPayload, "趣味答题只支持 state 或 ranking。");
        SettleNow();
        return store.ReadActivityProjection(data =>
        {
            _ = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, accountId));
            var now = clock.GetUtcNow();
            return new GetFeatureViewResponse { ProjectionJson = Bytes(Project(data, accountId, request.View, now)) };
        });
    }

    public ExecuteFeatureActionResponse Execute(ulong accountId, ExecuteFeatureActionRequest request)
    {
        var quote = ReadQuote(request);
        var raw = request.ToByteArray();
        var hash = FormationReceiptPolicy.Hash(raw);
        var key = Key(accountId, request.OperationId);
        return store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var operation)) return null;
            if (!IsReceipt(operation) || operation.RequestSha256 != hash)
                throw Reject(ResultCode.RequestConflict, "趣味答题操作号已绑定另一请求。");
            var account = WorldService.RequireAccount(data, accountId);
            var response = ExecuteFeatureActionResponse.Parser.ParseFrom(operation.Response);
            if (response.Grant is not null) _rewards.Value.Reconcile(response.Grant, WorldService.ReadSavedWorld(account));
            response.ResultJson = AnswerResult(operation.FunAnswerReceipt!, true);
            return response;
        }, data =>
        {
            var now = clock.GetUtcNow();
            var at = now.ToUnixTimeMilliseconds();
            var state = data.FunAnswer ?? throw Reject(ResultCode.ActivityUnavailable, "趣味答题尚未开放。");
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            var previous = Answers(data, state).ToArray();
            RequireClock(state, previous, at);
            var round = FunAnswerRules.At(now);
            if (round.StartsAtMs < state.ActivatedAtMs || round.Phase(at, out var slot) != "question")
                throw Reject(ResultCode.ActivityUnavailable, "当前不在该题答题时间。");
            var authority = FunAnswerMigration.Authority(data);
            var question = FunAnswerRules.Order(round, authority)[slot!.Value.Number - 1];
            if (quote.RoundId != round.Id || quote.Slot != slot.Value.Number || quote.QuestionId != question)
                throw Reject(ResultCode.RequestConflict, "题目已更换，请刷新。");
            var own = previous.Where(row => row.AccountId == accountId && row.Fact.RoundId == round.Id).ToArray();
            if (own.Any(row => row.Fact.Slot == quote.Slot))
                throw Reject(ResultCode.RequestConflict, "该题已经提交。");
            var answer = FunAnswerRules.Questions[question];
            var correct = quote.Choice == answer.Correct;
            var points = FunAnswerRules.Score(slot.Value, at, correct);
            var award = correct ? FunAnswerRules.AwardIndex(authority, round.Id, quote.Slot, accountId) : (uint?)null;
            var beforeWorld = world.ToByteArray();
            var beforePartners = account.PartnerState?.ToArray() ?? throw new InvalidDataException("Quiz role lacks its persisted partner state.");
            var role = world.Profile.Baseline.Role;
            var grant = award is { } index ? Grant(account, world, now, index) : null;
            if (grant is not null) account.World = world.ToByteArray();
            var fact = new FunAnswerReceipt(round.Id, quote.Slot, question, quote.Choice, at, role.Name, role.AvatarId,
                role.Level, points, checked(own.Aggregate(0u, (sum, row) => sum + row.Fact.Points) + points), award, raw, beforeWorld, beforePartners,
                FormationReceiptPolicy.Hash(world.ToByteArray()));
            var reply = new ExecuteFeatureActionResponse { ResultJson = AnswerResult(fact, false), Grant = grant };
            var committed = new OperationRecord { ReceiptFormat = FunAnswerRules.Version, CommittedAtMs = at, RequestSha256 = hash,
                Response = reply.ToByteArray(), FunAnswerReceipt = fact, ResourceRuleVersion = BanxiaResourceCatalog.Version,
                ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256 };
            data.Operations.Add(key, committed);
            FormationReceiptPolicy.AddCurrent(data, key, committed);
            return reply;
        });
    }

    private ResourceGrantCommit Grant(AccountRecord account, EnterWorldResponse world, DateTimeOffset now, uint index)
    {
        var row = FunAnswerRules.Awards[index];
        _rewards.Value.Validate([row]);
        ResourceRecovery.Settle(world, now);
        return _rewards.Value.Grant(account, world, now, [row]);
    }

    internal static void RefreshHome(SaveData data, EnterWorldResponse world, DateTimeOffset now)
    {
        if (data.FunAnswer is not { } state) return;
        var entries = world.Home.Baseline.Activities;
        var old = entries.SingleOrDefault(row => row.DefinitionId == DefinitionId);
        if (old is not null && old.ActivityId != ActivityId) throw new InvalidDataException("Quiz Home activity identity collides.");
        var round = FunAnswerRules.At(now);
        var at = now.ToUnixTimeMilliseconds();
        var active = round.StartsAtMs >= state.ActivatedAtMs && at >= round.StartsAtMs && at < round.EndsAtMs;
        if (!active)
        {
            if (old is not null) entries.Remove(old);
            return;
        }
        if (old is null)
        {
            old = new ActivityEntry { DefinitionId = DefinitionId, ActivityId = ActivityId };
            entries.Add(old);
        }
        old.WindowId = round.Id;
    }

    public static void ValidateWire(ExecuteFeatureActionRequest request, ReadOnlySpan<byte> raw)
    {
        var canonical = new ExecuteFeatureActionRequest { Feature = request.Feature, Action = request.Action,
            OperationId = request.OperationId, PayloadJson = request.PayloadJson };
        if (!raw.SequenceEqual(canonical.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "趣味答题动作必须使用唯一标准编码。");
        _ = ReadQuote(request);
    }

    private static AnswerQuote ReadQuote(ExecuteFeatureActionRequest request)
    {
        if (request.Feature != Feature || request.Action != AnswerAction || request.OperationId.Length != 16)
            throw Reject(ResultCode.BadPayload, "趣味答题动作缺少原操作号或答题动作。");
        try
        {
            using var document = JsonDocument.Parse(request.PayloadJson.Memory);
            var fields = document.RootElement.EnumerateObject().ToDictionary(row => row.Name, row => row.Value.GetUInt32(), StringComparer.Ordinal);
            if (fields.Count == 4 && fields.TryGetValue("round_id", out var round) && round != 0 &&
                fields.TryGetValue("slot", out var slot) && slot is >= 1 and <= FunAnswerRound.QuestionCount &&
                fields.TryGetValue("question_id", out var id) && id is >= 1 and <= 169 &&
                fields.TryGetValue("choice", out var choice) && choice is >= 1 and <= 4)
                return new(round, slot, id, choice);
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException or FormatException)
        {
            throw Reject(ResultCode.BadPayload, "趣味答题参数必须是四个唯一整数。");
        }
        throw Reject(ResultCode.BadPayload, "趣味答题参数超出有效范围。");
    }

    private static object Project(SaveData data, ulong owner, string view, DateTimeOffset now)
    {
        var at = now.ToUnixTimeMilliseconds();
        var round = FunAnswerRules.At(now);
        if (data.FunAnswer is not { } state)
            return Projection(view, "unavailable", at, null, 0, 0, null, null, [], [], false);
        var answers = Answers(data, state).ToArray();
        RequireClock(state, answers, at);
        var phase = round.StartsAtMs >= state.ActivatedAtMs ? round.Phase(at, out _) : "closed";
        if (view == "ranking" && phase == "closed" && state.Settlements.LastOrDefault() is { } latest)
            round = FunAnswerRules.Round(latest.RoundId);
        var prefix = answers.Where(row => row.Fact.RoundId == round.Id).ToArray();
        var ranks = state.Settlements.SingleOrDefault(row => row.RoundId == round.Id)?.Placements ?? Rank(prefix);
        FunAnswerReceipt? own = null;
        object? question = null;
        var transition = phase switch
        {
            "ready" => round.Slot(1).OpensAtMs,
            "settling" => round.EndsAtMs,
            "rest" => round.Slot(checked((uint)((at - round.Slot(1).OpensAtMs) / 21_000) + 2)).OpensAtMs,
            _ => 0L
        };
        var currentSlot = phase switch
        {
            "question" or "rest" => checked((uint)((at - round.Slot(1).OpensAtMs) / 21_000) + 1),
            "settling" => (uint)FunAnswerRound.QuestionCount,
            _ => 0u
        };
        if (phase == "question")
        {
            _ = round.Phase(at, out var open);
            var slot = open!.Value;
            transition = slot.ClosesAtMs;
            own = prefix.SingleOrDefault(row => row.AccountId == owner && row.Fact.Slot == slot.Number)?.Fact;
            if (view == "state")
            {
                var id = FunAnswerRules.Order(round, FunAnswerMigration.Authority(data))[slot.Number - 1];
                var source = FunAnswerRules.Questions[id];
                question = new { slot = slot.Number, id, title = source.Title, choices = source.Choices,
                    opens_at_ms = slot.OpensAtMs, closes_at_ms = slot.ClosesAtMs };
            }
        }
        return Projection(view, phase, at, round, transition, currentSlot, question, own, ranks, Messages(data, owner, prefix), true, owner);
    }

    private static object Projection(string view, string phase, long at, FunAnswerRound? round, long transition, uint currentSlot,
        object? question, FunAnswerReceipt? answer, FunAnswerPlacement[] ranks, object[] messages, bool active, ulong owner = 0)
    {
        var ownRank = ranks.SingleOrDefault(row => row.AccountId == owner);
        return new { mode = Feature, view, phase, server_time_ms = at, phase_ends_at_ms = transition,
            round_id = round?.Id ?? 0, activity_end_at_ms = round?.EndsAtMs ?? 0, question_count = active ? FunAnswerRound.QuestionCount : 0, current_slot = currentSlot,
            score = ownRank?.Score ?? 0, my_rank = ownRank?.Rank ?? 0, answered = answer is not null,
            selected_choice = answer?.Choice ?? 0, correct = answer is null ? (bool?)null : answer.AwardIndex.HasValue, question, messages,
            rankings = view == "ranking" ? ranks.Take(300).Select(row => new { rank = row.Rank,
                player_id = row.AccountId.ToString(CultureInfo.InvariantCulture), name = row.Name, avatar_id = row.AvatarId, level = row.Level, score = row.Score }) : [],
            rank_rewards = view == "ranking" && active ? FunAnswerRules.Bands.Select(row => new { start_rank = row.First, end_rank = row.Last,
                rewards = row.Rewards.Select(grant => new { reward_type = grant.RewardType, definition_id = grant.DefinitionId, quantity = grant.Quantity }) }) : [] };
    }

    private static object[] Messages(SaveData data, ulong viewer, IEnumerable<AnswerSource> answers) =>
        answers.Where(row => !data.FriendEnergy!.Blocks.Any(block => block.AccountId == viewer && block.TargetId == row.AccountId))
            .TakeLast(11).Select(row => new
            {
                message_id = row.Key, player_id = row.AccountId.ToString(CultureInfo.InvariantCulture),
                player_name = row.Fact.Name, avatar_id = row.Fact.AvatarId,
                content = FunAnswerRules.Questions[row.Fact.QuestionId].Choices[row.Fact.Choice - 1],
                created_at = row.Fact.AtMs / 1000, channel = 12
            }).ToArray<object>();

    private static ByteString AnswerResult(FunAnswerReceipt fact, bool replayed) => Bytes(new { mode = Feature, action = AnswerAction,
        round_id = fact.RoundId, slot = fact.Slot, question_id = fact.QuestionId, choice = fact.Choice, correct = fact.AwardIndex.HasValue, score = fact.Score, replayed });
    private static ByteString Bytes<T>(T value) => ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(value));
    private static string Key(ulong accountId, ByteString operationId) => FormattableString.Invariant($"{accountId}/{Command}/{Convert.ToHexString(operationId.Span)}");
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
    private sealed record AnswerQuote(uint RoundId, uint Slot, uint QuestionId, uint Choice);
}
