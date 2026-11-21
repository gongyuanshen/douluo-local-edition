using System.IO.Compression;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record SoulCoreDungeonContext(ulong AccountId,ulong Sequence,SoulCoreCombatContext Core);
public sealed partial class DungeonService
{
    public const string CoreContextReceiptFormat="dungeon-core-context-v1";
    internal static SoulCoreDungeonContext? CoreContext(AccountRecord account)=>account.SoulCore is {} core?
        new(account.AccountId,core.Sequence,SoulCoreService.CombatContext(core)!):null;
    public static void ValidateCoreOperation(OperationRecord operation,ushort command)
    {
        try
        {
            if(command!=33){if(operation.ReceiptFormat==CoreContextReceiptFormat||operation.DivineWingBattleVersion is not null||operation.SoulWeaponBattleVersion is not null||operation.DressBattleVersion is not null)throw new InvalidDataException("Dungeon combat context is attached to another command.");return;}
            using var json=JsonDocument.Parse(operation.Response);var hasField=json.RootElement.TryGetProperty("SoulCoreBefore",out _);
            var saved=JsonSerializer.Deserialize<SavedDungeonBattle>(operation.Response)??throw new InvalidDataException("Dungeon battle receipt is null.");
            ValidateDivineWingOperation(operation,saved);
            ValidateSoulWeaponOperation(operation,saved);
            ValidateDressOperation(operation,saved);
            var hasActors=saved.Actors?.Any(x=>x.SoulCoreBase is not null)==true;
            if(operation.ReceiptFormat!=CoreContextReceiptFormat)
            {if(hasField||hasActors)throw new InvalidDataException("Legacy dungeon format cannot carry new Core context or actor base metadata.");return;}
            var context=saved.SoulCoreBefore??throw new InvalidDataException("Current dungeon Core receipt has no exact frozen source context.");
            var response=BattleResult.Parser.ParseFrom(saved.Response);using var compressed=new MemoryStream(response.FrozenScript.ToByteArray());using var gzip=new GZipStream(compressed,CompressionMode.Decompress);using var raw=new MemoryStream();gzip.CopyTo(raw);
            var script=BattleFrozenScript.Parser.ParseFrom(raw.ToArray());
            ValidateCoreActors(context,saved.Actors??throw new InvalidDataException("Dungeon Core actors missing."),script);
        }
        catch(JsonException error)
        {
            throw new InvalidDataException("Dungeon Core receipt has malformed or incomplete battle JSON; the original parse error is retained.",error);
        }
    }
    internal static void ValidateCoreActors(SoulCoreDungeonContext context,IReadOnlyList<DungeonBattleActorSnapshot> actors,BattleFrozenScript? script=null)
    {
        if(context.Core is null||context.AccountId==0||context.Sequence!=context.Core.Sequence)throw new InvalidDataException("Core battle source account/generation context is incomplete.");SoulCoreService.ValidateContextHeader(context.Core);
        foreach(var actor in actors)
        {
            var expected=actor.Position<=6?new SoulCoreBattleBase(SoulCoreBattleBase.CurrentVersion,SoulCoreCatalog.SourceSha256,context.AccountId,context.Sequence,context.Core.BattleBaseId,
                context.Core.BattleBaseId switch{1001=>0u,1002=>70002u,1003=>70003u,1004=>70004u,_=>throw new InvalidDataException("Core source base is unknown.")}):null;
            expected?.Validate();if(actor.SoulCoreBase!=expected)throw new InvalidDataException("Frozen actor base differs from its actual account/Core generation context.");
        }
        if(script is null)return;
        if(script.Events.Count==0||script.Events[0].Started is null)throw new InvalidDataException("Core script lacks its actual started actors.");
        foreach(var actor in script.Events[0].Started.Actors)
        {
            var snapshot=actors.Single(x=>x.Position==actor.ActorId);
            if(SoulCoreBattleBaseProtocol.Read(actor)!=snapshot.SoulCoreBase)throw new InvalidDataException("Original frozen script dropped or changed the source actor base.");
        }
    }
}
