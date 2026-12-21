using DLHH.Protocol.Growth.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SoulCoreService
{
    internal static IEnumerable<uint> DefinitionIdsForProjection(SoulCoreCatalog catalog, bool legacy) =>
        legacy
            ? catalog.Definitions.Keys.Where(id => id is >= 64001 and <= 64076).Order()
            : catalog.Definitions.Keys.Order();

    private ExecuteGrowthActionResponse BuildReceiptActionResponse(AccountRecord account, EnterWorldResponse world, DateTimeOffset now, bool replayed, GrowthAction action, bool legacy) =>
        BuildReceiptActionResponseForRequest(account, world, now, replayed, new ExecuteGrowthActionRequest { Action = action }, legacy);

    private ExecuteGrowthActionResponse BuildReceiptActionResponseForRequest(AccountRecord account, EnterWorldResponse world, DateTimeOffset now, bool replayed, ExecuteGrowthActionRequest request, bool legacy)
    {
        if (!legacy) return ActionResponse(account, world, now, replayed, request);
        var response = LegacyResponse(account, world, now, replayed);
        if (request.Action == GrowthAction.GodspeedUpgrade)
        {
            DivineBlessing.Project(response.State, account, world);
            foreach (var id in new uint[] { 40399, 40400 })
                response.ItemPatches.Add(new GrowthItemPatch { ItemId = id, Quantity = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == id)?.Quantity ?? 0 });
        }
        return response;
    }

    private ExecuteGrowthActionResponse LegacyResponse(AccountRecord account, EnterWorldResponse world, DateTimeOffset now, bool replayed)
    {
        var response = new ExecuteGrowthActionResponse
        {
            State = ProjectState(account, world, now, _catalog, _rewards.Growth, legacy: true),
            Replayed = replayed,
            CombatState = HeartMethodService.Combat(world)
        };
        response.ItemPatches.Add(DefinitionIdsForProjection(_catalog, legacy: true)
            .Select(id => new GrowthItemPatch { ItemId = id, Quantity = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == id)?.Quantity ?? 0 }));
        response.CurrencyPatches.Add(world.Wallet.Baseline.Currencies.Select(x => new GrowthCurrencyPatch { CurrencyId = x.CurrencyId, Balance = x.Balance }));
        return response;
    }

    internal byte[] StampReceiptResponseWithSource(uint command, byte[] response, AccountRecord account, EnterWorldResponse world, WorldPublicationStamp stamp, DateTimeOffset acceptedAt, string sourceSha256)
    {
        var legacy = sourceSha256 == SoulCoreCatalog.LegacySourceSha256;
        if (command == 223) return GrowthDomainProtocol.StampReceipt(GetGrowthStateResponse.Parser.ParseFrom(response), account, world, stamp, sourceSha256).ToByteArray();
        if (command == 224) return GrowthDomainProtocol.StampReceipt(ExecuteGrowthActionResponse.Parser.ParseFrom(response), account, world, stamp, sourceSha256).ToByteArray();
        if (command == 261)
        {
            var result = DLHH.Protocol.Battle.V1.BattleResult.Parser.ParseFrom(response);
            var commit = DLHH.Protocol.SoulCore.V1.SoulCoreBattleCommit.Parser.ParseFrom(result.StateOps);
            commit.Growth = GrowthDomainProtocol.StampReceipt(commit.Growth, account, world, stamp, sourceSha256);
            result.StateOps = commit.ToByteString();
            return result.ToByteArray();
        }
        if (command is 68 or 201)
        {
            var growth = GrowthDomainProtocol.StampReceipt(new GetGrowthStateResponse { State = ProjectState(account, world, acceptedAt, _catalog, _rewards.Growth, legacy) }, account, world, stamp, sourceSha256);
            if (command == 68)
            {
                var purchased = DLHH.Protocol.Shop.V1.PurchaseShopItemResponse.Parser.ParseFrom(response);
                purchased.Mutation = DLHH.Protocol.Shop.V1.ShopMutation.Parser.ParseFrom(SoulCoreShopProtocol.StampReceipt(purchased.Mutation, 68, growth, account.AccountId, sourceSha256));
                return purchased.ToByteArray();
            }
            return SoulCoreShopProtocol.StampReceipt(DLHH.Protocol.Shop.V1.GetShopConfigResponse.Parser.ParseFrom(response), 201, growth, account.AccountId, sourceSha256);
        }
        return response;
    }
}
