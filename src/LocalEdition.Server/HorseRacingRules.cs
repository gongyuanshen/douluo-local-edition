using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace LocalEdition.Server;

internal sealed record HorseRacingWindow(uint Id, DateTimeOffset PrepareAt)
{
    internal DateTimeOffset StartAt => PrepareAt.AddMinutes(30);
    internal DateTimeOffset FinishAt => StartAt.AddMinutes(20);
    internal DateTimeOffset CloseAt => FinishAt.AddMinutes(10);

    internal string Phase(DateTimeOffset now) => now < PrepareAt || now >= CloseAt ? "closed" :
        now < StartAt ? "ready" : now < FinishAt ? "running" : "settled";
}

internal sealed record HorseRacingTrack(uint HorseId,int Distance,int FinishMilliseconds);
internal sealed record HorseRacingPayout(ulong Diamonds,ulong Tickets);

internal static class HorseRacingRules
{
    internal const string Version = "HR-local-race-v1";
    internal const uint MinimumBet = 10;
    internal const uint MaximumBet = 2500;
    internal const int FinishDistance = 10000;
    internal const int SprintDistance = (78 * FinishDistance + 92) / 93;
    private static readonly TimeSpan Zone = TimeSpan.FromHours(8);
    private static readonly uint[] Horses = [101,102,103,104];
    private static readonly uint[] DiamondBasisPoints = [12000,8000,4000,0];
    private static readonly uint[] TicketBasisPoints = [8000,10000,12000,14000];

    internal static HorseRacingWindow Window(DateOnly day,int hour)
    {
        if (hour is not (12 or 20)) throw new ArgumentOutOfRangeException(nameof(hour), "Race preparation opens at the two original hours.");
        var id = checked((uint)(day.Year * 1000000 + day.Month * 10000 + day.Day * 100 + hour));
        return new(id,new DateTimeOffset(day.ToDateTime(new TimeOnly(hour,0)),Zone));
    }

    internal static HorseRacingWindow ViewWindow(DateTimeOffset now)
    {
        var local = now.ToOffset(Zone);
        var day = DateOnly.FromDateTime(local.DateTime);
        var noon = Window(day,12);
        if (local < noon.CloseAt) return noon;
        var evening = Window(day,20);
        return local < evening.CloseAt ? evening : Window(day.AddDays(1),12);
    }

    internal static HorseRacingWindow ParseWindow(uint id)
    {
        if (id % 100 is not (12 or 20) || !DateOnly.TryParseExact((id / 100).ToString(CultureInfo.InvariantCulture),
            "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw new InvalidDataException($"Invalid horse racing window {id}.");
        return Window(day, (int)(id % 100));
    }

    internal static bool TryParseWindowId(string text, out uint windowId)
    {
        windowId = 0;
        if (string.IsNullOrEmpty(text) || text.Length != 10 ||
            !uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ||
            parsed.ToString(CultureInfo.InvariantCulture) != text ||
            parsed % 100 is not (12 or 20) ||
            !DateOnly.TryParseExact((parsed / 100).ToString(CultureInfo.InvariantCulture), "yyyyMMdd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            return false;
        windowId = parsed;
        return true;
    }

    internal static int PhaseOrdinal(string phase) => phase switch
    {
        "upcoming" => 0,
        "ready" => 1,
        "running" => 2,
        "settled" => 3,
        _ => 4
    };

    internal static void ValidateBet(uint amount)
    {
        if (amount is < MinimumBet or > MaximumBet || amount % 10 != 0)
            throw new ArgumentOutOfRangeException(nameof(amount), "Race stake must be 10 to 2500 diamonds in original 10-diamond steps.");
    }

    internal static HorseRacingPayout Payout(uint amount,int rank)
    {
        ValidateBet(amount);
        var (diamonds, tickets) = Rates(rank);
        return new((ulong)amount * diamonds / 10000, (ulong)amount * tickets / 10000);
    }

    internal static (uint Diamonds, uint Tickets) Rates(int rank) => rank is >= 1 and <= 4 ?
        (DiamondBasisPoints[rank - 1], TicketBasisPoints[rank - 1]) :
        throw new ArgumentOutOfRangeException(nameof(rank), "Four original horses require ranks 1 to 4.");

    internal static HorseRacingTrack[] Track(HorseRacingWindow window,DateTimeOffset now,ReadOnlySpan<byte> authority)
    {
        if (authority.Length != 32) throw new ArgumentException("Race requires its exact paired 32-byte signing authority.",nameof(authority));
        var input = Encoding.ASCII.GetBytes(Version + "/" + window.Id.ToString(CultureInfo.InvariantCulture));
        var seed = HMACSHA256.HashData(authority,input);
        var elapsed = Math.Max(0L,(now-window.StartAt).Ticks / TimeSpan.TicksPerMillisecond);
        return Horses.Select((horse,index) =>
        {
            var sample = BinaryPrimitives.ReadUInt16BigEndian(seed.AsSpan(index*2,2));
            var finish = 1080000 + sample*120000L/ushort.MaxValue;
            return new HorseRacingTrack(horse,checked((int)Math.Min(FinishDistance,elapsed*FinishDistance/finish)),checked((int)finish));
        }).ToArray();
    }

    internal static uint[] Ranking(HorseRacingWindow window,DateTimeOffset now,ReadOnlySpan<byte> authority)
    {
        if (now < window.FinishAt) throw new InvalidOperationException("Final race ranks may only be settled after the original racing phase.");
        return Track(window,now,authority).OrderBy(row=>row.FinishMilliseconds).ThenBy(row=>row.HorseId).Select(row=>row.HorseId).ToArray();
    }
}
