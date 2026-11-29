using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    internal static IEnumerable<(AccountRecord Account, uint Rank)> HegemonyInvitationsAt(SaveData data, long cutoffMs)
    {
        if (data.Arena is not { } arena) yield break;
        var ranks = arena.Ranks;
        if (arena.ObservedAtMs >= cutoffMs)
        {
            ranks = new(ranks);
            foreach (var battle in data.Operations.Values.Select(row => row.ArenaReceipt)
                         .Where(receipt => receipt is not null && receipt.AtMs >= cutoffMs)
                         .SelectMany(receipt => receipt!.Battles).OrderByDescending(battle => battle.Sequence))
            {
                var change = battle.Rank;
                if (change.Before != change.After)
                    (ranks[change.Before], ranks[change.After]) = (ranks[change.After], ranks[change.Before]);
            }
        }
        for (uint rank = 1; rank <= 50; rank++)
        {
            var seat = ranks[rank];
            if (seat.Robot) continue;
            var account = WorldService.RequireAccount(data, seat.Identity);
            if (account.Arena!.EnrolledAtMs < cutoffMs) yield return (account, rank);
        }
    }

    internal ArenaPlayer CaptureCrossPlayerDisplay(SaveData data, AccountRecord account, EnterWorldResponse world, DateTimeOffset now) =>
        PlayerForWorld(data, account, world, 0u, false, now);

    public ArenaPlayer CaptureCrossPlayerSnapshot(
        SaveData data,
        AccountRecord account,
        EnterWorldResponse world,
        uint zoneId,
        string zoneName,
        DateTimeOffset now,
        out DungeonBattleActorSnapshot[] frozenActors) =>
        CaptureCrossPlayerSnapshot(data, account, world, zoneId, zoneName, now, out frozenActors, equipmentKeys: null);

    internal ArenaPlayer CaptureCrossPlayerSnapshot(
        SaveData data, AccountRecord account, EnterWorldResponse world, uint zoneId, string zoneName, DateTimeOffset now,
        out DungeonBattleActorSnapshot[] frozenActors, IReadOnlyList<string>? equipmentKeys)
    {
        var combatants = Prepare(data, account, world, now, equipmentKeys: equipmentKeys);
        frozenActors = combatants.Select(P3cActorSnapshotCodec.Freeze).ToArray();
        var player = PlayerForPreparedWorld(account, world, 0u, true, combatants);
        player.ZoneId = zoneId;
        player.ZoneName = zoneName;
        return player;
    }

    public static BattleResult BuildStandaloneBattleEnvelope(DungeonBattleRun run)
    {
        var result = Envelope(run, new ArenaCommit { BattleCompletion = run.Script.Completion });
        result.StateOps = ByteString.Empty;
        return result;
    }
}
