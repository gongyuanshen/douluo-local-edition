using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.ItemUse.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Voucher.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class MonthCardService(LocalStore store,TimeProvider clock,string catalogRoot)
{
    public const string Version=MonthCardCatalog.Version;
    public const string SourceSha256=MonthCardCatalog.SourceSha256;
    public const uint ProductId=1;
    private readonly Lazy<AcquisitionRewards> _rewards=new(()=>new(catalogRoot));
    public ItemUseMutation Activate(ulong owner,UseDirectItemRequest request)
    {
        ValidateRequest(request);
        var key=Key(owner,53,request.OperationId);var hash=FormationReceiptPolicy.Hash(request.ToByteArray());
        return store.ResolveOrCommit(data=>
        {
            if(!data.Operations.TryGetValue(key,out var saved))return null;
            CheckReplay(saved,hash,key,53);Require(data,owner,clock.GetUtcNow());
            var account=WorldService.RequireAccount(data,owner);var world=WorldService.ReadSavedWorld(account);ResourceRecovery.Settle(world,clock.GetUtcNow());
            var result=ItemUseMutation.Parser.ParseFrom(saved.Response);Reconcile(result,world);result.Replayed=true;return result;
        },data=>
        {
            var now=clock.GetUtcNow();Require(data,owner,now);
            var account=WorldService.RequireAccount(data,owner);var world=WorldService.ReadSavedWorld(account);ResourceRecovery.Settle(world,now);
            var fact=Fact(data,account,world,request);
            ApplyActivation(account,world,now);
            var result=new ItemUseMutation{ConsumedQuantity=1};Reconcile(result,world);
            Commit(data,account,world,key,hash,result.ToByteArray(),fact,now,53);return result;
        });
    }
    public VoucherStateResponse GetState(ulong owner,VoucherStateRequest request)
    {
        ValidateWire(request,request.ToByteArray());
        return store.ReadActivityProjection(data=>ProjectState(data,WorldService.RequireAccount(data,owner),clock.GetUtcNow()));
    }
    internal static VoucherStateResponse ProjectState(SaveData data,AccountRecord a,DateTimeOffset now)
    {
        var w=WorldService.ReadSavedWorld(a);
        var result=new VoucherStateResponse{VoucherBalance=a.VoucherBalance,VipExperience=w.Profile.Baseline.VipExperience,
            VipLevel=w.Profile.Baseline.VipLevel,ServerTimeMs=checked((ulong)now.ToUnixTimeMilliseconds())};
        if(data.FormationReceiptAudit?.NightMarketVouchers is null)return result;
        Require(data,a.AccountId,now);
        var product=new RechargeProduct{ProductId=ProductId,Name="普通月卡",ServiceKey="month_card_50",ProductType=RechargeProductType.Card,DurationDays=30,VoucherPrice=VoucherPrice,Renewable=true};
        product.ImmediateRewards.Add(PurchaseReward());
        product.DailyRewards.Add(Daily());result.Products.Add(product);
        if(a.MonthCard is not null)result.Cards.Add(Card(a.MonthCard,now));
        VoucherCommerceService.ProjectState(data,a,now,result);
        return result;
    }
    public ClaimRechargeCardResponse Claim(ulong owner,ClaimRechargeCardRequest request)
    {
        ValidateRequest(request);
        var key=Key(owner,152,request.OpId);var hash=FormationReceiptPolicy.Hash(request.ToByteArray());
        return store.ResolveOrCommit(data=>
        {
            if(!data.Operations.TryGetValue(key,out var saved))return null;
            CheckReplay(saved,hash,key,152);Require(data,owner,clock.GetUtcNow());
            var a=WorldService.RequireAccount(data,owner);var w=WorldService.ReadSavedWorld(a);ResourceRecovery.Settle(w,clock.GetUtcNow());
            var result=ClaimRechargeCardResponse.Parser.ParseFrom(saved.Response);Reconcile(result.Mutation,w);result.Mutation.Card=Card(a.MonthCard!,clock.GetUtcNow());
            result.Mutation.VoucherBalance=a.VoucherBalance;result.Mutation.Replayed=true;return result;
        },data=>
        {
            var now=clock.GetUtcNow();Require(data,owner,now);
            var a=WorldService.RequireAccount(data,owner);var w=WorldService.ReadSavedWorld(a);ResourceRecovery.Settle(w,now);var fact=Fact(data,a,w,request);
            var result=ApplyClaim(a,w,now);
            Commit(data,a,w,key,hash,result.ToByteArray(),fact,now,152);
            // The historical 152 receipt has no voucher-balance field; only the live response projects it.
            result.Mutation.VoucherBalance=a.VoucherBalance;return result;
        });
    }
    private ClaimRechargeCardResponse ApplyClaim(AccountRecord a,EnterWorldResponse w,DateTimeOffset now)
    {
        a.MonthCard=ClaimState(a.MonthCard,now);
        var grant=_rewards.Value.Grant(a,w,now,[new ResourceRewardSummary{RewardType=95,Quantity=300}]);
        var mutation=new VoucherMutation{ProductId=ProductId,Card=Card(a.MonthCard,now)};
        mutation.Rewards.Add(grant.Rewards.Select(r=>new RechargeReward{RewardType=r.RewardType,DefinitionId=r.DefinitionId,Quantity=r.Quantity}));
        Reconcile(mutation,w);return new(){Mutation=mutation};
    }
    private static void ApplyActivation(AccountRecord a,EnterWorldResponse w,DateTimeOffset now)
    {
        var next=ActivateState(a.MonthCard,now);
        var stack=w.Inventory.Baseline.Items.SingleOrDefault(i=>i.ItemId==40515);
        if(stack is null||stack.Quantity==0)throw Reject(ResultCode.ItemNotEnough,"月卡兑换券不足。");
        stack.Quantity--;if(stack.Quantity==0)w.Inventory.Baseline.Items.Remove(stack);
        a.MonthCard=next;
    }
    private static MonthCardAccountState ActivateState(MonthCardAccountState? prior,DateTimeOffset now)
    {
        var nowMs=now.ToUnixTimeMilliseconds();
        if(prior is not null&&nowMs<prior.ExpiresAtMs)
        {
            var priorEnd=DateTimeOffset.FromUnixTimeMilliseconds(prior.ExpiresAtMs).ToOffset(TimeSpan.FromHours(8));
            var extendedEnd=new DateTimeOffset(priorEnd.Date.AddDays(30),TimeSpan.FromHours(8));
            return prior with{ExpiresAtMs=extendedEnd.ToUnixTimeMilliseconds()};
        }
        var end=new DateTimeOffset(now.ToOffset(TimeSpan.FromHours(8)).Date.AddDays(30),TimeSpan.FromHours(8));
        return new(nowMs,end.ToUnixTimeMilliseconds(),0);
    }
    private static MonthCardAccountState ClaimState(MonthCardAccountState? prior,DateTimeOffset now)
    {
        if(prior is null||now.ToUnixTimeMilliseconds()<prior.ActivatedAtMs||now.ToUnixTimeMilliseconds()>=prior.ExpiresAtMs||prior.LastClaimDay==NightMarketService.Day(now).Id)
            throw Reject(ResultCode.ActivityUnavailable,"月卡未生效、已到期或今日已领取。");
        return prior with{LastClaimDay=NightMarketService.Day(now).Id};
    }
    private static RechargeCardState Card(MonthCardAccountState s,DateTimeOffset now)
    {
        var card=new RechargeCardState{ProductId=ProductId,ExpiresAtMs=checked((ulong)s.ExpiresAtMs),LastClaimDay=s.LastClaimDay,
            Claimable=now.ToUnixTimeMilliseconds()>=s.ActivatedAtMs&&now.ToUnixTimeMilliseconds()<s.ExpiresAtMs&&s.LastClaimDay!=NightMarketService.Day(now).Id};
        card.DailyRewards.Add(Daily());return card;
    }
    private static RechargeReward Daily()=>new(){RewardType=95,Quantity=300};
    private static void Reconcile(ItemUseMutation r,EnterWorldResponse w)
    {
        r.ItemStacks.Clear();r.ItemStacks.Add(w.Inventory.Baseline.Items.Select(i=>i.Clone()));
        if(!r.ItemStacks.Any(i=>i.ItemId==40515))r.ItemStacks.Add(new ItemStack{ItemId=40515});
        r.CurrencyBalances.Clear();r.CurrencyBalances.Add(w.Wallet.Baseline.Currencies.Select(c=>c.Clone()));
        r.VipExperience=w.Profile.Baseline.VipExperience;r.VipLevel=w.Profile.Baseline.VipLevel;
    }
    private static void Reconcile(VoucherMutation r,EnterWorldResponse w)
    {
        r.Currencies.Clear();r.Currencies.Add(w.Wallet.Baseline.Currencies.Select(c=>new VoucherCurrencyState{CurrencyId=c.CurrencyId,Balance=c.Balance}));
        r.Items.Clear();r.Items.Add(w.Inventory.Baseline.Items.Select(i=>new VoucherItemState{ItemId=i.ItemId,Quantity=i.Quantity}));
        if(!r.Items.Any(i=>i.ItemId==40515))r.Items.Add(new VoucherItemState{ItemId=40515});
        r.VipExperience=w.Profile.Baseline.VipExperience;r.VipLevel=w.Profile.Baseline.VipLevel;
    }
    private static MonthCardTransaction Fact(SaveData d,AccountRecord a,EnterWorldResponse w,IMessage request)
    {var before=JsonSerializer.Deserialize<AccountRecord>(JsonSerializer.SerializeToUtf8Bytes(a))!;before.World=w.ToByteArray();return new(SourceSha256,JsonSerializer.SerializeToUtf8Bytes(before),request.ToByteArray(),
        d.Guilds?.NextSequence??0,d.GuildEconomy?.NextSequence??0,d.GuildResearch?.NextSequence??0,d.GuildDungeon?.NextSequence??0,
        d.GuildDungeonChapterRewards?.NextSequence??0,d.GuildDungeonTreasure?.NextSequence??0,d.GuildBoss?.NextSequence??0,d.GuildBossRewards?.NextSequence??0,GuildWarIncome.Current(d));}
    private static AccountRecord Before(MonthCardTransaction fact)=>JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)??throw new InvalidDataException("Month-card before-account missing.");
    private void Commit(SaveData d,AccountRecord a,EnterWorldResponse w,string key,string hash,byte[] response,MonthCardTransaction fact,DateTimeOffset now,uint command)
    {
        var op=new OperationRecord{RequestSha256=hash,Response=response,CommittedAtMs=now.ToUnixTimeMilliseconds(),ReceiptFormat=command==PurchaseCommand?PurchaseVersion:Version,
            ResourceRuleVersion=BanxiaResourceCatalog.Version,ResourceSourceSha256=BanxiaResourceCatalog.ManifestSha256,MonthCardTransaction=fact};
        ValidateOperation(op,key,command);a.World=w.ToByteArray();d.Operations.Add(key,op);store.RegisterFinalReceipt(d,key,op);
    }
    public static bool IsReceipt(OperationRecord op)=>op.ReceiptFormat is Version or PurchaseVersion||op.MonthCardTransaction is not null;
    public static void ValidateOperation(OperationRecord op,string key,uint command)
    {
        if(!IsReceipt(op))return;
        _=MonthCardCatalog.Shared;
        if(command is not (53 or 152 or PurchaseCommand)||op.ReceiptFormat!=(command==PurchaseCommand?PurchaseVersion:Version)||op.MonthCardTransaction is not{}fact||fact.SourceSha256!=SourceSha256||fact.BeforeAccount.Length==0||fact.Request.Length==0||
            op.ResourceRuleVersion!=BanxiaResourceCatalog.Version||op.ResourceSourceSha256!=BanxiaResourceCatalog.ManifestSha256||op.CommittedAtMs<=0||FormationReceiptPolicy.Hash(fact.Request)!=op.RequestSha256)
            throw new InvalidDataException($"Month-card receipt {key} lost source/input facts.");
        var a=Before(fact);var w=WorldService.ReadSavedWorld(a);var now=DateTimeOffset.FromUnixTimeMilliseconds(op.CommittedAtMs);ByteString id;
        try
        {
            if(command==53){var q=UseDirectItemRequest.Parser.ParseFrom(fact.Request);ValidateWire(q,fact.Request);id=q.OperationId;ApplyActivation(a,w,now);var expected=new ItemUseMutation{ConsumedQuantity=1};Reconcile(expected,w);
                if(!expected.Equals(ItemUseMutation.Parser.ParseFrom(op.Response)))throw new InvalidDataException("Month-card activation differs from actual coupon debit.");}
            else if(command==PurchaseCommand)
            {
                var q=PurchaseWithVouchersRequest.Parser.ParseFrom(fact.Request);ValidatePurchaseWire(q,fact.Request);id=q.OpId;
                ApplyPurchase(a,now);
                var diamonds=w.Wallet.Baseline.Currencies.Single(c=>c.CurrencyId==3);
                diamonds.Balance=checked(diamonds.Balance+InitialDiamonds);
                if(!PurchaseResponse(a,w,now).ToByteArray().AsSpan().SequenceEqual(op.Response))
                    throw new InvalidDataException("Month-card purchase differs from exact coupon debit and initial diamond grant.");
            }
            else{var q=ClaimRechargeCardRequest.Parser.ParseFrom(fact.Request);ValidateWire(q,fact.Request);id=q.OpId;
                a.MonthCard=ClaimState(a.MonthCard,now);var result=ClaimRechargeCardResponse.Parser.ParseFrom(op.Response);
                var c=w.Wallet.Baseline.Currencies.Single(c=>c.CurrencyId==3);c.Balance=checked(c.Balance+300);
                var expected=new VoucherMutation{ProductId=ProductId,Card=Card(a.MonthCard,now)};expected.Rewards.Add(Daily());Reconcile(expected,w);
                if(!new ClaimRechargeCardResponse{Mutation=expected}.Equals(result))throw new InvalidDataException("Month-card claim differs from actual300 credit or VIP/profile state.");}
        }
        catch(CommandRejectedException e){throw new InvalidDataException($"Month-card receipt {key} has impossible source request/state.",e);}
        if(a.AccountId==0||w.Profile.Baseline.Role.PlayerId!=a.AccountId||key!=Key(a.AccountId,command,id))throw new InvalidDataException("Month-card receipt owner/key mismatch.");
    }
    public void ValidateSourceReceipts(SaveData data)
    {
        ValidateState(data);
        foreach(var row in History(data))
        {
            var op=row.Operation;var a=Before(op.MonthCardTransaction!);var w=WorldService.ReadSavedWorld(a);var now=DateTimeOffset.FromUnixTimeMilliseconds(op.CommittedAtMs);
            if(row.Entry.Command==152&&!ApplyClaim(a,w,now).Equals(ClaimRechargeCardResponse.Parser.ParseFrom(op.Response)))throw new InvalidDataException($"Month-card receipt {row.Entry.OperationKey} cannot reconstruct AcquisitionRewards grant.");
        }
    }
    public static void ValidateState(SaveData data)
    {
        var history=History(data).ToArray();
        if(history.Length==0&&!data.Accounts.Any(a=>a.MonthCard is not null))
        {
            ActivityReceiptReadIndex.RecordMonthCards(data, new Dictionary<ulong, long>());
            return;
        }
        var activation=VoucherChainMigration.RequireCurrent(data);
        var states=new Dictionary<ulong,MonthCardAccountState>();var times=new Dictionary<ulong,long>();
        // O(signed registry history), not dictionary/hash order or a mutable derived claim counter.
        foreach(var row in history)
        {
            var op=row.Operation;ValidateOperation(op,row.Entry.OperationKey,row.Entry.Command);var before=Before(op.MonthCardTransaction!);
            if(row.Index<activation.BeforeAuditCount||before.AccountId!=row.Entry.AccountId||op.CommittedAtMs<activation.AtMs||op.CommittedAtMs<times.GetValueOrDefault(before.AccountId)||before.MonthCard!=states.GetValueOrDefault(before.AccountId))
                throw new InvalidDataException("Month-card ledger input differs from its signed predecessor.");
            var now=DateTimeOffset.FromUnixTimeMilliseconds(op.CommittedAtMs);
            var f=op.MonthCardTransaction!;
            if(f.GuildNextSequence>(data.Guilds?.NextSequence??0)||f.EconomyNextSequence>(data.GuildEconomy?.NextSequence??0)||
                f.ResearchNextSequence>(data.GuildResearch?.NextSequence??0)||f.DungeonNextSequence>(data.GuildDungeon?.NextSequence??0)||
                f.ChapterNextSequence>(data.GuildDungeonChapterRewards?.NextSequence??0)||f.TreasureNextSequence>(data.GuildDungeonTreasure?.NextSequence??0)||
                f.BossNextSequence>(data.GuildBoss?.NextSequence??0)||f.BossRewardNextSequence>(data.GuildBossRewards?.NextSequence??0)||
                f.WarNextSequence>GuildWarIncome.Current(data)||op.GuildWarIncomePrefix is {} war&&f.WarNextSequence!=war.WarNextSequence)
                throw new InvalidDataException("Month-card source prefix differs from actual signed domain history.");
            states[before.AccountId]=row.Entry.Command==152?ClaimState(before.MonthCard,now):ActivateState(before.MonthCard,now);
            times[before.AccountId]=op.CommittedAtMs;
        }
        if(states.Keys.Any(id=>!data.Accounts.Any(a=>a.AccountId==id)))throw new InvalidDataException("Month-card history owner missing from save.");
        foreach(var a in data.Accounts)if(a.MonthCard!=states.GetValueOrDefault(a.AccountId))throw new InvalidDataException("Month-card account state differs from signed history.");
        ActivityReceiptReadIndex.RecordMonthCards(data, times);
    }
    private static IEnumerable<(LegacyFormationReceipt Entry,OperationRecord Operation,int Index)> History(SaveData data)
    {
        var entries=data.FormationReceiptAudit?.CurrentReceipts??[];
        var rows=entries.Select((e,i)=>(Entry:e,Index:i)).Where(r=>data.Operations.TryGetValue(r.Entry.OperationKey,out var o)&&IsReceipt(o)).Select(r=>(Entry:r.Entry,Operation:data.Operations[r.Entry.OperationKey],Index:r.Index)).ToArray();
        if(rows.Length!=data.Operations.Count(r=>IsReceipt(r.Value))||rows.Any(r=>r.Entry.RecordSha256!=FormationReceiptPolicy.RecordHash(r.Operation)))throw new InvalidDataException("Month-card receipt missing signed registry identity.");
        return rows;
    }
    private static void Require(SaveData d,ulong owner,DateTimeOffset now)
    {
        _ = MonthCardCatalog.Shared;
        var at = now.ToUnixTimeMilliseconds();
        if (ActivityReceiptReadIndex.MonthCards(d) is { } times && d.FormationReceiptAudit?.NightMarketVouchers is { } verified)
        {
            if (at < verified.AtMs || at < times.GetValueOrDefault(owner))
                throw new InvalidDataException("Month-card clock predates signed history.");
            return;
        }
        var activation = VoucherChainMigration.RequireCurrent(d);
        if (at < activation.AtMs || History(d).Any(r => r.Entry.AccountId == owner && r.Operation.CommittedAtMs > at))
            throw new InvalidDataException("Month-card clock predates signed history.");
    }
    private static void CheckReplay(OperationRecord op,string hash,string key,uint command)
    {if(op.RequestSha256!=hash)throw Reject(ResultCode.RequestConflict,"操作编号已用于其他参数。");if(!IsReceipt(op))throw new InvalidDataException("Month-card replay receipt missing.");ValidateOperation(op,key,command);}
    private static string Key(ulong owner,uint cmd,ByteString id)=>FormattableString.Invariant($"{owner}/{cmd}/{Convert.ToHexString(id.Span)}");
    public static void ValidateWire(UseDirectItemRequest q,ReadOnlySpan<byte> wire){ValidateRequest(q);if(!wire.SequenceEqual(q.ToByteArray()))throw Reject(ResultCode.BadPayload,"月卡使用请求非规范编码。");}
    public static void ValidateWire(ClaimRechargeCardRequest q,ReadOnlySpan<byte> wire){ValidateRequest(q);if(!wire.SequenceEqual(q.ToByteArray()))throw Reject(ResultCode.BadPayload,"月卡领奖请求非规范编码。");}
    public static void ValidateWire(VoucherStateRequest q,ReadOnlySpan<byte> wire){if(wire.Length!=0||!q.Equals(new VoucherStateRequest()))throw Reject(ResultCode.BadPayload,"月卡状态请求含未支持字段。");}
    private static void ValidateRequest(UseDirectItemRequest q){if(q.OperationId.Length!=16||q.ItemId!=40515||q.Quantity!=1||!q.Equals(new UseDirectItemRequest{OperationId=q.OperationId,ItemId=40515,Quantity=1}))throw Reject(ResultCode.BadPayload,"月卡券只允许单张激活。");}
    private static void ValidateRequest(ClaimRechargeCardRequest q){if(q.OpId.Length!=16||q.ProductId!=ProductId||!q.Equals(new ClaimRechargeCardRequest{OpId=q.OpId,ProductId=ProductId}))throw Reject(ResultCode.BadPayload,"月卡领奖参数无效。");}
    private static CommandRejectedException Reject(ResultCode code,string text)=>new(code,text);
}




