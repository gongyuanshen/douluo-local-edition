using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.DivineWing.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class DivineWingService(LocalStore store,TimeProvider clock,HeroDevelopmentService heroes,HeroGrowth growth,Func<int,int>? random=null)
{
    public const string Version="local-divine-wing-v1";
    public const string GemConvertFeature="divine-wing-gem-convert-v1";
    public const string GemConvertAction="convert";
    public const ushort FeatureActionCommand=259;
    public const ushort ConvertGemCommand=288;
    private static DivineWingSourceCatalog Catalog=>DivineWingSourceCatalog.Shared;
    private readonly Func<int,int> _draw=random??RandomNumberGenerator.GetInt32;

    public ComposeDivineWingResponse Compose(ulong accountId,ComposeDivineWingRequest request)=>Execute(accountId,86,request,ComposeDivineWingResponse.Parser);
    public ChangeDivineWingLoadoutResponse ChangeLoadout(ulong accountId,ChangeDivineWingLoadoutRequest request)=>Execute(accountId,87,request,ChangeDivineWingLoadoutResponse.Parser);
    public AdvanceDivineWingStrengthResponse AdvanceStrength(ulong accountId,AdvanceDivineWingStrengthRequest request)=>Execute(accountId,88,request,AdvanceDivineWingStrengthResponse.Parser);
    public RefineDivineWingResponse Refine(ulong accountId,RefineDivineWingRequest request)=>Execute(accountId,89,request,RefineDivineWingResponse.Parser);
    public EcloseDivineWingResponse Eclose(ulong accountId,EcloseDivineWingRequest request)=>Execute(accountId,90,request,EcloseDivineWingResponse.Parser);
    public AdvanceDivineWingQualityResponse AdvanceQuality(ulong accountId,AdvanceDivineWingQualityRequest request)=>Execute(accountId,91,request,AdvanceDivineWingQualityResponse.Parser);
    public InlayDivineWingGemResponse InlayGem(ulong accountId,InlayDivineWingGemRequest request)=>Execute(accountId,92,request,InlayDivineWingGemResponse.Parser);
    public ComposeDivineWingGemResponse ComposeGem(ulong accountId,ComposeDivineWingGemRequest request)=>Execute(accountId,93,request,ComposeDivineWingGemResponse.Parser);
    public ConfirmDivineWingLifecycleResponse ConfirmLifecycle(ulong accountId,ConfirmDivineWingLifecycleRequest request)=>Execute(accountId,95,request,ConfirmDivineWingLifecycleResponse.Parser);
    public DecomposeDivineWingGemResponse DecomposeGem(ulong accountId,DecomposeDivineWingGemRequest request)=>Execute(accountId,96,request,DecomposeDivineWingGemResponse.Parser);

    private T Execute<T>(ulong accountId,ushort command,IMessage request,MessageParser<T> parser) where T:IMessage<T>
    {
        ValidateRequest(command,request);
        return store.Commit(data=>
        {
            FormationReceiptPolicy.RequireCurrent(data);
            var at=clock.GetUtcNow();
            var (account,world,_,partners,_)=heroes.ReadRole(data,accountId,projectionTime:at);
            ValidateInvestments(account,world);RequireOpen(world);
            var key=OperationKey(accountId,command,request);
            if(data.Operations.TryGetValue(key,out var previous))
            {
                if(previous.RequestSha256!=Hash(request.ToByteArray()))throw Reject(ResultCode.RequestConflict,"神翼操作标识已用于不同请求。");
                var receipt=ReadReceipt(previous,accountId,command);
                var replay=parser.ParseFrom(receipt.Response);
                Reconcile(Mutation(replay),world,true,Mutation(replay).ItemStacks.Select(x=>x.ItemId).ToArray());
                var currentIds=Items(world).Select(x=>x.DivineWingInstanceId).ToHashSet();
                foreach(var retired in Items(EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore)).Concat(Items(EnterWorldResponse.Parser.ParseFrom(receipt.WorldAfter)))
                    .Select(x=>x.DivineWingInstanceId).Distinct().Where(id=>!currentIds.Contains(id)))
                    if(!Mutation(replay).RemovedDivineWingInstanceIds.Contains(retired))Mutation(replay).RemovedDivineWingInstanceIds.Add(retired);
                return replay;
            }
            var before=world.ToByteArray();var beforeState=StateBytes(account.DivineWingState);var draws=new List<DivineWingDraw>();
            int Draw(int upper)
            {
                var value=_draw(upper);
                if(value<0||value>=upper)throw new InvalidDataException("Divine-wing random source returned an out-of-range result.");
                draws.Add(new(upper,value));return value;
            }
            var response=Apply(command,request,account,world,at,Draw,data.TicketSigningKey);
            Refresh(world,account);
            growth.ApplyFormation(world,partners,HeartMethodService.Context(account,at));
            CompleteAction(command,request,account,world);
            Reconcile(Mutation(response),world,false,EnterWorldResponse.Parser.ParseFrom(before).Inventory.Baseline.Items.Select(x=>x.ItemId));
            account.World=world.ToByteArray();
            var receiptAfter=new DivineWingReceipt(Version,DivineWingSourceCatalog.SourceSha256,DivineWingSourceCatalog.PolicySha256,accountId,command,
                request.ToByteArray(),response.ToByteArray(),before,account.World,beforeState,StateBytes(account.DivineWingState),draws.ToArray(),at.ToUnixTimeMilliseconds());
            var record=new OperationRecord{ReceiptFormat=Version,RequestSha256=Hash(request.ToByteArray()),Response=JsonSerializer.SerializeToUtf8Bytes(receiptAfter),CommittedAtMs=at.ToUnixTimeMilliseconds()};
            data.Operations.Add(key,record);
            ValidateCommitted(data,record,ByteString.CopyFrom(Convert.FromHexString(key.Split('/')[2])),accountId,command);
            store.RegisterFinalReceipt(data,key,record);
            return parser.ParseFrom(response.ToByteArray());
        });
    }

    private static IMessage Apply(ushort command,IMessage request,AccountRecord account,EnterWorldResponse world,DateTimeOffset at,Func<int,int> draw,byte[] signingKey,bool legacy42=false)=>command switch
    {
        86=>ApplyCompose(account,world,(ComposeDivineWingRequest)request),
        87=>ApplyLoadout(account,world,(ChangeDivineWingLoadoutRequest)request),
        88=>ApplyStrength(account,world,(AdvanceDivineWingStrengthRequest)request),
        89=>ApplyRefine(account,world,(RefineDivineWingRequest)request),
        90=>ApplyEclose(account,world,(EcloseDivineWingRequest)request,draw),
        91=>ApplyQuality(account,world,(AdvanceDivineWingQualityRequest)request),
        92=>ApplyInlay(world,(InlayDivineWingGemRequest)request),
        93=>ApplyGemCompose(world,(ComposeDivineWingGemRequest)request,draw),
        95=>ApplyLifecycle(account,world,(ConfirmDivineWingLifecycleRequest)request,at,signingKey,legacy42),
        96=>ApplyGemDecompose(world,(DecomposeDivineWingGemRequest)request,draw),
        _=>throw new InvalidDataException("Unsupported divine-wing mutation command.")
    };

    private static DivineWingMutation Mutation(IMessage message)=>(DivineWingMutation)message.Descriptor.FindFieldByNumber(1).Accessor.GetValue(message);
    private static DivineWingInstance[] Items(EnterWorldResponse world)=>world.DivineWings.SelectMany(x=>x.BaselineChunk.DivineWings).ToArray();
    private static DivineWingInstance Owned(EnterWorldResponse world,ulong id)=>Items(world).SingleOrDefault(x=>x.DivineWingInstanceId==id)
        ??throw Reject(ResultCode.DivineWingNotFound,"指定神翼实例不存在。");
    private static DivineWingInvestment Investment(AccountRecord account,ulong id)=>account.DivineWingState!.Investments[id];
    private static void RequireOpen(EnterWorldResponse world)
    {if(world.Profile.Baseline.Role.Level<Catalog.Source.FeatureOpenLevel)throw Reject(ResultCode.DivineWingFeatureLocked,$"神翼需要角色{Catalog.Source.FeatureOpenLevel}级。");}
    private static void RequirePage(DivineWingInstance item,uint page)
    {
        var rule=Catalog.Source.TabUnlocks.Single(x=>x.Page==page);var definition=Catalog.Definition(item.DivineWingDefinitionId);
        if(item.BreakthroughLevel<rule.MinimumBreakthroughLevel||item.RefineLevel<rule.MinimumRefineLevel||item.EclosionLevel<rule.MinimumEclosionLevel||definition.Quality<rule.MinimumQuality)
            throw Reject(ResultCode.DivineWingFeatureLocked,rule.UserTip);
    }
    private static void Pay(EnterWorldResponse world,uint type,uint id,ulong quantity)
    {
        if(quantity==0)return;
        if(type==4)
        {
            var item=world.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==id);
            if(item is null||item.Quantity<quantity)throw Reject(ResultCode.DivineWingMaterialNotEnough,$"神翼需要物品{id}×{quantity}。");
            item.Quantity-=quantity;if(item.Quantity==0)world.Inventory.Baseline.Items.Remove(item);
        }
        else
        {
            var currency=world.Wallet.Baseline.Currencies.SingleOrDefault(x=>x.CurrencyId==CurrencyId(type));
            if(currency is null||currency.Balance<quantity)throw Reject(ResultCode.DivineWingCurrencyNotEnough,$"神翼需要货币{type}×{quantity}。");
            currency.Balance-=quantity;
        }
    }
    private static void Add(EnterWorldResponse world,uint type,uint id,ulong quantity)
    {
        if(quantity==0)return;
        if(type==4)
        {
            var item=world.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==id);
            if(item is null){item=new ItemStack{ItemId=id};world.Inventory.Baseline.Items.Add(item);}item.Quantity=checked(item.Quantity+quantity);
        }
        else
        {
            var currency=world.Wallet.Baseline.Currencies.SingleOrDefault(x=>x.CurrencyId==CurrencyId(type));
            if(currency is null){currency=new(){CurrencyId=CurrencyId(type)};world.Wallet.Baseline.Currencies.Add(currency);}currency.Balance=checked(currency.Balance+quantity);
        }
    }
    private static uint CurrencyId(uint type)=>type switch{52=>2u,95=>3u,_=>throw new InvalidDataException($"Unpublished divine-wing payment currency {type}.")};
    private static void PayCultivation(AccountRecord account,EnterWorldResponse world,DivineWingInstance item,string kind,IEnumerable<DLHH.Protocol.Catalog.V1.DivineWingResourceCost> costs)
    {
        foreach(var cost in costs)
        {
            Pay(world,cost.RewardType,cost.DefinitionId,cost.Quantity);
            Investment(account,item.DivineWingInstanceId).Costs.Add(new(kind,cost.RewardType,cost.DefinitionId,cost.Quantity));
        }
    }
    private static bool Refundable(DivineWingPaidCost cost)=>cost.Kind is not("Strengthen" or "Breakthrough")||cost.RewardType!=52;
    private static void Refresh(EnterWorldResponse world,AccountRecord account,bool legacy42=false)
    {
        foreach(var item in Items(world))
        {
            if(legacy42)Catalog.ApplyLegacy42(item);else Catalog.Apply(item);
            item.HasRecoverableInvestment=Investment(account,item.DivineWingInstanceId).Costs.Any(Refundable);
        }
        ResourceRecovery.AfterMutation(world);
    }
    private static void Reconcile(DivineWingMutation mutation,EnterWorldResponse world,bool replayed,IEnumerable<uint> priorItems)
    {
        var ids=priorItems.Concat(world.Inventory.Baseline.Items.Select(x=>x.ItemId)).Distinct().Order().ToArray();
        mutation.DivineWingUpserts.Clear();mutation.DivineWingUpserts.Add(Items(world).Select(x=>x.Clone()));
        mutation.ItemStacks.Clear();mutation.ItemStacks.Add(ids.Select(id=>new ItemStack{ItemId=id,Quantity=world.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==id)?.Quantity??0}));
        mutation.CurrencyBalances.Clear();mutation.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(x=>x.Clone()));
        mutation.AffectedHeroes.Clear();mutation.AffectedHeroes.Add(world.Heroes.SelectMany(x=>x.BaselineChunk.Heroes).Select(x=>x.Clone()));
        mutation.FormationCombatPower=world.Formation.Baseline.CombatPower;mutation.Replayed=replayed;
    }
    private static string Hash(byte[] value)=>Convert.ToHexString(SHA256.HashData(value));
    private static byte[] StateBytes(DivineWingState? state)=>JsonSerializer.SerializeToUtf8Bytes(state);
    private static string Fingerprint(AccountRecord account,DivineWingInstance item)=>Hash(item.ToByteArray().Concat(JsonSerializer.SerializeToUtf8Bytes(Investment(account,item.DivineWingInstanceId))).ToArray());
    private static string OperationKey(ulong account,ushort command,IMessage request)
    {
        var id=OperationId(request);
        // Incremental actions append immutable signed receipts; the public action ID never changes.
        if(command is 88 or 89)id=ByteString.CopyFrom(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{account}/{command}/").Concat(request.ToByteArray()).ToArray())[..16]);
        return $"{account}/{command}/{Convert.ToHexString(id.Span)}";
    }
    private static ByteString OperationId(IMessage request)=>(ByteString)request.Descriptor.FindFieldByNumber(1).Accessor.GetValue(request);
    private static CommandRejectedException Reject(ResultCode code,string message)=>new(code,message);
}
