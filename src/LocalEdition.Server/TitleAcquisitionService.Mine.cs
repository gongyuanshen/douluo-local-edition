using System.Text.Json;
using System.Text.Json.Nodes;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed partial class TitleAcquisitionService
{
    // Projection() and Result() remain the exact signed acquisition-v1 receipt
    // format. Only outgoing current views expose the now-connected Mine route.
    private JsonObject CurrentProjection(AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        var projection = JsonSerializer.SerializeToNode(Projection(account.AccountId, world, account.TitleAcquisition!, now))!.AsObject();
        var state = account.Mine;
        var level = world.Profile.Baseline.Role.Level;
        foreach (var row in projection["titles"]!.AsArray().Select(x => x!.AsObject()).Where(x => (string)x["route"]! == "mine-normal-store"))
        {
            var token = (uint)row["token_id"]!;
            var offer = mine.Value.Catalog.StoreOffers.Single(x => x.Kind == MineMapKind.Normal && x.ItemId == token && x.ItemType == 4);
            var requiredLevel = Math.Max(45u, offer.RequiredLevel);
            var purchased = state is null ? 0u : state.StorePurchases.GetValueOrDefault(MineMapKind.Normal + "/" + offer.Id);
            var costs = offer.Costs.Select(x => new { currency_id = MineService.WalletId(x.RewardType), amount = N(checked((ulong)x.Count)) }).ToArray();
            var reason = state is null ? "mine_not_enabled"
                : level < requiredLevel ? "level_required"
                : state.HighestCompletedFloor < offer.RequiredFloor ? "floor_required"
                : offer.WeeklyLimit > 0 && purchased >= offer.WeeklyLimit ? "already_claimed"
                : offer.Costs.Any(x => (world.Wallet.Baseline.Currencies.SingleOrDefault(c => c.CurrencyId == MineService.WalletId(x.RewardType))?.Balance ?? 0) < checked((ulong)x.Count)) ? "insufficient_currency" : "";
            row["action"] = "mine-store";
            row["period"] = state is null ? "" : N(state.WeekId);
            row["available"] = reason == "";
            row["blocked_reason"] = reason;
            row["mine_mode"] = 1;
            row["mine_offer_id"] = offer.Id;
            row["required_level"] = requiredLevel;
            row["required_floor"] = offer.RequiredFloor;
            row["weekly_limit"] = offer.WeeklyLimit;
            row["purchased"] = purchased;
            row["costs"] = JsonSerializer.SerializeToNode(costs);
        }
        return projection;
    }
}
