using System.Globalization;
using System.Reflection;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed record PeakRoadPeriod(string Id, long OpensAtMs, long ClosesAtMs);
public sealed record PeakRoadRankBand(uint First, uint Last, ResourceRewardSummary[] Grants);

public sealed class PeakRoadRules
{
    public const string Version = "PR-local-v1";
    public const string SourceSha256 = "19B2B023C0E80347E6D2613A0E080B23E29AE6DBC3FA2EDCACC89D1ED3DF37E1";
    public const uint StageId = 9000005;
    public const uint BattleType = 15;
    public const uint OpenLevel = 60;
    public const uint HourlyBounty = 500;
    public const uint WinFixed = 500;
    public const uint WinPrestige = 100;
    public const uint LossPrestige = 25;
    public const uint WinCultivation = 10;
    internal const uint NaturalAttackCap = 10;
    internal const long HourMs = 3_600_000;
    private readonly (uint Attack, uint Revenge)[] _limits;
    private readonly uint[] _attack;
    private readonly uint[] _revenge;
    public IReadOnlyList<PeakRoadRankBand> RankRewards { get; }
    public IReadOnlyDictionary<uint, ResourceRewardSummary[]> Achievements { get; }

    public PeakRoadRules()
    {
        using var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("PeakRoad.source.json")
            ?? throw new InvalidDataException("Missing exact embedded PeakRoad source rules.");
        using var stream = new MemoryStream();
        resource.CopyTo(stream);
        var bytes = stream.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != SourceSha256)
            throw new InvalidDataException("PeakRoad exact Banxia source data differs.");
        using var document = JsonDocument.Parse(bytes);
        var source = document.RootElement;
        var limits = source.GetProperty("paidAttemptLimitByVip").EnumerateArray().OrderBy(row => U(row, "vip")).ToArray();
        if (!source.GetProperty("passed").GetBoolean() ||
            !limits.Select(row => U(row, "vip")).SequenceEqual(Enumerable.Range(0, 21).Select(value => (uint)value)))
            throw new InvalidDataException("PeakRoad source VIP rows do not cover each original tier exactly.");
        _limits = limits.Select(row => (U(row, "attack"), U(row, "revenge"))).ToArray();
        var price = source.GetProperty("buyPrice");
        _attack = PriceRows(price.GetProperty("Attack"));
        _revenge = PriceRows(price.GetProperty("Revenge"));
        RankRewards = source.GetProperty("sourceRankRewards").EnumerateObject().Select(row => row.Value)
            .Select(row => new PeakRoadRankBand(U(row, "StartRank"), U(row, "EndRank"), Rewards(row)))
            .OrderBy(row => row.First).ToArray();
        Achievements = source.GetProperty("sourceAchievementRewards").EnumerateObject().Select(row => row.Value)
            .OrderBy(row => U(row, "defineid")).ToDictionary(row => U(row, "defineid"), Rewards);
        if (RankRewards.Count != 9 || !RankRewards.SelectMany(row => Enumerable.Range(checked((int)row.First), checked((int)(row.Last - row.First + 1))))
                .SequenceEqual(Enumerable.Range(1, 200)) || Achievements.Count != 15 || Achievements.Keys.First() != 7500 || Achievements.Keys.Last() != 84000)
            throw new InvalidDataException("PeakRoad source rank or achievement intervals are incomplete.");
    }

    public static PeakRoadPeriod? Active(DateTimeOffset now)
    {
        var local = now.ToOffset(TimeSpan.FromHours(8));
        if (local.DayOfWeek is not (DayOfWeek.Tuesday or DayOfWeek.Thursday) || local.Hour is < 12 or >= 20) return null;
        var opens = new DateTimeOffset(local.Year, local.Month, local.Day, 12, 0, 0, local.Offset);
        return new(local.ToString("yyyyMMdd", CultureInfo.InvariantCulture), opens.ToUnixTimeMilliseconds(), opens.AddHours(8).ToUnixTimeMilliseconds());
    }

    public static uint FixedAccrual(PeakRoadPeriod period, DateTimeOffset now)
    {
        var completed = (Math.Min(now.ToUnixTimeMilliseconds(), period.ClosesAtMs) - period.OpensAtMs) / HourMs;
        if (now.ToUnixTimeMilliseconds() < period.OpensAtMs) throw new InvalidDataException("PeakRoad accrual precedes the actual period.");
        return checked((uint)completed * HourlyBounty);
    }

    public static uint InitialBounty(uint? ordinaryRank) => ordinaryRank switch
    {
        > 0 and <= 10 => 2000,
        <= 100 and > 10 => 1500,
        <= 1000 and > 100 => 1000,
        _ => 500
    };

    public static uint Risk(uint mobile) => checked((uint)((ulong)mobile * 15 / 100));
    public uint PurchaseLimit(uint vip, bool revenge)
    {
        var limit = _limits[checked((int)vip)];
        return revenge ? limit.Revenge : limit.Attack;
    }

    public ulong Price(uint alreadyBought, uint count, bool revenge)
    {
        var ladder = revenge ? _revenge : _attack;
        var limit = checked(alreadyBought + count);
        ulong price = 0;
        for (var index = alreadyBought; index < limit; index++)
            price = checked(price + ladder[Math.Min(index, checked((uint)ladder.Length - 1))]);
        return price;
    }

    private static ResourceRewardSummary[] Rewards(JsonElement row)
    {
        var grants = row.GetProperty("Reward").EnumerateObject().OrderBy(entry => uint.Parse(entry.Name, CultureInfo.InvariantCulture))
            .Select(entry => new ResourceRewardSummary { RewardType = U(entry.Value, "RewardType"), DefinitionId = U(entry.Value, "DefineID"),
                Quantity = entry.Value.GetProperty("Count").GetUInt64() }).ToArray();
        if (grants.Length != 2 || grants.Any(reward => reward.Quantity == 0))
            throw new InvalidDataException("PeakRoad source reward must have exactly two positive typed awards.");
        return grants;
    }

    private static uint[] PriceRows(JsonElement row)
    {
        var values = row.EnumerateObject().OrderBy(entry => uint.Parse(entry.Name, CultureInfo.InvariantCulture)).ToArray();
        if (!values.Select(entry => uint.Parse(entry.Name, CultureInfo.InvariantCulture)).SequenceEqual(Enumerable.Range(1, 18).Select(value => (uint)value)))
            throw new InvalidDataException("PeakRoad source ladder must have the exact 18 price steps.");
        return values.Select(entry => entry.Value.GetUInt32()).ToArray();
    }

    private static uint U(JsonElement row, string name) => row.GetProperty(name).GetUInt32();
}

public sealed record PeakRoadTimes(uint Attacks, uint Revenges, uint AttackBought, uint RevengeBought, long NextAttackMs)
{
    public static PeakRoadTimes Open() => new(PeakRoadRules.NaturalAttackCap, 1, 0, 0, 0);

    public PeakRoadTimes Recover(DateTimeOffset now)
    {
        var at = now.ToUnixTimeMilliseconds();
        if (NextAttackMs == 0 || at < NextAttackMs) return this;
        var elapsed = checked((ulong)((at - NextAttackMs) / PeakRoadRules.HourMs + 1));
        var granted = checked((uint)Math.Min(elapsed, PeakRoadRules.NaturalAttackCap - Attacks));
        var attacks = Attacks + granted;
        return this with { Attacks = attacks,
            NextAttackMs = attacks == PeakRoadRules.NaturalAttackCap ? 0 : checked(NextAttackMs + granted * PeakRoadRules.HourMs) };
    }

    public PeakRoadTimes Spend(DateTimeOffset now, bool revenge)
    {
        var state = Recover(now);
        if (revenge)
        {
            if (state.Revenges == 0) throw new CommandRejectedException(ResultCode.ShopPurchaseLimit, "巅峰之路复仇次数已用完。");
            return state with { Revenges = state.Revenges - 1 };
        }
        if (state.Attacks == 0) throw new CommandRejectedException(ResultCode.ShopPurchaseLimit, "巅峰之路挑战次数已用完。");
        var attacks = state.Attacks - 1;
        return state with { Attacks = attacks, NextAttackMs = attacks < PeakRoadRules.NaturalAttackCap && state.NextAttackMs == 0 ?
            checked(now.ToUnixTimeMilliseconds() + PeakRoadRules.HourMs) : state.NextAttackMs };
    }

    public PeakRoadTimes Buy(uint count, bool revenge)
    {
        if (revenge) return this with { Revenges = checked(Revenges + count), RevengeBought = checked(RevengeBought + count) };
        var attacks = checked(Attacks + count);
        return this with { Attacks = attacks, AttackBought = checked(AttackBought + count),
            NextAttackMs = attacks >= PeakRoadRules.NaturalAttackCap ? 0 : NextAttackMs };
    }
}
