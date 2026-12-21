using DLHH.Protocol.Growth.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SoulCoreService
{
    // Projection only: never replace the account/world behind a signed historical receipt.
    internal static EnterWorldResponse PublicationWorld(AccountRecord account,EnterWorldResponse current,HeroGrowth growth,DateTimeOffset capturedAt)
    {
        var world=current.Clone();ResourceRecovery.Settle(world,capturedAt);
        var partners=GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState);
        growth.ApplyFormation(world,partners,HeartMethodService.Context(account,capturedAt));
        return world;
    }
    internal static GetGrowthStateResponse PublishGrowth(GetGrowthStateResponse response,AccountRecord account,EnterWorldResponse world,HeroGrowth growth,WorldPublicationStamp stamp,DateTimeOffset capturedAt)
    {
        response.State=ProjectState(account,world,capturedAt,growth.SoulCores,growth,legacy:false);
        return GrowthDomainProtocol.StampPublication(response,account,world,stamp,capturedAt);
    }
    internal static ExecuteGrowthActionResponse PublishGrowth(ExecuteGrowthActionResponse response,AccountRecord account,EnterWorldResponse world,HeroGrowth growth,WorldPublicationStamp stamp,DateTimeOffset capturedAt)
    {
        var blessing = response.State.Godspeed.Count != 0;
        response.State=ProjectState(account,world,capturedAt,growth.SoulCores,growth,legacy:false);response.CombatState=HeartMethodService.Combat(world);
        if (blessing) DivineBlessing.Project(response.State, account, world, allowZero: true);
        foreach(var patch in response.ItemPatches)patch.Quantity=world.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==patch.ItemId)?.Quantity??0;
        foreach(var patch in response.CurrencyPatches)patch.Balance=world.Wallet.Baseline.Currencies.Single(x=>x.CurrencyId==patch.CurrencyId).Balance;
        return GrowthDomainProtocol.StampPublication(response,account,world,stamp,capturedAt);
    }
    private byte[] StampPublicationResponse(uint command,byte[] response,AccountRecord account,EnterWorldResponse current,WorldPublicationStamp stamp,DateTimeOffset capturedAt)
    {
        var world=PublicationWorld(account,current,_rewards.Growth,capturedAt);
        if(command==223)return PublishGrowth(GetGrowthStateResponse.Parser.ParseFrom(response),account,world,_rewards.Growth,stamp,capturedAt).ToByteArray();
        if(command==224)return PublishGrowth(ExecuteGrowthActionResponse.Parser.ParseFrom(response),account,world,_rewards.Growth,stamp,capturedAt).ToByteArray();
        if(command==261)
        {
            var battle=DLHH.Protocol.Battle.V1.BattleResult.Parser.ParseFrom(response);var commit=DLHH.Protocol.SoulCore.V1.SoulCoreBattleCommit.Parser.ParseFrom(battle.StateOps);
            commit.Growth=PublishGrowth(commit.Growth,account,world,_rewards.Growth,stamp,capturedAt);battle.StateOps=commit.ToByteString();return battle.ToByteArray();
        }
        var growth=PublishGrowth(new GetGrowthStateResponse(),account,world,_rewards.Growth,stamp,capturedAt);
        if(command==68)
        {
            var purchased=PurchaseShopItemResponse.Parser.ParseFrom(response);_sourceShop.Value.Reconcile(purchased.Mutation,world);
            purchased.Mutation=ShopMutation.Parser.ParseFrom(SoulCoreShopProtocol.Stamp(purchased.Mutation,68,growth,account.AccountId));return purchased.ToByteArray();
        }
        if(command==201)return SoulCoreShopProtocol.Stamp(GetShopConfigResponse.Parser.ParseFrom(response),201,growth,account.AccountId);
        throw new InvalidDataException("Finite Core publication command is not registered.");
    }
}
