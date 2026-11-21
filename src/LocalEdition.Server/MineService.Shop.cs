using DLHH.Protocol.World.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Wallet.V1;
namespace LocalEdition.Server;
public sealed partial class MineService
{
 private IReadOnlyList<MineReward> BuyStore(MineAccountState state,EnterWorldResponse world,MineMapKind kind,uint offerId,uint quantity)
 {
  var offer=Catalog.StoreOffers.SingleOrDefault(x=>x.Kind==kind&&x.Id==offerId)??throw Reject("矿洞商品不存在。");
  var key=kind+"/"+offerId;var purchased=state.StorePurchases.GetValueOrDefault(key);
  if(world.Profile.Baseline.Role.Level<offer.RequiredLevel||state.HighestCompletedFloor<offer.RequiredFloor||offer.WeeklyLimit>0&&quantity>offer.WeeklyLimit-purchased)throw Reject("矿洞商品等级、真实通关层数或本周额度不足。");
  if(offer.TotalLimit!=0)throw new InvalidDataException("Mine source store acquired an unapproved lifetime limit.");
  foreach(var cost in offer.Costs)Spend(world,WalletId(cost.RewardType),checked((ulong)cost.Count*quantity));
  state.StorePurchases[key]=checked(purchased+quantity);return[new(offer.ItemId,offer.ItemType,checked(offer.Quantity*quantity))];
 }
 private void ValidateRewards(IEnumerable<MineReward> rewards)
 {
  var rows=rewards.ToArray();if(rows.Any(x=>x.Count<=0||x.RewardType==81&&x.DefineId!=0))throw new InvalidDataException("Mine source reward quantity or currency identity is invalid.");
  _grants.Validate(rows.Where(x=>x.RewardType!=81).Select(Reward));
 }
 private void Grant(AccountRecord account,EnterWorldResponse world,DateTimeOffset now,IEnumerable<MineReward> rewards)
 {
  var rows=rewards.ToArray();ValidateRewards(rows);
  foreach(var row in rows.Where(x=>x.RewardType==81))
  {
   var currency=world.Wallet.Baseline.Currencies.SingleOrDefault(x=>x.CurrencyId==81);
   if(currency is null){currency=new CurrencyBalance{CurrencyId=81};world.Wallet.Baseline.Currencies.Add(currency);}
   currency.Balance=checked(currency.Balance+(ulong)row.Count);
  }
  _grants.Grant(account,world,now,rows.Where(x=>x.RewardType!=81).Select(Reward));
 }
 private static ResourceRewardSummary Reward(MineReward value)=>new(){RewardType=value.RewardType==51?95:value.RewardType,DefinitionId=value.DefineId,Quantity=checked((ulong)value.Count)};
 internal static uint WalletId(uint source)=>source switch{51=>3,52=>2,81 or 84=>source,_=>throw new InvalidDataException("Mine source cost has no published wallet mapping: "+source)};
 private static void Spend(EnterWorldResponse world,uint id,ulong amount)
 {
  var balance=world.Wallet.Baseline.Currencies.SingleOrDefault(x=>x.CurrencyId==id);
  if(balance is null||balance.Balance<amount)throw Reject("矿洞购买所需真实货币不足。",DLHH.Protocol.Boot.V1.ResultCode.ShopCurrencyNotEnough);
  balance.Balance-=amount;
 }
}
