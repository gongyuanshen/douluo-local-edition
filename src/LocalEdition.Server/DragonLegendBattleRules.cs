using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Battle.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record DragonLegendFighter(ulong AccountId, ulong Generation, uint Position, DungeonBattleActorSnapshot[] Actors,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DragonLegendFighterTitle? Title = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GroupDupFighterTitle? GroupTitle = null);

public sealed record DragonLegendRound(uint FirstPosition, uint SecondPosition, bool FirstWon, bool FirstRetired, bool SecondRetired,
    Dictionary<uint, ulong> FirstHp, Dictionary<uint, ulong> SecondHp, byte[] Script, DungeonBattleRandomDraw[] Draws);

public sealed record DragonLegendFight(bool FirstWon, DragonLegendRound[] Rounds);

public static class DragonLegendBattleRules
{
    public static DragonLegendFight Play(ulong sequence, DragonLegendFighter[] first, DragonLegendFighter[] second, Func<int, int> draw) =>
        Resolve(sequence, first, second, _ => draw);

    public static void Replay(ulong sequence, DragonLegendFighter[] first, DragonLegendFighter[] second, DragonLegendFight expected)
    {
        var replay = Resolve(sequence, first, second, index =>
        {
            if (index >= expected.Rounds.Length) throw new InvalidDataException("Dragon Legend replay lacks a real bout.");
            var draws = expected.Rounds[index].Draws;
            var cursor = 0;
            return upper =>
            {
                if (cursor >= draws.Length || draws[cursor].UpperBound != upper)
                    throw new InvalidDataException("Dragon Legend replay RNG bounds differ from the actual engine.");
                return draws[cursor++].Value;
            };
        });
        if (!JsonSerializer.SerializeToUtf8Bytes(replay).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(expected)))
            throw new InvalidDataException("Dragon Legend round outcomes, retirements, HP, script or RNG differ from source replay.");
    }

    private static DragonLegendFight Resolve(ulong sequence, DragonLegendFighter[] first, DragonLegendFighter[] second,
        Func<int, Func<int, int>> draw)
    {
        if (first.Length != 5 || second.Length != 5 ||
            first.Concat(second).Select(fighter => fighter.AccountId).Distinct().Count() != 10)
            throw new InvalidDataException("Dragon Legend requires two teams of five distinct real accounts.");
        var firstSeat = 0;
        var secondSeat = 0;
        var firstBouts = 0;
        var secondBouts = 0;
        Dictionary<uint, ulong>? firstHp = null;
        Dictionary<uint, ulong>? secondHp = null;
        var rounds = new List<DragonLegendRound>();
        while (firstSeat < 5 && secondSeat < 5)
        {
            var left = first[firstSeat];
            var right = second[secondSeat];
            var leftActors = Actors(left, firstHp, false);
            var rightActors = Actors(right, secondHp, true);
            var run = DungeonBattleSimulation.Simulate(checked(sequence * 32 + (ulong)rounds.Count + 1),
                new BattleScenario(1, DragonLegendService.Version) { BattleType = 8 },
                leftActors.Concat(rightActors).ToArray(), draw(rounds.Count));

            firstHp = leftActors.Where(actor => actor.HiddenWeapon is null)
                .ToDictionary(actor => actor.Position, actor => run.FinalHealthByPosition[actor.Position]);
            secondHp = rightActors.Where(actor => actor.HiddenWeapon is null)
                .ToDictionary(actor => actor.Position - 6, actor => run.FinalHealthByPosition[actor.Position]);
            var leftRemaining = Total(firstHp.Values);
            var rightRemaining = Total(secondHp.Values);
            var firstWon = FirstWins(run.Script.Completion, left.AccountId, right.AccountId,
                leftRemaining, Total(leftActors.Where(a => a.HiddenWeapon is null).Select(a => a.Hero.Health)),
                rightRemaining, Total(rightActors.Where(a => a.HiddenWeapon is null).Select(a => a.Hero.Health)));
            var retireFirst = ++firstBouts == 3 || !firstWon || leftRemaining == 0;
            var retireSecond = ++secondBouts == 3 || firstWon || rightRemaining == 0;
            rounds.Add(new(left.Position, right.Position, firstWon, retireFirst, retireSecond,
                firstHp, secondHp, run.Script.ToByteArray(), run.RandomDraws.ToArray()));
            if (retireFirst) { firstSeat++; firstBouts = 0; firstHp = null; }
            if (retireSecond) { secondSeat++; secondBouts = 0; secondHp = null; }
        }
        return new(secondSeat == 5 && (firstSeat < 5 || rounds[^1].FirstWon), rounds.ToArray());
    }

    public static bool FirstWins(BattleCompletionReason completion, ulong firstId, ulong secondId,
        ulong firstRemaining, ulong firstMaximum, ulong secondRemaining, ulong secondMaximum)
    {
        if (completion == BattleCompletionReason.Draw || (firstRemaining == 0 && secondRemaining == 0))
        {
            var firstRatio = (UInt128)firstRemaining * secondMaximum;
            var secondRatio = (UInt128)secondRemaining * firstMaximum;
            return firstRatio == secondRatio ? firstId < secondId : firstRatio > secondRatio;
        }
        return completion switch
        {
            BattleCompletionReason.Victory => true,
            BattleCompletionReason.Defeat => false,
            _ => throw new InvalidDataException($"Unexpected Dragon Legend battle outcome {completion}.")
        };
    }

    public static bool IsDoubleHour(DateTimeOffset now)
    {
        var hour = now.ToOffset(TimeSpan.FromHours(8)).Hour;
        return hour is >= 12 and < 14 or >= 18 and < 22;
    }

    public static (uint Base, uint Amount) PointAward(bool won, uint remaining, DateTimeOffset now)
    {
        var basis = remaining == 0 ? 0u : won ? 100u : 50u;
        return (basis, basis * (IsDoubleHour(now) ? 2u : 1u));
    }

    public static (uint RawBase, uint WindowBase, uint BonusAward, uint TotalAward) PointAwardWithTeamBonus(
        bool won, uint remaining, DateTimeOffset now, uint teamBonusPercent)
    {
        if (teamBonusPercent > 26 || teamBonusPercent % 2 != 0)
            throw new InvalidDataException($"Dragon Legend team bonus percent {teamBonusPercent} is outside approved even 0..26 range.");
        var (rawBase, windowBase) = PointAward(won, remaining, now);
        if (remaining == 0) return (0u, 0u, 0u, 0u);
        var bonusAward = checked((windowBase * teamBonusPercent) / 100u);
        return (rawBase, windowBase, bonusAward, checked(windowBase + bonusAward));
    }

    internal static ulong Total(IEnumerable<ulong> hp) => hp.Aggregate(0UL, (sum, value) => checked(sum + value));

    private static BattleCombatant[] Actors(DragonLegendFighter fighter, Dictionary<uint, ulong>? carry, bool enemy) =>
        fighter.Actors.Select(WorldBossService.RestoreActor).Select(actor => actor with
        {
            Position = enemy ? actor.HiddenWeapon is null ? checked(actor.Position + 6) : 14u : actor.Position,
            InitialCurrentHp = carry is not null && actor.HiddenWeapon is null ? carry[actor.Position] : null,
            DragonLegendTitle = actor.HiddenWeapon is null ? fighter.Title : null,
            GroupDupTitle = actor.HiddenWeapon is null ? fighter.GroupTitle : null
        }).ToArray();
}
