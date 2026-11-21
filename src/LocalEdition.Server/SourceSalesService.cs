using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.SoulWeapon.V1;
using DLHH.Protocol.World.V1;
using DLHH.Protocol.Wallet.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record WingGemSaleRule(uint DefinitionId,uint Level,ulong UnitPrice,uint RewardType);
public sealed record SourceSaleLine(uint ItemId,ulong Quantity,ulong UnitPrice,uint RewardType);
public sealed record SourceSaleReceipt(string Version,string SourceSha256,uint Command,byte[] Request,byte[] Response,
    SourceSaleLine[] Sold,ulong Reward,byte[] WorldBefore,byte[] WorldAfter);

public sealed class SourceSalesService(LocalStore store,TimeProvider clock)
{
    public const string Version=FormationReceiptPolicy.SourceSalesFormat;
    public const string Feature="inventory-sales";
    public const string RulesSha256="F9DE6E832E3365814418BADC64258F47694C6E990875F842B2AA0AA65D39AEE3";
    private static readonly JsonSerializerOptions PayloadJson=new(){UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
    private static readonly Lazy<IReadOnlyDictionary<uint,WingGemSaleRule>> Rules=new(ReadRules);
    public static IReadOnlyDictionary<uint,WingGemSaleRule> WingGemRules=>Rules.Value;

    public GetFeatureViewResponse GetView(ulong accountId,GetFeatureViewRequest request)
    {
        if(request.Feature!=Feature||request.View!="rules")throw Reject(ResultCode.BadPayload,"Unknown source-specific sales rule view.");
        var account=store.Read().Accounts.SingleOrDefault(x=>x.AccountId==accountId)??throw Reject(ResultCode.InvalidCredentials,"Sales account is absent.");
        if(account.World is null)throw Reject(ResultCode.RoleRequired,"Sales require a role.");
        return new(){ProjectionJson=ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new{policy_id=Version,source_sha256=RulesSha256,
            wing_gem_sale_rules=new{executable=true,reward_type=84,rules=WingGemRules.Values.OrderBy(x=>x.DefinitionId).ToArray()},
            residue=new{source_id=40667,native_id=40688,unit_price=10,reward_type=52,whole_stack=true,local_rule=true}}))};
    }
    public SellSoulWeaponResidueResponse SellResidue(ulong accountId,SellSoulWeaponResidueRequest request)
    {
        if(!request.Equals(new SellSoulWeaponResidueRequest{OperationId=request.OperationId}))throw Reject(ResultCode.BadPayload,"Residue107 contains fields outside its source whole-stack request.");
        return SellSoulWeaponResidueResponse.Parser.ParseFrom(Execute(accountId,107,request.OperationId,request.ToByteArray(),[40688]));
    }
    public ExecuteFeatureActionResponse SellWingGems(ulong accountId,ExecuteFeatureActionRequest request)
    {
        if(request.Feature!=Feature||request.Action!="sell-wing-gems")throw Reject(ResultCode.BadPayload,"Unknown source-specific sales action.");
        WingGemPayload payload;
        try{payload=JsonSerializer.Deserialize<WingGemPayload>(request.PayloadJson.Span,PayloadJson)??throw new JsonException("Null sales payload.");}
        catch(JsonException error){throw Reject(ResultCode.BadPayload,"Invalid wing-gem sale selectors: "+error.Message);}
        if(payload.item_ids is null||payload.item_ids.Length is <1 or >60||payload.item_ids.Distinct().Count()!=payload.item_ids.Length||payload.item_ids.Any(id=>!WingGemRules.ContainsKey(id)))
            throw Reject(ResultCode.BadPayload,"Wing-gem sales require distinct IDs from all60 source-white/green sale rules only.");
        return ExecuteFeatureActionResponse.Parser.ParseFrom(Execute(accountId,259,request.OperationId,request.ToByteArray(),payload.item_ids));
    }

    private byte[] Execute(ulong accountId,uint command,ByteString op,byte[] request,uint[] ids)
    {
        if(op.Length!=16)throw Reject(ResultCode.BadPayload,"Source-specific sales require a16-byte operation ID.");
        var key=$"{accountId}/{command}/{Convert.ToHexString(op.Span)}";var hash=Hash(request);
        return store.Commit(data=>
        {
            FormationReceiptPolicy.RequireCurrent(data);
            var account=data.Accounts.SingleOrDefault(x=>x.AccountId==accountId)??throw Reject(ResultCode.InvalidCredentials,"Sales account is absent.");
            if(account.World is null)throw Reject(ResultCode.RoleRequired,"Sales require a role.");
            var world=EnterWorldResponse.Parser.ParseFrom(account.World);ResourceRecovery.Settle(world,clock.GetUtcNow());
            if(data.Operations.TryGetValue(key,out var old))
            {
                if(old.RequestSha256!=hash)throw Reject(ResultCode.RequestConflict,"Sales operation ID belongs to different selectors.");
                var audit=ReadReceipt(old,op,command);
                var result=Build(command,world,audit.Sold,audit.Reward,true);
                account.World=world.ToByteArray();return result;
            }
            var before=world.ToByteArray();var lines=new List<SourceSaleLine>();ulong reward=0;
            foreach(var id in ids)
            {
                var stack=world.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==id);
                if(stack is null||stack.Quantity==0)throw Reject(ResultCode.ItemNotEnough,$"Sale item{id} has no real owned stack.");
                var price=command==107?10uL:WingGemRules[id].UnitPrice;var type=command==107?52u:84u;
                reward=checked(reward+stack.Quantity*price);lines.Add(new(id,stack.Quantity,price,type));
                world.Inventory.Baseline.Items.Remove(stack);
            }
            var currency=command==107?2u:84u;var balance=world.Wallet.Baseline.Currencies.SingleOrDefault(x=>x.CurrencyId==currency);
            if(balance is null){balance=new CurrencyBalance{CurrencyId=currency};world.Wallet.Baseline.Currencies.Add(balance);}
            balance.Balance=checked(balance.Balance+reward);ResourceRecovery.AfterMutation(world);
            var response=Build(command,world,lines.ToArray(),reward,false);account.World=world.ToByteArray();
            var receipt=new SourceSaleReceipt(Version,RulesSha256,command,request,response,lines.ToArray(),reward,before,account.World);
            var record=new OperationRecord{ReceiptFormat=Version,RequestSha256=hash,Response=JsonSerializer.SerializeToUtf8Bytes(receipt),CommittedAtMs=clock.GetUtcNow().ToUnixTimeMilliseconds()};
            _=ReadReceipt(record,op,command);data.Operations.Add(key,record);FormationReceiptPolicy.AddCurrent(data,key,record);
            return response;
        });
    }
    private static byte[] Build(uint command,EnterWorldResponse world,SourceSaleLine[] lines,ulong reward,bool replay)
    {
        var items=lines.Select(x=>new ItemStack{ItemId=x.ItemId,Quantity=world.Inventory.Baseline.Items.SingleOrDefault(y=>y.ItemId==x.ItemId)?.Quantity??0}).ToArray();
        if(command==107)
        {
            var mutation=new SoulWeaponMutation{Replayed=replay};
            mutation.ItemStacks.Add(items);mutation.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(x=>x.Clone()));
            mutation.Rewards.Add(new SoulWeaponRewardSummary{RewardType=52,Quantity=reward});
            return new SellSoulWeaponResidueResponse{Mutation=mutation}.ToByteArray();
        }
        var result=new ExecuteFeatureActionResponse{ResultJson=ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new{policy_id=Version,source_sha256=RulesSha256,
            action="sell-wing-gems",replayed=replay,sold=lines,reward_type=84,reward_quantity=reward.ToString(CultureInfo.InvariantCulture)})),Grant=new ResourceGrantCommit()};
        result.Grant.Rewards.Add(new ResourceRewardSummary{RewardType=84,Quantity=reward});result.Grant.ItemStacks.Add(items);
        result.Grant.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(x=>new ResourceCurrencyBalanceSet{CurrencyId=x.CurrencyId,Balance=x.Balance}));
        result.ItemStacks.Add(items);result.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(x=>x.Clone()));return result.ToByteArray();
    }
    public static void ValidateCommitted(OperationRecord record,ByteString op,uint command)=>_=ReadReceipt(record,op,command);
    private static SourceSaleReceipt ReadReceipt(OperationRecord record,ByteString op,uint command)
    {
        SourceSaleReceipt value;
        try{value=JsonSerializer.Deserialize<SourceSaleReceipt>(record.Response)??throw new InvalidDataException("Source sale receipt is null.");}
        catch(JsonException error){throw new InvalidDataException("Source sale receipt JSON is invalid.",error);}
        if(record.ReceiptFormat!=Version||value.Version!=Version||value.SourceSha256!=RulesSha256||value.Command!=command||command is not(107 or 259)||
            op.Length!=16||Hash(value.Request)!=record.RequestSha256||value.Sold is null||value.Sold.Length==0||value.Sold.Select(x=>x.ItemId).Distinct().Count()!=value.Sold.Length)
            throw new InvalidDataException("Source sale identity, request or exact source version is invalid.");
        uint[] ids;
        if(command==107)
        {
            var request=SellSoulWeaponResidueRequest.Parser.ParseFrom(value.Request);if(request.OperationId!=op)throw new InvalidDataException("Residue request operation differs.");ids=[40688];
        }
        else
        {
            var request=ExecuteFeatureActionRequest.Parser.ParseFrom(value.Request);
            if(request.OperationId!=op||request.Feature!=Feature||request.Action!="sell-wing-gems")throw new InvalidDataException("Wing-gem sale request selectors changed.");
            ids=(JsonSerializer.Deserialize<WingGemPayload>(request.PayloadJson.Span,PayloadJson)??throw new InvalidDataException("Wing-gem sale selectors missing.")).item_ids;
            if(ids is null||ids.Length is <1 or >60||ids.Any(id=>!WingGemRules.ContainsKey(id)))throw new InvalidDataException("Wing-gem sale contains an unpriced or ineligible ID.");
        }
        var before=EnterWorldResponse.Parser.ParseFrom(value.WorldBefore);var after=EnterWorldResponse.Parser.ParseFrom(value.WorldAfter);
        if(!ids.SequenceEqual(value.Sold.Select(x=>x.ItemId)))throw new InvalidDataException("Source sale requested IDs differ from actually removed stacks.");
        ulong total=0;
        foreach(var line in value.Sold)
        {
            var price=command==107?10uL:WingGemRules[line.ItemId].UnitPrice;
            if(line.Quantity==0||line.UnitPrice!=price||line.RewardType!=(command==107?52u:84u)||
                before.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==line.ItemId)?.Quantity!=line.Quantity||after.Inventory.Baseline.Items.Any(x=>x.ItemId==line.ItemId))
                throw new InvalidDataException("Source sale line differs from its complete real stack or source-specific price.");
            total=checked(total+line.Quantity*price);
        }
        var currency=command==107?2u:84u;var oldBalance=before.Wallet.Baseline.Currencies.SingleOrDefault(x=>x.CurrencyId==currency)?.Balance??0;
        if(total!=value.Reward||after.Wallet.Baseline.Currencies.Single(x=>x.CurrencyId==currency).Balance!=checked(oldBalance+total)||
            !Build(command,after,value.Sold,total,false).SequenceEqual(value.Response))throw new InvalidDataException("Source sale actual credit or frozen response differs.");
        return value;
    }
    private static IReadOnlyDictionary<uint,WingGemSaleRule> ReadRules()
    {
        using var stream=typeof(SourceSalesService).Assembly.GetManifestResourceStream("SourceSales.rules.json")??throw new InvalidDataException("Source-specific sales rules resource is missing.");
        using var buffer=new MemoryStream();stream.CopyTo(buffer);var bytes=buffer.ToArray();if(Hash(bytes)!=RulesSha256)throw new InvalidDataException("Source-specific sales rule bytes changed.");
        using var doc=JsonDocument.Parse(bytes);var root=doc.RootElement;
        if(root.GetProperty("version").GetString()!=Version)throw new InvalidDataException("Source sale rule version differs.");
        var rows=root.GetProperty("wingGems").EnumerateArray().Select(x=>new WingGemSaleRule(x.GetProperty("definitionId").GetUInt32(),x.GetProperty("level").GetUInt32(),x.GetProperty("unitPrice").GetUInt64(),x.GetProperty("rewardType").GetUInt32())).ToDictionary(x=>x.DefinitionId);
        if(rows.Count!=60||rows.Values.Any(x=>x.RewardType!=84||x.Level is <1 or >3||x.UnitPrice!=(x.Level==1?40uL:x.Level==2?120uL:360uL))||rows.Values.GroupBy(x=>x.Level).Any(x=>x.Count()!=20))
            throw new InvalidDataException("Source wing-gem sale denominator, levels or40/120/360 prices differ.");
        return rows;
    }
    private static string Hash(byte[] value)=>Convert.ToHexString(SHA256.HashData(value));
    private static CommandRejectedException Reject(ResultCode code,string message)=>new(code,message);
    private sealed record WingGemPayload(uint[] item_ids);
}
