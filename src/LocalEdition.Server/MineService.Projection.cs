using DLHH.Protocol.Mine.V1;
using DLHH.Protocol.World.V1;
namespace LocalEdition.Server;
public sealed partial class MineService
{
 // Original KuangDongMainUI/KuangDongLiuLiMainUI.initZhuang chooses decorative
 // tiles 1..28. Use a distinct frozen-seed domain, without changing gameplay
 // generation or the existing historical Project/receipt bytes.
 private void ProjectCurrent(MineCommandCommit commit,MineAccountState state,EnterWorldResponse world,MineTitleTimingCapture timing)
 {
  Project(commit,state,world,timing);
  void Decorate(MineMapState? saved,DLHH.Protocol.Mine.V1.MineState projected)
  {
   if(saved is null)return;
   var random=new MineHmacRandom(saved.Identity,saved.SourceSha256);
   foreach(var cell in projected.Blocks)cell.Background=1+random.Below($"decoration.background.position{cell.Position}",28);
  }
  Decorate(state.Normal,commit.NormalState);Decorate(state.High,commit.HighState);
  commit.State=(commit.Mode==MineMode.Normal?commit.NormalState:commit.HighState).Clone();
  world.Mine.Baseline.Normal=commit.NormalState.Clone();world.Mine.Baseline.High=commit.HighState.Clone();
 }
 private void Project(MineCommandCommit commit,MineAccountState state,EnterWorldResponse world,MineTitleTimingCapture timing)
 {
  DLHH.Protocol.Mine.V1.MineState Map(MineMapKind kind,MineMapState? saved)
  {
   var dig=Meter(kind,true);var attack=Meter(kind,false);var dp=timing.Current[dig];var ap=timing.Current[attack];
   var result=new DLHH.Protocol.Mine.V1.MineState{Mode=kind==MineMapKind.Normal?MineMode.Normal:MineMode.High,Initialized=saved is not null,Floor=(uint)(saved?.Identity.Floor??0),DigRemaining=checked((uint)state.Meters[dig].Balance),AttackRemaining=checked((uint)state.Meters[attack].Balance),DigLimit=(uint)dp.Cap,AttackLimit=(uint)ap.Cap,
    DigPurchased=checked((uint)state.PurchasedToday[dig]),AttackPurchased=checked((uint)state.PurchasedToday[attack]),DigRecoveryAtMs=checked((ulong)MineRules.NextRecoveryAt(dig,state.Meters[dig],dp.Cap,dp.CooldownReduction)),AttackRecoveryAtMs=checked((ulong)MineRules.NextRecoveryAt(attack,state.Meters[attack],ap.Cap,ap.CooldownReduction))};
   if(saved is not null)foreach(var cell in saved.Cells)
   {
    var type=!cell.Revealed?MineBlockType.BaseRock:cell.Kind switch{MineCellKind.Rock=>MineBlockType.BaseRock,MineCellKind.Monster=>MineBlockType.Formation,MineCellKind.SilverBox=>MineBlockType.SilverBox,MineCellKind.GoldBox=>MineBlockType.GoldBox,MineCellKind.HighEntry=>MineBlockType.HighEntry,MineCellKind.Exit=>kind==MineMapKind.Normal?MineBlockType.Entry:MineBlockType.HighExit,_=>throw new InvalidDataException("Unknown persisted mine cell kind.")};
    result.Blocks.Add(new MineBlock{Position=(uint)cell.Position,Type=type,Revealed=cell.Revealed,Opened=cell.Used||cell.Dead,FormationId=cell.Revealed?cell.FormationId:0,Image=cell.Revealed?cell.Image:0});
   }
   return result;
  }
  commit.NormalState=Map(MineMapKind.Normal,state.Normal);commit.HighState=Map(MineMapKind.High,state.High);commit.State=(commit.Mode==MineMode.Normal?commit.NormalState:commit.HighState).Clone();
  commit.BusinessDay=state.BusinessDay;commit.WeekId=state.WeekId;commit.StorePurchases.Clear();
  foreach(var offer in Catalog.StoreOffers)commit.StorePurchases.Add(new MineStorePurchaseState{Mode=offer.Kind==MineMapKind.Normal?MineMode.Normal:MineMode.High,OfferId=offer.Id,Purchased=checked((uint)state.StorePurchases.GetValueOrDefault(offer.Kind+"/"+offer.Id))});
  bool Available(MineStoreOffer offer)=>world.Profile.Baseline.Role.Level>=offer.RequiredLevel&&state.HighestCompletedFloor>=offer.RequiredFloor&&(offer.WeeklyLimit==0||state.StorePurchases.GetValueOrDefault(offer.Kind+"/"+offer.Id)<offer.WeeklyLimit)&&offer.Costs.All(cost=>(world.Wallet.Baseline.Currencies.SingleOrDefault(x=>x.CurrencyId==WalletId(cost.RewardType))?.Balance??0)>=checked((ulong)cost.Count));
  commit.NormalStoreRedPoint=Catalog.StoreOffers.Any(x=>x.Kind==MineMapKind.Normal&&Available(x));commit.HighStoreRedPoint=Catalog.StoreOffers.Any(x=>x.Kind==MineMapKind.High&&Available(x));
  commit.Currencies.Clear();commit.Currencies.Add(world.Wallet.Baseline.Currencies.Select(x=>new MineCurrencySet{CurrencyId=x.CurrencyId,Balance=x.Balance}));commit.Items.Clear();commit.Items.Add(world.Inventory.Baseline.Items.Select(x=>new MineItemSet{ItemId=x.ItemId,Quantity=x.Quantity}));
  world.Mine.Baseline=new MineBaseline{Normal=commit.NormalState.Clone(),High=commit.HighState.Clone(),WeekId=state.WeekId,BusinessDay=state.BusinessDay,StorePurchases={commit.StorePurchases.Select(x=>x.Clone())},NormalStoreRedPoint=commit.NormalStoreRedPoint,HighStoreRedPoint=commit.HighStoreRedPoint};
 }
}
