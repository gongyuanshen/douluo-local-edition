using System.Text.Json;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    public const string CoreContextReceiptFormat="arena-core-context-v1";
    internal static bool HasCore(ArenaReceipt receipt)=>receipt.BeforeAccount.SoulCore is not null||receipt.BeforeTarget?.SoulCore is not null;
    internal static void ValidateCoreFormat(OperationRecord operation)
    {
        var receipt=operation.ArenaReceipt!;
        if(operation.ReceiptFormat!=CoreContextReceiptFormat)
        {if(HasCore(receipt)||receipt.RoleInputs is not null||receipt.Battles.SelectMany(x=>x.Actors).Any(x=>x.SoulCoreBase is not null))throw new InvalidDataException("Legacy arena receipt cannot carry new Core role inputs or actor bases.");return;}
        if(!HasCore(receipt))throw new InvalidDataException("Current arena Core format has no actual Core source account.");
        if(receipt.Command==71){if(receipt.RoleInputs is not null)throw new InvalidDataException("Arena shop receipt cannot carry battle role inputs.");return;}
        var ids=receipt.BeforeTarget is null?new[]{receipt.AccountId}:new[]{receipt.AccountId,receipt.BeforeTarget.AccountId};
        if(receipt.RoleInputs is null||!receipt.RoleInputs.Keys.Order().SequenceEqual(ids.Order()))throw new InvalidDataException("Arena Core battle lacks both actual source-account role inputs.");
        foreach(var battle in receipt.Battles)
        {
            ValidateCoreActors(receipt.BeforeAccount,battle.Actors.Where(x=>x.Position<=6).ToArray());
            if(receipt.BeforeTarget is {} defender)ValidateCoreActors(defender,battle.Actors.Where(x=>x.Position is>=7 and<=12).ToArray());
            else if(battle.Actors.Where(x=>x.Position is>=7 and<=12).Any(x=>x.SoulCoreBase is not null))throw new InvalidDataException("Source arena NPC cannot acquire a player's Core base.");
        }
    }
    private static void ValidateCoreActors(AccountRecord owner,DungeonBattleActorSnapshot[] actors)
    {
        var expected=owner.SoulCore is {} core?new SoulCoreBattleBase(SoulCoreBattleBase.CurrentVersion,SoulCoreCatalog.SourceSha256,owner.AccountId,core.Sequence,core.BattleBaseId,
            core.BattleBaseId switch{1001=>0u,1002=>70002u,1003=>70003u,1004=>70004u,_=>throw new InvalidDataException("Arena source Core base is unknown.")}):null;
        expected?.Validate();if(actors.Any(x=>x.SoulCoreBase!=expected))throw new InvalidDataException("Arena source actor base differs from its actual frozen account/generation.");
    }
}
