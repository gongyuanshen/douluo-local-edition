using System.Text.Json;
using DLHH.Protocol.Mine.V1;
using Google.Protobuf;
namespace LocalEdition.Server;

public sealed class MineAccountState
{
 public required string Version {get;set;}
 public required long ActivatedAtMs {get;set;}
 public required uint WeekId {get;set;}
 public required uint BusinessDay {get;set;}
 public uint Band {get;set;}
 public MineMapKind ActiveMap {get;set;}
 public MineMapState? Normal {get;set;}
 public MineMapState? High {get;set;}
 public string HighParentGeneration {get;set;}="";
 public bool HighAbandoned {get;set;}
 public bool HighExitClaimed {get;set;}
 public bool Completed {get;set;}
 public uint HighestCompletedFloor {get;set;}
 public long HighestReachedAtMs {get;set;}
 public required Dictionary<MineMeterKind,MineMeterState> Meters {get;set;}
 public Dictionary<MineMeterKind,int> PurchasedToday {get;set;}=Enum.GetValues<MineMeterKind>().ToDictionary(k=>k,_=>0);
 public Dictionary<string,long> StorePurchases {get;set;}=[];
}
public sealed record MineImportedAccount(ulong AccountId,MineAccountState Initial);
public sealed record MineActivation(string Version,string SourceSha256,string BeforeSaveSha256,string BackupPath,long AtMs,MineImportedAccount[] Accounts);
public static class MineStorage
{
 public const string SourceSha256="B44A67A8AA7BB8A22B5A1B8607FE08ADA868A1EC2F057889049B8F1F22729C93";
 public static (uint Day,uint Week) Calendar(DateTimeOffset time)
 {var d=time.ToOffset(TimeSpan.FromHours(8)).Date;var monday=d.AddDays(-(((int)d.DayOfWeek+6)%7));return(checked((uint)(d.Year*10000+d.Month*100+d.Day)),checked((uint)(monday.Year*10000+monday.Month*100+monday.Day)));}
 public static MineAccountState Initial(DateTimeOffset now)=>new(){Version=MineCatalog.RuleVersion,ActivatedAtMs=now.ToUnixTimeMilliseconds(),WeekId=Calendar(now).Week,BusinessDay=Calendar(now).Day,Meters=MineRules.InitialMeters(now.ToUnixTimeMilliseconds()).ToDictionary(x=>x.Key,x=>x.Value)};
 public static void InitializeNewRole(SaveData data,AccountRecord account,DateTimeOffset now)
 {
  if(data.FormationReceiptAudit?.Mine is null)return;
  if(account.Mine is not null||account.Titles is null)throw new InvalidDataException("Mine role initialization requires the actual preceding title activation and an empty Mine state.");
  account.Mine=Initial(now);
 }
 public static void ValidateState(SaveData data)
 {
  var activation=data.FormationReceiptAudit?.Mine;
  if(activation is null){if(data.Accounts.Any(x=>x.Mine is not null))throw new InvalidDataException("Mine state exists without explicit signed activation.");return;}
  MineMigration.ValidateActivation(activation);
  foreach(var account in data.Accounts)
  {
   if(account.World is null){if(account.Mine is not null)throw new InvalidDataException("Roleless account has Mine state.");continue;}
   var state=account.Mine??throw new InvalidDataException("Activated Mine account state is missing.");
   if(state.Version!=MineCatalog.RuleVersion||state.ActivatedAtMs<activation.AtMs||state.Band>3||state.Meters is null||!state.Meters.Keys.Order().SequenceEqual(Enum.GetValues<MineMeterKind>().Order())||state.Meters.Any(x=>x.Value.Balance<0||x.Value.Work<0||x.Value.SettledAtMs<state.ActivatedAtMs))throw new InvalidDataException("Mine account version,activation or complete meter state differs.");
   if(state.HighestCompletedFloor>100||state.PurchasedToday is null||!state.PurchasedToday.Keys.Order().SequenceEqual(Enum.GetValues<MineMeterKind>().Order())||state.PurchasedToday.Any(x=>x.Value<0||x.Value>(x.Key==MineMeterKind.HighBattle?3000:999999))||state.StorePurchases is null||state.StorePurchases.Any(x=>x.Value<0)||state.Completed!=(state.HighestCompletedFloor==100)||state.HighestCompletedFloor>0&&state.HighestReachedAtMs<state.ActivatedAtMs)throw new InvalidDataException("Mine completion,actual score,purchase counters or store quantities are malformed.");
   if(state.Band==0&&(state.Normal is not null||state.High is not null||state.ActiveMap!=MineMapKind.Normal||state.HighestCompletedFloor!=0)||state.ActiveMap==MineMapKind.High&&(state.High is null||state.Normal is null||state.HighAbandoned))throw new InvalidDataException("Mine weekly group or active high-map state is inconsistent.");
   if(state.High is null?state.HighParentGeneration!="":state.Normal is null||state.HighParentGeneration!=state.Normal.Identity.GenerationId||state.High.Identity.Floor!=state.Normal.Identity.Floor)throw new InvalidDataException("Mine saved high map is detached from its exact normal parent generation.");
   var imported=activation.Accounts.SingleOrDefault(x=>x.AccountId==account.AccountId);
   var prior=imported?.Initial??Initial(DateTimeOffset.FromUnixTimeMilliseconds(state.ActivatedAtMs));
   foreach(var row in data.FormationReceiptAudit!.CurrentReceipts.Where(x=>x.AccountId==account.AccountId))
   {
    var operation=data.Operations[row.OperationKey];
    if(operation.MineWeeklyReceipt is{} weekly)
    {
     MineService.ValidateWeeklyReceipt(row.OperationKey,operation);if(!JsonSerializer.SerializeToUtf8Bytes(prior).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(weekly.Before)))throw new InvalidDataException("Mine weekly predecessor differs from protected progress.");
     if(weekly.Mail is not null){var expected=DLHH.Protocol.Mail.V1.MailEntry.Parser.ParseFrom(weekly.Mail);var actual=WorldService.ReadSavedWorld(account).Mailbox.Baseline.Mails.SingleOrDefault(x=>x.MailId==expected.MailId)??throw new InvalidDataException("Mine protected weekly mail is missing.");MineService.RequireMineMail(data,account.AccountId,actual);}
     prior=weekly.After;continue;
    }
    if(operation.ReceiptFormat!=MineService.ReceiptFormat)continue;MineService.ValidateReceipt(row.OperationKey,operation);
    if(!JsonSerializer.SerializeToUtf8Bytes(prior).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(operation.MineReceipt!.Before)))throw new InvalidDataException("Mine receipt predecessor differs from actual protected state.");prior=operation.MineReceipt.After;
   }
   if(!JsonSerializer.SerializeToUtf8Bytes(prior).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(state)))throw new InvalidDataException("Mine progress has no protected actual operation history.");
  }
 }
 internal static void ValidateOld(MineBaseline baseline)
 {
  var normal=new DLHH.Protocol.Mine.V1.MineState{Mode=MineMode.Normal,DigRemaining=10,AttackRemaining=10,DigLimit=10,AttackLimit=10};
  var high=new DLHH.Protocol.Mine.V1.MineState{Mode=MineMode.High,DigRemaining=10,AttackRemaining=10,DigLimit=10,AttackLimit=10};
  var exact=new MineBaseline{BusinessDay=baseline.BusinessDay,WeekId=baseline.WeekId,Normal=normal,High=high};
  if(!exact.Equals(baseline))throw new InvalidDataException("Historical initialized Mine map,balance,purchases or recovery lacks a verified original timeline. Keep the original pair; refusing inferred replacement.");
 }
}
