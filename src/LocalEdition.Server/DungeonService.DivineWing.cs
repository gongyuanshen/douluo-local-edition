namespace LocalEdition.Server;

public sealed partial class DungeonService
{
    public const string DivineWingContextVersion="dungeon-divine-wing-v1";

    private static void ValidateDivineWingOperation(OperationRecord operation,SavedDungeonBattle saved)
    {
        var hasWing=saved.Actors?.Any(actor=>actor.DivineWing is not null)==true;
        if(hasWing ? operation.DivineWingBattleVersion!=DivineWingContextVersion : operation.DivineWingBattleVersion is not null)
            throw new InvalidDataException("Dungeon divine-wing actors lack their explicit signed receipt context or carry an unrelated version.");
        if(hasWing)
            foreach(var actor in saved.Actors!) DivineWingBattleProfile.ValidateFrozen(actor);
    }
}
