using System.Text.Json;
namespace LocalEdition.Server;
public sealed partial class BeastService
{
    public const string CoreContextReceiptFormat="beast-core-context-v1";
    private static void ValidateCoreFormat(OperationRecord operation,BeastOperationReceipt receipt)
    {
        using var json=JsonDocument.Parse(operation.Response);var has=json.RootElement.TryGetProperty("SoulCoreBefore",out _);
        if(operation.ReceiptFormat!=CoreContextReceiptFormat)
        {if(has||receipt.Actors?.Any(x=>x.SoulCoreBase is not null)==true)throw new InvalidDataException("Legacy beast receipt cannot carry new Core source context/actor bases.");return;}
        var core=receipt.SoulCoreBefore??throw new InvalidDataException("Current beast receipt lacks its actual Core context.");
        DungeonService.ValidateCoreActors(core,receipt.Actors??throw new InvalidDataException("Core beast battle actors are missing."));
    }
}
