using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalEdition.PlayerActions;

namespace LocalEdition.Server;

public sealed record TianMaHorseDefinition(
    [property: JsonPropertyName("id")] uint Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("effect")] string Effect);

public sealed record TianMaRacingWindow(uint Id, DateTimeOffset PrepareAt)
{
    public DateTimeOffset StartAt => PrepareAt.AddMinutes(30);
    public DateTimeOffset FinishAt => StartAt.AddMinutes(20);
    public DateTimeOffset CloseAt => FinishAt.AddMinutes(10);

    public string Phase(DateTimeOffset now) => now < PrepareAt || now >= CloseAt ? "closed" :
        now < StartAt ? "ready" : now < FinishAt ? "running" : "settled";
}

public sealed record TianMaRacingPayout(ulong Vouchers, ulong Diamonds);

public sealed class TianMaRacingCatalog
{
    public const string RuleVersion = "tianma-racing-v1";
    public const string ExpectedSourceSha256 = "1F121E6D55F19BF93A8B6718995778D58A551720A3D9EB283FB28FB8527CDAA4";

    private static readonly Lazy<TianMaRacingCatalog> Instance = new(() => new());
    public static TianMaRacingCatalog Shared => Instance.Value;

    public string SourceSha256 { get; }
    public IReadOnlyList<TianMaHorseDefinition> Horses { get; }
    public string HelpText { get; }

    private TianMaRacingCatalog()
    {
        using var stream = typeof(TianMaRacingCatalog).Assembly.GetManifestResourceStream("TianMaRacing.source.json")
            ?? throw new InvalidDataException("Missing embedded TianMaRacing.source.json rules.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        SourceSha256 = FormationReceiptPolicy.Hash(bytes);
        if (SourceSha256 != ExpectedSourceSha256)
            throw new InvalidDataException($"TianMaRacing.source.json SHA-256 mismatch: {SourceSha256}.");

        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        if (root.GetProperty("ruleVersion").GetString() != RuleVersion)
            throw new InvalidDataException("TianMaRacing ruleVersion mismatch.");

        var schedule = root.GetProperty("schedule");
        if (schedule.GetProperty("utcOffsetHours").GetInt32() != 8 ||
            schedule.GetProperty("dailyHour").GetInt32() != TianMaRacingWire.DailyHourUtc8 ||
            schedule.GetProperty("readySeconds").GetInt32() != 1800 ||
            schedule.GetProperty("runningSeconds").GetInt32() != 1200 ||
            schedule.GetProperty("rewardSeconds").GetInt32() != 600)
            throw new InvalidDataException("TianMaRacing schedule contract changed.");

        var betting = root.GetProperty("betting");
        var forbidden = betting.GetProperty("forbiddenItemIds").EnumerateArray().Select(x => x.GetUInt32()).ToArray();
        if (betting.GetProperty("currency").GetString() != "voucher-wallet" ||
            !forbidden.Contains(TianMaRacingWire.ForbiddenBanxiaVoucherItemId) ||
            betting.GetProperty("minimumBet").GetUInt32() != TianMaRacingWire.MinimumBet ||
            betting.GetProperty("maximumBet").GetUInt32() != TianMaRacingWire.MaximumBet ||
            betting.GetProperty("step").GetUInt32() != TianMaRacingWire.BetStep ||
            betting.GetProperty("maxBetsPerRound").GetUInt32() != 1u ||
            betting.GetProperty("countsTowardVipExperience").GetBoolean() ||
            betting.GetProperty("countsTowardVoucherRebate").GetBoolean() ||
            betting.GetProperty("countsTowardSevenDayRebate").GetBoolean() ||
            betting.GetProperty("producesTickets").GetBoolean() ||
            betting.GetProperty("hasShop").GetBoolean() ||
            betting.GetProperty("settlementPayoutMode").GetString() != "direct-idempotent-permanent")
            throw new InvalidDataException("TianMaRacing anti-arbitrage or voucher isolation contract changed.");

        var payouts = root.GetProperty("payouts").EnumerateArray().ToArray();
        if (payouts.Length != 4)
            throw new InvalidDataException("TianMaRacing requires exactly 4 rank payout tiers.");
        for (var i = 0; i < 4; i++)
        {
            var row = payouts[i];
            if (row.GetProperty("rank").GetInt32() != i + 1 ||
                row.GetProperty("voucherBasisPoints").GetUInt32() != TianMaRacingWire.VoucherReturnBasisPoints[i] ||
                row.GetProperty("diamondMultiplier").GetUInt32() != TianMaRacingWire.DiamondReturnMultipliers[i])
                throw new InvalidDataException($"TianMaRacing payout tier {i + 1} violates approved negative-EV guardrail.");
        }

        var horses = root.GetProperty("horses").EnumerateArray()
            .Select(row => new TianMaHorseDefinition(
                row.GetProperty("id").GetUInt32(),
                row.GetProperty("name").GetString()!,
                row.GetProperty("effect").GetString()!))
            .OrderBy(h => h.Id)
            .ToArray();
        if (!horses.Select(h => h.Id).SequenceEqual(new uint[] { 101, 102, 103, 104 }) ||
            horses.Any(h => string.IsNullOrWhiteSpace(h.Name) || string.IsNullOrWhiteSpace(h.Effect)))
            throw new InvalidDataException("TianMaRacing horses contract changed.");

        var help = root.GetProperty("helpText").GetString();
        if (string.IsNullOrWhiteSpace(help) || !help.Contains("不计入VIP经验", StringComparison.Ordinal))
            throw new InvalidDataException("TianMaRacing helpText missing required rules.");

        Horses = Array.AsReadOnly(horses);
        HelpText = help;
    }
}

public static class TianMaRacingRules
{
    public const string StateVersion = TianMaRacingCatalog.RuleVersion;
    public const string BetVersion = "TM-bet-v1";
    public const string ItemsVersion = "TM-items-v1";
    public const string ChatVersion = "TM-chat-v1";
    public const string SettleEventVersion = "TM-settle-v1";
    public const string SettleEventNamespace = "tianma.settle";
    public const uint MinimumBet = TianMaRacingWire.MinimumBet;
    public const uint MaximumBet = TianMaRacingWire.MaximumBet;
    public const uint BetStep = TianMaRacingWire.BetStep;
    public const int DailyHour = TianMaRacingWire.DailyHourUtc8;
    public const int FinishDistance = HorseRacingRules.FinishDistance;
    public const int SprintDistance = HorseRacingRules.SprintDistance;

    private static readonly TimeSpan Zone = TimeSpan.FromHours(8);
    private static readonly uint[] Horses = [101, 102, 103, 104];

    public static TianMaRacingWindow Window(DateOnly day)
    {
        var id = checked((uint)(day.Year * 1000000 + day.Month * 10000 + day.Day * 100 + DailyHour));
        return new(id, new DateTimeOffset(day.ToDateTime(new TimeOnly(DailyHour, 0)), Zone));
    }

    public static TianMaRacingWindow ViewWindow(DateTimeOffset now)
    {
        var local = now.ToOffset(Zone);
        var day = DateOnly.FromDateTime(local.DateTime);
        var today = Window(day);
        return local < today.CloseAt ? today : Window(day.AddDays(1));
    }

    public static TianMaRacingWindow ParseWindow(uint id)
    {
        if (id % 100 != DailyHour || !DateOnly.TryParseExact((id / 100).ToString(CultureInfo.InvariantCulture),
            "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new InvalidDataException($"Invalid TianMa racing window {id}.");
        return Window(day);
    }

    public static bool TryParseWindowId(string? text, out uint windowId)
    {
        windowId = 0;
        if (string.IsNullOrEmpty(text) || text.Length != 10 ||
            !uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ||
            parsed.ToString(CultureInfo.InvariantCulture) != text ||
            parsed % 100 != DailyHour ||
            !DateOnly.TryParseExact((parsed / 100).ToString(CultureInfo.InvariantCulture), "yyyyMMdd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            return false;
        windowId = parsed;
        return true;
    }

    internal static int PhaseOrdinal(string phase) => HorseRacingRules.PhaseOrdinal(phase);

    internal static void ValidateBetAmount(uint amount)
    {
        if (amount is < MinimumBet or > MaximumBet || amount % BetStep != 0)
            throw new ArgumentOutOfRangeException(nameof(amount), "天马赛场助威金额须为 10 至 50 代金券且为 10 的整数倍。");
    }

    internal static TianMaRacingPayout Payout(uint amount, int rank)
    {
        ValidateBetAmount(amount);
        return new(
            TianMaRacingWire.ComputeVoucherReturn(amount, rank),
            TianMaRacingWire.ComputeDiamondReturn(amount, rank));
    }

    internal static HorseRacingTrack[] Track(TianMaRacingWindow window, DateTimeOffset now, ReadOnlySpan<byte> authority)
    {
        if (authority.Length != 32)
            throw new ArgumentException("TianMa race requires its exact paired 32-byte signing authority.", nameof(authority));
        var input = Encoding.ASCII.GetBytes(StateVersion + "/" + window.Id.ToString(CultureInfo.InvariantCulture));
        var seed = HMACSHA256.HashData(authority, input);
        var elapsed = Math.Max(0L, (now - window.StartAt).Ticks / TimeSpan.TicksPerMillisecond);
        return Horses.Select((horse, index) =>
        {
            var sample = BinaryPrimitives.ReadUInt16BigEndian(seed.AsSpan(index * 2, 2));
            var finish = 1080000 + sample * 120000L / ushort.MaxValue;
            return new HorseRacingTrack(horse, checked((int)Math.Min(FinishDistance, elapsed * FinishDistance / finish)), checked((int)finish));
        }).ToArray();
    }
}
