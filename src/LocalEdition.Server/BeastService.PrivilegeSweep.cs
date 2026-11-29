using System.Buffers.Binary;
using System.Security.Cryptography;
using DLHH.Protocol.Dungeon.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record ForbiddenSweepStrongEnemyAudit(string Policy, string Outcome, ulong InvasionId, ulong BattleId,
    byte[] BattleResult, ulong[] BeforeHp, ulong[] AfterHp, DungeonBattleActorSnapshot[] Actors, DungeonBattleRandomDraw[] Draws,
    DungeonBattleImpact[] Impacts, DungeonBattleEffect[] Effects, ResourceRewardSummary[] Rewards);
internal sealed record BeastSweepAttackResult(DungeonSweepStrongEnemyResult? Summary, ForbiddenSweepStrongEnemyAudit Audit);

public sealed partial class BeastService
{
    public const string SweepAttackPolicy = "owned-once-normal-skip-explicit-v1";
    internal byte[] SweepInvasionBytes(SaveData data, ulong invasionId) => InvasionBytes(data,
        (data.Beasts ?? throw new InvalidDataException("Sweep beast state is absent.")).Invasions[invasionId]);

    // This reducer is a substep of the actual normal-sweep transaction, not a
    // fabricated259 request. It never commits, buys attempts or repeats attacks.
    internal BeastSweepAttackResult AttackOwnedOnce(SaveData data, AccountRecord account, EnterWorldResponse world, DateTimeOffset now,
        bool enabled, ByteString actionId, uint runIndex, Func<int,int> battleDraw, Func<IReadOnlyList<BattleCombatant>> preparePlayers)
    {
        if (!enabled) return Skipped("disabled", 0);
        var state = RequireState(data, account);
        var invasion = state.Invasions.Values.SingleOrDefault(row => row.OwnerAccountId == account.AccountId && row.ExpiresAtMs > now.ToUnixTimeMilliseconds() && row.CurrentHp.Any(hp => hp > 0));
        if (invasion is null) return Skipped("no-owned-live", 0);
        if (Currency(world, 9) == 0) return Skipped("no-attempts", invasion.InvasionId);
        ResetDay(account.BeastDay!, now);
        using var identity = new MemoryStream();
        using (var writer = new BinaryWriter(identity, System.Text.Encoding.UTF8, true))
        { writer.Write(SweepAttackPolicy); writer.Write(account.AccountId); writer.Write(actionId.ToByteArray()); writer.Write(runIndex); writer.Write(invasion.InvasionId); }
        var battleId = BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(identity.ToArray()));
        if (battleId == 0) throw new InvalidDataException("Deterministic actual sweep-beast battle identity is zero.");
        var outcome = new BeastActionOutcome();
        AttackAt(data, account, world, state, now, new BeastActionPayload { invasion_id = invasion.InvasionId.ToString(System.Globalization.CultureInfo.InvariantCulture), attack_type = 1 }, outcome, battleId, battleDraw,preparePlayers);
        state.StateVersion = checked(state.StateVersion + 1);
        _ = _rewards.Grant(account, world, now, outcome.Rewards);
        var battle = outcome.Battle ?? throw new InvalidDataException("A paid sweep-beast attack did not produce its actual engine battle.");
        return new(new DungeonSweepStrongEnemyResult { Name = _catalog.Invasions[invasion.DefinitionId].Name, Cost = checked((uint)outcome.AttackCost),
            Damage = outcome.Damage, Merit = outcome.Merit, WarMerit = outcome.WarMerit, Defeated = outcome.Defeated },
            new(SweepAttackPolicy, "attacked", invasion.InvasionId, battleId, battle.Result.ToByteArray(), outcome.BeforeHp!, battle.RemainingHp,
                battle.Run.Actors.ToArray(), battle.Run.RandomDraws.ToArray(), battle.Run.Impacts.ToArray(), battle.Run.Effects.ToArray(), outcome.Rewards.Select(row => row.Clone()).ToArray()));
    }
    private static BeastSweepAttackResult Skipped(string reason, ulong invasionId) => new(null,
        new(SweepAttackPolicy, reason, invasionId, 0, [], [], [], [], [], [], [], []));
}
