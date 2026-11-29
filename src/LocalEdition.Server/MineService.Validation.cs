using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Mine.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
namespace LocalEdition.Server;
public sealed partial class MineService
{
 public static void ValidateReceipt(string key,OperationRecord operation)
 {
  var receipt=operation.MineReceipt??throw new InvalidDataException("Mine source receipt is absent.");
  if(operation.ReceiptFormat!=ReceiptFormat||receipt.Version!=ReceiptFormat||receipt.SourceSha256!=MineStorage.SourceSha256||receipt.AccountId==0||receipt.AtMs!=operation.CommittedAtMs||receipt.AtMs<=0||!operation.Response.SequenceEqual(receipt.Response)||FormationReceiptPolicy.Hash(receipt.Request)!=operation.RequestSha256)throw new InvalidDataException("Mine receipt source,owner,time or original bytes differ.");
  var request=ExecuteMineCommandRequest.Parser.ParseFrom(receipt.Request);ValidateRequest(request);var context=MineProtocol.ReadContext(request,receipt.AccountId);
  if(key!=$"{receipt.AccountId}/142/{Convert.ToHexString(request.OperationId.Span)}"||context.WeekId!=receipt.Before.WeekId||context.NormalGeneration!=(receipt.Before.Normal?.Identity.GenerationId??"")||context.HighGeneration!=(receipt.Before.High?.Identity.GenerationId??""))throw new InvalidDataException("Mine receipt is attached to a different operation,map or week.");
  var result=BattleResult.Parser.ParseFrom(receipt.Response);var commit=MineCommandCommit.Parser.ParseFrom(result.StateOps);
  if(commit.OperationId!=request.OperationId||commit.Action!=request.Action||commit.Mode!=request.Mode||commit.Position!=request.Position||commit.Replayed||commit.NormalState is null||commit.HighState is null||(request.Action==MineCommandAction.Battle)!=(receipt.Battle is not null)||(request.Action==MineCommandAction.Battle)!=(receipt.RoleInputs is not null))throw new InvalidDataException("Mine receipt action,presentation or actual role context differs.");
  if(receipt.Battle is null&&(result.BattleId!=0||!result.FrozenScript.IsEmpty)||receipt.Battle is not null&&(result.BattleId!=receipt.Battle.BattleId||result.FrozenScript.IsEmpty))throw new InvalidDataException("Mine Fresh battle presentation is missing or attached to a nonbattle action.");
  var canonical=new OperationRecord{ReceiptFormat=ReceiptFormat,RequestSha256=operation.RequestSha256,CommittedAtMs=receipt.AtMs,Response=receipt.Response,MineReceipt=receipt,GuildWarIncomePrefix=operation.GuildWarIncomePrefix};
  if(!Bytes(canonical).SequenceEqual(Bytes(operation)))throw new InvalidDataException("Mine operation carries unrelated or partial audit metadata.");
 }
 public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

 internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
 {
  FormationReceiptPolicy.RequireCurrent(data, startupAudit);MineStorage.ValidateState(data);
  foreach(var row in data.FormationReceiptAudit!.CurrentReceipts)
  {
   var operation=data.Operations[row.OperationKey];if(operation.MineWeeklyReceipt is not null){ValidateWeeklySource(data,row.OperationKey,operation);continue;}if(operation.ReceiptFormat!=ReceiptFormat)continue;ValidateReceipt(row.OperationKey,operation);var receipt=operation.MineReceipt!;
   var account=Copy(WorldService.RequireAccount(data,receipt.AccountId));account.Mine=Copy(receipt.Before);account.World=receipt.BeforeWorld.ToArray();account.PartnerState=receipt.BeforePartners.ToArray();account.HeartMethods=receipt.HeartBefore is null?null:Copy(receipt.HeartBefore);account.SoulCore=receipt.CoreBefore is null?null:SoulCoreService.Copy(receipt.CoreBefore);
   var timing=MineTitleTiming.CaptureInTransaction(data,account,account.Mine.Meters.Values.Min(x=>x.SettledAtMs),receipt.AtMs,row.OperationKey);
   if(!Bytes(timing).SequenceEqual(Bytes(receipt.Timing)))throw new InvalidDataException("Mine timing differs from protected actual preceding title chronology.");
   account.Titles=Copy(receipt.Timing.FrozenTitleState);
   var world=EnterWorldResponse.Parser.ParseFrom(account.World);var request=ExecuteMineCommandRequest.Parser.ParseFrom(receipt.Request);var role=receipt.RoleInputs?.Restore(account,data,row.OperationKey);
   var replay=Apply(data,account,world,request,MineProtocol.ReadContext(request,account.AccountId),DateTimeOffset.FromUnixTimeMilliseconds(receipt.AtMs),timing,receipt.GeneratedMaps,receipt.Battle,role);
   if(!Bytes(account.Mine).SequenceEqual(Bytes(receipt.After))||!world.ToByteArray().SequenceEqual(receipt.AfterWorld)||!account.PartnerState.SequenceEqual(receipt.AfterPartners)||!replay.Response.ToByteArray().SequenceEqual(receipt.Response))throw new InvalidDataException("Mine actual map,cost,rewards,battle or full projection differs from source replay.");
  }
 }
}
