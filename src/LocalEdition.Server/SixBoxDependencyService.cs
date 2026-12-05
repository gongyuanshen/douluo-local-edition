using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using DLHH.Protocol.Wallet.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SixBoxDependencyService
{
    public const string Feature="historical-resources";
    public const uint MedalSupplyOfferId=60040001;
    public const string MedalSupplyVersion="local-diamond-medal-supply-v1";
    public const string MedalSupplyPolicy="{\"ruleVersion\":\"local-diamond-medal-supply-v1\",\"offerId\":60040001,\"cost\":{\"rewardType\":95,\"definitionId\":0,\"quantity\":120},\"reward\":{\"rewardType\":4,\"definitionId\":64080,\"quantity\":1},\"unlimited\":true,\"minimumLevel\":0,\"rechargeRequired\":false}";
    public static readonly string MedalSupplySha256=Hash(System.Text.Encoding.UTF8.GetBytes(MedalSupplyPolicy));
    private readonly LocalStore store;private readonly TimeProvider clock;private readonly SixBoxDependencyCatalog catalog;
    private readonly AcquisitionRewards grants;private readonly Func<int,int> draw;private readonly BanxiaResourceCatalog resources;
    private static readonly JsonSerializerOptions PayloadJson=new(){UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
    public SixBoxDependencyService(LocalStore store,TimeProvider clock,string catalogRoot,Func<int,int>? draw=null)
    {this.store=store;this.clock=clock;catalog=new(catalogRoot);grants=new(catalogRoot);resources=new(catalogRoot);this.draw=draw??RandomNumberGenerator.GetInt32;grants.Validate(catalog.Offers.Values.SelectMany(row=>row.Rewards).Concat(catalog.EnergyResults.SelectMany(row=>row.Rewards)).Concat(ProtectionOffers.Values.SelectMany(row=>row.Rewards)));}

    public static SixBoxDependencyProgress NewProgress(DateTimeOffset now)=>new(){RuleVersion=SixBoxDependencyCatalog.Version,
        SourceSha256=SixBoxDependencyCatalog.ManifestSha256,ShopBusinessDay=Day(now),Revision=1,
        ShopDailyBought=SixBoxDependencyCatalog.ExpectedOffers.Values.Where(row=>row.Daily).ToDictionary(row=>row.Id,_=>0u,StringComparer.Ordinal),
        MedalLifetimeBought=SixBoxDependencyCatalog.ExpectedOffers.Values.Where(row=>!row.Daily).ToDictionary(row=>row.Id,_=>0u,StringComparer.Ordinal)};

    public GetFeatureViewResponse GetView(ulong accountId,GetFeatureViewRequest request)
    {
        if(request.Feature!=Feature || request.View is not("state"or"wonderland"))throw Reject(ResultCode.UnsupportedCommand,"Unknown historical-resource view.");
        if(request.View=="wonderland"){ValidateWorkshopViewWire(request,request.ToByteArray());return GetWonderlandWorkshop(accountId);}
        return store.Commit(data=>{var(account,world,progress)=Read(data,accountId);Settle(progress,clock.GetUtcNow());ResourceRecovery.Settle(world,clock.GetUtcNow());account.World=world.ToByteArray();
            return new GetFeatureViewResponse{ProjectionJson=ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(Projection(world,progress,data.FormationReceiptAudit?.BanxiaRetirement is not null)))};});
    }

    public ExecuteFeatureActionResponse Execute(ulong accountId,ExecuteFeatureActionRequest request)
        =>ExecuteCore(accountId,request,259,request.ToByteArray());

    private ExecuteFeatureActionResponse ExecuteCore(ulong accountId,ExecuteFeatureActionRequest request,ushort command,byte[] wireRequest)
    {
        if(request.Feature!=Feature || request.Action is not("exchange"or"occult"or"medal-supply"or"exchange-protection"or"occult-batch"))throw Reject(ResultCode.UnsupportedCommand,"Unknown historical-resource action.");
        if(IsWorkshop(request.Action))ValidateWorkshopWire(request,wireRequest);
        if(request.OperationId.Length!=16)throw Reject(ResultCode.BadPayload,"Dependency action requires a16-byte operation ID.");
        SixBoxDependencyPayload payload;
        try{payload=JsonSerializer.Deserialize<SixBoxDependencyPayload>(request.PayloadJson.Span,PayloadJson)??throw new JsonException("Null dependency payload.");}
        catch(JsonException error){throw Reject(ResultCode.BadPayload,"Malformed dependency payload: "+error.Message);}
        ValidatePayload(request.Action,payload,catalog.Offers,catalog.EnergyInputs);
        var key=$"{accountId}/{command}/{Convert.ToHexString(request.OperationId.Span)}";var hash=Hash(wireRequest);
        return store.ResolveOrCommit(data => IsWorkshop(request.Action) ? ResolveWorkshopReplay(data,accountId,request,key,hash) : null, data=>{
            var(account,world,progress)=Read(data,accountId);var now=clock.GetUtcNow();Settle(progress,now);ResourceRecovery.Settle(world,now);
            var retired = data.FormationReceiptAudit?.BanxiaRetirement is not null;
            var retiredExchange = retired && request.Action == "exchange" && BanxiaRetirement.RetiredOffer(catalog.Offers[payload.offer_id]);
            if(data.Operations.TryGetValue(key,out var saved))
            {
                if(saved.DependencyRuleVersion!=SixBoxDependencyCatalog.Version || saved.RequestSha256!=hash)throw Reject(ResultCode.RequestConflict,"Operation ID belongs to another committed dependency request.");
                ValidateCommitted(saved,request.OperationId,command);
                var receipt=JsonSerializer.Deserialize<SixBoxDependencyReceipt>(saved.Response)!;var replay=ExecuteFeatureActionResponse.Parser.ParseFrom(receipt.Response);
                grants.Reconcile(replay.Grant,world);Absolute(replay,world);var result=JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(replay.ResultJson.Span)!;
                result["replayed"]=JsonSerializer.SerializeToElement(true);
                result["projection"]=JsonSerializer.SerializeToElement(IsWorkshop(request.Action)?WorkshopProjection(world,progress,now):Projection(world,progress,retired));
                if (retiredExchange) result["retired_purchased_count"]=JsonSerializer.SerializeToElement(progress.MedalLifetimeBought[payload.offer_id]);
                replay.ResultJson=ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(result));account.World=world.ToByteArray();return replay;
            }
            if (retired && (request.Action == "medal-supply" || retiredExchange))
                throw Reject(ResultCode.ActivityUnavailable, "半夏服专属兑换及供给已退役。");
            var beforeWorld=world.Clone();
            ResourceRewardSummary[] costs;ResourceRewardSummary[] rewards;DependencyEnergyDraw[] draws;
            if(request.Action=="medal-supply")
            {
                costs=[new(){RewardType=95,Quantity=checked(120uL*payload.quantity)}];
                rewards=[new(){RewardType=4,DefinitionId=64080,Quantity=payload.quantity}];draws=[];
                foreach(var cost in costs)Pay(world,cost);
            }
            else if(request.Action is "exchange"or"exchange-protection")
            {
                var offer=OffersFor(request.Action,catalog.Offers)[payload.offer_id];if(world.Profile.Baseline.Role.Level<offer.MinimumLevel)throw Reject(ResultCode.UnsupportedCommand,"Source occult shop opens at player level60.");
                var counters=request.Action=="exchange-protection" ? InitializeProtectionCounters(progress) : offer.Daily?progress.ShopDailyBought:progress.MedalLifetimeBought;
                if(payload.quantity>offer.Limit-counters[offer.Id])throw Reject(ResultCode.ItemResourceAtLimit,"Source exchange allowance is exhausted.");
                costs=Multiply(offer.Costs,payload.quantity);rewards=Multiply(offer.Rewards,payload.quantity);draws=[];
                foreach(var cost in costs)Pay(world,cost);counters[offer.Id]=checked(counters[offer.Id]+payload.quantity);
            }
            else
            {
                if(world.Profile.Baseline.Role.Level<60)throw Reject(ResultCode.UnsupportedCommand,"Source occult ritual opens at player level60.");
                var count=request.Action=="occult-batch"?payload.times:1;
                costs=OccultCosts(payload.items,count);
                foreach(var cost in costs)Pay(world,cost);
                // Pay the complete batch first; each ritual keeps the original independent source draws.
                draws=Enumerable.Range(0,count).SelectMany(_=>payload.items.Select(id=>{
                    var input=catalog.EnergyInputs[id];var sample=draw(input.Maximum-input.Minimum+1);
                    if(sample<0 || sample>input.Maximum-input.Minimum)throw new InvalidDataException("Occult random sample is outside its exact configured interval.");
                    return new DependencyEnergyDraw(id,input.Minimum,input.Maximum,sample,checked(input.Minimum+sample));})).ToArray();
                rewards=OccultRewards(draws,payload.items.Length,catalog.EnergyResults);
            }
            var grant=grants.Grant(account,world,now,rewards);progress.Revision=checked(progress.Revision+1);account.World=world.ToByteArray();
            var response=new ExecuteFeatureActionResponse{Grant=grant,ResultJson=ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new{
                policy_id=IsWorkshop(request.Action)?WorkshopVersion:request.Action=="medal-supply"?MedalSupplyVersion:SixBoxDependencyCatalog.Version,action=request.Action,offer_id=payload.offer_id,replayed=false,energy=draws.Sum(row=>row.Value),
                energy_draws=draws,source_sha256=IsWorkshop(request.Action)?WorkshopSourceSha256:request.Action=="medal-supply"?MedalSupplySha256:SixBoxDependencyCatalog.ManifestSha256,projection=IsWorkshop(request.Action)?WorkshopProjection(world,progress,now):Projection(world,progress,retired)}))};Absolute(response,world);
            var committed=new OperationRecord{RequestSha256=hash,CommittedAtMs=now.ToUnixTimeMilliseconds(),
                ResourceRuleVersion=BanxiaResourceCatalog.Version,ResourceSourceSha256=resources.SourceSha256,
                DependencyRuleVersion=SixBoxDependencyCatalog.Version,DependencySourceSha256=SixBoxDependencyCatalog.ManifestSha256,
                ReceiptFormat=SixBoxDependencyCatalog.Version,Response=JsonSerializer.SerializeToUtf8Bytes(new SixBoxDependencyReceipt(
                    SixBoxDependencyCatalog.Version,SixBoxDependencyCatalog.Version,SixBoxDependencyCatalog.ManifestSha256,command,wireRequest,request.ToByteArray(),response.ToByteArray(),costs,rewards,draws,
                    costs.Concat(rewards).Select(row=>(row.RewardType,row.DefinitionId)).Distinct().Select(row=>new DependencyBalanceAudit(row.RewardType,row.DefinitionId,
                        Count(beforeWorld,row.RewardType,row.DefinitionId),Count(world,row.RewardType,row.DefinitionId))).ToArray(),
                    IsWorkshop(request.Action)?WorkshopVersion:request.Action=="medal-supply"?MedalSupplyVersion:null,IsWorkshop(request.Action)?WorkshopSourceSha256:request.Action=="medal-supply"?MedalSupplySha256:null))};
            if(IsWorkshop(request.Action))ValidateCommitted(committed,request.OperationId,command);
            data.Operations.Add(key,committed);
            return response;
        });
    }

    private object Projection(EnterWorldResponse world,SixBoxDependencyProgress progress,bool retired)=>new{
        policy_id=SixBoxDependencyCatalog.Version,state_version=progress.Revision,server_time=clock.GetUtcNow().ToUnixTimeSeconds(),
        resource_balances=SixBoxDependencyCatalog.ResourceWalletIds.Select(id=>new{currency_id=id,balance=Count(world,id,0).ToString(CultureInfo.InvariantCulture)}).ToArray(),
        shop_business_day=progress.ShopBusinessDay,shop_offers=catalog.Offers.Values.Where(row=>row.Daily).Select(row=>View(row,world,progress)).ToArray(),
        medal_offers=catalog.Offers.Values.Where(row=>!row.Daily&&(!retired||!BanxiaRetirement.RetiredOffer(row))).Select(row=>View(row,world,progress)).ToArray(),
        energy_inputs=catalog.EnergyInputs.Values.ToArray(),maximum_energy_slots=3,
        policy_boundary=retired?"半夏专属纪念牌已退役；其余两类纪念牌及普通资源兑换不变。":"三牌独立永久有效；缺失活动表采用已批准本地同表；仅实际扣材；秘术为源区间独立等概率；公共采集保护商品6..8尚未发布。"
        };
    private static object View(DependencyOffer offer,EnterWorldResponse world,SixBoxDependencyProgress progress)
    {var used=(offer.Daily?progress.ShopDailyBought:progress.MedalLifetimeBought)[offer.Id];var remaining=offer.Limit-used;
        var maximum=Math.Min(remaining,offer.Costs.Min(row=>Count(world,row.RewardType,row.DefinitionId)/row.Quantity));
        if(world.Profile.Baseline.Role.Level<offer.MinimumLevel)maximum=0;
        return new{id=offer.Id,source_row=offer.SourceRow,limit=offer.Limit,used,remaining,max_purchase_count=maximum,daily=offer.Daily,
            minimum_level=offer.MinimumLevel,costs=offer.Costs,rewards=offer.Rewards};}

    private static (AccountRecord,EnterWorldResponse,SixBoxDependencyProgress) Read(SaveData data,ulong accountId)
    {
        RequireCurrent(data);var account=data.Accounts.SingleOrDefault(row=>row.AccountId==accountId)??throw Reject(ResultCode.InvalidCredentials,"Dependency account is absent.");
        if(account.World is null)throw Reject(ResultCode.RoleRequired,"Dependency action requires a role.");
        var world=EnterWorldResponse.Parser.ParseFrom(account.World);return(account,world,account.Dependencies!);
    }
    private static void ValidatePayload(string action,SixBoxDependencyPayload payload,IReadOnlyDictionary<string,DependencyOffer> offers,IReadOnlyDictionary<uint,DependencyEnergyInput> inputs)
    {
        if(IsWorkshop(action)){ValidateWorkshopPayload(action,payload);return;}
        if(payload.times!=0)throw Reject(ResultCode.BadPayload,"Only occult-batch accepts ritual times.");
        if(payload.items is null || payload.offer_id is null || action=="exchange" && (payload.quantity==0 || payload.items.Length!=0 || !offers.ContainsKey(payload.offer_id)) ||
            action=="occult" && (payload.quantity!=0 || payload.offer_id.Length!=0 || payload.items.Length is <1 or >3 || payload.items.Any(id=>!inputs.ContainsKey(id))))
            throw Reject(ResultCode.BadPayload,"Dependency action selectors do not match the exact source offer or one-to-three energy slots.");
        if(action=="medal-supply" && (payload.quantity==0 || payload.offer_id.Length!=0 || payload.items.Length!=0))
            throw Reject(ResultCode.BadPayload,"Medal supply requires a positive quantity and no source-exchange or ritual selectors.");
    }
    private static ResourceRewardSummary[] Multiply(IReadOnlyList<ResourceRewardSummary> values,uint quantity)=>values.Select(row=>new ResourceRewardSummary{
        RewardType=row.RewardType,DefinitionId=row.DefinitionId,Quantity=checked(row.Quantity*quantity)}).ToArray();
    private static ulong Count(EnterWorldResponse world,uint type,uint definition)=>type==4?world.Inventory.Baseline.Items.SingleOrDefault(row=>row.ItemId==definition)?.Quantity??0:
        world.Wallet.Baseline.Currencies.SingleOrDefault(row=>row.CurrencyId==(type==95?3:type))?.Balance??0;
    private static void Pay(EnterWorldResponse world,ResourceRewardSummary cost)
    {
        if(Count(world,cost.RewardType,cost.DefinitionId)<cost.Quantity)throw Reject(ResultCode.ItemNotEnough,"The exact source exchange material is insufficient.");
        if(cost.RewardType==4){var stack=world.Inventory.Baseline.Items.Single(row=>row.ItemId==cost.DefinitionId);stack.Quantity-=cost.Quantity;if(stack.Quantity==0)world.Inventory.Baseline.Items.Remove(stack);}
        else world.Wallet.Baseline.Currencies.Single(row=>row.CurrencyId==(cost.RewardType==95?3:cost.RewardType)).Balance-=cost.Quantity;
    }
    private static void Absolute(ExecuteFeatureActionResponse response,EnterWorldResponse world)
    {response.CurrencyBalances.Clear();response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(row=>row.Clone()));response.ItemStacks.Clear();response.ItemStacks.Add(response.Grant.ItemStacks.Select(row=>row.Clone()));}
    private static void Settle(SixBoxDependencyProgress progress,DateTimeOffset now)
    {var day=Day(now);if(string.CompareOrdinal(day,progress.ShopBusinessDay)<0)throw new InvalidDataException("Dependency business clock moved backwards.");if(progress.ShopBusinessDay==day)return;progress.ShopBusinessDay=day;foreach(var id in progress.ShopDailyBought.Keys)progress.ShopDailyBought[id]=0;if(progress.WonderlandProtectionDailyBought is not null)foreach(var id in progress.WonderlandProtectionDailyBought.Keys)progress.WonderlandProtectionDailyBought[id]=0;}
    public static string Day(DateTimeOffset now)=>now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
    public static void RequireCurrent(SaveData data)
    {if(data.DependencyRuleVersion!=SixBoxDependencyCatalog.Version)throw new InvalidDataException("Six-box dependencies require explicit backed-up historical-save activation.");ValidateShape(data);}
    public static void ValidateShape(SaveData data)
    {
        if(data.DependencyRuleVersion is null){if(data.Accounts.Any(row=>row.Dependencies is not null)||data.Operations.Values.Any(row=>row.DependencyRuleVersion is not null||row.DependencySourceSha256 is not null))throw new InvalidDataException("Partial six-box activation.");return;}
        if(data.DependencyRuleVersion!=SixBoxDependencyCatalog.Version)throw new InvalidDataException("Unknown six-box save version.");
        foreach(var account in data.Accounts.Where(row=>row.World is not null))
        {
            var progress=account.Dependencies??throw new InvalidDataException("Activated role lacks dependency progress.");
            if(progress.RuleVersion!=SixBoxDependencyCatalog.Version || progress.SourceSha256!=SixBoxDependencyCatalog.ManifestSha256 || progress.Revision==0 ||
                !DateOnly.TryParseExact(progress.ShopBusinessDay,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out _) || progress.ShopDailyBought is null || progress.MedalLifetimeBought is null)
                throw new InvalidDataException("Dependency progress source or business date is invalid.");
            foreach(var daily in new[]{true,false})
            {var expected=SixBoxDependencyCatalog.ExpectedOffers.Values.Where(row=>row.Daily==daily).ToDictionary(row=>row.Id);var actual=daily?progress.ShopDailyBought:progress.MedalLifetimeBought;
                if(!actual.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(expected.Keys) || actual.Any(row=>row.Value>expected[row.Key].Limit))throw new InvalidDataException("Dependency quota shape or exact source cap is invalid.");}
            ValidateProtectionLedger(data,account,progress);
            var expectedDaily=progress.ShopDailyBought.Keys.ToDictionary(id=>id,_=>0u,StringComparer.Ordinal);
            var expectedLifetime=progress.MedalLifetimeBought.Keys.ToDictionary(id=>id,_=>0u,StringComparer.Ordinal);ulong committed=0;
            foreach(var (key,operation) in data.Operations.Where(row=>row.Key.StartsWith(account.AccountId.ToString(CultureInfo.InvariantCulture)+"/",StringComparison.Ordinal)&&row.Value.DependencyRuleVersion==SixBoxDependencyCatalog.Version))
            {
                var parts=key.Split('/');var operationId=ByteString.CopyFrom(Convert.FromHexString(parts[2]));ValidateCommitted(operation,operationId,ushort.Parse(parts[1],CultureInfo.InvariantCulture));committed++;
                var receipt=JsonSerializer.Deserialize<SixBoxDependencyReceipt>(operation.Response)!;var request=ExecuteFeatureActionRequest.Parser.ParseFrom(receipt.Request);
                if(request.Action!="exchange")continue;
                var payload=JsonSerializer.Deserialize<SixBoxDependencyPayload>(request.PayloadJson.Span,PayloadJson)!;var offer=SixBoxDependencyCatalog.ExpectedOffers[payload.offer_id];
                if(offer.Daily){if(Day(DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs))==progress.ShopBusinessDay)expectedDaily[offer.Id]=checked(expectedDaily[offer.Id]+payload.quantity);}
                else expectedLifetime[offer.Id]=checked(expectedLifetime[offer.Id]+payload.quantity);
            }
            if(progress.Revision!=checked(1+committed)||expectedDaily.Any(row=>progress.ShopDailyBought[row.Key]!=row.Value)||expectedLifetime.Any(row=>progress.MedalLifetimeBought[row.Key]!=row.Value))
                throw new InvalidDataException("Dependency revision or quotas differ from the complete committed source ledger.");
            var world=EnterWorldResponse.Parser.ParseFrom(account.World);
            if(SixBoxDependencyCatalog.ResourceWalletIds.Any(id=>world.Wallet.Baseline.Currencies.Count(row=>row.CurrencyId==id)!=1))throw new InvalidDataException("Independent three-resource wallet is incomplete.");
        }
    }
    public static void ValidateCommitted(OperationRecord operation,ByteString operationId,ushort command)
    {
        if(command is not(158 or 259) || operation.DependencyRuleVersion!=SixBoxDependencyCatalog.Version || operation.DependencySourceSha256!=SixBoxDependencyCatalog.ManifestSha256 || operation.ReceiptFormat!=SixBoxDependencyCatalog.Version)
            throw new InvalidDataException("Dependency operation lacks its exact command/source envelope.");
        var receipt=JsonSerializer.Deserialize<SixBoxDependencyReceipt>(operation.Response)??throw new InvalidDataException("Dependency receipt is null.");
        if(receipt.Format!=SixBoxDependencyCatalog.Version || receipt.RuleVersion!=SixBoxDependencyCatalog.Version || receipt.SourceSha256!=SixBoxDependencyCatalog.ManifestSha256 ||
            receipt.Command!=command || receipt.WireRequest is not{Length:>0} || receipt.Request is not{Length:>0} || receipt.Response is not{Length:>0} || receipt.Costs is null || receipt.Rewards is null || receipt.EnergyDraws is null || receipt.Balances is null || Hash(receipt.WireRequest)!=operation.RequestSha256)
            throw new InvalidDataException("Dependency receipt source/request identity is invalid.");
        var request=ExecuteFeatureActionRequest.Parser.ParseFrom(receipt.Request);if(request.OperationId!=operationId || request.Feature!=Feature || request.Action is not("exchange"or"occult"or"medal-supply"or"exchange-protection"or"occult-batch"))throw new InvalidDataException("Dependency receipt command selectors changed.");
        var supply=request.Action=="medal-supply";
        if(IsWorkshop(request.Action)) { ValidateWorkshopCommitted(operation,operationId,command,receipt,request);return; }
        if(supply ? receipt.LocalPolicyVersion!=MedalSupplyVersion || receipt.LocalPolicySha256!=MedalSupplySha256 : receipt.LocalPolicyVersion is not null || receipt.LocalPolicySha256 is not null)
            throw new InvalidDataException("Dependency receipt local policy does not match its exact action.");
        if(command==259&&!receipt.WireRequest.AsSpan().SequenceEqual(receipt.Request)||command==158&&!NativeRequest(DLHH.Protocol.Activity.V1.PurchaseValueSaleOfferRequest.Parser.ParseFrom(receipt.WireRequest)).Equals(request))
            throw new InvalidDataException("Dependency wire request differs from its exact source action.");
        var payload=JsonSerializer.Deserialize<SixBoxDependencyPayload>(request.PayloadJson.Span,PayloadJson)??throw new InvalidDataException("Dependency receipt payload is null.");
        ValidatePayload(request.Action,payload,SixBoxDependencyCatalog.ExpectedOffers,SixBoxDependencyCatalog.ExpectedEnergyInputs);
        ResourceRewardSummary[] costs;ResourceRewardSummary[] rewards;
        if(supply)
        {
            if(receipt.EnergyDraws.Length!=0)throw new InvalidDataException("Fixed medal supply cannot carry random draws.");
            costs=[new(){RewardType=95,Quantity=checked(120uL*payload.quantity)}];
            rewards=[new(){RewardType=4,DefinitionId=64080,Quantity=payload.quantity}];
        }
        else if(request.Action=="exchange")
        {var offer=SixBoxDependencyCatalog.ExpectedOffers[payload.offer_id];if(receipt.EnergyDraws.Length!=0 || payload.quantity>offer.Limit)throw new InvalidDataException("Dependency exchange receipt carries impossible quota or random evidence.");costs=Multiply(offer.Costs,payload.quantity);rewards=Multiply(offer.Rewards,payload.quantity);}
        else
        {
            if(receipt.EnergyDraws.Length!=payload.items.Length)throw new InvalidDataException("Occult receipt lacks every input draw.");
            for(var i=0;i<payload.items.Length;i++){var input=SixBoxDependencyCatalog.ExpectedEnergyInputs[payload.items[i]];var sample=receipt.EnergyDraws[i];
                if(sample.ItemId!=input.ItemId || sample.Minimum!=input.Minimum || sample.Maximum!=input.Maximum || sample.Sample<0 || sample.Sample>input.Maximum-input.Minimum || sample.Value!=input.Minimum+sample.Sample)throw new InvalidDataException("Occult frozen per-crystal sample differs from its exact interval.");}
            costs=payload.items.GroupBy(id=>id).Select(group=>new ResourceRewardSummary{RewardType=4,DefinitionId=group.Key,Quantity=checked((ulong)group.Count())}).ToArray();
            var total=receipt.EnergyDraws.Sum(row=>row.Value);rewards=SixBoxDependencyCatalog.ExpectedEnergyResults.Single(row=>total>=row.Minimum&&total<=row.Maximum).Rewards.Select(row=>row.Clone()).ToArray();
        }
        var response=ExecuteFeatureActionResponse.Parser.ParseFrom(receipt.Response);
        if(!receipt.Costs.SequenceEqual(costs)||!receipt.Rewards.SequenceEqual(rewards)||response.Grant is null||!response.Grant.Rewards.SequenceEqual(rewards)||
            response.Grant.HeroUpserts.Count!=0||response.Grant.EquipmentUpserts.Count!=0||response.Grant.SoulBoneUpserts.Count!=0||response.Grant.GrantedHeroes.Count!=0||response.Grant.GrantedEquipment.Count!=0||
            response.Grant.VipExperience!=0||response.Grant.VipLevel!=0||
            response.ItemStacks.Select(row=>row.ItemId).Distinct().Count()!=response.ItemStacks.Count||!response.ItemStacks.Equals(response.Grant.ItemStacks)||
            response.CurrencyBalances.Select(row=>row.CurrencyId).Distinct().Count()!=response.CurrencyBalances.Count||
            !response.CurrencyBalances.Select(row=>(row.CurrencyId,row.Balance)).SequenceEqual(response.Grant.CurrencyBalances.Select(row=>(row.CurrencyId,row.Balance))))
            throw new InvalidDataException("Dependency receipt does not contain its full exact debit/grant domain.");
        var touched=costs.Concat(rewards).Select(row=>(row.RewardType,row.DefinitionId)).ToHashSet();
        if(receipt.Balances.Length!=touched.Count||!receipt.Balances.Select(row=>(row.RewardType,row.DefinitionId)).ToHashSet().SetEquals(touched))throw new InvalidDataException("Dependency receipt lacks unique before/after balances for its complete cost/reward domain.");
        foreach(var balance in receipt.Balances)
        {
            var paid=costs.Where(row=>row.RewardType==balance.RewardType&&row.DefinitionId==balance.DefinitionId).Aggregate(0uL,(sum,row)=>checked(sum+row.Quantity));
            var award=rewards.Where(row=>row.RewardType==balance.RewardType&&row.DefinitionId==balance.DefinitionId).Aggregate(0uL,(sum,row)=>checked(sum+row.Quantity));
            if(balance.Before<paid||ulong.MaxValue-(balance.Before-paid)<award||balance.After!=balance.Before-paid+award)throw new InvalidDataException("Dependency receipt balance delta differs from its exact source price and reward.");
            var actual=balance.RewardType==4?response.ItemStacks.SingleOrDefault(row=>row.ItemId==balance.DefinitionId)?.Quantity:
                response.CurrencyBalances.SingleOrDefault(row=>row.CurrencyId==(balance.RewardType==95?3:balance.RewardType))?.Balance;
            if(actual!=balance.After)throw new InvalidDataException("Dependency response absolute balance differs from its frozen debit/grant audit.");
        }
        using var result=JsonDocument.Parse(response.ResultJson.Memory);
        if(result.RootElement.GetProperty("policy_id").GetString()!=(supply?MedalSupplyVersion:SixBoxDependencyCatalog.Version)||result.RootElement.GetProperty("source_sha256").GetString()!=(supply?MedalSupplySha256:SixBoxDependencyCatalog.ManifestSha256)||result.RootElement.GetProperty("action").GetString()!=request.Action||result.RootElement.GetProperty("replayed").GetBoolean()||
            result.RootElement.GetProperty("energy").GetInt32()!=receipt.EnergyDraws.Sum(row=>row.Value))throw new InvalidDataException("Dependency result audit differs from its frozen source receipt.");
    }
    private static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    private static CommandRejectedException Reject(ResultCode code,string message)=>new(code,message);
}
