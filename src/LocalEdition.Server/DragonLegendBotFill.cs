using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Formation.V1;

namespace LocalEdition.Server;

// F29 robot seat: a source arena NPC seat scaled to an explicit reference power. It never names or copies a real role.
public sealed record DragonLegendBotSeat(uint Identity, ulong ReferencePower, string Name, uint Level,
    uint ModelId, uint AvatarId, uint Quality, ulong CombatPower);

public sealed record DragonLegendBotFillActivation(
    string Version,
    string ContractSha256,
    string BeforeSaveSha256,
    ulong BeforeDragonSequence,
    string BeforeDragonSha256,
    long AtMs,
    string Signature);

public sealed record CrossDragonLegendBotFillActivation(
    string Version,
    string ContractSha256,
    string BeforeSaveSha256,
    ulong BeforeSequence,
    long AtMs);

public static class DragonLegendBotFill
{
    public const string Version = "DL-bot-fill-local-v1";
    public const string ContractSha256 = "422DFC39EDA89B676D8F739075A85459B306B865F88FE62FAFC9409CD1D40E6F";
    public const long PartialTeamWaitMs = 15_000;
    public const long FullTeamWaitMs = 60_000;
    public const string ZoneName = "机器人";
    public const int OwnSide = 0;
    public const int BotSide = 1;
    private const int TeamSize = 5;
    private const ulong BotFlag = 1UL << 63;
    private const uint SourceSeats = 5000;

    private static readonly ConcurrentDictionary<string, Lazy<ArenaCatalog>> Arenas = new(StringComparer.Ordinal);

    public static bool IsBot(ulong id) => (id & BotFlag) != 0;

    public static ulong BotId(int side, int seatIndex)
    {
        if (side is not (OwnSide or BotSide) || seatIndex is < 0 or >= TeamSize)
            throw new ArgumentOutOfRangeException(nameof(seatIndex), "Dragon Legend robot seat is outside the two five-seat sides.");
        return BotFlag | ((ulong)side << 8) | (uint)seatIndex;
    }

    public static ArenaCatalog Arena(string catalogRoot) =>
        Arenas.GetOrAdd(Path.GetFullPath(catalogRoot), root => new Lazy<ArenaCatalog>(() => new ArenaCatalog(root))).Value;

    public static ulong RealPower(DragonLegendBattleRole role) =>
        WorldService.ReadSavedWorld(role.RealBefore()).Formation.Baseline.CombatPower;

    public static long WaitMs(DragonLegendTeamRecord team) => team.Members.Count == TeamSize ? FullTeamWaitMs : PartialTeamWaitMs;

    // Partial teams: one to four real roles, every non-leader ready.
    public static bool PartialReady(DragonLegendTeamRecord team) =>
        team.Members.Count is >= 1 and < TeamSize && team.Members.All(pair => pair.Key == team.Leader || pair.Value.Ready);

    public static bool IsFullReady(DragonLegendTeamRecord team) =>
        team.Members.Count == TeamSize && team.Members.All(pair => pair.Key == team.Leader || pair.Value.Ready);

    public static bool QueueReady(DragonLegendTeamRecord team, bool active) => IsFullReady(team) || active && PartialReady(team);

    public static bool Due(DragonLegendTeamRecord team, long at) =>
        team.Queue is { } queue && at < queue.ExpiresAtMs && at >= checked(queue.EnqueuedAtMs + WaitMs(team));

    public static uint Identity(ulong sequence, int side, int seatIndex)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{Version}/{sequence}/{side}/{seatIndex}")));
        return checked((uint)(BinaryPrimitives.ReadUInt64LittleEndian(digest) % SourceSeats) + 1);
    }

    public static ulong AverageReference(IReadOnlyCollection<ulong> humanPowers)
    {
        if (humanPowers.Count is 0 or > TeamSize) throw new InvalidDataException("Dragon Legend robot fill requires one to five real roles.");
        var total = humanPowers.Aggregate(UInt128.Zero, (sum, value) => sum + value);
        return checked((ulong)(total / (uint)humanPowers.Count));
    }

    // Builds one source NPC fighter at an own-side position (1..5 seat order, 1..6 lineup slots).
    public static (DragonLegendFighter Fighter, DragonLegendBotSeat Seat) Create(ArenaCatalog arena, ulong sequence, int side,
        int seatIndex, ulong referencePower)
    {
        var identity = Identity(sequence, side, seatIndex);
        var source = arena.NpcActors(identity).OrderBy(actor => actor.Position).ToArray();
        if (source.Any(actor => HeroCombatPower.Calculate(actor.Hero) != Dimensions4(actor.Hero) / 4))
            throw new InvalidDataException($"Arena NPC seat {identity} carries attributes outside the linear power formula.");
        // Exact rational base: 4 x (3 ATK + HP/4 + 5 (PDEF + MDEF)), so scaled power never exceeds the reference.
        var basePower = source.Aggregate(UInt128.Zero, (sum, actor) => sum + Dimensions4(actor.Hero));
        if (basePower == 0) throw new InvalidDataException($"Arena NPC seat {identity} has no combat power to scale.");
        var target = (UInt128)Math.Max(referencePower, 1UL) * 4;
        var actors = source.Select(actor =>
        {
            var hero = actor.Hero.Clone();
            var position = checked(actor.Position - 6);
            hero.HeroInstanceId = position;
            hero.Health = Scale(hero.Health, target, basePower);
            hero.Attack = Scale(hero.Attack, target, basePower);
            hero.PhysicalDefense = Scale(hero.PhysicalDefense, target, basePower);
            hero.MagicDefense = Scale(hero.MagicDefense, target, basePower);
            hero.CombatPower = HeroCombatPower.Calculate(hero);
            return actor with { Hero = hero, Position = position };
        }).ToArray();
        var first = actors[0];
        var appearance = arena.MonsterAppearance(first.Hero.HeroDefinitionId);
        var power = actors.Aggregate(0UL, (sum, actor) => checked(sum + actor.Hero.CombatPower));
        var seat = new DragonLegendBotSeat(identity, referencePower, arena.NpcName(identity), ArenaCatalog.NpcLevel(identity),
            first.ModelId, appearance.Icon, first.DisplayQuality, power);
        var fighter = new DragonLegendFighter(BotId(side, seatIndex), 0, checked((uint)seatIndex + 1),
            DungeonBattleSimulation.CaptureActors(actors).ToArray());
        return (fighter, seat);
    }

    public static DragonLegendBattleRole Role(ArenaCatalog arena, ulong sequence, int side, int seatIndex, ulong referencePower)
    {
        var (fighter, seat) = Create(arena, sequence, side, seatIndex, referencePower);
        return new DragonLegendBattleRole(fighter, null, null, "", 0, 0, 0, Bot: seat);
    }

    // Seats the frozen real roles at their room positions and fills the empty positions in ascending order.
    public static (DragonLegendBattleRole[] Own, DragonLegendBattleRole[] Opponents) Fill(ArenaCatalog arena, ulong sequence,
        IReadOnlyList<DragonLegendBattleRole> humans, Func<DragonLegendBattleRole, ulong> humanPower)
    {
        if (humans.Count is 0 or > TeamSize || humans.Any(role => role.Bot is not null || role.Before is null) ||
            humans.Select(role => role.Fighter.Position).Distinct().Count() != humans.Count ||
            humans.Any(role => role.Fighter.Position is < 1 or > TeamSize))
            throw new InvalidDataException("Dragon Legend robot fill requires one to five distinct seated real roles.");
        var average = AverageReference(humans.Select(humanPower).ToArray());
        var own = new DragonLegendBattleRole[TeamSize];
        var references = new ulong[TeamSize];
        for (var index = 0; index < TeamSize; index++)
        {
            var human = humans.SingleOrDefault(role => role.Fighter.Position == index + 1);
            own[index] = human ?? Role(arena, sequence, OwnSide, index, average);
            references[index] = human is null ? average : humanPower(human);
        }
        var opponents = Enumerable.Range(0, TeamSize).Select(index => Role(arena, sequence, BotSide, index, references[index])).ToArray();
        return (own, opponents);
    }

    public static void ValidateFill(ArenaCatalog arena, ulong sequence, DragonLegendBattleRole[] own, DragonLegendBattleRole[] opponents,
        Func<DragonLegendBattleRole, ulong> humanPower)
    {
        if (own.Length != TeamSize || opponents.Length != TeamSize)
            throw new InvalidDataException("Dragon Legend robot battle does not have two five-seat sides.");
        var humans = own.Where(role => role.Bot is null).ToArray();
        if (opponents.Any(role => role.Bot is null) || own.Select(role => role.Fighter.Position).ToArray() is var positions &&
            !positions.SequenceEqual(Enumerable.Range(1, TeamSize).Select(value => (uint)value)))
            throw new InvalidDataException("Dragon Legend robot battle seats are not ordered real seats plus robots.");
        var (expectedOwn, expectedOpponents) = Fill(arena, sequence, humans, humanPower);
        if (!Same(expectedOwn.Where(role => role.Bot is not null), own.Where(role => role.Bot is not null)) ||
            !Same(expectedOpponents, opponents))
            throw new InvalidDataException("Dragon Legend robot identities, power or frozen actors differ from DL-bot-fill-local-v1.");
        foreach (var role in own.Concat(opponents).Where(role => role.Bot is not null))
        {
            if (role.Before is not null || role.Source is not null || role.AfterWorldSha256.Length != 0 || role.BeforeAttempts != 0 ||
                role.BaseAward != 0 || role.Award != 0 || role.Bonus is not null || role.Fighter.Title is not null ||
                role.Fighter.GroupTitle is not null || role.Fighter.Generation != 0 || !IsBot(role.Fighter.AccountId))
                throw new InvalidDataException("Dragon Legend robot seat carries a real role, award, bonus or title.");
        }
    }

    // Robots never take MVP: only the winning side's real roles with the most bout wins (> 0), first two by seat.
    public static (HashSet<ulong> Ids, string[] Names) Mvps(DragonLegendBattleRole[] first, DragonLegendBattleRole[] second,
        DragonLegendFight fight, Func<DragonLegendBattleRole, string> name)
    {
        var winningIsFirst = fight.FirstWon;
        var scored = (winningIsFirst ? first : second).Where(role => role.Bot is null).Select(role =>
        {
            var position = role.Fighter.Position;
            var wins = fight.Rounds.Count(round => round.FirstWon == winningIsFirst &&
                (winningIsFirst ? round.FirstPosition : round.SecondPosition) == position);
            return (role.Fighter.AccountId, Position: position, Wins: wins, Name: name(role));
        }).ToArray();
        var max = scored.Length == 0 ? 0 : scored.Max(row => row.Wins);
        if (max <= 0) return ([], []);
        var selected = scored.Where(row => row.Wins == max).OrderBy(row => row.Position).Take(2).ToArray();
        return (selected.Select(row => row.AccountId).ToHashSet(), selected.Select(row => row.Name).ToArray());
    }

    public static Dictionary<string, object> MemberView(DragonLegendBattleRole role, DragonLegendFight fight, bool friend, bool first)
    {
        var bot = role.Bot ?? throw new InvalidDataException("Dragon Legend robot projection requires a robot seat.");
        var heroes = role.Fighter.Actors.Where(actor => actor.HiddenWeapon is null)
            .Select(actor => HeroSummary.Parser.ParseFrom(actor.HeroSnapshot)).ToArray();
        var maximum = DragonLegendBattleRules.Total(heroes.Select(hero => hero.Health));
        return new Dictionary<string, object>
        {
            ["player_id"] = role.Fighter.AccountId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["name"] = bot.Name, ["server_id"] = 0, ["server_name"] = ZoneName, ["position"] = role.Fighter.Position,
            ["level"] = bot.Level, ["vip_level"] = 0, ["avatar_id"] = bot.AvatarId, ["model_id"] = bot.ModelId,
            ["quality"] = bot.Quality, ["battle_power"] = bot.CombatPower, ["robot"] = true, ["faction_name"] = "",
            ["side"] = friend ? "friend" : "enemy", ["maximum_hp"] = maximum, ["current_hp"] = maximum,
            ["win_times"] = fight.Rounds.Count(round => friend == (round.FirstWon == first) &&
                role.Fighter.Position == (friend == first ? round.FirstPosition : round.SecondPosition)),
            ["mvp"] = false
        };
    }

    private static UInt128 Dimensions4(HeroSummary hero) =>
        (UInt128)hero.Attack * 12 + hero.Health + ((UInt128)hero.PhysicalDefense + hero.MagicDefense) * 20;

    private static ulong Scale(ulong value, UInt128 target, UInt128 basePower)
    {
        var scaled = (UInt128)value * target / basePower;
        if (scaled > long.MaxValue) throw new InvalidDataException("Dragon Legend robot attribute exceeds the battle engine range.");
        return Math.Max(1UL, (ulong)scaled);
    }

    private static bool Same(IEnumerable<DragonLegendBattleRole> expected, IEnumerable<DragonLegendBattleRole> actual) =>
        JsonSerializer.SerializeToUtf8Bytes(expected.ToArray()).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(actual.ToArray()));
}
