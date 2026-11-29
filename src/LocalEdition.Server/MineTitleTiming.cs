using DLHH.Protocol.Title.V1;
using Google.Protobuf;
namespace LocalEdition.Server;

public sealed record MineMeterPolicy(int Cap,decimal CooldownReduction);
public sealed record MineTitleTimingCapture(string TitleSourceSha256,string TitlePolicySha256,IReadOnlyList<string> TitleOperationKeys,
 IReadOnlyDictionary<MineMeterKind,IReadOnlyList<MineMeterSegment>> Segments,IReadOnlyDictionary<MineMeterKind,MineMeterPolicy> Current,TitleState FrozenTitleState);

// Recovery replays the signed actual title chronology, including expiry while offline.
// Historical Mine replay supplies its own operation key to exclude later same-millisecond title writes.
public static class MineTitleTiming
{
 public static MineTitleTimingCapture Capture(SaveData data,AccountRecord account,long fromMs,long toMs,string? beforeOperationKey=null)
 {
  FormationReceiptPolicy.RequireCurrent(data);
  return CaptureInTransaction(data,account,fromMs,toMs,beforeOperationKey);
 }
 // Only owning store callbacks or source replay that has already validated this same root may use the core.
 internal static MineTitleTimingCapture CaptureInTransaction(SaveData data,AccountRecord account,long fromMs,long toMs,string? beforeOperationKey=null)
  =>CaptureCore(data,account,fromMs,toMs,beforeOperationKey,liveState:null);

 internal static MineTitleTimingCapture CaptureCurrentInTransaction(SaveData data,AccountRecord account,DateTimeOffset now)
 {
  var state=account.Mine??throw new InvalidDataException("Activated Mine role state is absent.");
  return CaptureCore(data,account,state.Meters.Values.Min(x=>x.SettledAtMs),now.ToUnixTimeMilliseconds(),beforeOperationKey:null,liveState:state);
 }

 private static MineTitleTimingCapture CaptureCore(SaveData data,AccountRecord account,long fromMs,long toMs,string? beforeOperationKey,MineAccountState? liveState)
 {
  TitleService.ValidateState(data);
  var activation=data.FormationReceiptAudit!.Titles??throw new InvalidDataException("Mine timing requires explicitly activated real title history.");
  if(account.Titles is null||fromMs<activation.AtMs||(liveState is null&&toMs<fromMs))throw new InvalidDataException("Mine title interval is before activation or reverses the actual clock.");
  var audit=data.FormationReceiptAudit.CurrentReceipts;
  var cutoff=beforeOperationKey is null?audit.Length:Array.FindIndex(audit,x=>x.OperationKey==beforeOperationKey);
  if(cutoff<0)throw new InvalidDataException("Historical mine timing cutoff is absent from the protected operation registry.");
  var transitions=audit.Take(cutoff).Where(x=>x.AccountId==account.AccountId)
   .Select(x=>(x.OperationKey,Transition:TitleService.FrozenTransition(data.Operations[x.OperationKey])))
   .Where(x=>x.Transition is not null).ToArray();
  var keys=transitions.Select(x=>x.OperationKey).ToArray();
  var imported=activation.Accounts.SingleOrDefault(x=>x.AccountId==account.AccountId);
  var first=new TitleState(TitleRulesCatalog.Version,imported is null?new TitleBaseline().ToByteArray():imported.RawBaseline.ToArray());
  var states=new List<(long At,TitleState State)>{(activation.AtMs,first)};
  foreach(var item in transitions)
  {
   var transition=item.Transition!;
   if(transition.AtMs<states[^1].At)throw new InvalidDataException("Actual title chronology moved backward; Mine cannot infer an ordering.");
   states.Add((transition.AtMs,transition.After));
  }
  TitleState At(long time)=>states.Last(x=>x.At<=time).State;
  var titleAt=states[^1].At;
  if(liveState is not null)
  {
   var meterAt=liveState.Meters.Values.Max(x=>x.SettledAtMs);
   var durableAt=Math.Max(meterAt,titleAt);
   if(toMs<durableAt)
   {
    MineStorage.ValidateState(data);
    foreach(var (kind,meter) in liveState.Meters)MineRules.ValidateMeter(kind,meter);
    throw new DurableClockBehindException(meterAt>=titleAt?"Mine meter recovery":"Mine title history",toMs,durableAt);
   }
  }
  if(titleAt>toMs)throw new InvalidDataException("Mine capture clock precedes the actual latest title operation.");
  var boundaries=new SortedSet<long>{fromMs,toMs};
  for(var index=0;index<states.Count;index++)
  {
   var state=states[index];
   if(state.At>fromMs&&state.At<toMs)boundaries.Add(state.At);
   var start=Math.Max(fromMs,state.At);var end=index+1<states.Count?Math.Min(toMs,states[index+1].At):toMs;
   if(end>start)foreach(var expiry in TitleEffects.ChangeTimes(state.State,start,end))boundaries.Add(expiry);
  }
  var rules=new TitleRulesCatalog();var times=boundaries.ToArray();
  MineMeterPolicy Policy(MineMeterKind kind,long at)
  {
   var context=TitleEffects.Capture(account.AccountId,At(at),DateTimeOffset.FromUnixTimeMilliseconds(at));
   var bonus=TitleEffects.MineModifiers(context);var dig=kind is MineMeterKind.NormalDig or MineMeterKind.HighDig;
   return new(checked(10+(dig?(int)bonus.MaximumDigsAddition:0)),(dig?bonus.DigCooldownReductionBasisPoints:bonus.BattleCooldownReductionBasisPoints)/10000m);
  }
  var segments=Enum.GetValues<MineMeterKind>().ToDictionary(kind=>kind,kind=>(IReadOnlyList<MineMeterSegment>)times.Zip(times.Skip(1)).Select(pair=>{var policy=Policy(kind,pair.First);return new MineMeterSegment(pair.First,pair.Second,policy.Cap,policy.CooldownReduction);}).ToArray());
  var current=Enum.GetValues<MineMeterKind>().ToDictionary(kind=>kind,kind=>Policy(kind,toMs));
  return new(rules.SourceSha256,rules.PolicySha256,keys,segments,current,At(toMs));
 }
}
