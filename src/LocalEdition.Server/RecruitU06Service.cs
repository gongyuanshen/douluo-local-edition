using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.ShenYu.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class RecruitU06Progress
{
    public string Version {get;set;}=RecruitU06Catalog.Version;
    public string BusinessDay {get;set;}="";
    public uint PaidCount {get;set;}
    public uint FreeUsed {get;set;}
    public ulong FreeReadyAtMs {get;set;}
    public uint Lucky {get;set;}
    public uint PrayerCount {get;set;}
    public uint TwentyCount {get;set;}
    public ulong Redemptions {get;set;}
    public ulong Sequence {get;set;}
}
public sealed record RecruitU06Draw(int Upper,int Value,uint DefinitionId,uint FragmentId);
public sealed record RecruitU06Receipt(string Version,string SourceSha256,ulong AccountId,uint Command,byte[] Request,byte[] Response,
    long AtMs,RecruitU06Progress Before,RecruitU06Progress After,byte[] WorldBefore,byte[] WorldAfter,byte[] PartnersBefore,byte[] PartnersAfter,
    ulong? NextHeroBefore,ulong? NextHeroAfter,DailyTaskState? TasksBefore,DailyTaskState TasksAfter,HeartMethodProgress? HeartBefore,SoulCoreProgress? CoreBefore,RecruitU06Draw[] Draws)
{
    // Missing in legacy receipts means no title input, never the account's current title state.
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TitleState? TitlesBefore {get;init;}
}

public sealed partial class RecruitU06Service
{
    private readonly LocalStore store;private readonly TimeProvider clock;private readonly HeroGrowth growth;private readonly Func<int,int> draw;
    private readonly DailyTaskService tasks;private readonly AcquisitionRewards rewards;private readonly uint[] itemIds;
    public RecruitU06Catalog Catalog {get;}
    public RecruitU06Service(LocalStore store,TimeProvider clock,string catalogRoot,HeroGrowth growth,Func<int,int>? draw=null)
    {
        this.store=store;this.clock=clock;this.growth=growth;this.draw=draw??RandomNumberGenerator.GetInt32;
        Catalog=new(catalogRoot);tasks=new(store,clock,catalogRoot);rewards=new(catalogRoot);itemIds=new InventoryCatalog(catalogRoot).Items.Definitions.Select(x=>x.DefinitionId).ToArray();
        foreach(var row in Catalog.Pools[10])
        {
            var definition=growth.Partners.ByDefinition(row.DefinitionId);var hero=growth.Partners.CreateHero(row.DefinitionId,2);
            if(definition.FragmentId!=row.FragmentId||definition.Color!=row.Quality||!growth.Partners.CanGrant(row.DefinitionId))throw new InvalidDataException("U06 real fragment/partner source mapping differs.");
            growth.Awakening.Validate(hero);_=growth.PartnerBattle.For(hero);rewards.Validate([new(){RewardType=4,DefinitionId=row.FragmentId,Quantity=5}]);
        }
        foreach(var id in Catalog.Reds.Values.SelectMany(x=>x)){var hero=growth.Partners.CreateHero(id,2);growth.Awakening.Validate(hero);_=growth.PartnerBattle.For(hero);}
    }
    public static void Initialize(AccountRecord account,EnterWorldResponse world,DateTimeOffset now)
    {
        if(account.RecruitU06 is not null||world.Shop.Baseline.RecruitPools.Any(x=>x.PoolId is 3 or 10))throw new InvalidDataException("Unknown existing U06 state cannot be inferred or overwritten.");
        account.RecruitU06=new(){BusinessDay=Day(now)};world.Shop.Baseline.RecruitPools.Add(new ShopRecruitPoolState{PoolId=3});world.Shop.Baseline.RecruitPools.Add(new ShopRecruitPoolState{PoolId=10});
    }
    public static void Settle(AccountRecord account,EnterWorldResponse world,DateTimeOffset now) =>
        Settle(account,world,now,currentClock:false);

    internal static void SettleCurrent(AccountRecord account,EnterWorldResponse world,DateTimeOffset now) =>
        Settle(account,world,now,currentClock:true);

    private static void Settle(AccountRecord account,EnterWorldResponse world,DateTimeOffset now,bool currentClock)
    {
        if(account.RecruitU06 is not{} state)return;
        var day=Day(now);var compare=string.CompareOrdinal(day,state.BusinessDay);
        if(compare<0)
        {
            if(!currentClock||!DateOnly.TryParseExact(state.BusinessDay,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var durableDay))
                throw new InvalidDataException("U06 source business day is invalid or moved backwards.");
            var durableAt=new DateTimeOffset(durableDay.ToDateTime(TimeOnly.MinValue),TimeSpan.FromHours(8));
            throw new DurableClockBehindException("U06 business day",now.ToUnixTimeMilliseconds(),durableAt.ToUnixTimeMilliseconds());
        }
        if(compare>0){state.BusinessDay=day;state.PaidCount=0;state.FreeUsed=0;}
        var prayer=world.Shop.Baseline.RecruitPools.Single(x=>x.PoolId==3);prayer.FreeUsed=state.FreeUsed;prayer.FreeReadyAtMs=state.FreeReadyAtMs;prayer.DrawCount=state.PrayerCount;prayer.ShenyuLucky=state.Lucky;
        world.Shop.Baseline.RecruitPools.Single(x=>x.PoolId==10).DrawCount=state.TwentyCount;
    }
    public GetShenYuStateResponse Get(ulong accountId,GetShenYuStateRequest request)
    {
        if(!request.Equals(new GetShenYuStateRequest()))throw Reject(ResultCode.BadPayload,"249 is an exact empty read request.");
        var capture=store.ReadPublished(accountId,(data,stamp)=>
        {
            var(account,world)=Read(data,accountId);var now=clock.GetUtcNow();RequireLevel(world,60);PrepareTime(account,world,now);
            var response=new GetShenYuStateResponse{Projection=Projection(account,now)};
            return RecruitU06Protocol.Stamp(response,249,world,tasks.Project(account,world,now),stamp);
        });return GetShenYuStateResponse.Parser.ParseFrom(capture.Payload.Span);
    }
    public PrayShenYuResponse Pray(ulong accountId,PrayShenYuRequest request)=>PrayShenYuResponse.Parser.ParseFrom(Execute(accountId,250,request,request.OpId));
    public RedeemShenYuResponse Redeem(ulong accountId,RedeemShenYuRequest request)=>RedeemShenYuResponse.Parser.ParseFrom(Execute(accountId,251,request,request.OpId));
    public RecruitShopResponse Twenty(ulong accountId,RecruitShopRequest request)=>RecruitShopResponse.Parser.ParseFrom(Execute(accountId,70,request,request.OpId));
    private byte[] Execute(ulong accountId,uint command,IMessage request,ByteString op)
    {
        if(op.Length!=16)throw Reject(ResultCode.BadPayload,"U06 needs an actual16-byte operation ID.");
        ValidateRequest(command,request);var key=$"{accountId}/{command}/{Convert.ToHexString(op.Span)}";var hash=FormationReceiptPolicy.Hash(request.ToByteArray());
        DateTimeOffset acceptedAt=default;
        var captured=store.CommitPublished(accountId,data=>
        {
            var(account,world)=Read(data,accountId);var now=acceptedAt=clock.GetUtcNow();
            if(data.Operations.TryGetValue(key,out var old))
            {
                if(old.RequestSha256!=hash||old.RecruitU06Receipt is not{} receipt||receipt.Command!=command||receipt.AccountId!=accountId)throw Reject(ResultCode.RequestConflict,"U06 operation ID belongs to another exact request.");
                PrepareTime(account,world,now);var result=Response(command,receipt.Response);Refresh(result,account,world,now,true);account.World=world.ToByteArray();return result;
            }
            PrepareTime(account,world,now);var before=Copy(account.RecruitU06!);var beforeWorld=world.ToByteArray();var beforePartners=account.PartnerState!.ToArray();var beforeCursor=account.NextHeroInstanceId;var beforeTasks=Copy(account.DailyTasks);
            var heart=Copy(account.HeartMethods);var core=Copy(account.SoulCore);var titles=Copy(account.Titles);var draws=new List<RecruitU06Draw>();
            var response=Perform(account,world,command,request,now,upper=>draw(upper),draws);
            account.World=world.ToByteArray();var receiptNew=new RecruitU06Receipt(RecruitU06Catalog.Version,RecruitU06Catalog.SourceSha256,accountId,command,request.ToByteArray(),response.ToByteArray(),now.ToUnixTimeMilliseconds(),before,Copy(account.RecruitU06!),beforeWorld,account.World,beforePartners,account.PartnerState!,beforeCursor,account.NextHeroInstanceId,beforeTasks,Copy(account.DailyTasks!),heart,core,draws.ToArray()){TitlesBefore=titles};
            var record=new OperationRecord{ReceiptFormat=RecruitU06Catalog.Version,RequestSha256=hash,Response=response.ToByteArray(),CommittedAtMs=now.ToUnixTimeMilliseconds(),RecruitU06Receipt=receiptNew};
            data.Operations.Add(key,record);store.RegisterFinalReceipt(data,key,record);return response;
        },(data,response,stamp)=>
        {
            var account=data.Accounts.Single(x=>x.AccountId==accountId);var world=EnterWorldResponse.Parser.ParseFrom(account.World);
            return RecruitU06Protocol.Stamp(response,command,world,tasks.Project(account,world,acceptedAt),stamp);
        });return captured.Payload.ToArray();
    }
    private IMessage Perform(AccountRecord account,EnterWorldResponse world,uint command,IMessage request,DateTimeOffset now,Func<int,int> choose,List<RecruitU06Draw> draws)
    {
        var state=account.RecruitU06!;var partners=GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState);IMessage result;var mutation=new ShopMutation();
        if(command==70)
        {
            var actual=(RecruitShopRequest)request;
            if(world.Profile.Baseline.VipLevel<8&&world.Profile.Baseline.Role.Level<80)throw Reject(ResultCode.UnsupportedCommand,"Twenty recruit requires actualVIP8 or actualrole80; no VIP qualification is created.");
            Capacity(world,20);var token=world.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==50037);
            if(token is not null&&token.Quantity>0){token.Quantity--;if(token.Quantity==0)world.Inventory.Baseline.Items.Remove(token);}else Debit(world,500);
            var pool=Catalog.Pools[10];for(var i=0;i<20;i++){var row=Pick(pool,choose,draws);mutation.HeroUpserts.Add(InventoryRewards.GrantPartners(account,world,partners,growth,row.DefinitionId,1));mutation.Rewards.Add(new ShopRewardSummary{RewardType=1,DefinitionId=row.DefinitionId,Quantity=1});}
            state.TwentyCount=checked(state.TwentyCount+actual.DrawCount);result=new RecruitShopResponse{Mutation=mutation};
        }
        else
        {
            RequireLevel(world,60);var(plain,binding)=RecruitU06Protocol.ReadBinding(request);var period=RecruitU06Catalog.Period(now);
            if(binding.AccountId!=account.AccountId||binding.Faction!=period.Faction||binding.RotationEndsAtMs!=period.EndsAtMs)throw Reject(ResultCode.RequestConflict,"This U06 page belongs to another account or period; refresh249 before a new request.");
            if(command==250)
            {
                var actual=(PrayShenYuRequest)plain;var free=actual.Count==1&&Free(state,now);
                if((ulong)state.Lucky+actual.Count*10UL>int.MaxValue)throw Reject(ResultCode.ItemResourceAtLimit,"The complete U06 lucky increment exceeds the approved signed-client bound.");
                if(!free&&state.PaidCount+actual.Count>50)throw Reject(ResultCode.ItemResourceAtLimit,"The complete prayer batch exceeds the remaining50 paid daily prayers.");
                if(free){state.FreeUsed=1;state.FreeReadyAtMs=checked((ulong)(now.ToUnixTimeMilliseconds()+RecruitU06Catalog.PeriodMs));}else{Debit(world,actual.Count==1?488UL:4880UL);state.PaidCount=checked(state.PaidCount+actual.Count);}
                var response=new PrayShenYuResponse{Count=actual.Count,Mutation=mutation};var grants=new List<ResourceRewardSummary>();
                for(var i=0;i<actual.Count;i++){var row=Pick(Catalog.FactionPool(period.Faction),choose,draws);grants.Add(new(){RewardType=4,DefinitionId=row.FragmentId,Quantity=5});mutation.Rewards.Add(new ShopRewardSummary{RewardType=4,DefinitionId=row.FragmentId,Quantity=5});response.Results.Add(new DLHH.Protocol.ShenYu.V1.ShenYuFragmentResult{FragmentDefinitionId=row.FragmentId,FragmentCount=5,Lucky=10});}
                rewards.Grant(account,world,now,grants);state.Lucky=checked(state.Lucky+actual.Count*10);state.PrayerCount=checked(state.PrayerCount+actual.Count);DailyTaskService.Record(account,DailyTaskService.ShenyuCounter,actual.Count);result=response;
            }
            else
            {
                var actual=(RedeemShenYuRequest)plain;if(!Catalog.Reds[period.Faction].Contains(actual.PartnerDefinitionId))throw Reject(ResultCode.BadPayload,"Choose one of the two actual current-faction source red partners.");
                Capacity(world,1);if(state.Lucky<1000)throw Reject(ResultCode.ItemNotEnough,"Red exchange requires1000 actual Shenyu points.");
                state.Lucky-=1000;state.Redemptions=checked(state.Redemptions+1);mutation.HeroUpserts.Add(InventoryRewards.GrantPartners(account,world,partners,growth,actual.PartnerDefinitionId,1));mutation.Rewards.Add(new ShopRewardSummary{RewardType=1,DefinitionId=actual.PartnerDefinitionId,Quantity=1});result=new RedeemShenYuResponse{Mutation=mutation};
            }
        }
        state.Sequence=checked(state.Sequence+1);growth.ApplyFormation(world,partners,HeartMethodService.Context(account,now));account.PartnerState=partners.ToByteArray();ResourceRecovery.AfterMutation(world);Settle(account,world,now);Refresh(result,account,world,now,false);return result;
    }
    private void Refresh(IMessage response,AccountRecord account,EnterWorldResponse world,DateTimeOffset now,bool replay)
    {
        var mutation=response switch{RecruitShopResponse r=>r.Mutation,PrayShenYuResponse r=>r.Mutation,RedeemShenYuResponse r=>r.Mutation,_=>throw new InvalidDataException("U06 response has no mutation.")};
        var owned=world.Heroes.SelectMany(x=>x.BaselineChunk.Heroes).ToDictionary(x=>x.HeroInstanceId);
        for(var i=0;i<mutation.HeroUpserts.Count;i++){var hero=mutation.HeroUpserts[i];if(!owned.TryGetValue(hero.HeroInstanceId,out var current)||current.HeroDefinitionId!=hero.HeroDefinitionId)throw Reject(ResultCode.RequestConflict,"招募或兑换已完成，伙伴已消耗或改变，请重新登录同步；不会再次扣发。");mutation.HeroUpserts[i]=current.Clone();}
        mutation.Shop=world.Shop.Clone();mutation.Currencies.Clear();mutation.Currencies.Add(world.Wallet.Baseline.Currencies.Select(x=>new ShopCurrencyState{CurrencyId=x.CurrencyId,Balance=x.Balance}));var items=world.Inventory.Baseline.Items.ToDictionary(x=>x.ItemId,x=>x.Quantity);mutation.Items.Clear();mutation.Items.Add(itemIds.Select(id=>new ShopItemState{ItemId=id,Quantity=items.GetValueOrDefault(id)}));mutation.Replayed=replay;
        if(response is PrayShenYuResponse prayer)prayer.Projection=Projection(account,now);if(response is RedeemShenYuResponse redemption)redemption.Projection=Projection(account,now);
    }
    private ShenYuProjection Projection(AccountRecord account,DateTimeOffset now)
    {var state=account.RecruitU06!;var period=RecruitU06Catalog.Period(now);return new(){PoolId=3,Faction=period.Faction,RotationEndsAtMs=period.EndsAtMs,SinglePrice=488,TenPrice=4880,DailyPaidLimit=50,PaidCount=state.PaidCount,FreeAvailable=Free(state,now),Lucky=state.Lucky,LuckyTarget=1000,RedPartnerDefinitionIds={Catalog.Reds[period.Faction]}};}
    private static (AccountRecord Account,EnterWorldResponse World) Read(SaveData data,ulong accountId)
    {RecruitU06Migration.RequireActive(data);var account=WorldService.RequireAccount(data,accountId);if(account.World is null)throw Reject(ResultCode.RoleRequired,"U06 requires an actual role.");if(account.RecruitU06 is null)throw new InvalidDataException("This role lacks its explicit zero U06 activation.");return(account,EnterWorldResponse.Parser.ParseFrom(account.World));}
    private static void PrepareTime(AccountRecord account,EnterWorldResponse world,DateTimeOffset now){ResourceRecovery.SettleCurrent(world,now);RecruitService.Settle(world.Shop.Baseline,now);SettleCurrent(account,world,now);DailyTaskService.EnsureDay(account,world,now);}
    private static RecruitU06Candidate Pick(RecruitU06Candidate[] pool,Func<int,int> random,List<RecruitU06Draw> draws){var upper=pool.Sum(x=>x.Weight);var value=random(upper);var row=RecruitU06Catalog.Select(pool,value);draws.Add(new(upper,value,row.DefinitionId,row.FragmentId));return row;}
    private static void ValidateRequest(uint command,IMessage request)
    {
        if(command==70){var r=(RecruitShopRequest)request;if(r.PoolId!=10||r.DrawCount!=20||!r.Equals(new RecruitShopRequest{OpId=r.OpId,PoolId=10,DrawCount=20}))throw Reject(ResultCode.BadPayload,"Pool10 requires exactly20 draws and original request fields.");return;}
        var(plain,_)=RecruitU06Protocol.ReadBinding(request);if(command==250){var r=(PrayShenYuRequest)plain;if(r.Count is not(1 or 10)||!r.Equals(new PrayShenYuRequest{OpId=r.OpId,Count=r.Count}))throw Reject(ResultCode.BadPayload,"Prayer requires1 or10 results.");}else{var r=(RedeemShenYuRequest)plain;if(r.PartnerDefinitionId==0||!r.Equals(new RedeemShenYuRequest{OpId=r.OpId,PartnerDefinitionId=r.PartnerDefinitionId}))throw Reject(ResultCode.BadPayload,"Redemption requires exactly one selected definition.");}
    }
    private static IMessage Response(uint command,byte[] bytes)=>command switch{70=>RecruitShopResponse.Parser.ParseFrom(bytes),250=>PrayShenYuResponse.Parser.ParseFrom(bytes),251=>RedeemShenYuResponse.Parser.ParseFrom(bytes),_=>throw new InvalidDataException("Unregistered U06 command.")};
    private static bool Free(RecruitU06Progress state,DateTimeOffset now)=>state.FreeUsed==0&&state.FreeReadyAtMs<=(ulong)now.ToUnixTimeMilliseconds();
    internal static string Day(DateTimeOffset now)=>now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
    private static void Debit(EnterWorldResponse world,ulong amount){var diamonds=world.Wallet.Baseline.Currencies.Single(x=>x.CurrencyId==3);if(diamonds.Balance<amount)throw Reject(ResultCode.ShopCurrencyNotEnough,"The whole U06 request needs its actual diamond price.");diamonds.Balance-=amount;}
    private static void Capacity(EnterWorldResponse world,uint count){if((ulong)world.Heroes.Sum(x=>x.BaselineChunk.Heroes.Count)+count>PartnerCatalog.MaximumOwnedCount)throw Reject(ResultCode.ItemResourceAtLimit,$"The complete U06 grant exceeds{PartnerCatalog.MaximumOwnedCount} partners including the protagonist.");}
    private static void RequireLevel(EnterWorldResponse world,uint level){if(world.Profile.Baseline.Role.Level<level)throw Reject(ResultCode.UnsupportedCommand,"U06 source level qualification is not met.");}
    private static T Copy<T>(T value)=>JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value))!;
    private static CommandRejectedException Reject(ResultCode code,string message)=>new(code,message);
}
