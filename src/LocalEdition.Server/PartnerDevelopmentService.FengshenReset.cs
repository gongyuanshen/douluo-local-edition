using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
namespace LocalEdition.Server;
public sealed partial class PartnerDevelopmentService
{
 public const string FengshenResetFormat="personal-fengshen-reset-v1";
 private sealed record FsPreview(ulong AccountId,ulong HeroId,long Expires,string Fingerprint);
 private sealed record FsReceipt(string RuleVersion,byte[] Request,byte[] Response,HeartMethodProgress? Heart,SoulCoreProgress? Core,TitleState? Titles);
 private static void FsRequest(ExecutePartnerDevelopmentRequest r)
 {
  var expected=new ExecutePartnerDevelopmentRequest{OperationId=r.OperationId,HeroInstanceId=r.HeroInstanceId,Action=r.Action,ResetPreviewToken=r.ResetPreviewToken};
  if(!expected.Equals(r)||r.OperationId.Length!=16||r.HeroInstanceId<=1||(r.Action==PartnerDevelopmentAction.FengshenResetPreview?r.ResetPreviewToken.Length!=0:r.ResetPreviewToken.Length==0))throw Reject(ResultCode.BadPayload,"Invalid fengshen reset fields or operation identity.");
 }
 private void FsEligible(HeroSummary h,uint level)
 {
  var d=growth.Partners.ByDefinition(h.HeroDefinitionId);
  if(!d.IsFengshenAllowed||d.Color is not(5 or 6)||level<80||h.BreakthroughLevel<8||h.AscensionLevel==0)throw Reject(ResultCode.UnsupportedCommand,"Fengshen reset requires ordinary orange/red, player80, breakthrough8 and ascension1 or higher.");
  if(h.GoldAdvanced||h.SoulSpirits.Count!=0)throw Reject(ResultCode.UnsupportedCommand,"Soul-spirit or gold cultivation prevents fengshen reset.");
 }
 private ExecutePartnerDevelopmentResponse ExecuteFengshenReset(ulong accountId,ExecutePartnerDevelopmentRequest r)
 {
  FsRequest(r);
  if(r.Action==PartnerDevelopmentAction.FengshenResetPreview)
  {
   var data=store.Read();FormationReceiptPolicy.RequireCurrent(data);var (_,w,h,p,_)=heroes.ReadRole(data,accountId,r.HeroInstanceId);FsEligible(h,w.Profile.Baseline.Role.Level);
   var claims=FsClaims(data,accountId,h);FsValidateSourceCosts(data,claims);var refunds=FsRefunds(data,claims);var result=new ExecutePartnerDevelopmentResponse{OperationId=r.OperationId,Action=r.Action};result.ResetRefunds.Add(refunds);result.ResetCosts.Add(FsFee());
   var bytes=JsonSerializer.SerializeToUtf8Bytes(new FsPreview(accountId,h.HeroInstanceId,clock.GetUtcNow().AddMinutes(5).ToUnixTimeMilliseconds(),FsFingerprint(h,claims)));
   result.ResetPreviewToken=Convert.ToBase64String(bytes.Concat(HMACSHA256.HashData(data.TicketSigningKey,bytes)).ToArray());Reconcile(result,w,p);return result;
  }
  var key=Key(accountId,228,r.OperationId);var hash=Hash(r.ToByteArray());
  return store.Commit(data=>{
   var now=clock.GetUtcNow();FormationReceiptPolicy.RequireCurrent(data);var (account,w,h,p,_)=heroes.ReadRole(data,accountId,r.HeroInstanceId,projectionTime:now);
   if(data.Operations.TryGetValue(key,out var old)){
    if(old.RequestSha256!=hash)throw Reject(ResultCode.RequestConflict,"Reset operation identity has different parameters.");ValidateFengshenResetCommitted(data,old,r.OperationId,accountId);
    var replay=ExecutePartnerDevelopmentResponse.Parser.ParseFrom(JsonSerializer.Deserialize<FsReceipt>(old.Response)!.Response);Reconcile(replay,w,p);replay.Replayed=true;return replay;
   }
   FsEligible(h,w.Profile.Baseline.Role.Level);var claims=FsClaims(data,accountId,h);FsValidateSourceCosts(data,claims);var quote=FsReadPreview(data,r.ResetPreviewToken,now);
   if(quote.AccountId!=accountId||quote.HeroId!=h.HeroInstanceId||quote.Fingerprint!=FsFingerprint(h,claims))throw Reject(ResultCode.RequestConflict,"Reset quote is stale or belongs to another target.");
   var capture=PartnerInvestmentLedger.Capture(account,h.HeroInstanceId,w,p);var diamond=w.Wallet.Baseline.Currencies.Single(x=>x.CurrencyId==3);
   if(diamond.Balance<1000)throw Reject(ResultCode.ItemNotEnough,"Fengshen reset requires1000 diamonds.");diamond.Balance-=1000;
   var refunds=FsRefunds(data,claims);foreach(var reward in refunds){var item=w.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==reward.DefinitionId);if(item is null){item=new ItemStack{ItemId=reward.DefinitionId};w.Inventory.Baseline.Items.Add(item);}item.Quantity=checked(item.Quantity+reward.Quantity);}
   h.AscensionLevel=0;growth.ApplyFormation(w,p,HeartMethodService.Context(account,now));
   var result=new ExecutePartnerDevelopmentResponse{OperationId=r.OperationId,Action=r.Action};result.ResetRefunds.Add(refunds);result.ResetCosts.Add(FsFee());result.ItemStacks.Add(refunds.Select(x=>new ItemStack{ItemId=x.DefinitionId}));Reconcile(result,w,p);
   account.World=w.ToByteArray();account.PartnerState=p.ToByteArray();var record=new OperationRecord{ReceiptFormat=FengshenResetFormat,RequestSha256=hash,CommittedAtMs=now.ToUnixTimeMilliseconds(),Response=JsonSerializer.SerializeToUtf8Bytes(new FsReceipt(FengshenResetFormat,r.ToByteArray(),result.ToByteArray(),account.HeartMethods,account.SoulCore,account.Titles))};
   data.Operations.Add(key,record);PartnerInvestmentLedger.Seal(data,key,capture,"FengshenResetConfirm",FengshenResetFormat,claims:claims,exactCosts:[new(95,0,1000,false)]);ValidateFengshenResetCommitted(data,record,r.OperationId,accountId);return result;
  });
 }
 private static FsPreview FsReadPreview(SaveData data,string token,DateTimeOffset now)
 {
  byte[] bytes;try{bytes=Convert.FromBase64String(token);}catch(FormatException){throw Reject(ResultCode.BadPayload,"Invalid reset quote encoding.");}
  if(bytes.Length<=32||!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(data.TicketSigningKey,bytes.AsSpan(0,bytes.Length-32)),bytes.AsSpan(bytes.Length-32)))throw Reject(ResultCode.BadPayload,"Invalid reset quote signature.");
  FsPreview? quote;try{quote=JsonSerializer.Deserialize<FsPreview>(bytes.AsSpan(0,bytes.Length-32));}catch(JsonException){throw Reject(ResultCode.BadPayload,"Invalid reset quote payload.");}
  if(quote is null||quote.Expires<=now.ToUnixTimeMilliseconds())throw Reject(ResultCode.RequestConflict,"Reset quote expired.");return quote;
 }
 private static string FsFingerprint(HeroSummary h,PartnerInvestmentClaim[] claims)=>Hash(h.ToByteArray().Concat(JsonSerializer.SerializeToUtf8Bytes(claims)).Concat(System.Text.Encoding.UTF8.GetBytes(FengshenResetFormat)).ToArray());
 private static ResourceRewardSummary FsFee()=>new(){RewardType=95,Quantity=1000};
 private static ResourceRewardSummary[] FsRefunds(SaveData data,PartnerInvestmentClaim[] claims)=>claims.Where(x=>x.Disposition=="Refunded").Select(x=>{var c=data.Operations[x.OriginalOperationKey].PartnerInvestment!.Costs[x.CostIndex];if(c.RewardType!=4)throw new InvalidDataException("Invalid fengshen refund type.");return new ResourceRewardSummary{RewardType=4,DefinitionId=c.DefinitionId,Quantity=x.Quantity};}).GroupBy(x=>x.DefinitionId).OrderBy(x=>x.Key).Select(x=>new ResourceRewardSummary{RewardType=4,DefinitionId=x.Key,Quantity=x.Aggregate(0UL,(sum,y)=>checked(sum+y.Quantity))}).ToArray();
 // Only the fengshen cursor is required; unrelated legacy cultivation is not a refund proof.
 private static PartnerInvestmentClaim[] FsClaims(SaveData data,ulong account,HeroSummary target,string? stop=null)
 {
  uint cursor=0;uint? identity=null;var paid=new Dictionary<string,PartnerInvestmentProof>();var used=new Dictionary<(string,int),ulong>();
  foreach(var (key,record) in PartnerInvestmentLedger.CurrentHistory(data)){
   if(key==stop)break;var proof=record.PartnerInvestment;
   if(proof is not null&&proof.AccountId==account&&proof.HeroInstanceId==target.HeroInstanceId&&proof.Kind is "FengshenUpgrade" or "FengshenResetConfirm"){
    var b=All(EnterWorldResponse.Parser.ParseFrom(proof.WorldBefore)).Single(x=>x.HeroInstanceId==target.HeroInstanceId);var a=All(EnterWorldResponse.Parser.ParseFrom(proof.WorldAfter)).Single(x=>x.HeroInstanceId==target.HeroInstanceId);
    identity??=b.HeroDefinitionId;if(b.HeroDefinitionId!=identity||a.HeroDefinitionId!=identity||b.AscensionLevel!=cursor)throw new InvalidDataException("Fengshen actual history is missing or discontinuous; historical investment cannot be inferred.");
    if(proof.Kind=="FengshenUpgrade"){
     if(a.AscensionLevel!=cursor+1)throw new InvalidDataException("Invalid actual fengshen step.");paid.Add(key,proof);
    }else if(a.AscensionLevel!=0)throw new InvalidDataException("Fengshen reset cursor is invalid.");cursor=a.AscensionLevel;
   }
   if(proof is{Kind:HeroMirrorService.Kind}&&proof.AccountId==account&&proof.HeroInstanceId==target.HeroInstanceId&&identity is not null)identity=HeroMirrorService.Target(proof);if(record.PartnerRecovery is {} recovery&&recovery.AccountId==account){var restored=recovery.Plan.CreatedHeroes.Select(HeroSummary.Parser.ParseFrom).SingleOrDefault(x=>x.HeroInstanceId==target.HeroInstanceId);if(restored is not null&&restored.AscensionLevel==0)cursor=0;}

   foreach(var c in record.PartnerInvestment?.Claims??[])used[(c.OriginalOperationKey,c.CostIndex)]=checked(used.GetValueOrDefault((c.OriginalOperationKey,c.CostIndex))+c.Quantity);
   foreach(var c in record.PartnerRecovery?.Plan.Claims??[])used[(c.OriginalOperationKey,c.CostIndex)]=checked(used.GetValueOrDefault((c.OriginalOperationKey,c.CostIndex))+c.Quantity);
  }
  if(cursor!=target.AscensionLevel||identity is{} last&&last!=target.HeroDefinitionId)throw new InvalidDataException("Fengshen state lacks continuous actual0-to-N investment evidence.");
  return paid.SelectMany(x=>x.Value.Costs.Select((c,i)=>new PartnerInvestmentClaim(x.Key,i,checked(c.Quantity-used.GetValueOrDefault((x.Key,i))),c.RewardType==52?"ConsumedWithoutRefund":"Refunded"))).Where(x=>x.Quantity>0).OrderBy(x=>x.OriginalOperationKey,StringComparer.Ordinal).ThenBy(x=>x.CostIndex).ToArray();
 }
 private static bool FsSame<T>(T a,T b)=>JsonSerializer.SerializeToUtf8Bytes(a).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(b));
 public static void ValidateFengshenResetCommitted(SaveData data,OperationRecord record,ByteString operationId,ulong accountId)
 {
  var audit=JsonSerializer.Deserialize<FsReceipt>(record.Response)??throw new InvalidDataException("Missing reset receipt.");var r=ExecutePartnerDevelopmentRequest.Parser.ParseFrom(audit.Request);FsRequest(r);var result=ExecutePartnerDevelopmentResponse.Parser.ParseFrom(audit.Response);var p=record.PartnerInvestment??throw new InvalidDataException("Missing reset investment proof.");
  if(record.ReceiptFormat!=FengshenResetFormat||audit.RuleVersion!=FengshenResetFormat||record.RequestSha256!=Hash(audit.Request)||r.Action!=PartnerDevelopmentAction.FengshenResetConfirm||r.OperationId!=operationId||result.OperationId!=operationId||result.Action!=r.Action||result.Replayed||p.AccountId!=accountId||p.HeroInstanceId!=r.HeroInstanceId||p.Kind!="FengshenResetConfirm"||p.SourceRule!=FengshenResetFormat||!result.ResetCosts.SequenceEqual(new[]{FsFee()}))throw new InvalidDataException("Reset receipt identity/action/source/fee mismatch.");
  var before=EnterWorldResponse.Parser.ParseFrom(p.WorldBefore);var after=EnterWorldResponse.Parser.ParseFrom(p.WorldAfter);var b=All(before).Single(x=>x.HeroInstanceId==r.HeroInstanceId);var a=All(after).Single(x=>x.HeroInstanceId==r.HeroInstanceId);
  var key=$"{accountId}/228/{Convert.ToHexString(operationId.Span)}";var claims=FsClaims(data,accountId,b,key);
  if(b.AscensionLevel==0||a.AscensionLevel!=0||b.SoulSpirits.Count!=0||b.GoldAdvanced||!FsSame(claims,p.Claims)||!result.ResetRefunds.SequenceEqual(FsRefunds(data,claims)))throw new InvalidDataException("Reset history/claims/refunds or cultivation cursor mismatch.");
  byte[] token;try{token=Convert.FromBase64String(r.ResetPreviewToken);}catch(FormatException e){throw new InvalidDataException("Invalid committed reset quote.",e);}
  if(token.Length<=32||!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(data.TicketSigningKey,token.AsSpan(0,token.Length-32)),token.AsSpan(token.Length-32)))throw new InvalidDataException("Committed reset quote signature differs.");
  var quote=JsonSerializer.Deserialize<FsPreview>(token.AsSpan(0,token.Length-32))??throw new InvalidDataException("Missing quote.");
  if(quote.AccountId!=accountId||quote.HeroId!=b.HeroInstanceId||quote.Expires<=record.CommittedAtMs||quote.Fingerprint!=FsFingerprint(b,claims))throw new InvalidDataException("Committed reset quote differs from original target and claims.");
  var expectedResponse=new ExecutePartnerDevelopmentResponse{OperationId=r.OperationId,Action=r.Action};expectedResponse.ResetCosts.Add(FsFee());expectedResponse.ResetRefunds.Add(FsRefunds(data,claims));expectedResponse.ItemStacks.Add(expectedResponse.ResetRefunds.Select(x=>new ItemStack{ItemId=x.DefinitionId}));Reconcile(expectedResponse,after,GetPartnerDevelopmentStateResponse.Parser.ParseFrom(p.PartnersAfter));
  if(!expectedResponse.Equals(result))throw new InvalidDataException("Reset response differs from authoritative committed result.");
  if(b.HeroInstanceId!=a.HeroInstanceId||b.HeroDefinitionId!=a.HeroDefinitionId||b.Level!=a.Level||b.Experience!=a.Experience||b.BreakthroughLevel!=a.BreakthroughLevel||b.StarLevel!=a.StarLevel||b.DestinyLevel!=a.DestinyLevel||b.DestinyProgress!=a.DestinyProgress||b.DestinyDay!=a.DestinyDay||b.AwakeningLevel!=a.AwakeningLevel||!b.AwakeningItemIds.SequenceEqual(a.AwakeningItemIds)||!b.Promotions.SequenceEqual(a.Promotions)||b.SpecialTrainingLocked!=a.SpecialTrainingLocked||b.RecoveryBlocked!=a.RecoveryBlocked||a.GoldAdvanced||a.SoulSpirits.Count!=0)throw new InvalidDataException("Reset changed unrelated cultivation.");
 }
 private void FsValidateSourceCosts(SaveData data,PartnerInvestmentClaim[] claims)
 {
   foreach(var claim in claims){var original=data.Operations[claim.OriginalOperationKey].PartnerInvestment!;var bh=All(EnterWorldResponse.Parser.ParseFrom(original.WorldBefore)).Single(x=>x.HeroInstanceId==original.HeroInstanceId);var d=growth.Partners.ByDefinition(bh.HeroDefinitionId);var row=growth.Partners.Fengshen(d.Id,bh.AscensionLevel+1);var costs=new[]{new PartnerPaidCost(4,row.ItemId,row.ItemCost,true),new PartnerPaidCost(4,d.FragmentId,row.FragmentCost,true),new PartnerPaidCost(52,0,row.CoinCost,true)}.OrderBy(x=>x.RewardType==4?0:1).ThenBy(x=>x.DefinitionId).ToArray();if(!FsSame(costs,original.Costs))throw new InvalidDataException("Original fengshen costs differ from source row.");}
 }
 public static void ValidateFengshenResetState(SaveData data,ulong account,EnterWorldResponse world)
 {
  var touched=PartnerInvestmentLedger.CurrentHistory(data).Where(x=>x.Value.ReceiptFormat==FengshenResetFormat&&x.Value.PartnerInvestment!.AccountId==account).Select(x=>x.Value.PartnerInvestment!.HeroInstanceId).ToHashSet();
  foreach(var hero in All(world).Where(x=>touched.Contains(x.HeroInstanceId)))_=FsClaims(data,account,hero);
 }
 public void ValidateFengshenResetSourceReceipts(SaveData data)
 {
  foreach(var (key,record) in PartnerInvestmentLedger.CurrentHistory(data).Where(x=>x.Value.ReceiptFormat==FengshenResetFormat)){
   var p=record.PartnerInvestment!;ValidateFengshenResetCommitted(data,record,ByteString.CopyFrom(Convert.FromHexString(key.Split('/')[2])),p.AccountId);
   FsValidateSourceCosts(data,p.Claims);
   var world=EnterWorldResponse.Parser.ParseFrom(p.WorldBefore);var partners=GetPartnerDevelopmentStateResponse.Parser.ParseFrom(p.PartnersBefore);var audit=JsonSerializer.Deserialize<FsReceipt>(record.Response)!;var account=new AccountRecord{AccountId=p.AccountId,Username="frozen-fengshen-reset",PasswordSalt=[],PasswordHash=[],ResumeCredential=[],RegistrationId=[],RegistrationRequestHash="",World=p.WorldBefore,PartnerState=p.PartnersBefore,HeartMethods=audit.Heart,SoulCore=audit.Core,Titles=audit.Titles};var h=All(world).Single(x=>x.HeroInstanceId==p.HeroInstanceId);FsEligible(h,world.Profile.Baseline.Role.Level);
   world.Wallet.Baseline.Currencies.Single(x=>x.CurrencyId==3).Balance=checked(world.Wallet.Baseline.Currencies.Single(x=>x.CurrencyId==3).Balance-1000);
   foreach(var refund in FsRefunds(data,p.Claims)){var item=world.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==refund.DefinitionId);if(item is null){item=new ItemStack{ItemId=refund.DefinitionId};world.Inventory.Baseline.Items.Add(item);}item.Quantity=checked(item.Quantity+refund.Quantity);}
   h.AscensionLevel=0;growth.ApplyFormation(world,partners,HeartMethodService.Context(account,DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs)));
   if(!world.ToByteArray().SequenceEqual(p.WorldAfter)||!partners.ToByteArray().SequenceEqual(p.PartnersAfter))throw new InvalidDataException("Reset full source replay differs from frozen world/partner result.");
  }
 }
}
