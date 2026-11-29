using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record NightMarketVoucherTransaction(string SourceSha256, uint Quantity, uint BoughtBefore, byte[] BeforeAccount);

public sealed class NightMarketVoucherService(LocalStore store, TimeProvider clock, string catalogRoot)
{
    public const string Version = NightMarketVoucherCatalog.Version;
    public const string SourceSha256 = NightMarketVoucherCatalog.SourceSha256;
    private static NightMarketVoucherCatalog Source => NightMarketVoucherCatalog.Shared;
    private readonly Lazy<AcquisitionRewards> _rewards = new(() => new(catalogRoot));

    public static bool Owns(ExecuteActivityActionRequest request) => request.ActivityId == NightMarketService.ActivityId &&
        (request.ActionKind == ActivityActionKind.NightMarketBuy &&
            (request.TargetType == 1 && request.ActionId == 5 || request.TargetType == 3 && request.ActionId == 1) ||
         request.ActionKind == ActivityActionKind.NightMarketMix && request.ActionId == 6);

    public ExecuteActivityActionResponse Execute(ulong owner, ExecuteActivityActionRequest request)
    {
        ValidateRequest(request);
        var key = FormattableString.Invariant($"{owner}/179/{Convert.ToHexString(request.OpId.Span)}");
        var hash = FormationReceiptPolicy.Hash(request.ToByteArray());
        return store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var saved)) return null;
            if (saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "操作编号已用于其他参数。");
            if (!IsReceipt(saved)) throw new InvalidDataException("Night-market voucher replay has another receipt format.");
            var now = clock.GetUtcNow();
            Require(data, owner, now, NightMarketService.Day(now).Id);
            var account = WorldService.RequireAccount(data, owner);
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.SettleCurrent(world, now);
            NightMarketBuffEffects.Evaluate(world, now);
            _rewards.Value.Growth.ApplyFormation(world,GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState),HeartMethodService.Context(account,now));
            var result = ExecuteActivityActionResponse.Parser.ParseFrom(saved.Response);
            _rewards.Value.Reconcile(result.Grant, world);
            result.NightMarket = NightMarketService.Project(data, world, now);
            result.Replayed = true;
            return result;
        }, data =>
        {
            var now = clock.GetUtcNow();
            Require(data, owner, now, request.WindowId);
            var account = WorldService.RequireAccount(data, owner);
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.SettleCurrent(world, now);
            NightMarketBuffEffects.Evaluate(world, now);
            var before = Clone(account); before.World = world.ToByteArray();
            var bought = request.ActionKind == ActivityActionKind.NightMarketBuy
                ? Counts(data, owner, request.WindowId).GetValueOrDefault((request.TargetType,request.ActionId)) : 0;
            var fact = new NightMarketVoucherTransaction(SourceSha256, request.Quantity, bought, JsonSerializer.SerializeToUtf8Bytes(before));
            var grant = Apply(account, world, request, now, bought);
            var response = new ExecuteActivityActionResponse
            {
                OpId = request.OpId, ActivityId = request.ActivityId, WindowId = request.WindowId,
                ActionKind = request.ActionKind, ActionId = request.ActionId, TargetType = request.TargetType,
                ActionCount = request.ActionKind == ActivityActionKind.NightMarketBuy ? checked(bought+request.Quantity) : request.Quantity,
                Grant = grant
            };
            var reward = Award(request);
            if (reward is not null) response.DisplayReward = Configured(reward.DefinitionId,reward.Quantity);
            response.NightMarket = NightMarketService.Project(data,world,now);
            if (request.ActionKind == ActivityActionKind.NightMarketBuy)
                response.NightMarket.Goods.Single(row => row.FairType == request.TargetType && row.Position == request.ActionId).Bought = checked(bought+request.Quantity);
            var operation = new OperationRecord { RequestSha256 = hash, Response = response.ToByteArray(),
                CommittedAtMs = now.ToUnixTimeMilliseconds(), ReceiptFormat = Version,
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256,
                NightMarketVoucherTransaction = fact };
            ValidateOperation(operation,key,179);
            NightMarketService.RefreshHome(data,world,now);
            account.World = world.ToByteArray();
            data.Operations.Add(key,operation);
            store.RegisterFinalReceipt(data,key,operation);
            return response;
        });
    }

    private ResourceGrantCommit Apply(AccountRecord account, EnterWorldResponse world, ExecuteActivityActionRequest request,
        DateTimeOffset now, uint bought)
    {
        Spend(world,request,bought);
        var reward = Award(request)!;
        _rewards.Value.Validate([reward]);
        return _rewards.Value.Grant(account,world,now,[reward]);
    }

    public void ValidateSourceReceipts(SaveData data)
    {
        ValidateState(data);
        foreach (var (key,operation) in data.Operations.Where(row => IsReceipt(row.Value)))
        {
            ValidateOperation(operation,key,179);
            var fact = operation.NightMarketVoucherTransaction!;
            var account = Before(fact);
            var world = WorldService.ReadSavedWorld(account);
            var response = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
            var expected = Apply(account,world,Request(response,fact.Quantity),
                DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs),fact.BoughtBefore);
            if (!expected.Equals(response.Grant)) throw new InvalidDataException($"Night-market voucher receipt {key} cannot reconstruct its actual material cost and grant.");
            foreach (var good in Source.Goods.Values)
            {
                var projected=response.NightMarket.Goods.Single(row=>row.FairType==good.FairType&&row.Position==good.Position);
                if (projected.DiamondCost!=good.DiamondCost || projected.Stock!=good.MaxBuy || projected.Owned!=Owned(world,good.ItemId) ||
                    !Configured(good.ItemId,good.Quantity).Equals(projected.Reward))
                    throw new InvalidDataException($"Voucher receipt {key} changed its frozen material projection.");
            }
            var recipe=response.NightMarket.Recipes.Single(row=>row.DefinitionId==6);
            var source=Source.Recipes[6];
            if (!Configured(source.First.ItemId,source.First.Quantity).Equals(recipe.First) ||
                !Configured(source.Second.ItemId,source.Second.Quantity).Equals(recipe.Second) ||
                !Configured(source.Target.ItemId,source.Target.Quantity).Equals(recipe.Target) ||
                recipe.OwnedFirst!=Owned(world,source.First.ItemId) || recipe.OwnedSecond!=Owned(world,source.Second.ItemId) ||
                response.NightMarket.DiamondBalance!=Diamonds(world).Balance)
                throw new InvalidDataException($"Voucher receipt {key} changed its frozen recipe6 projection.");
        }
    }

    public static bool IsReceipt(OperationRecord operation) => operation.ReceiptFormat == Version || operation.NightMarketVoucherTransaction is not null;
    public static void ValidateOperation(OperationRecord operation,string key,uint command)
    {
        if (!IsReceipt(operation)) return;
        if (command != 179 || operation.ReceiptFormat != Version || operation.NightMarketVoucherTransaction is not { } fact ||
            fact.SourceSha256 != SourceSha256 || fact.BeforeAccount.Length == 0 ||
            operation.ResourceRuleVersion != BanxiaResourceCatalog.Version || operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
            throw new InvalidDataException($"Night-market voucher receipt {key} lost its protected source or input.");
        var response = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
        var request = Request(response,fact.Quantity);
        try { ValidateRequest(request); }
        catch (CommandRejectedException error) { throw new InvalidDataException($"Night-market voucher receipt {key} contains invalid request fields.",error); }
        var before = Before(fact);
        var world = WorldService.ReadSavedWorld(before);
        if (before.AccountId == 0 || world.Profile.Baseline.Role.PlayerId != before.AccountId ||
            response.Replayed || response.Grant is null || response.RuleId.Length != 0 || response.DrawSlot != 0 ||
            response.Grant.GrantedHeroes.Count != 0 || response.Grant.EquipmentUpserts.Count != 0 ||
            response.Grant.GrantedEquipment.Count != 0 || response.Grant.SoulBoneUpserts.Count != 0 ||
            operation.CommittedAtMs <= 0 || response.WindowId != NightMarketService.Day(DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs)).Id ||
            !key.Equals(FormattableString.Invariant($"{before.AccountId}/179/{Convert.ToHexString(response.OpId.Span)}"),StringComparison.Ordinal) ||
            operation.RequestSha256 != FormationReceiptPolicy.Hash(request.ToByteArray()) ||
            response.ActionCount != (request.ActionKind == ActivityActionKind.NightMarketBuy ? checked(fact.BoughtBefore+fact.Quantity) : fact.Quantity) ||
            request.ActionKind != ActivityActionKind.NightMarketBuy && fact.BoughtBefore != 0)
            throw new InvalidDataException($"Night-market voucher receipt {key} differs from its canonical protected request.");
        var reward = Award(request);
        if (reward is null ? response.Grant.Rewards.Count != 0 || response.DisplayReward is not null :
            response.Grant.Rewards.Count != 1 || !response.Grant.Rewards[0].Equals(reward) ||
            !Configured(reward.DefinitionId,reward.Quantity).Equals(response.DisplayReward))
            throw new InvalidDataException($"Night-market voucher receipt {key} changed its real reward.");
        try { Spend(world,request,fact.BoughtBefore); }
        catch (CommandRejectedException error) { throw new InvalidDataException($"Night-market voucher receipt {key} was unaffordable.",error); }
        var costs = Costs(request);
        if (costs.Any(cost => response.Grant.ItemStacks.Single(row => row.ItemId == cost.Key).Quantity != Owned(world,cost.Key)) ||
            response.Grant.CurrencyBalances.Single(row => row.CurrencyId == 3).Balance != Diamonds(world).Balance ||
            reward is not null && response.Grant.ItemStacks.Single(row => row.ItemId == reward.DefinitionId).Quantity != checked(Owned(world,reward.DefinitionId)+reward.Quantity))
            throw new InvalidDataException($"Night-market voucher receipt {key} omits an actual debit or credit.");
    }

    public static void ValidateState(SaveData data)
    {
        var audit=data.FormationReceiptAudit;
        if (audit?.NightMarketVouchers is null)
        {
            if (data.Operations.Values.Any(IsReceipt)) throw new InvalidDataException("Voucher production requires explicit activation.");
            return;
        }
        var activation=VoucherChainMigration.RequireCurrent(data);
        var counts=new Dictionary<(ulong,uint,uint,uint),uint>();
        var times=new Dictionary<ulong,long>();
        for (var i=0;i<audit.CurrentReceipts.Length;i++)
        {
            var entry=audit.CurrentReceipts[i]; var operation=data.Operations[entry.OperationKey];
            if (!IsReceipt(operation)) continue;
            if (i<activation.BeforeAuditCount || operation.CommittedAtMs<activation.AtMs ||
                operation.CommittedAtMs<times.GetValueOrDefault(entry.AccountId))
                throw new InvalidDataException("Voucher production history crosses its activation or owner chronology.");
            ValidateOperation(operation,entry.OperationKey,entry.Command);
            var fact=operation.NightMarketVoucherTransaction!;
            if (Before(fact).AccountId!=entry.AccountId) throw new InvalidDataException("Voucher production has another before-account owner.");
            var response=ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
            if (response.ActionKind==ActivityActionKind.NightMarketBuy)
            {
                var key=(entry.AccountId,response.WindowId,response.TargetType,response.ActionId);
                if (fact.BoughtBefore!=counts.GetValueOrDefault(key))
                    throw new InvalidDataException("Voucher purchase changed its actual signed daily count prefix.");
                counts[key]=checked(fact.BoughtBefore+fact.Quantity);
            }
            if (response.NightMarket is not { Goods.Count:17, Recipes.Count:12 } projection || projection.WindowId!=response.WindowId ||
                projection.ActivityId!=NightMarketService.ActivityId)
                throw new InvalidDataException("Voucher receipt lost its complete 17/12 market projection.");
            foreach (var good in Source.Goods.Values)
                if (projection.Goods.Single(row=>row.FairType==good.FairType&&row.Position==good.Position).Bought!=
                    counts.GetValueOrDefault((entry.AccountId,response.WindowId,good.FairType,good.Position)))
                    throw new InvalidDataException("Voucher receipt changed its frozen signed purchase-count projection.");
            times[entry.AccountId]=operation.CommittedAtMs;
        }
    }

    internal static AccountRecord Before(NightMarketVoucherTransaction fact) =>
        JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount) ?? throw new InvalidDataException("Night-market voucher before-account is absent.");
    private static AccountRecord Clone(AccountRecord account) => JsonSerializer.Deserialize<AccountRecord>(JsonSerializer.SerializeToUtf8Bytes(account))!;

    public static void ExtendState(SaveData data,EnterWorldResponse world,DateTimeOffset now,NightMarketState state)
    {
        if (data.FormationReceiptAudit?.NightMarketVouchers is null) return;
        Require(data,world.Profile.Baseline.Role.PlayerId,now,state.WindowId);
        var counts = Counts(data,world.Profile.Baseline.Role.PlayerId,state.WindowId);
        state.Goods.Add(Source.Goods.Values.OrderBy(row => row.Position).Select(row => new NightMarketGood
        {
            FairType=row.FairType,Position=row.Position,DiamondCost=row.DiamondCost,Stock=row.MaxBuy,
            Bought=counts.GetValueOrDefault((row.FairType,row.Position)),Owned=Owned(world,row.ItemId),Reward=Configured(row.ItemId,row.Quantity)
        }));
        var goods = state.Goods.OrderBy(row => row.FairType).ThenBy(row => row.Position).ToArray(); state.Goods.Clear(); state.Goods.Add(goods);
        foreach (var row in Source.Recipes.Values.OrderBy(row => row.DefinitionId))
        {
            var first=Owned(world,row.First.ItemId); var second=Owned(world,row.Second.ItemId);
            state.Recipes.Add(new NightMarketRecipe { DefinitionId=row.DefinitionId,First=Configured(row.First.ItemId,row.First.Quantity),
                Second=Configured(row.Second.ItemId,row.Second.Quantity),Target=Configured(row.Target.ItemId,row.Target.Quantity),OwnedFirst=first,OwnedSecond=second });
        }
        var recipes = state.Recipes.OrderBy(row => row.DefinitionId).ToArray();
        state.Recipes.Clear(); state.Recipes.Add(recipes);
    }
    internal static IEnumerable<(LegacyFormationReceipt Entry,OperationRecord Operation)> History(SaveData data,ulong owner) =>
        data.FormationReceiptAudit!.CurrentReceipts.Where(row => row.AccountId==owner&&row.Command==179)
            .Select(row => (Entry:row,Operation:data.Operations[row.OperationKey])).Where(row => IsReceipt(row.Operation));
    private static Dictionary<(uint,uint),uint> Counts(SaveData data,ulong owner,uint day)
    {
        // O(signed personal history); no second mutable purchase counter.
        var counts=new Dictionary<(uint,uint),uint>();
        foreach (var (_,operation) in History(data,owner))
        {
            var response=ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
            if (response.WindowId==day&&response.ActionKind==ActivityActionKind.NightMarketBuy)
            {
                var key=(response.TargetType,response.ActionId);
                counts[key]=checked(counts.GetValueOrDefault(key)+operation.NightMarketVoucherTransaction!.Quantity);
            }
        }
        return counts;
    }
    private static void Require(SaveData data,ulong owner,DateTimeOffset now,uint window)
    {
        var activation=VoucherChainMigration.RequireCurrent(data);
        var at = now.ToUnixTimeMilliseconds();
        DurableClockBehindException.ThrowIfBehind("Night market voucher activation", at, activation.AtMs);
        foreach (var (_, operation) in History(data, owner))
            DurableClockBehindException.ThrowIfBehind("Night market voucher history", at, operation.CommittedAtMs);
        if (NightMarketService.Day(now).Id!=window) throw Reject(ResultCode.RequestConflict,"夜市业务日已变化，请重新打开。");
    }
    public static void ValidateWire(ExecuteActivityActionRequest request,ReadOnlySpan<byte> wire)
    {
        ValidateRequest(request);
        if (!wire.SequenceEqual(Canonical(request).ToByteArray())) throw Reject(ResultCode.BadPayload,"夜市券生产请求含非规范字段。");
    }
    private static void ValidateRequest(ExecuteActivityActionRequest request)
    {
        if (!Owns(request)||request.OpId.Length!=16||request.WindowId==0||request.Quantity==0||!request.Equals(Canonical(request)))
            throw Reject(ResultCode.BadPayload,"夜市券生产操作参数无效。");
        var valid=request.ActionKind switch
        {
            ActivityActionKind.NightMarketBuy=>Source.Goods.ContainsKey((request.TargetType,request.ActionId)),
            ActivityActionKind.NightMarketMix=>request.TargetType==0&&Source.Recipes.ContainsKey(request.ActionId),
            _=>false
        };
        if (!valid) throw Reject(ResultCode.BadPayload,"夜市券生产条目未开放。");
    }
    private static ExecuteActivityActionRequest Canonical(ExecuteActivityActionRequest request)=>new()
        { OpId=request.OpId,ActivityId=request.ActivityId,WindowId=request.WindowId,ActionKind=request.ActionKind,
          ActionId=request.ActionId,TargetType=request.TargetType,Quantity=request.Quantity };
    private static ExecuteActivityActionRequest Request(ExecuteActivityActionResponse response,uint quantity)=>new()
        { OpId=response.OpId,ActivityId=response.ActivityId,WindowId=response.WindowId,ActionKind=response.ActionKind,
          ActionId=response.ActionId,TargetType=response.TargetType,Quantity=quantity };
    private static ResourceRewardSummary? Award(ExecuteActivityActionRequest request)=>request.ActionKind switch
    {
        ActivityActionKind.NightMarketBuy=>new() { RewardType=4,DefinitionId=Source.Goods[(request.TargetType,request.ActionId)].ItemId,
            Quantity=checked(Source.Goods[(request.TargetType,request.ActionId)].Quantity*request.Quantity) },
        ActivityActionKind.NightMarketMix=>new() { RewardType=4,DefinitionId=Source.Recipes[request.ActionId].Target.ItemId,
            Quantity=checked(Source.Recipes[request.ActionId].Target.Quantity*request.Quantity) },
        _=>null
    };
    private static Dictionary<uint,ulong> Costs(ExecuteActivityActionRequest request)=>request.ActionKind switch
    {
        ActivityActionKind.NightMarketBuy=>[],
        _=>new[] { Source.Recipes[request.ActionId].First,Source.Recipes[request.ActionId].Second }.GroupBy(row=>row.ItemId)
            .ToDictionary(group=>group.Key,group=>checked(group.Aggregate(0UL,(sum,row)=>checked(sum+row.Quantity))*request.Quantity))
    };
    private static void Spend(EnterWorldResponse world,ExecuteActivityActionRequest request,uint bought)
    {
        if (request.ActionKind==ActivityActionKind.NightMarketBuy)
        {
            var good=Source.Goods[(request.TargetType,request.ActionId)];
            if ((ulong)bought+request.Quantity>good.MaxBuy) throw Reject(ResultCode.ActivityUnavailable,"今日该食材已售罄。");
            var amount=checked(good.DiamondCost*request.Quantity);
            if (Diamonds(world).Balance<amount) throw Reject(ResultCode.ActivityUnavailable,"钻石不足。");
            Diamonds(world).Balance-=amount;
        }
        else
        {
            var costs=Costs(request);
            if (costs.Any(row=>Owned(world,row.Key)<row.Value)) throw Reject(ResultCode.ActivityUnavailable,"合成所需食材不足。");
            foreach (var (id,amount) in costs)
            {
                var stack=world.Inventory.Baseline.Items.Single(row=>row.ItemId==id);
                stack.Quantity-=amount;
                if (stack.Quantity==0) world.Inventory.Baseline.Items.Remove(stack);
            }
        }
    }
    private static ActivityConfiguredReward Configured(uint id,ulong quantity)=>new() { RewardType=4,DefinitionId=id,Quantity=quantity };
    private static DLHH.Protocol.Wallet.V1.CurrencyBalance Diamonds(EnterWorldResponse world)=>world.Wallet.Baseline.Currencies.Single(row=>row.CurrencyId==3);
    private static ulong Owned(EnterWorldResponse world,uint id)=>world.Inventory.Baseline.Items.SingleOrDefault(row=>row.ItemId==id)?.Quantity??0;
    private static CommandRejectedException Reject(ResultCode code,string text)=>new(code,text);
}
