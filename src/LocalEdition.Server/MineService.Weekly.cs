using System.Security.Cryptography;
using System.Text;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.Mine.V1;
using Google.Protobuf;
namespace LocalEdition.Server;
public sealed record MineWeeklyReceipt(string Version,string SourceSha256,ulong AccountId,long AtMs,long CutoffMs,
 MineAccountState Before,MineAccountState After,MineTitleTimingCapture Timing,MineRankPoint[] RankPoints,byte[]? Mail);
public sealed partial class MineService
{
 public const string WeeklyFormat="mine-real-weekly-receipt-v1";
 public const string WeeklyNamespace="mine.week";
 public static string WeeklyKey(ulong account,uint week)=>$"{account}/{WeeklyNamespace}/{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{MineRankingPolicy.Version}/{MineStorage.SourceSha256}/{account}/{week}")).AsSpan(0,16))}";
 private static MineRankPoint Point(AccountRecord a)=>new(a.AccountId,a.Mine!.WeekId,a.Mine.Band,a.Mine.HighestCompletedFloor,a.Mine.HighestReachedAtMs);
 public void SettleNow()
 {
  if(!_store.ReadSettlementDecision(data=>
  {
   if(data.FormationReceiptAudit?.Mine is null)return false;
   var week=MineStorage.Calendar(_clock.GetUtcNow()).Week;
   return data.Accounts.Any(x=>x.Mine is not null&&x.Mine.WeekId!=week);
  }))return;
  _store.Commit(data=>{SettleDueInTransaction(data,_clock.GetUtcNow(),currentClock:true);return true;});
 }
 public void SettleDue(SaveData data,DateTimeOffset now)
 {
  FormationReceiptPolicy.RequireCurrent(data);
  SettleDueInTransaction(data,now);
 }
 // Owning LocalStore pending callbacks still pass the original complete validation before commit returns.
 internal void SettleDueInTransaction(SaveData data,DateTimeOffset now,bool currentClock=false)
 {
  if(data.FormationReceiptAudit?.Mine is null)throw Reject("矿洞尚未显式备份启用。");
  var week=MineStorage.Calendar(now).Week;var frozen=data.Accounts.Where(x=>x.Mine is not null).Select(Point).OrderBy(x=>x.AccountId).ToArray();
  foreach(var account in data.Accounts.Where(x=>x.Mine is not null&&x.Mine.WeekId!=week).OrderBy(x=>x.AccountId))
  {
   var before=Copy(account.Mine!);var start=MineRankingPolicy.WeekStart(before.WeekId);
   var cutoff=start.AddDays(7).ToUnixTimeMilliseconds();var at=now.ToUnixTimeMilliseconds();
   if(!currentClock&&at<cutoff)throw new InvalidDataException("Mine clock moved behind its committed business week.");
   var key=WeeklyKey(account.AccountId,before.WeekId);if(data.Operations.ContainsKey(key))throw new InvalidDataException("Mine completed weekly state was rolled back behind its protected receipt.");
   if(currentClock&&now<start)
   {
    MineStorage.ValidateState(data);
    throw new DurableClockBehindException("Mine committed business week",at,start.ToUnixTimeMilliseconds());
   }
   var timing=currentClock?MineTitleTiming.CaptureCurrentInTransaction(data,account,now)
    :MineTitleTiming.CaptureInTransaction(data,account,before.Meters.Values.Min(x=>x.SettledAtMs),at);
   var points=frozen.Where(x=>x.WeekId==before.WeekId).ToArray();
   ResetWeek(account.Mine!,now,timing);var world=WorldService.ReadSavedWorld(account);
   var mail=WeeklyMail(account.AccountId,before,points,cutoff);
   if(mail is not null)
   {if(world.Mailbox.Baseline.Mails.Any(x=>x.MailId==mail.MailId))throw new InvalidDataException("Mine deterministic mail ID collides with an existing mail; refusing overwrite.");world.Mailbox.Baseline.Mails.Add(mail);MailService.ValidateMailbox(world.Mailbox);}
   if(currentClock)ResourceRecovery.SettleCurrent(world,now);else ResourceRecovery.Settle(world,now);
   Project(new MineCommandCommit{Mode=MineMode.Normal},account.Mine!,world,timing);account.World=world.ToByteArray();
   var receipt=new MineWeeklyReceipt(WeeklyFormat,Catalog.SourceSha256,account.AccountId,now.ToUnixTimeMilliseconds(),cutoff,before,Copy(account.Mine!),timing,points,mail?.ToByteArray());
   var operation=new OperationRecord{ReceiptFormat=WeeklyFormat,RequestSha256=FormationReceiptPolicy.Hash(Encoding.UTF8.GetBytes(key)),CommittedAtMs=receipt.AtMs,Response=Bytes(receipt.After),MineWeeklyReceipt=receipt};
   data.Operations.Add(key,operation);FormationReceiptPolicy.AddCurrent(data,key,operation);
  }
 }
 private static void ResetWeek(MineAccountState state,DateTimeOffset now,MineTitleTimingCapture timing)
 {
  foreach(var kind in Enum.GetValues<MineMeterKind>())state.Meters[kind]=MineRules.SettleMeter(kind,state.Meters[kind],now.ToUnixTimeMilliseconds(),timing.Segments[kind]);
  var calendar=MineStorage.Calendar(now);state.WeekId=calendar.Week;state.BusinessDay=calendar.Day;
  state.Band=0;state.Normal=null;state.High=null;state.HighParentGeneration="";state.ActiveMap=MineMapKind.Normal;state.HighAbandoned=false;state.HighExitClaimed=false;state.Completed=false;state.HighestCompletedFloor=0;state.HighestReachedAtMs=0;state.StorePurchases.Clear();
  foreach(var kind in Enum.GetValues<MineMeterKind>())state.PurchasedToday[kind]=0;
 }
 private MailEntry? WeeklyMail(ulong owner,MineAccountState before,IEnumerable<MineRankPoint> points,long cutoff)
 {
  if(before.Band==0||before.HighestCompletedFloor==0)return null;
  var board=MineRankingPolicy.Order(points,before.WeekId,before.Band);var rank=Array.FindIndex(board,x=>x.AccountId==owner)+1;
  if(rank==0)throw new InvalidDataException("Mine positive score owner is absent from the actual frozen board.");
  var award=MineRankingPolicy.Award(Catalog,rank);if(award is null)return null;
  var mail=new MailEntry{MailId=MineRankingPolicy.MailId(before.WeekId,before.Band,owner),Category=MailCategory.System,
   Title="矿洞每周排名奖励",Content=$"本地矿洞{before.WeekId}周第{before.Band}组，真实通关{before.HighestCompletedFloor}层，第{rank}名。源行{award.SourceOrder}完整奖励，长期保留。",CreatedAtMs=checked((ulong)cutoff),ExpiresAtMs=BeastService.PermanentRankMailExpiryMs};
  mail.Attachments.Add(award.BandRewards[(int)before.Band].Select(r=>new MailAttachment{RewardType=r.RewardType,DefinitionId=r.RewardType==81?50025u:r.DefineId,Quantity=checked((ulong)r.Count)}));return mail;
 }
 public static void ValidateWeeklyReceipt(string key,OperationRecord operation)
 {
  var r=operation.MineWeeklyReceipt??throw new InvalidDataException("Mine weekly source receipt is absent.");
  if(operation.ReceiptFormat!=WeeklyFormat||r.Version!=WeeklyFormat||r.SourceSha256!=MineStorage.SourceSha256||r.AccountId==0||key!=WeeklyKey(r.AccountId,r.Before.WeekId)||operation.RequestSha256!=FormationReceiptPolicy.Hash(Encoding.UTF8.GetBytes(key))||r.AtMs!=operation.CommittedAtMs||r.CutoffMs!=MineRankingPolicy.WeekStart(r.Before.WeekId).AddDays(7).ToUnixTimeMilliseconds()||r.AtMs<r.CutoffMs||r.After.WeekId!=MineStorage.Calendar(DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs)).Week||!operation.Response.SequenceEqual(Bytes(r.After)))throw new InvalidDataException("Mine weekly owner,time,week,source or protected result differs.");
  var expected=new OperationRecord{ReceiptFormat=WeeklyFormat,RequestSha256=operation.RequestSha256,CommittedAtMs=r.AtMs,Response=Bytes(r.After),MineWeeklyReceipt=r,GuildWarIncomePrefix=operation.GuildWarIncomePrefix};
  if(!Bytes(operation).SequenceEqual(Bytes(expected)))throw new InvalidDataException("Mine weekly operation has unrelated metadata.");
 }
 public static void RequireMineMail(SaveData data,ulong account,MailEntry mail)
 {
  var matches=data.Operations.Where(x=>x.Value.MineWeeklyReceipt?.AccountId==account&&x.Value.MineWeeklyReceipt.Mail is not null).Where(x=>MailEntry.Parser.ParseFrom(x.Value.MineWeeklyReceipt!.Mail).MailId==mail.MailId).ToArray();
  VerifyMineMail(account,mail,matches,data.FormationReceiptAudit?.CurrentReceipts ?? []);
 }
 internal static Action<ulong, MailEntry> CreateMailVerifier(SaveData data)
 {
  var sources = data.Operations.Where(row => row.Value.MineWeeklyReceipt?.Mail is not null)
   .ToLookup(row => (row.Value.MineWeeklyReceipt!.AccountId, MailEntry.Parser.ParseFrom(row.Value.MineWeeklyReceipt.Mail!).MailId));
  var receipts = data.FormationReceiptAudit?.CurrentReceipts.ToLookup(row => row.OperationKey, StringComparer.Ordinal);
  return (account, mail) =>
  {
   var matches = sources[(account, mail.MailId)].Take(2).ToArray();
   VerifyMineMail(account, mail, matches, matches.Length == 1 && receipts is not null ? receipts[matches[0].Key] : []);
  };
 }
 private static void VerifyMineMail(ulong account, MailEntry mail, KeyValuePair<string, OperationRecord>[] matches, IEnumerable<LegacyFormationReceipt> receipts)
 {
  if(matches.Length!=1)throw new InvalidDataException("Mine gold mail has no unique protected real weekly source.");
  if(!receipts.Any(x=>x.AccountId==account&&x.OperationKey==matches[0].Key&&x.RecordSha256==FormationReceiptPolicy.RecordHash(matches[0].Value)))throw new InvalidDataException("Mine gold mail lacks its actual signed registry entry.");
  ValidateWeeklyReceipt(matches[0].Key,matches[0].Value);var actual=mail.Clone();actual.Read=false;actual.Claimed=false;
  if(!actual.ToByteArray().SequenceEqual(matches[0].Value.MineWeeklyReceipt!.Mail!))throw new InvalidDataException("Mine weekly mail differs from its protected complete source attachments.");
 }
 private void ValidateWeeklySource(SaveData data,string key,OperationRecord operation)
 {
  ValidateWeeklyReceipt(key,operation);var r=operation.MineWeeklyReceipt!;
  var points=new List<MineRankPoint>();
  foreach(var current in data.Accounts.Where(x=>x.Mine is not null&&x.Mine.ActivatedAtMs<r.CutoffMs))
  {
   var state=data.FormationReceiptAudit!.Mine!.Accounts.SingleOrDefault(x=>x.AccountId==current.AccountId)?.Initial??MineStorage.Initial(DateTimeOffset.FromUnixTimeMilliseconds(current.Mine!.ActivatedAtMs));
   foreach(var row in data.FormationReceiptAudit.CurrentReceipts.Where(x=>x.AccountId==current.AccountId))
   {var op=data.Operations[row.OperationKey];if(op.CommittedAtMs>=r.CutoffMs)continue;if(op.MineReceipt is{} action)state=action.After;if(op.MineWeeklyReceipt is{} week)state=week.After;}
   if(state.WeekId==r.Before.WeekId)points.Add(new(current.AccountId,state.WeekId,state.Band,state.HighestCompletedFloor,state.HighestReachedAtMs));
  }
  if(!Bytes(points.OrderBy(x=>x.AccountId).ToArray()).SequenceEqual(Bytes(r.RankPoints)))throw new InvalidDataException("Mine weekly ranks differ from actual protected pre-cutoff account progress.");
  var account=Copy(WorldService.RequireAccount(data,r.AccountId));account.Mine=Copy(r.Before);
  var timing=MineTitleTiming.CaptureInTransaction(data,account,r.Before.Meters.Values.Min(x=>x.SettledAtMs),r.AtMs,key);
  if(!Bytes(timing).SequenceEqual(Bytes(r.Timing)))throw new InvalidDataException("Mine weekly timing differs from preceding real title history.");
  ResetWeek(account.Mine,DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs),timing);
  var mail=WeeklyMail(r.AccountId,r.Before,r.RankPoints,r.CutoffMs);
  if(!Bytes(account.Mine).SequenceEqual(Bytes(r.After))||(mail is null)!=(r.Mail is null)||mail is not null&&!mail.ToByteArray().SequenceEqual(r.Mail!))throw new InvalidDataException("Mine weekly reset or full award differs from approved source execution.");
  if(mail is not null)RequireMineMail(data,r.AccountId,WorldService.ReadSavedWorld(WorldService.RequireAccount(data,r.AccountId)).Mailbox.Baseline.Mails.Single(x=>x.MailId==mail.MailId));
 }
}
