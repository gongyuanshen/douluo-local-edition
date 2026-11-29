using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record NightMarketBuffTransaction(string SourceSha256, uint Quantity, uint BoughtBefore, byte[] BeforeAccount);

public sealed class NightMarketBuffService(LocalStore store, TimeProvider clock, string catalogRoot)
{
    public const string Version = NightMarketBuffCatalog.Version;
    public const string SourceSha256 = NightMarketBuffCatalog.SourceSha256;
    private static NightMarketBuffCatalog Source => NightMarketBuffCatalog.Shared;
    private readonly Lazy<AcquisitionRewards> _rewards = new(() => new(catalogRoot));

    internal static bool Owns(ExecuteActivityActionRequest request) => request.ActivityId == NightMarketService.ActivityId &&
        (request.ActionKind == ActivityActionKind.NightMarketUseBuff ||
         request.ActionKind == ActivityActionKind.NightMarketBuy && request.TargetType == 2 ||
         request.ActionKind == ActivityActionKind.NightMarketMix && request.ActionId >= 7);

    public ExecuteActivityActionResponse Execute(ulong owner, ExecuteActivityActionRequest request)
    {
        ValidateRequest(request);
        var key = FormattableString.Invariant($"{owner}/179/{Convert.ToHexString(request.OpId.Span)}");
        var hash = FormationReceiptPolicy.Hash(request.ToByteArray());
        return store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var saved)) return null;
            if (saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "操作编号已用于其他参数。");
            if (!IsReceipt(saved)) throw new InvalidDataException("Night-market Buff replay has another receipt format.");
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
            var fact = new NightMarketBuffTransaction(SourceSha256, request.Quantity, bought, JsonSerializer.SerializeToUtf8Bytes(before));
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
                NightMarketBuffTransaction = fact };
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
        if (request.ActionKind == ActivityActionKind.NightMarketUseBuff)
        {
            var old = NightMarketBuffEffects.Read(world);
            var definition = Source.Buffs[request.ActionId];
            var rows = old?.Buffs.ToDictionary(row => row.DefinitionId) ?? new Dictionary<uint,NightMarketBuffExpiry>();
            var at = now.ToUnixTimeMilliseconds();
            var end = checked(Math.Max(at,rows.GetValueOrDefault(request.ActionId)?.ExpiresAtMs ?? at) +
                checked((long)request.Quantity * definition.DurationSeconds * 1000));
            rows[request.ActionId] = new(request.ActionId,end);
            NightMarketBuffEffects.Bind(world,new(Version,SourceSha256,account.AccountId,checked((old?.Sequence ?? 0)+1),at,
                rows.Values.OrderBy(row => row.DefinitionId).ToArray()));
            var heroesBefore = world.Heroes.SelectMany(row => row.BaselineChunk.Heroes).ToDictionary(row => row.HeroInstanceId,row => row.Clone());
            var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState);
            _rewards.Value.Growth.ApplyFormation(world,partners,HeartMethodService.Context(account,now));
            var result = _rewards.Value.Grant(account,world,now,[]);
            result.HeroUpserts.Add(world.Heroes.SelectMany(row => row.BaselineChunk.Heroes)
                .Where(row => !row.Equals(heroesBefore[row.HeroInstanceId])).Select(row => row.Clone()));
            return result;
        }
        var reward = Award(request)!;
        _rewards.Value.Validate([reward]);
        return _rewards.Value.Grant(account,world,now,[reward]);
    }

    public void ValidateSourceReceipts(SaveData data)
    {
        foreach (var (key,operation) in data.Operations.Where(row => IsReceipt(row.Value)))
        {
            ValidateOperation(operation,key,179);
            var fact = operation.NightMarketBuffTransaction!;
            var account = Before(fact);
            var world = WorldService.ReadSavedWorld(account);
            var response = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
            var expected = Apply(account,world,Request(response,fact.Quantity),
                DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs),fact.BoughtBefore);
            if (!expected.Equals(response.Grant)) throw new InvalidDataException($"Night-market Buff receipt {key} cannot reconstruct actual costs, timers and attributes.");
            if (response.ActionKind == ActivityActionKind.NightMarketUseBuff)
            {
                var state = new NightMarketState();
                AddActive(world,DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs),state);
                if (!state.ActiveBuffs.SequenceEqual(response.NightMarket.ActiveBuffs))
                    throw new InvalidDataException($"Night-market Buff receipt {key} changed its frozen active state.");
            }
        }
    }

    internal static bool IsReceipt(OperationRecord operation) => operation.ReceiptFormat == Version || operation.NightMarketBuffTransaction is not null;
    internal static void ValidateOperation(OperationRecord operation,string key,ushort command)
    {
        if (!IsReceipt(operation)) return;
        if (command != 179 || operation.ReceiptFormat != Version || operation.NightMarketBuffTransaction is not { } fact ||
            fact.SourceSha256 != SourceSha256 || fact.BeforeAccount.Length == 0 ||
            operation.ResourceRuleVersion != BanxiaResourceCatalog.Version || operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
            throw new InvalidDataException($"Night-market Buff receipt {key} lost its protected source or input.");
        var response = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
        var request = Request(response,fact.Quantity);
        try { ValidateRequest(request); }
        catch (CommandRejectedException error) { throw new InvalidDataException($"Night-market Buff receipt {key} contains invalid request fields.",error); }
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
            throw new InvalidDataException($"Night-market Buff receipt {key} differs from its canonical protected request.");
        var reward = Award(request);
        if (reward is null ? response.Grant.Rewards.Count != 0 || response.DisplayReward is not null :
            response.Grant.Rewards.Count != 1 || !response.Grant.Rewards[0].Equals(reward) ||
            !Configured(reward.DefinitionId,reward.Quantity).Equals(response.DisplayReward))
            throw new InvalidDataException($"Night-market Buff receipt {key} changed its real reward.");
        try { Spend(world,request,fact.BoughtBefore); }
        catch (CommandRejectedException error) { throw new InvalidDataException($"Night-market Buff receipt {key} was unaffordable.",error); }
        var costs = Costs(request);
        if (costs.Any(cost => response.Grant.ItemStacks.Single(row => row.ItemId == cost.Key).Quantity != Owned(world,cost.Key)) ||
            response.Grant.CurrencyBalances.Single(row => row.CurrencyId == 3).Balance != Diamonds(world).Balance ||
            reward is not null && response.Grant.ItemStacks.Single(row => row.ItemId == reward.DefinitionId).Quantity != checked(Owned(world,reward.DefinitionId)+reward.Quantity))
            throw new InvalidDataException($"Night-market Buff receipt {key} omits an actual debit or credit.");
    }

    internal static AccountRecord Before(NightMarketBuffTransaction fact) =>
        JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount) ?? throw new InvalidDataException("Night-market Buff before-account is absent.");
    private static AccountRecord Clone(AccountRecord account) => JsonSerializer.Deserialize<AccountRecord>(JsonSerializer.SerializeToUtf8Bytes(account))!;

    internal static void ExtendState(SaveData data,EnterWorldResponse world,DateTimeOffset now,NightMarketState state)
    {
        if (data.FormationReceiptAudit?.NightMarketBuffs is null) return;
        Require(data,world.Profile.Baseline.Role.PlayerId,now,state.WindowId);
        NightMarketBuffEffects.Evaluate(world,now);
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
            if (row.First.ItemId==row.Second.ItemId)
            {
                var total=row.First.Quantity+row.Second.Quantity;
                var split=first/total*row.First.Quantity+Math.Min(first%total,row.First.Quantity);
                second=first-split; first=split;
            }
            state.Recipes.Add(new NightMarketRecipe { DefinitionId=row.DefinitionId,First=Configured(row.First.ItemId,row.First.Quantity),
                Second=Configured(row.Second.ItemId,row.Second.Quantity),Target=Configured(row.Target.ItemId,row.Target.Quantity),OwnedFirst=first,OwnedSecond=second });
        }
        AddActive(world,now,state);
    }
    private static void AddActive(EnterWorldResponse world,DateTimeOffset now,NightMarketState state)
    {
        var buffs=NightMarketBuffEffects.Read(world);
        if (buffs is null) return;
        foreach (var row in NightMarketBuffEffects.Active(buffs,now.ToUnixTimeMilliseconds()))
        {
            var source=Source.Buffs[row.DefinitionId];
            var entry=new NightMarketActiveBuff { DefinitionId=row.DefinitionId,CommodityId=source.ItemId,Name=source.Name,ExpiresAtMs=checked((ulong)row.ExpiresAtMs) };
            entry.Attributes.Add(source.Attributes.OrderBy(row => row.Key,StringComparer.Ordinal).Select(row => new NightMarketBuffAttribute
                { Key=row.Key,ValueMillionths=checked((long)(row.Value*1000000)) }));
            state.ActiveBuffs.Add(entry);
        }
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
                counts[key]=checked(counts.GetValueOrDefault(key)+operation.NightMarketBuffTransaction!.Quantity);
            }
        }
        return counts;
    }
    private static void Require(SaveData data,ulong owner,DateTimeOffset now,uint window)
    {
        var activation=data.FormationReceiptAudit?.NightMarketBuffs ?? throw Reject(ResultCode.ActivityUnavailable,"夜市Buff尚未启用。");
        var at = now.ToUnixTimeMilliseconds();
        DurableClockBehindException.ThrowIfBehind("Night market Buff activation", at, activation.AtMs);
        foreach (var (_, operation) in History(data, owner))
            DurableClockBehindException.ThrowIfBehind("Night market Buff history", at, operation.CommittedAtMs);
        if (NightMarketService.Day(now).Id!=window) throw Reject(ResultCode.RequestConflict,"夜市业务日已变化，请重新打开。");
    }
    internal static void ValidateWire(ExecuteActivityActionRequest request,ReadOnlySpan<byte> wire)
    {
        ValidateRequest(request);
        if (!wire.SequenceEqual(Canonical(request).ToByteArray())) throw Reject(ResultCode.BadPayload,"夜市Buff请求含非规范字段。");
    }
    private static void ValidateRequest(ExecuteActivityActionRequest request)
    {
        if (!Owns(request)||request.OpId.Length!=16||request.WindowId==0||request.Quantity==0||!request.Equals(Canonical(request)))
            throw Reject(ResultCode.BadPayload,"夜市Buff操作参数无效。");
        var valid=request.ActionKind switch
        {
            ActivityActionKind.NightMarketBuy=>Source.Goods.ContainsKey((request.TargetType,request.ActionId)),
            ActivityActionKind.NightMarketMix=>request.TargetType==0&&Source.Recipes.ContainsKey(request.ActionId),
            ActivityActionKind.NightMarketUseBuff=>request.TargetType==0&&Source.Buffs.ContainsKey(request.ActionId),
            _=>false
        };
        if (!valid) throw Reject(ResultCode.BadPayload,"夜市Buff条目未开放。");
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
        ActivityActionKind.NightMarketUseBuff=>new() { [Source.Buffs[request.ActionId].ItemId]=request.Quantity },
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
            if (costs.Any(row=>Owned(world,row.Key)<row.Value)) throw Reject(ResultCode.ActivityUnavailable,"食材或Buff成品不足。");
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
