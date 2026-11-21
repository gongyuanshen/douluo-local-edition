namespace LocalEdition.Server;

public sealed partial class DungeonService
{
    public const string DressContextVersion = "dungeon-dress-v1";

    private static void ValidateDressOperation(OperationRecord operation, SavedDungeonBattle saved)
    {
        var hasDress = saved.Actors?.Any(actor => actor.Dress is not null) == true;
        if (hasDress ? operation.DressBattleVersion != DressContextVersion : operation.DressBattleVersion is not null)
            throw new InvalidDataException("Dungeon dress actors lack their explicit signed source context or carry an unrelated version.");
        if (hasDress)
            foreach (var actor in saved.Actors!) DressBattleProfile.ValidateFrozen(actor);
    }
}
