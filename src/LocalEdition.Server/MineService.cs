using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Mine.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
namespace LocalEdition.Server;

public sealed record MineReceipt(string Version,string SourceSha256,ulong AccountId,long AtMs,byte[] Request,byte[] Response,
 MineAccountState Before,MineAccountState After,byte[] BeforeWorld,byte[] AfterWorld,byte[] BeforePartners,byte[] AfterPartners,
 MineTitleTimingCapture Timing,IReadOnlyList<MineMapState> GeneratedMaps,SeaTrialBattleEvidence? Battle,
 HeartMethodProgress? HeartBefore,SoulCoreProgress? CoreBefore,SoulCoreBattleRoleInputs? RoleInputs);

public sealed partial class MineService
{
 public const string ReceiptFormat="mine-complete-source-transaction-v1";
 private readonly LocalStore _store;private readonly TimeProvider _clock;private readonly MineRules _rules;
 private readonly MineBattleCatalog _enemies;private readonly DungeonService _battle;private readonly AcquisitionRewards _grants;
 private readonly Func<MineMapRequest,byte[]> _seed;private readonly Func<int,int> _draw;
 private readonly Lazy<TitleService> _publicationTitles;
 public MineCatalog Catalog {get;}
 public MineService(LocalStore store,TimeProvider clock,string catalogRoot,Func<MineMapRequest,byte[]>? seed=null,Func<int,int>? draw=null)
 {
  _store=store;_clock=clock;Catalog=new(catalogRoot);_rules=new(Catalog);_enemies=new(Catalog);_grants=new(catalogRoot);
  _publicationTitles=new(()=>new(store,clock,catalogRoot));
  var dungeon=new DungeonCatalog(catalogRoot);var growth=new HeroGrowth(Path.Combine(catalogRoot,"formation-catalog.json"),Path.Combine(catalogRoot,"partner-development-catalog.json"));
  _battle=new(store,clock,dungeon,Path.Combine(catalogRoot,"ItemCatalog.bytes"),growth);
  _seed=seed??(_=>RandomNumberGenerator.GetBytes(32));_draw=draw??RandomNumberGenerator.GetInt32;
  foreach(var context in Catalog.Contexts.Values)ValidateRewards(context.ExitRewards.Concat(context.SilverRewards.SelectMany(x=>x)).Concat(context.GoldRewards.SelectMany(x=>x)).Concat(context.MonsterRewards.SelectMany(x=>x)));
  foreach(var offer in Catalog.StoreOffers)ValidateRewards([new(offer.ItemId,offer.ItemType,offer.Quantity)]);
 }
 public BattleResult Execute(ulong accountId,ExecuteMineCommandRequest request)
 {
  var context=MineProtocol.ReadContext(request,accountId);ValidateRequest(request);
  var hash=FormationReceiptPolicy.Hash(request.ToByteArray());var key=$"{accountId}/142/{Convert.ToHexString(request.OperationId.Span)}";
  var captured=_store.CommitPublished(accountId,data=>
  {
   FormationReceiptPolicy.RequireCurrent(data);var now=_clock.GetUtcNow();SettleDueInTransaction(data,now);var account=WorldService.RequireAccount(data,accountId);
   if(data.FormationReceiptAudit?.Mine is null||account.Mine is null)throw Reject("矿洞尚未显式备份启用。");
   var world=WorldService.ReadSavedWorld(account);
   if(data.Operations.TryGetValue(key,out var prior))
   {
    if(prior.ReceiptFormat!=ReceiptFormat||prior.RequestSha256!=hash)throw Reject("矿洞操作编号已用于不同参数。",ResultCode.RequestConflict);
    ValidateReceipt(key,prior);var response=BattleResult.Parser.ParseFrom(prior.Response);var commit=MineCommandCommit.Parser.ParseFrom(response.StateOps);
    var projected=Copy(account.Mine);var timing=MineTitleTiming.CaptureInTransaction(data,account,projected.Meters.Values.Min(x=>x.SettledAtMs),now.ToUnixTimeMilliseconds());Settle(projected,now,timing);
    ResourceRecovery.Settle(world,now);Project(commit,projected,world,timing);account.World=world.ToByteArray();commit.Replayed=true;response.StateOps=commit.ToByteString();return (Response:response,At:now);
   }
   if(world.Profile.Baseline.Role.Level<45)throw Reject("矿洞需要角色45级。");
   if(context.WeekId!=account.Mine.WeekId||context.NormalGeneration!=(account.Mine.Normal?.Identity.GenerationId??"")||context.HighGeneration!=(account.Mine.High?.Identity.GenerationId??""))throw Reject("矿洞地图已经变化，请刷新当前地图。",ResultCode.RequestConflict);
   if(context.Band is <1 or >3||account.Mine.Band!=0&&context.Band!=account.Mine.Band)throw Reject("本周矿洞分组已锁定，请刷新。");
   var before=Copy(account.Mine);var beforeWorld=world.ToByteArray();var beforePartners=account.PartnerState!.ToArray();
   var timingNow=MineTitleTiming.CaptureInTransaction(data,account,before.Meters.Values.Min(x=>x.SettledAtMs),now.ToUnixTimeMilliseconds());
   var role=request.Action==MineCommandAction.Battle?SoulCoreBattleRoleInputs.Capture(data,account):null;
   var heart=account.HeartMethods is null?null:Copy(account.HeartMethods);var core=account.SoulCore is null?null:SoulCoreService.Copy(account.SoulCore);
   var result=Apply(data,account,world,request,context,now,timingNow,null,null,null,useHomeEquipmentIndex:true);account.World=world.ToByteArray();
   var receipt=new MineReceipt(ReceiptFormat,Catalog.SourceSha256,accountId,now.ToUnixTimeMilliseconds(),request.ToByteArray(),result.Response.ToByteArray(),before,Copy(account.Mine),beforeWorld,account.World,beforePartners,account.PartnerState!,timingNow,result.Maps,result.Battle,heart,core,role);
   var record=new OperationRecord{ReceiptFormat=ReceiptFormat,RequestSha256=hash,CommittedAtMs=receipt.AtMs,Response=receipt.Response,MineReceipt=receipt};
   data.Operations.Add(key,record);FormationReceiptPolicy.AddCurrent(data,key,record);return (Response:result.Response,At:now);
  },(data,result,stamp)=>
  {
   var response=result.Response;var at=result.At;
   var account=WorldService.RequireAccount(data,accountId);var current=WorldService.ReadSavedWorld(account);
   var projected=Copy(account.Mine!);var timing=MineTitleTiming.CaptureInTransaction(data,account,projected.Meters.Values.Min(x=>x.SettledAtMs),at.ToUnixTimeMilliseconds());Settle(projected,at,timing);ResourceRecovery.Settle(current,at);
   var commit=MineCommandCommit.Parser.ParseFrom(response.StateOps);ProjectCurrent(commit,projected,current,timing);response.StateOps=ByteString.CopyFrom(MinePublicationProtocol.Stamp(commit,projected,stamp,at));return _publicationTitles.Value.PublishMine(data,accountId,response,142,stamp,at);
  });
  return BattleResult.Parser.ParseFrom(captured.Payload.Span);
 }
 private (BattleResult Response,IReadOnlyList<MineMapState> Maps,SeaTrialBattleEvidence? Battle) Apply(SaveData history,AccountRecord account,EnterWorldResponse world,ExecuteMineCommandRequest request,MineRequestContext context,DateTimeOffset now,MineTitleTimingCapture timing,IReadOnlyList<MineMapState>? frozenMaps,SeaTrialBattleEvidence? frozenBattle,SoulCoreBattleRoleInputs.HistorySelection? roleHistory,bool useHomeEquipmentIndex=false)
 {
  var state=account.Mine!;Settle(state,now,timing);ResourceRecovery.Settle(world,now);
  var maps=new List<MineMapState>();var rewards=new List<MineReward>();SeaTrialBattleEvidence? battle=null;var won=false;
  MineMapState NewMap(MineMapKind kind,int floor)
  {
   var identity=new MineMapRequest(account.AccountId.ToString(System.Globalization.CultureInfo.InvariantCulture),state.WeekId.ToString(System.Globalization.CultureInfo.InvariantCulture),Convert.ToHexString(request.OperationId.Span)+"-"+kind+"-"+floor,(int)state.Band,floor,kind,[]);
   var frozen=frozenMaps is null?null:frozenMaps[maps.Count];var seed=frozen?.Identity.Seed??_seed(identity);var generated=_rules.GenerateMap(identity with{Seed=seed},null);
   if(frozen is not null&&!Bytes(frozen).SequenceEqual(Bytes(generated)))throw new InvalidDataException("Mine frozen map source,seed or generation differs from actual source regeneration.");maps.Add(generated);return generated;
  }
  var kind=request.Mode==MineMode.Normal?MineMapKind.Normal:MineMapKind.High;
  if(state.Completed&&request.Action is not(MineCommandAction.Enter or MineCommandAction.BuyAttempts or MineCommandAction.BuyStore))throw Reject("本周普通矿洞100层已经完成。");
  if(request.Action==MineCommandAction.Enter)
  {
   if(kind==MineMapKind.Normal)
   {
    if(state.Normal is null&&!state.Completed){state.Band=context.Band;state.Normal=NewMap(MineMapKind.Normal,1);}
   }
   else
   {
    if(state.Normal is null||state.HighAbandoned)throw Reject("当前普通地图没有可进入的琉璃矿洞。");
    var entry=Cell(state.Normal,request.Position,MineCellKind.HighEntry);RequireAccessible(state.Normal,entry);
    if(state.High is null){state.High=NewMap(MineMapKind.High,state.Normal.Identity.Floor);state.HighParentGeneration=state.Normal.Identity.GenerationId;}
    state.ActiveMap=MineMapKind.High;
   }
  }
  else if(request.Action==MineCommandAction.BuyAttempts)
  {
   var meter=Meter(kind,request.DefinitionId==1);var quote=_rules.QuotePurchase(meter,state.PurchasedToday[meter],checked((int)request.Quantity));
   Spend(world,3,checked((ulong)quote.TotalDiamonds));state.Meters[meter]=MineRules.AddPurchased(state.Meters[meter],request.Quantity);state.PurchasedToday[meter]=checked(state.PurchasedToday[meter]+(int)request.Quantity);
  }
  else if(request.Action==MineCommandAction.BuyStore)rewards.AddRange(BuyStore(state,world,kind,request.DefinitionId,request.Quantity));
  else
  {
   if(state.ActiveMap!=kind)throw Reject("请求模式不是当前实际矿洞地图。");
   var map=(kind==MineMapKind.Normal?state.Normal:state.High)??throw Reject("当前地图尚未进入。");var cells=map.Cells.ToArray();
   if(request.Action==MineCommandAction.Dig)
   {
    var cell=map.Cells[checked((int)request.Position-1)];if(cell.Revealed||_rules.IsBlocked(map,(int)request.Position))throw Reject("该格已挖掘或被已揭示的存活怪物阻挡。");
    var meter=Meter(kind,true);if(state.Meters[meter].Balance<1)throw Reject("挖掘次数不足。");state.Meters[meter]=MineRules.Spend(state.Meters[meter],1);map=_rules.Reveal(map,(int)request.Position);
   }
   else if(request.Action==MineCommandAction.OpenBox)
   {
    var cell=Cell(map,request.Position,MineCellKind.SilverBox,MineCellKind.GoldBox);RequireAccessible(map,cell);if(cell.RewardClaimed||cell.Used)throw Reject("宝箱已经领取。");
    rewards.AddRange(cell.Rewards);cells[cell.Position-1]=cell with{Used=true,RewardClaimed=true};map=map with{Cells=cells};
   }
   else if(request.Action==MineCommandAction.Battle)
   {
    var cell=Cell(map,request.Position,MineCellKind.Monster);if(!cell.Revealed||cell.Dead)throw Reject("当前格没有已揭示的存活怪物。");var meter=Meter(kind,false);if(state.Meters[meter].Balance<1)throw Reject("战斗次数不足。");
    battle=Play(history,account,world,request,now,cell.FormationId,frozenBattle,roleHistory,useHomeEquipmentIndex);won=BattleFrozenScript.Parser.ParseFrom(battle.Script).Completion==BattleCompletionReason.Victory;state.Meters[meter]=MineRules.Spend(state.Meters[meter],1);
    if(won){rewards.AddRange(cell.Rewards);cells[cell.Position-1]=cell with{Dead=true,Used=true,RewardClaimed=true};map=map with{Cells=cells};}
   }
   else if(request.Action==MineCommandAction.NextFloor)
   {
    if(kind!=MineMapKind.Normal)throw Reject("琉璃单层矿洞必须先完成或放弃退出。");var exit=Cell(map,request.Position,MineCellKind.Exit);RequireAccessible(map,exit);
    if(exit.RewardClaimed)throw Reject("该层出口奖励已经领取。");rewards.AddRange(exit.Rewards);state.HighestCompletedFloor=(uint)map.Identity.Floor;state.HighestReachedAtMs=now.ToUnixTimeMilliseconds();
    state.High=null;state.HighParentGeneration="";state.HighAbandoned=false;state.HighExitClaimed=false;
    if(map.Identity.Floor==100){cells[exit.Position-1]=exit with{Used=true,RewardClaimed=true};map=map with{Cells=cells};state.Completed=true;}
    else map=NewMap(MineMapKind.Normal,map.Identity.Floor+1);
   }
   else if(request.Action==MineCommandAction.ExitHigh)
   {
    if(kind!=MineMapKind.High)throw Reject("当前不在琉璃矿洞。");
    if(request.Position==0){state.HighAbandoned=!state.HighExitClaimed;}
    else
    {
     var exit=Cell(map,request.Position,MineCellKind.Exit);RequireAccessible(map,exit);
     if(!state.HighExitClaimed){rewards.AddRange(exit.Rewards);cells[exit.Position-1]=exit with{Used=true,RewardClaimed=true};map=map with{Cells=cells};state.HighExitClaimed=true;}
    }
    state.ActiveMap=MineMapKind.Normal;
   }
   if(kind==MineMapKind.Normal)state.Normal=map;else state.High=map;
  }
  if(frozenMaps is not null&&maps.Count!=frozenMaps.Count)throw new InvalidDataException("Mine source replay did not consume the exact generated map sequence.");
  Grant(account,world,now,rewards);var commit=new MineCommandCommit{OperationId=request.OperationId,Action=request.Action,Mode=request.Mode,Position=request.Position,Won=won,Rewards={rewards.Select(Reward)}};
  Project(commit,state,world,timing);var response=Envelope(battle,commit);return(response,maps,battle);
 }
 private static void ValidateRequest(ExecuteMineCommandRequest request)
 {
  if(request.OperationId.Length!=16||request.Mode is not(MineMode.Normal or MineMode.High)||request.Action is <MineCommandAction.Enter or >MineCommandAction.BuyStore)throw Reject("矿洞需要16字节操作编号和明确动作、模式。",ResultCode.BadPayload);
  var position=request.Position;var valid=request.Action switch
  {
   MineCommandAction.Enter=>request.Quantity==0&&request.DefinitionId==0&&(request.Mode==MineMode.Normal?position==0:position is>=1 and<=36),
   MineCommandAction.Dig or MineCommandAction.OpenBox or MineCommandAction.Battle or MineCommandAction.NextFloor=>position is>=1 and<=36&&request.Quantity==0&&request.DefinitionId==0,
   MineCommandAction.ExitHigh=>position<=36&&request.Quantity==0&&request.DefinitionId==0,
   MineCommandAction.BuyAttempts=>position==0&&request.Quantity>0&&request.Quantity<=999999&&request.DefinitionId is 1 or 2,
   MineCommandAction.BuyStore=>position==0&&request.Quantity>0&&request.DefinitionId>0,_=>false
  };if(!valid)throw Reject("矿洞动作字段不符合原生协议。",ResultCode.BadPayload);
 }
 private static void Settle(MineAccountState state,DateTimeOffset now,MineTitleTimingCapture timing)
 {
  var(day,week)=MineStorage.Calendar(now);if(week!=state.WeekId)throw new InvalidDataException("Mine command reached core execution before authoritative weekly settlement.");
  foreach(var kind in Enum.GetValues<MineMeterKind>())state.Meters[kind]=MineRules.SettleMeter(kind,state.Meters[kind],now.ToUnixTimeMilliseconds(),timing.Segments[kind]);
  if(day!=state.BusinessDay){state.BusinessDay=day;foreach(var kind in Enum.GetValues<MineMeterKind>())state.PurchasedToday[kind]=0;}
 }
 private MineCell Cell(MineMapState map,uint position,params MineCellKind[] kinds)
 {if(position is<1 or>36)throw Reject("矿洞位置无效。");var cell=map.Cells[(int)position-1];if(!kinds.Contains(cell.Kind))throw Reject("当前格类型不符合请求动作。");return cell;}
 private void RequireAccessible(MineMapState map,MineCell cell){if(!cell.Revealed||_rules.IsBlocked(map,cell.Position))throw Reject("该格尚未揭示或被存活怪物阻挡。");}
 private static MineMeterKind Meter(MineMapKind kind,bool dig)=>kind==MineMapKind.Normal?(dig?MineMeterKind.NormalDig:MineMeterKind.NormalBattle):(dig?MineMeterKind.HighDig:MineMeterKind.HighBattle);
 private static T Copy<T>(T value)=>JsonSerializer.Deserialize<T>(Bytes(value))!;
 private static byte[] Bytes<T>(T value)=>JsonSerializer.SerializeToUtf8Bytes(value);
 private static CommandRejectedException Reject(string message,ResultCode code=ResultCode.RequestConflict)=>new(code,message);
}
