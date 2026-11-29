using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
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
