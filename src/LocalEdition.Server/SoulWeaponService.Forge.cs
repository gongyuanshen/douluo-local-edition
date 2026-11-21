using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.SoulWeapon.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed partial class SoulWeaponService
{
    private static ForgeSoulWeaponResponse ApplyForge(EnterWorldResponse world, ForgeSoulWeaponRequest r, Func<int, int> draw)
    {
        var response = new ForgeSoulWeaponResponse { Mutation = new() }; var state = Domain(world).ForgeState;
        for (uint i = 0; i < r.RunCount; i++)
        {
            var rule = Catalog.ForgeRule(state.CurrentSmith); var cost = rule.GetProperty("cost")[0];
            if (!CanPay(world, N(cost, "RewardType"), N(cost, "DefineID"), N(cost, "Count"))) break;
            Pay(world, N(cost, "RewardType"), N(cost, "DefineID"), N(cost, "Count"));
            var pool = rule.GetProperty("itemlist").EnumerateArray().ToArray();
            var reward = Weighted(pool, x => checked((int)N(x, "weight")), draw);
            var summary = new SoulWeaponRewardSummary { RewardType = N(reward, "RewardType"), DefinitionId = N(reward, "DefineID"), Quantity = N(reward, "Count") };
            Add(world, summary.RewardType, summary.DefinitionId, summary.Quantity);
            var jump = rule.GetProperty("jumpweight").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            var succeeded = draw(checked(jump.Sum())) >= jump[0]; var before = state.CurrentSmith;
            state.CurrentSmith = succeeded ? Math.Min(5, before + 1) : before == 5 ? 1 : Math.Max(1, before - 1);
            response.Steps.Add(new SoulWeaponForgeStep { SmithBefore = before, SmithAfter = state.CurrentSmith, Reward = summary });
            AddReward(response.Mutation.Rewards, summary.RewardType, summary.DefinitionId, summary.Quantity);
        }
        if (response.Steps.Count == 0) throw Reject(ResultCode.SoulWeaponMaterialNotEnough, "晶尘不足以支付当前工匠的一次真实打造。");
        return response;
    }
    private static T Weighted<T>(IReadOnlyList<T> rows, Func<T, int> weight, Func<int, int> draw)
    {
        var sample = draw(checked(rows.Sum(x => weight(x)))); var boundary = 0;
        return rows.First(x => (boundary = checked(boundary + weight(x))) > sample);
    }
    private static PurchaseSoulWeaponShopResponse ApplyPurchase(EnterWorldResponse world, PurchaseSoulWeaponShopRequest r)
    {
        var rule = Catalog.ShopRule(r.OfferId);
        if (world.Profile.Baseline.Role.Level < N(rule, "needlevel")) throw Reject(ResultCode.SoulWeaponFeatureLocked, "魂兵商店需要85级。");
        Pay(world, N(rule, "mtype1"), N(rule, "mid1"), checked((ulong)N(rule, "mnum1") * r.Quantity));
        Add(world, N(rule, "itemtype"), N(rule, "itemid"), checked((ulong)N(rule, "num") * r.Quantity));
        var purchase = Domain(world).ShopPurchases.SingleOrDefault(x => x.OfferId == r.OfferId);
        if (purchase is null) { purchase = new() { OfferId = r.OfferId }; Domain(world).ShopPurchases.Add(purchase); }
        purchase.Purchased = checked(purchase.Purchased + r.Quantity);
        return new() { Mutation = new() };
    }
    private static void AddReward(Google.Protobuf.Collections.RepeatedField<SoulWeaponRewardSummary> rows, uint type, uint id, ulong quantity)
    {
        if (quantity == 0) return;
        var row = rows.SingleOrDefault(x => x.RewardType == type && x.DefinitionId == id);
        if (row is null) { row = new() { RewardType = type, DefinitionId = id }; rows.Add(row); }
        row.Quantity = checked(row.Quantity + quantity);
    }
}
