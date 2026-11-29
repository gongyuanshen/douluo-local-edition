using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Resource.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GuildDungeonService
{
    public GuildFeatureActionResponse Purchase(ulong id,GuildFeatureActionRequest request,GuildExpectation expected)
    {
        if(request.OpId.Length!=16 || request.Kind!=GuildFeatureActionKind.BuyDungeonAttempts || request.Quantity==0 || GuildProtocol.Read(request)!=expected ||
            !request.Equals(GuildProtocol.Bind(new GuildFeatureActionRequest { OpId=request.OpId,Kind=GuildFeatureActionKind.BuyDungeonAttempts,Quantity=request.Quantity },expected)))
            throw Reject(ResultCode.BadPayload,"Guild dungeon234 requires a positive purchase quantity,16-byte op_id and canonical captured membership.");
        var raw=request.ToByteArray();var key=Key(id,234,request.OpId);var hash=FormationReceiptPolicy.Hash(raw);
        return store.Commit(data=>
        {
            var state=Require(data);var account=WorldService.RequireAccount(data,id);var world=WorldService.ReadSavedWorld(account);var now=clock.GetUtcNow();var at=now.ToUnixTimeMilliseconds();
            var progress=Gate(data,account,world,expected,at);
            var guilds=new GuildService(store,clock,catalogRoot);
            if(data.Operations.TryGetValue(key,out var old))
            {
                if(!IsReceipt(old)) throw Reject(ResultCode.RequestConflict,"This234 op_id belongs to another actual guild feature.");
                ValidateCommitted(data,key,old);
                if(old.RequestSha256!=hash || old.GuildDungeonReceipt!.Expected!=expected) throw Reject(ResultCode.RequestConflict,"Guild dungeon purchase op_id has different actual parameters.");
                var replay=GuildFeatureActionResponse.Parser.ParseFrom(old.Response);replay.Replayed=true;replay.JsonPayload=Mutation(data,id,expected,true,world,guilds.Entry(data,id,progress));
                rewards.Value.Reconcile(replay.Grant,world);return replay;
            }
            if(now.ToOffset(TimeSpan.FromHours(8)).Hour is <10 or >=22) throw Reject(ResultCode.ActivityUnavailable,"Guild dungeon purchases require the10:00–21:59 attack window.");
            var before=Hash(state);var dayKey=Day(now);var player=PlayerDay(state,id,dayKey);var limit=catalog.Value.MaximumPurchases(world.Profile.Baseline.VipLevel);
            if(request.Quantity>(player.Purchased<limit?limit-player.Purchased:0u)) throw Reject((ResultCode)188,"The actual account-day VIP purchase limit is exhausted.");
            ulong cost=0;for(uint index=0;index<request.Quantity;index++)cost=checked(cost+catalog.Value.PurchasePrice(checked(player.Purchased+index)));
            var diamonds=Balance(world,3);var contribution=Balance(world,57);var attempts=player.Attempts;var purchased=player.Purchased;var sequence=state.NextSequence;
            if(diamonds<cost) throw Reject((ResultCode)32,"The source diamond price exceeds the actual wallet balance.");
            world.Wallet.Baseline.Currencies.Single(row=>row.CurrencyId==3).Balance=diamonds-cost;
            player.Purchased=checked(player.Purchased+request.Quantity);state.NextSequence=checked(sequence+1);state.ObservedAtMs=at;
            var grant=new ResourceGrantCommit();rewards.Value.Reconcile(grant,world);account.ObservedWorldInteractionAtMs=(ulong)at;account.World=world.ToByteArray();
            var response=GuildProtocol.Bind(new GuildFeatureActionResponse { JsonPayload=Mutation(data,id,expected,false,world,guilds.Entry(data,id,progress)),Grant=grant },expected);var bytes=response.ToByteArray();
            var receipt=new GuildDungeonReceipt(Version,GuildDungeonCatalog.SourceSha256,id,234,sequence,at,expected,data.GuildEconomy!.NextSequence,data.GuildResearch!.NextSequence,
                0,before,Hash(state),raw,bytes,dayKey,0,0,world.Profile.Baseline.Role.Level,world.Profile.Baseline.VipLevel,[],[],0,0,0,attempts,purchased,
                diamonds,Balance(world,3),contribution,Balance(world,57),null,null,null,null,null);
            var record=new OperationRecord { ReceiptFormat=Version,GuildDungeonReceipt=receipt,RequestSha256=hash,Response=bytes,CommittedAtMs=at };
            data.Operations.Add(key,record);store.RegisterFinalReceipt(data,key,record);return response;
        });
    }
}
