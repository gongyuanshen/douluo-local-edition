using System.Text.Json;
using DLHH.Protocol.Battle.V1;
namespace LocalEdition.Server;
public sealed partial class SoulBoneRobService
{
    public const string CoreContextReceiptFormat="soul-bone-rob-core-context-v1";
    private static void ValidateCoreFormat(OperationRecord operation,SoulBoneRobReceipt receipt)
    {
        using var json=JsonDocument.Parse(operation.Response);var has=json.RootElement.TryGetProperty("SoulCoreBefore",out _);
        if(operation.ReceiptFormat!=CoreContextReceiptFormat)
        {if(has||receipt.Battles?.SelectMany(x=>x.Actors).Any(x=>x.SoulCoreBase is not null)==true)throw new InvalidDataException("Legacy soul-bone rob receipt cannot carry new Core context/actor bases.");return;}
        var context=receipt.SoulCoreBefore??throw new InvalidDataException("Current soul-bone rob receipt lacks its actual Core context.");
        if(receipt.Command!=48||receipt.Battles is null or{Length:0})throw new InvalidDataException("Core rob context belongs only to completed actual NPC battles.");
        foreach(var battle in receipt.Battles)DungeonService.ValidateCoreActors(context,battle.Actors,BattleFrozenScript.Parser.ParseFrom(battle.FrozenScript));
    }
}
