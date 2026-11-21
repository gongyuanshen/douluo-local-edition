namespace LocalEdition.Server;

public sealed partial class DungeonService
{
    public const string SoulWeaponContextVersion="dungeon-soul-weapon-v1";

    private static void ValidateSoulWeaponOperation(OperationRecord operation,SavedDungeonBattle saved)
    {
        var hasWeapon=saved.Actors?.Any(actor=>actor.SoulWeapon is not null)==true;
        if(hasWeapon ? operation.SoulWeaponBattleVersion!=SoulWeaponContextVersion : operation.SoulWeaponBattleVersion is not null)
            throw new InvalidDataException("Dungeon soul-weapon actors lack their explicit signed source context or carry an unrelated version.");
        if(hasWeapon)
            foreach(var actor in saved.Actors!) SoulWeaponBattleProfile.ValidateFrozen(actor);
    }
}
