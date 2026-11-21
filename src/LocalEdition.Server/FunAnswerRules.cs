using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

internal sealed record FunAnswerQuestion(uint Id, string Title, string[] Choices, uint Correct);
internal sealed record FunAnswerBand(uint First, uint Last, ResourceRewardSummary[] Rewards);
internal readonly record struct FunAnswerSlot(uint Number, long OpensAtMs, long ClosesAtMs);
internal readonly record struct FunAnswerRound(uint Id, long StartsAtMs)
{
    internal const int QuestionCount = 20;
    internal long EndsAtMs => StartsAtMs + 600_000;
    internal FunAnswerSlot Slot(uint slot)
    {
        var opens = StartsAtMs + 10_000 + (slot - 1) * 21_000;
        return new(slot, opens, opens + 15_000);
    }

    internal string Phase(long at, out FunAnswerSlot? slot)
    {
        slot = null;
        if (at < StartsAtMs || at >= EndsAtMs) return "closed";
        if (at < Slot(1).OpensAtMs) return "ready";
        if (at >= Slot(QuestionCount).ClosesAtMs) return "settling";
        var current = Slot(checked((uint)((at - Slot(1).OpensAtMs) / 21_000) + 1));
        if (at >= current.ClosesAtMs) return "rest";
        slot = current;
        return "question";
    }
}

internal static class FunAnswerRules
{
    internal const string Version = "QA-local-quiz-v1";
    internal const string SourceSha256 = "52AA9181F71458F2B0C2DD270247F169E8DD1BED7373D1B21C21490110C6792A";
    private static readonly TimeSpan BusinessOffset = TimeSpan.FromHours(8);
    private static readonly Lazy<(Dictionary<uint, FunAnswerQuestion> Questions, ResourceRewardSummary[] Awards, FunAnswerBand[] Bands)> Source = new(Load);
    internal static IReadOnlyDictionary<uint, FunAnswerQuestion> Questions => Source.Value.Questions;
    internal static ResourceRewardSummary[] Awards => Source.Value.Awards;
    internal static FunAnswerBand[] Bands => Source.Value.Bands;

    internal static FunAnswerRound At(DateTimeOffset time) => Round(DateOnly.FromDateTime(time.ToOffset(BusinessOffset).DateTime));

    internal static FunAnswerRound Round(uint id)
    {
        if (!DateOnly.TryParseExact(id.ToString(CultureInfo.InvariantCulture), "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date))
            throw new InvalidDataException($"Quiz round {id} has no business date.");
        return Round(date);
    }

    private static FunAnswerRound Round(DateOnly date) => new(checked((uint)(date.Year * 10000 + date.Month * 100 + date.Day)),
        new DateTimeOffset(date.ToDateTime(new TimeOnly(20, 0)), BusinessOffset).ToUnixTimeMilliseconds());

    internal static uint[] Order(FunAnswerRound round, byte[] authority) => Questions.Keys.OrderBy(id =>
        Convert.ToHexString(Hmac(authority, FormattableString.Invariant($"{Version}/{round.Id}/question/{id}"))), StringComparer.Ordinal)
        .Take(FunAnswerRound.QuestionCount).ToArray();

    internal static uint Score(FunAnswerSlot slot, long at, bool correct) =>
        correct ? checked((uint)(16 - (at - slot.OpensAtMs) / 1000)) : 1;

    internal static uint AwardIndex(byte[] authority, uint round, uint slot, ulong owner)
    {
        const uint bound = 11;
        for (var nonce = 0; ; nonce++)
        {
            var hash = Hmac(authority, FormattableString.Invariant($"{Version}/{round}/{slot}/{owner}/award/{nonce}"));
            var value = BinaryPrimitives.ReadUInt32BigEndian(hash);
            if (value >= unchecked(0u - bound) % bound) return value % bound;
        }
    }

    private static byte[] Hmac(byte[] authority, string key) => HMACSHA256.HashData(authority, Encoding.ASCII.GetBytes(key));

    private static (Dictionary<uint, FunAnswerQuestion>, ResourceRewardSummary[], FunAnswerBand[]) Load()
    {
        using var input = typeof(FunAnswerRules).Assembly.GetManifestResourceStream("FunAnswer.source.json")
            ?? throw new InvalidDataException("Exact quiz source resource is absent.");
        using var buffer = new MemoryStream();
        input.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != SourceSha256) throw new InvalidDataException("Exact quiz source bytes changed.");
        using var document = JsonDocument.Parse(bytes);
        var source = document.RootElement;
        var questions = source.GetProperty("questions").EnumerateObject().Select(row =>
        {
            var value = row.Value;
            return new FunAnswerQuestion(value.GetProperty("defineid").GetUInt32(), value.GetProperty("title").GetString()!,
                new[] { "A", "B", "C", "D" }.Select(key => value.GetProperty("dati_" + key).GetString()!).ToArray(),
                value.GetProperty("right").GetUInt32());
        }).ToDictionary(row => row.Id);
        var awards = source.GetProperty("questionRewards").EnumerateObject().Select(row => row.Value.GetProperty("Reward").EnumerateObject().Single().Value)
            .Select(row => Reward(row, "RewardType", "DefineID", "Count")).ToArray();
        var bands = source.GetProperty("rankRewards").EnumerateObject().Select(row => row.Value).Select(row => new FunAnswerBand(
            row.GetProperty("StartRank").GetUInt32(), row.GetProperty("EndRank").GetUInt32(),
            row.GetProperty("Reward1").EnumerateObject().Select(reward => Reward(reward.Value, "enctype", "id", "num")).ToArray())).ToArray();
        if (!questions.Keys.SequenceEqual(Enumerable.Range(1, 169).Select(id => (uint)id)) || awards.Length != 11 ||
            bands.Length != 7 || questions.Values.Any(row => row.Correct is < 1 or > 4 || string.IsNullOrWhiteSpace(row.Title) ||
                row.Choices.Any(string.IsNullOrWhiteSpace) || row.Choices.Distinct(StringComparer.Ordinal).Count() != 4))
            throw new InvalidDataException("Quiz source dimensions, question IDs or options differ.");
        return (questions, awards, bands);
    }

    private static ResourceRewardSummary Reward(JsonElement row, string type, string id, string count)
    {
        var kind = row.GetProperty(type).GetUInt32();
        return new() { RewardType = kind == 51 ? 95u : kind, DefinitionId = row.GetProperty(id).GetUInt32(),
            Quantity = row.GetProperty(count).GetUInt64() };
    }
}
