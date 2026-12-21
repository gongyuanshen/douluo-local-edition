using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
using LocalEdition.PlayerActions;

namespace LocalEdition.Server;

public sealed partial class SourceMineService(
    LocalStore store,
    TimeProvider clock,
    string catalogRoot,
    Func<int, int>? random = null,
    SourceMinePrivilegeConfig? extConfig = null)
{
    public const string Version = SourceMineCatalog.Version;
    public const string EventFormat = "SM-event-v1";
    public const string EventNamespace = "source_mine.event";
    public const uint DefinitionId = 41;
    public const ulong ActivityId = 8000000000000041;
    public const uint WindowId = 1;
    private static SourceMineCatalog Catalog => SourceMineCatalog.Shared;
    private readonly Lazy<AcquisitionRewards> rewards = new(() => new(catalogRoot));
    private readonly SourceMinePrivilegeConfig _extConfig = extConfig ?? SourceMinePrivilegeConfig.Load(catalogRoot);
    internal static SourceMineAccountState InitialState() => new(SourceMineCatalog.SourceSha256, []);

    public GetHomeActivityDetailResponse GetDetail(ulong owner, GetHomeActivityDetailRequest request)
    {
        var canonical = new GetHomeActivityDetailRequest { ActivityId = ActivityId, WindowId = WindowId };
        if (!request.ToByteArray().AsSpan().SequenceEqual(canonical.ToByteArray())) throw Reject(ResultCode.BadPayload, "源矿详情身份或字段不正确。");
        DateTimeOffset now = default;
        var longSec = _extConfig.LongStageSeconds;
        return store.ResolveOrCommit<GetHomeActivityDetailResponse>(data =>
        {
            now = clock.GetUtcNow(); RequireClock(data, now);
            var account = WorldService.RequireAccount(data, owner);
            _ = WorldService.ReadSavedWorld(account);
            return HasDue(data, now) ? null : new() { OreMining = Detail(account, SourceMineMigration.RequireCurrent(data).AtMs, now.ToUnixTimeMilliseconds(), live: true, longStageSeconds: longSec) };
        }, data =>
        {
            SettleDue(data, now);
            return new() { OreMining = Detail(WorldService.RequireAccount(data, owner), SourceMineMigration.RequireCurrent(data).AtMs, now.ToUnixTimeMilliseconds(), live: true, longStageSeconds: longSec) };
        });
    }

    public ExecuteActivityActionResponse Execute(ulong owner, ExecuteActivityActionRequest request)
    {
        var wire = request.ToByteArray(); ValidateWire(request, wire);
        var key = Key(owner, request.OpId); var hash = FormationReceiptPolicy.Hash(wire);
        var longSec = _extConfig.LongStageSeconds;
        return store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var record)) return null;
            if (record.ReceiptFormat != Version || record.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "源矿操作号已绑定其他请求。");
            RequireClock(data, clock.GetUtcNow()); ValidateOperation(record, key, 179);
            var replay = ExecuteActivityActionResponse.Parser.ParseFrom(record.Response);
            var account = WorldService.RequireAccount(data, owner);
            rewards.Value.Reconcile(replay.Grant, WorldService.ReadSavedWorld(account));
            replay.OreMining = Detail(account, SourceMineMigration.RequireCurrent(data).AtMs, clock.GetUtcNow().ToUnixTimeMilliseconds(), live: true, longStageSeconds: longSec);
            replay.Replayed = true; return replay;
        }, data =>
        {
            var now = clock.GetUtcNow(); RequireClock(data, now);
            SettleDue(data, now);
            var account = WorldService.RequireAccount(data, owner);
            var world = WorldService.ReadSavedWorld(account); ResourceRecovery.Settle(world, now);
            var before = Snapshot(account, world); var samples = new List<int>();
            int Draw(int bound) { var value = (random ?? RandomNumberGenerator.GetInt32)(bound); if (value < 0 || value >= bound) throw new InvalidDataException("Source-mine RNG returned an out-of-range sample."); samples.Add(value); return value; }
            var opening = SourceMineMigration.RequireCurrent(data).AtMs;
            var result = Apply(account, world, request, key, opening, now.ToUnixTimeMilliseconds(), Draw, live: true, longStageSeconds: longSec);
            RefreshHome(data, world, now); account.World = world.ToByteArray();
            var audit = data.FormationReceiptAudit!;
            var fact = new SourceMineTransaction(SourceMineCatalog.SourceSha256, before, wire, opening, samples.ToArray(), audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts), longSec);
            var record = new OperationRecord { ReceiptFormat = Version, RequestSha256 = hash, CommittedAtMs = now.ToUnixTimeMilliseconds(),
                SourceMineTransaction = fact, Response = result.ToByteArray(), ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256 };
            data.Operations.Add(key, record); store.RegisterFinalReceipt(data, key, record);
            // Keep the signed response in its exact historical shape; the client sees only current choices.
            result.OreMining = Detail(account, opening, now.ToUnixTimeMilliseconds(), live: true, longStageSeconds: longSec);
            return result;
        });
    }

    private ExecuteActivityActionResponse Apply(AccountRecord account, EnterWorldResponse world, ExecuteActivityActionRequest request, string key, long opening, long at, Func<int,int> draw, bool live = false, uint longStageSeconds = 0)
    {
        var rows = Change(account, world, request, key, opening, at, draw, live, longStageSeconds);
        rewards.Value.Validate(rows);
        var grant = rewards.Value.Grant(account, world, DateTimeOffset.FromUnixTimeMilliseconds(at), rows);
        return Response(account, request, opening, at, grant, longStageSeconds);
    }

    private static ExecuteActivityActionResponse Response(AccountRecord account, ExecuteActivityActionRequest request, long opening, long at, ResourceGrantCommit grant, uint longStageSeconds = 0) => new()
    {
        OpId = request.OpId, ActivityId = ActivityId, WindowId = WindowId, ActionKind = request.ActionKind,
        ActionId = request.ActionId, TargetType = request.TargetType, ActionCount = 1, Grant = grant, OreMining = Detail(account, opening, at, live: false, longStageSeconds: longStageSeconds)
    };

    private static ResourceRewardSummary[] Change(AccountRecord account, EnterWorldResponse world, ExecuteActivityActionRequest request, string key, long opening, long at, Func<int,int> draw, bool live = false, uint longStageSeconds = 0)
    {
        var state = account.SourceMine ?? throw new InvalidDataException("Activated role has no source-mine state.");
        if (at < opening) throw new InvalidDataException("Source-mine clock predates activation.");
        var end = Catalog.WindowEndsAtMs(opening);
        var pending = Pending(state);
        if ((uint)request.ActionKind == 35)
        {
            var origin = pending ?? throw Reject(ResultCode.ActivityUnavailable, "没有待处理商品。");
            RequireToken(request, OfferToken(origin));
            var offer = origin.Offer!;
            ResourceRewardSummary[] result = [];
            if (request.Choice == 1)
            {
                Debit(world, Catalog.DiscountCost(offer.BandId).Quantity);
                result = [Catalog.DiscountReward(offer.BandId, offer.CandidateIndex)];
            }
            Replace(state, origin, origin with { Offer = offer with { Decision = request.Choice == 1 ? "buy" : "decline" } });
            return result;
        }
        if (at >= end) throw Reject(ResultCode.ActivityUnavailable, "源矿购买期开采期已结束，期末收益由领奖中心领取。");
        var kind = request.TargetType; var wireRow = request.ActionId;
        if ((uint)request.ActionKind == 32)
        {
            if (pending is not null || Active(state) is not null) throw Reject(ResultCode.ActivityUnavailable, "须先完成当前源矿及待购商品。");
            var tier = ProjectTier(state, kind, wireRow);
            var row = wireRow == 4 ? 1u : wireRow;
            var project = Catalog.GetProject(kind, row, tier);
            if (live && project.SourceType == "charge")
                throw Reject(ResultCode.ActivityUnavailable, "源矿充值档不再接受钻石开采。");
            var daily = IsDaily(kind, row, tier); var day = daily ? Day(at) : 0;
            RequireToken(request, SelectToken(kind, wireRow, tier, project.PrincipalDiamonds, day));
            if (daily ? state.Attempts.Any(x => IsDaily(x.Kind,x.Row,x.Tier) && x.DailyDay == day) : state.Attempts.Any(x=>x.Kind==kind && x.Row==row && x.Tier==tier))
                throw Reject(ResultCode.ActivityUnavailable, "该源矿额度已使用。");
            if (tier > 1 && !Completed(state,kind,row,tier-1)) throw Reject(ResultCode.ActivityUnavailable,"须先真实完成前阶。");
            Debit(world, project.PrincipalDiamonds);
            state.Attempts.Add(new(kind,row,tier,wireRow,day,project.PrincipalDiamonds,key,at,"ready",0,[],0,0,0,null));
            return [];
        }
        var active = Active(state) ?? throw Reject(ResultCode.ActivityUnavailable, "没有已付源矿。");
        if (active.Kind != kind || active.WireRow != wireRow) throw Reject(ResultCode.ActivityUnavailable, "源矿行与实际开采对象不符。");
        if ((uint)request.ActionKind == 33)
        {
            RequireToken(request, StartToken(active, at));
            if (active.Status != "ready") throw Reject(ResultCode.ActivityUnavailable, "源矿已经开始。");
            var rates = Enumerable.Range(1,5).Select(i => { var range=Catalog.GetEventRange((uint)i); return checked(range.MinimumBasisPoints+1000u*(uint)draw(checked((int)((range.MaximumBasisPoints-range.MinimumBasisPoints)/1000+1)))); }).ToArray();
            var expiry = checked(9000u + 1000u * (uint)draw(3));
            var effectiveLongSec = kind == 2 ? longStageSeconds : 0u;
            _ = Catalog.EventTimesMs(kind, at, effectiveLongSec);
            Replace(state,active,active with { Status="running",StartedAtMs=at,Rates=rates,ExpiryRate=expiry,LongStageSeconds=effectiveLongSec }); return [];
        }
        RequireToken(request, StopToken(active));
        if (active.Status != "running") throw Reject(ResultCode.ActivityUnavailable,"源矿尚未开始。");
        var current = EventIndex(active, at); var bp = current == 0 ? 10000u : active.Rates[current-1];
        var reward = Catalog.SettlementReward(active.Kind,active.Row,active.Tier,bp);
        var band = Catalog.FindDiscountBand(reward.Quantity);
        var next = active with { Status="stopped", SettledAtMs=at, Proceeds=reward.Quantity,
            Offer=band is null ? null : new(band.Id,checked((uint)draw(band.Candidates.Count)+1),"pending") };
        Replace(state,active,next); return [reward];
    }

    private static void Debit(EnterWorldResponse world, ulong amount)
    {
        ShopCostDefinition[] costs=[new(){RewardType=95,DefinitionId=0,Quantity=amount}];
        ShopService.ValidateCosts(world,costs); ShopService.DebitCosts(world,costs);
    }
    private static SourceMineAttempt? Active(SourceMineAccountState state) => state.Attempts.SingleOrDefault(x=>x.Status is "ready" or "running");
    private static SourceMineAttempt? Pending(SourceMineAccountState state) => state.Attempts.SingleOrDefault(x=>x.Offer?.Decision=="pending");
    private static bool IsDaily(uint kind,uint row,uint tier) => kind==1 && row==1 && tier==1;
    private static bool Completed(SourceMineAccountState state,uint kind,uint row,uint tier) => state.Attempts.Any(x=>x.Kind==kind && x.Row==row && x.Tier==tier && x.Status is "stopped" or "expired");
    private static uint ProjectTier(SourceMineAccountState state,uint kind,uint wireRow)
    {
        if(wireRow==4) { if(kind!=1 || !Completed(state,1,1,1)) throw Reject(ResultCode.ActivityUnavailable,"日常矿尚未解锁。"); return 1; }
        var rows=Catalog.Projects.Where(x=>x.Kind==kind && x.Row==wireRow).ToArray();
        if(rows.Length==0) throw Reject(ResultCode.BadPayload,"未知矿组。");
        return rows.FirstOrDefault(x=>!Completed(state,kind,wireRow,x.Tier))?.Tier ?? rows[^1].Tier;
    }
    private static int EventIndex(SourceMineAttempt attempt,long at) => Catalog.EventTimesMs(attempt.Kind,attempt.StartedAtMs,attempt.LongStageSeconds).Count(x=>x<=at);
    private static void Replace(SourceMineAccountState state,SourceMineAttempt before,SourceMineAttempt after) => state.Attempts[state.Attempts.IndexOf(before)]=after;
    private static long Day(long at) => checked(at + 28_800_000L) / 86_400_000L;
    private static string SelectToken(uint kind,uint row,uint tier,ulong cost,long day) => FormattableString.Invariant($"SM1/S/{kind}/{row}/{tier}/{cost}/{day}");
    private static string StartToken(SourceMineAttempt x, long at) => FormattableString.Invariant($"SM1/B/{x.Kind}/{x.WireRow}/{x.Tier}/{x.Principal}/{(IsDaily(x.Kind,x.Row,x.Tier) ? Day(at) : 0)}");
    private static string StopToken(SourceMineAttempt x) => FormattableString.Invariant($"SM1/E/{x.Kind}/{x.WireRow}/{x.Tier}/{x.StartedAtMs}/{x.Principal}");
    private static string OfferToken(SourceMineAttempt x)
    {
        var reward=Catalog.DiscountReward(x.Offer!.BandId,x.Offer.CandidateIndex); var cost=Catalog.DiscountCost(x.Offer.BandId);
        return FormattableString.Invariant($"SM1/O/{x.Kind}/{x.WireRow}/{x.Tier}/{x.StartedAtMs}/{reward.RewardType}/{reward.DefinitionId}/{reward.Quantity}/{cost.Quantity}");
    }
    private static void RequireToken(ExecuteActivityActionRequest request,string token) { if(request.RuleId!=token) throw Reject(ResultCode.RequestConflict,"源矿确认上下文已变化，请重新读取。"); }
    private static string Key(ulong owner,ByteString op) => FormattableString.Invariant($"{owner}/179/{Convert.ToHexString(op.Span)}");
    private static CommandRejectedException Reject(ResultCode code,string message) => new(code,message);
    private static byte[] Snapshot(AccountRecord account,EnterWorldResponse world) => ZeroPurchaseService.Snapshot(account,world);
    private static AccountRecord Before(byte[] bytes) => ZeroPurchaseService.Before(bytes);

    private static OreMiningDetail Detail(AccountRecord account,long opening,long at,bool live = false,uint longStageSeconds = 0)
    {
        var state=account.SourceMine ?? throw new InvalidDataException("Source-mine projection lacks activated state.");
        var detail=new OreMiningDetail { ActivityId=ActivityId,WindowId=WindowId,StartsAtMs=checked((ulong)opening),EndsAtMs=checked((ulong)Catalog.WindowEndsAtMs(opening)),ServerTimeMs=checked((ulong)at),
            ShortStageSeconds=4,LongEventHour=12,RechargeWaitSeconds=0,ExpiryMinimumBasisPoints=9000,ExpiryMaximumBasisPoints=11000 };
        if(longStageSeconds>0) SourceMinePrivilegeWire.WriteLongStageSeconds(detail,longStageSeconds);
        var active=Active(state); var pending=Pending(state);
        for(uint kind=1;kind<=2;kind++)
        for(uint row=1;row<=(kind==1 && Completed(state,1,1,1)?4u:3u);row++)
        {
            var attempt=new[]{active,pending}.FirstOrDefault(x=>x is not null && x.Kind==kind && x.WireRow==row);
            var tier=attempt?.Tier ?? ProjectTier(state,kind,row); var sourceRow=row==4?1u:row; var p=Catalog.GetProject(kind,sourceRow,tier);
            var retired = live && attempt is null && p.SourceType == "charge";
            // The original paid-independent row remains sold out, without advertising a synthetic next tier.
            if (retired) { tier = 1; p = Catalog.GetProject(kind, sourceRow, tier); }
            var used=!retired && IsDaily(kind,sourceRow,tier) ? state.Attempts.Any(x=>IsDaily(x.Kind,x.Row,x.Tier)&&x.DailyDay==Day(at)) : Completed(state,kind,sourceRow,tier);
            var project=new OreMiningProject { Kind=kind,Row=row,Stage=tier,Name=row==4 ? p.Name+"（每日）" : p.Name, Icon=FormattableString.Invariant($"icon/item/{p.Icon}.png"),Quality=p.Color,
                DiamondCost=p.PrincipalDiamonds,Principal=p.PrincipalDiamonds,RechargeFen=0,Completed=used,State=0 };
            if(attempt is not null)
            {
                project.Completed=attempt.Status is "stopped" or "expired";
                project.State=attempt.Status=="ready"?2u:attempt.Status=="running"?3u:0u;
                project.StartedAtMs=checked((ulong)attempt.StartedAtMs);
                if(attempt.StartedAtMs>0) { project.RateBasisPoints.Add(attempt.Rates); project.EventTimesMs.Add(Catalog.EventTimesMs(kind,attempt.StartedAtMs,attempt.LongStageSeconds).Select(x=>checked((ulong)x))); project.CurrentEvent=(uint)EventIndex(attempt,at); }
                project.Proceeds=attempt.Status=="running" ? Catalog.SettlementReward(kind,sourceRow,tier,project.CurrentEvent==0?10000:attempt.Rates[project.CurrentEvent-1]).Quantity : attempt.Status=="ready" ? attempt.Principal : attempt.Proceeds;
            }
            detail.Projects.Add(project);
        }
        if(pending is not null) { var offer=pending.Offer!;var band=Catalog.DiscountBands.Single(x=>x.Id==offer.BandId);var reward=Catalog.DiscountReward(offer.BandId,offer.CandidateIndex);
            detail.Offer=new(){OriginalPrice=band.ListPrice,Price=Catalog.DiscountCost(offer.BandId).Quantity,Reward=new(){RewardType=reward.RewardType,DefinitionId=reward.DefinitionId,Quantity=reward.Quantity}}; }
        return detail;
    }

    internal static void RefreshHome(SaveData data,EnterWorldResponse world,DateTimeOffset now)
    {
        if(data.FormationReceiptAudit?.SourceMine is not {} activation) return;
        var account=WorldService.RequireAccount(data,world.Profile.Baseline.Role.PlayerId);
        var state=account.SourceMine ?? throw new InvalidDataException("Source-mine Home cannot invent role state.");
        var entries=world.Home.Baseline.Activities;var entry=entries.SingleOrDefault(x=>x.DefinitionId==DefinitionId);
        if(entry is not null && entry.ActivityId!=ActivityId) throw new InvalidDataException("Source-mine Home identity collision.");
        var open=now.ToUnixTimeMilliseconds()<Catalog.WindowEndsAtMs(activation.AtMs);
        if(!open && Pending(state) is null) { if(entry is not null) entries.Remove(entry);return; }
        if(entry is null) { entry=new(){DefinitionId=DefinitionId,ActivityId=ActivityId,WindowId=WindowId};entries.Add(entry); }
        entry.RedDot=Pending(state) is not null || Active(state) is not null;
    }

    public static void ValidateWire(ExecuteActivityActionRequest request,ReadOnlySpan<byte> wire)
    {
        var action=(uint)request.ActionKind;
        if(request.ActivityId!=ActivityId || request.WindowId!=WindowId || request.OpId.Length!=16 || action is <32 or >35 || request.Quantity!=1 || string.IsNullOrEmpty(request.RuleId)) throw Reject(ResultCode.BadPayload,"源矿请求身份/动作/操作号/确认上下文无效。");
        if(action==35 ? request.TargetType!=0 || !((request.ActionId==1 && request.Choice==1)||(request.ActionId==0 && request.Choice==0)) : request.TargetType is <1 or >2 || request.ActionId is <1 or >4 || request.ActionId==4 && request.TargetType!=1 || request.Choice!=0) throw Reject(ResultCode.BadPayload,"源矿行/类型/商品决定无效。");
        var canonical=new ExecuteActivityActionRequest { OpId=request.OpId,ActivityId=ActivityId,WindowId=WindowId,ActionKind=request.ActionKind,ActionId=request.ActionId,TargetType=request.TargetType,Quantity=1,Choice=request.Choice,RuleId=request.RuleId };
        if(!wire.SequenceEqual(canonical.ToByteArray())) throw Reject(ResultCode.BadPayload,"源矿请求含未知或非规范字段。");
    }

    private static void RequireClock(SaveData data,DateTimeOffset now)
    {
        var activation=SourceMineMigration.RequireCurrent(data);var at=now.ToUnixTimeMilliseconds();
        DurableClockBehindException.ThrowIfBehind("Source mine activation", at, activation.AtMs);
        if (data.Operations.Values.FirstOrDefault(row => IsReceipt(row) && row.CommittedAtMs > at) is { } future)
            throw new DurableClockBehindException("Source mine history", at, future.CommittedAtMs);
    }
}


