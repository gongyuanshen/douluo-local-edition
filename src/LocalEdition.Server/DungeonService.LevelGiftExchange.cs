using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Dungeon.V1;

namespace LocalEdition.Server;

public sealed partial class DungeonService
{
    internal static uint ProgressionReceiptLevel(OperationRecord operation, ushort command)
    {
        if (command == 117)
        {
            var saved = JsonSerializer.Deserialize<SavedDungeonTransaction>(operation.Response)
                ?? throw new InvalidDataException("Dungeon sweep progression receipt is null.");
            return AdvanceDungeonSweepResponse.Parser.ParseFrom(saved.Response).Commit.PlayerLevel;
        }
        if (command != 33) throw new InvalidDataException("Dungeon progression receipt command is not battle or sweep.");
        var wire = operation.SeaTrialReceipt is { } trial ? trial.Response :
            (JsonSerializer.Deserialize<SavedDungeonBattle>(operation.Response)
                ?? throw new InvalidDataException("Dungeon battle progression receipt is null.")).Response;
        return DungeonBattleCommit.Parser.ParseFrom(BattleResult.Parser.ParseFrom(wire).StateOps).PlayerLevel;
    }
}
