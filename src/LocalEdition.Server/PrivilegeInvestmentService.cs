using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class PrivilegeInvestmentService(LocalStore store,TimeProvider clock,string catalogRoot)
{
    public const string Version = PrivilegeInvestmentCatalog.Version;
    public const string SourceSha256 = PrivilegeInvestmentCatalog.SourceSha256;
    public const ulong ActivityId = 8000000000000042;
    public const uint WindowId = 1;
    private readonly Lazy<AcquisitionRewards> rewards = new(() => new(catalogRoot));
    private static PrivilegeInvestmentCatalog Catalog => PrivilegeInvestmentCatalog.Shared;

    public GetHomeActivityDetailResponse GetDetail(ulong owner,GetHomeActivityDetailRequest request)
    {
        if (!request.Equals(new GetHomeActivityDetailRequest {ActivityId=ActivityId,WindowId=WindowId}))
            throw Reject(ResultCode.BadPayload,"特权投资详情参数无效。");
        return store.ReadActivityProjection(data =>
        {
            var now=clock.GetUtcNow();var activation=Require(data,now);
            var account=WorldService.RequireAccount(data,owner);var world=WorldService.ReadSavedWorld(account);
            return new GetHomeActivityDetailResponse {PrivilegeInvestment=Project(account,world,activation.AtMs,now)};
        });
    }
    public ExecuteActivityActionResponse Execute(ulong owner,ExecuteActivityActionRequest request)
    {
        ValidateRequest(request);
        var key=$"{owner}/179/{Convert.ToHexString(request.OpId.Span)}";
        var hash=FormationReceiptPolicy.Hash(request.ToByteArray());
        return store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key,out var saved)) return null;
            if (saved.RequestSha256!=hash) throw Reject(ResultCode.RequestConflict,"操作编号已用于其他参数。");
            ValidateOperation(saved,key,179);
            if (!IsReceipt(saved)) throw new InvalidDataException("Privilege investment replay has another receipt format.");
            var now=clock.GetUtcNow();var activation=Require(data,now);
            var account=WorldService.RequireAccount(data,owner);var world=WorldService.ReadSavedWorld(account);
            ResourceRecovery.Settle(world,now);
            var result=ExecuteActivityActionResponse.Parser.ParseFrom(saved.Response);
            rewards.Value.Reconcile(result.Grant,world);result.PrivilegeInvestment=Project(account,world,activation.AtMs,now);
            result.Replayed=true;return result;
        },data =>
        {
            var now=clock.GetUtcNow();var activation=Require(data,now);
            var account=WorldService.RequireAccount(data,owner);var world=WorldService.ReadSavedWorld(account);
            ResourceRecovery.Settle(world,now);
            var before=Clone(account);before.World=world.ToByteArray();
            var fact=new PrivilegeInvestmentTransaction(SourceSha256,activation.AtMs,JsonSerializer.SerializeToUtf8Bytes(before),
                data.Guilds?.NextSequence??0,data.GuildEconomy?.NextSequence??0,data.GuildResearch?.NextSequence??0,data.GuildDungeon?.NextSequence??0,
                data.GuildDungeonChapterRewards?.NextSequence??0,data.GuildDungeonTreasure?.NextSequence??0,
                data.GuildBoss?.NextSequence??0,data.GuildBossRewards?.NextSequence??0,GuildWarIncome.Current(data));
            var grant=Apply(account,world,request,activation.AtMs,now);
            var result=new ExecuteActivityActionResponse {OpId=request.OpId,ActivityId=ActivityId,WindowId=WindowId,
                ActionKind=request.ActionKind,ActionId=request.ActionId,TargetType=request.TargetType,ActionCount=1,
                Grant=grant,PrivilegeInvestment=Project(account,world,activation.AtMs,now)};
            var record=new OperationRecord {ReceiptFormat=Version,RequestSha256=hash,CommittedAtMs=now.ToUnixTimeMilliseconds(),
                ResourceRuleVersion=BanxiaResourceCatalog.Version,ResourceSourceSha256=BanxiaResourceCatalog.ManifestSha256,
                Response=result.ToByteArray(),PrivilegeInvestmentTransaction=fact};
            ValidateOperation(record,key,179);
            RefreshHome(data,world,now);account.World=world.ToByteArray();data.Operations.Add(key,record);FormationReceiptPolicy.AddCurrent(data,key,record);
            return result;
        });
    }
    private ResourceGrantCommit Apply(AccountRecord account,EnterWorldResponse world,ExecuteActivityActionRequest request,long opening,DateTimeOffset now)
    {
        Change(account,world,request,opening,now);
        var tier=account.PrivilegeInvestment!.Tiers.Single(row=>row.TierId==request.TargetType);
        var rows=request.ActionKind==ActivityActionKind.PrivilegeInvestmentActivate ? Array.Empty<ResourceRewardSummary>() :
            Catalog.Rewards(request.TargetType,request.ActionId,tier.Multiplier);
        rewards.Value.Validate(rows);return rewards.Value.Grant(account,world,now,rows);
    }
    private static void Change(AccountRecord account,EnterWorldResponse world,ExecuteActivityActionRequest request,long opening,DateTimeOffset now)
    {
        var at=now.ToUnixTimeMilliseconds();
        if(at<opening) throw new InvalidDataException("Privilege investment clock predates explicit activation.");
        var state=account.PrivilegeInvestment;
        if(state is not null && (state.SourceSha256!=SourceSha256||state.OpeningAtMs!=opening||state.Tiers.Any(row=>row.ActivatedAtMs>at)))
            throw new InvalidDataException("Privilege investment state or clock differs from its opening anchor.");
        var tier=state?.Tiers.SingleOrDefault(row=>row.TierId==request.TargetType);
        if(request.ActionKind==ActivityActionKind.PrivilegeInvestmentActivate)
        {
            if(tier is not null) throw Reject(ResultCode.ActivityUnavailable,"该档特权投资终身只能激活一次。");
            if(world.Profile.Baseline.VipLevel<MinimumVip(request.TargetType)) throw Reject(ResultCode.ActivityUnavailable,"VIP等级不足。");
            var stack=world.Inventory.Baseline.Items.SingleOrDefault(row=>row.ItemId==64077);
            if(stack is null||stack.Quantity<1) throw Reject(ResultCode.ActivityUnavailable,"投资激活券不足。");
            stack.Quantity--;if(stack.Quantity==0) world.Inventory.Baseline.Items.Remove(stack);
            state??=new(SourceSha256,opening,[]);account.PrivilegeInvestment=state;
            state.Tiers.Add(new(request.TargetType,at,Multiplier(opening,now),[]));state.Tiers.Sort((a,b)=>a.TierId.CompareTo(b.TierId));
        }
        else
        {
            if(tier is null||CurrentDay(tier.ActivatedAtMs,now)<request.ActionId||tier.ClaimedDays.Contains(request.ActionId))
                throw Reject(ResultCode.ActivityUnavailable,"该日投资奖励尚未成熟或已领取。");
            tier.ClaimedDays.Add(request.ActionId);tier.ClaimedDays.Sort();
        }
    }
    private static PrivilegeInvestmentDetail Project(AccountRecord account,EnterWorldResponse world,long opening,DateTimeOffset now)
    {
        var result=new PrivilegeInvestmentDetail {ActivityId=ActivityId,WindowId=WindowId,StartsAtMs=checked((ulong)opening),
            EndsAtMs=0,ActivationCost=new RechargeEventReward {RewardType=4,DefinitionId=64077,Quantity=1},
            ActivationBalance=world.Inventory.Baseline.Items.SingleOrDefault(row=>row.ItemId==64077)?.Quantity??0,
            VipLevel=world.Profile.Baseline.VipLevel};
        for(uint id=1;id<=2;id++)
        {
            var state=account.PrivilegeInvestment?.Tiers.SingleOrDefault(row=>row.TierId==id);
            var current=state is null?0:CurrentDay(state.ActivatedAtMs,now);var multiplier=state?.Multiplier??Multiplier(opening,now);
            var tier=new PrivilegeInvestmentTier {TierId=id,MinimumVip=MinimumVip(id),ActivatedAtMs=checked((ulong)(state?.ActivatedAtMs??0)),
                CurrentDay=current,Doubled=multiplier==2,Activatable=state is null&&result.VipLevel>=MinimumVip(id)&&result.ActivationBalance>=1};
            for(uint day=1;day<=7;day++) tier.Days.Add(new PrivilegeInvestmentDay {Day=day,
                Claimed=state?.ClaimedDays.Contains(day)==true,Claimable=current>=day&&state?.ClaimedDays.Contains(day)==false,
                Rewards={Catalog.Rewards(id,day,multiplier).Select(PrivilegeInvestmentCatalog.Project)}});
            result.Tiers.Add(tier);
        }
        return result;
    }
    public static void RefreshHome(SaveData data,EnterWorldResponse world,DateTimeOffset now)
    {
        if(data.FormationReceiptAudit?.NightMarketVouchers is null)return;
        var activation=Require(data,now);
        var account=WorldService.RequireAccount(data,world.Profile.Baseline.Role.PlayerId);
        var detail=Project(account,world,activation.AtMs,now);
        var home=world.Home.Baseline;
        var entry=home.Activities.SingleOrDefault(row=>row.DefinitionId==42);
        if(entry is not null&&entry.ActivityId!=ActivityId)throw new InvalidDataException("Home definition42 belongs to another activity.");
        if(entry is null){entry=new ActivityEntry {DefinitionId=42,ActivityId=ActivityId};home.Activities.Add(entry);}
        entry.WindowId=WindowId;
        entry.RedDot=detail.Tiers.Any(tier=>tier.Activatable||tier.Days.Any(day=>day.Claimable));
        var local=now.ToOffset(TimeSpan.FromHours(8));
        var next=checked((ulong)new DateTimeOffset(local.Date.AddDays(1),local.Offset).ToUnixTimeMilliseconds());
        if(home.NextBoundaryMs<=checked((ulong)now.ToUnixTimeMilliseconds())||home.NextBoundaryMs>next)home.NextBoundaryMs=next;
    }

    public static void ValidateWire(byte[] wire,ExecuteActivityActionRequest request)
    {
        ValidateRequest(request);
        if(!wire.AsSpan().SequenceEqual(request.ToByteArray())) throw Reject(ResultCode.BadPayload,"特权投资请求包含非规范字段。");
    }
    private static void ValidateRequest(ExecuteActivityActionRequest request)
    {
        if(request.ActivityId!=ActivityId||request.WindowId!=WindowId||request.OpId.Length!=16||request.TargetType is <1 or >2||
            request.ActionKind is not (ActivityActionKind.PrivilegeInvestmentActivate or ActivityActionKind.PrivilegeInvestmentClaim)||
            request.ActionId is <1 or >7||request.ActionKind==ActivityActionKind.PrivilegeInvestmentActivate&&request.ActionId!=1||
            !request.Equals(Request(request.OpId,request.ActionKind,request.ActionId,request.TargetType)))
            throw Reject(ResultCode.BadPayload,"特权投资档位、奖励日或操作参数无效。");
    }
    private static ExecuteActivityActionRequest Request(ByteString id,ActivityActionKind kind,uint day,uint tier)=>new()
        {OpId=id,ActivityId=ActivityId,WindowId=WindowId,ActionKind=kind,ActionId=day,TargetType=tier,Quantity=1};
    public static bool IsReceipt(OperationRecord record)=>record.ReceiptFormat==Version||record.PrivilegeInvestmentTransaction is not null;
    public static void ValidateOperation(OperationRecord record,string key,uint command)
    {
        if(!IsReceipt(record))return;
        if(command!=179||record.ReceiptFormat!=Version||record.PrivilegeInvestmentTransaction is not {} fact||fact.SourceSha256!=SourceSha256||
            fact.OpeningAtMs<=0||record.CommittedAtMs<fact.OpeningAtMs||fact.BeforeAccount.Length==0||
            record.ResourceRuleVersion!=BanxiaResourceCatalog.Version||record.ResourceSourceSha256!=BanxiaResourceCatalog.ManifestSha256)
            throw new InvalidDataException($"Privilege investment receipt {key} lost its protected input/source.");
        var response=ExecuteActivityActionResponse.Parser.ParseFrom(record.Response);
        var request=Request(response.OpId,response.ActionKind,response.ActionId,response.TargetType);
        try {ValidateRequest(request);} catch(CommandRejectedException ex){throw new InvalidDataException("Invalid investment receipt request.",ex);}
        var account=Before(fact);var world=WorldService.ReadSavedWorld(account);var now=DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs);
        if(account.AccountId==0||world.Profile.Baseline.Role.PlayerId!=account.AccountId||
            key!=$"{account.AccountId}/179/{Convert.ToHexString(request.OpId.Span)}"||record.RequestSha256!=FormationReceiptPolicy.Hash(request.ToByteArray())||
            response.Replayed||response.ActivityId!=ActivityId||response.WindowId!=WindowId||response.RuleId.Length!=0||response.DrawSlot!=0||
            response.ActionCount!=1||response.Grant is null||response.DisplayReward is not null)
            throw new InvalidDataException($"Privilege investment receipt {key} changed its canonical request or response.");
        try {Change(account,world,request,fact.OpeningAtMs,now);} catch(CommandRejectedException ex){throw new InvalidDataException("Investment receipt has an ineligible input.",ex);}
        if(!Project(account,world,fact.OpeningAtMs,now).Equals(response.PrivilegeInvestment))
            throw new InvalidDataException($"Privilege investment receipt {key} changed its frozen entitlement projection.");
        var tier=account.PrivilegeInvestment!.Tiers.Single(row=>row.TierId==request.TargetType);
        var expected=request.ActionKind==ActivityActionKind.PrivilegeInvestmentActivate?Array.Empty<ResourceRewardSummary>():Catalog.Rewards(request.TargetType,request.ActionId,tier.Multiplier);
        if(!response.Grant.Rewards.SequenceEqual(expected))throw new InvalidDataException("Investment receipt reward rows changed.");
    }
    public void ValidateSourceReceipts(SaveData data)
    {
        ValidateState(data);
        foreach(var (key,record) in data.Operations.Where(row=>IsReceipt(row.Value)))
        {
            ValidateOperation(record,key,179);var fact=record.PrivilegeInvestmentTransaction!;var account=Before(fact);var world=WorldService.ReadSavedWorld(account);
            var response=ExecuteActivityActionResponse.Parser.ParseFrom(record.Response);var now=DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs);
            var grant=Apply(account,world,Request(response.OpId,response.ActionKind,response.ActionId,response.TargetType),fact.OpeningAtMs,now);
            var expected=new ExecuteActivityActionResponse {OpId=response.OpId,ActivityId=ActivityId,WindowId=WindowId,ActionKind=response.ActionKind,ActionId=response.ActionId,TargetType=response.TargetType,ActionCount=1,Grant=grant,PrivilegeInvestment=Project(account,world,fact.OpeningAtMs,now)};
            if(!expected.Equals(response))throw new InvalidDataException($"Investment receipt {key} cannot reconstruct its complete actual Grant.");
        }
    }
    public static void ValidateState(SaveData data)
    {
        foreach(var account in data.Accounts)ValidateAccountState(account.PrivilegeInvestment);
        var operations=data.Operations.Where(row=>IsReceipt(row.Value)).ToDictionary(row=>row.Key,row=>row.Value);
        if(operations.Count==0&&data.Accounts.All(row=>row.PrivilegeInvestment is null))return;
        var opening=VoucherChainMigration.RequireCurrent(data).AtMs;
        var audit=data.FormationReceiptAudit??throw new InvalidDataException("Investment history lacks signed order.");
        var states=new Dictionary<ulong,PrivilegeInvestmentAccountState?>();var seen=new HashSet<string>();var times=new Dictionary<ulong,long>();
        for(var index=0;index<audit.CurrentReceipts.Length;index++)
        {
            var entry=audit.CurrentReceipts[index];
            if(!operations.TryGetValue(entry.OperationKey,out var record))continue;
            ValidateOperation(record,entry.OperationKey,entry.Command);seen.Add(entry.OperationKey);
            var fact=record.PrivilegeInvestmentTransaction!;var account=Before(fact);
            if(index<VoucherChainMigration.RequireCurrent(data).BeforeAuditCount||account.AccountId!=entry.AccountId||fact.OpeningAtMs!=opening||record.CommittedAtMs<times.GetValueOrDefault(entry.AccountId)||
                !Same(account.PrivilegeInvestment,states.GetValueOrDefault(entry.AccountId))||
                entry.RecordSha256!=FormationReceiptPolicy.RecordHash(record)||
                fact.GuildNextSequence>(data.Guilds?.NextSequence??0)||fact.EconomyNextSequence>(data.GuildEconomy?.NextSequence??0)||
                fact.ResearchNextSequence>(data.GuildResearch?.NextSequence??0)||fact.DungeonNextSequence>(data.GuildDungeon?.NextSequence??0)||
                fact.ChapterNextSequence>(data.GuildDungeonChapterRewards?.NextSequence??0)||fact.TreasureNextSequence>(data.GuildDungeonTreasure?.NextSequence??0)||
                fact.BossNextSequence>(data.GuildBoss?.NextSequence??0)||fact.BossRewardNextSequence>(data.GuildBossRewards?.NextSequence??0)||
                fact.WarNextSequence>GuildWarIncome.Current(data)||
                record.GuildWarIncomePrefix is {} warPrefix&&fact.WarNextSequence!=warPrefix.WarNextSequence)
                throw new InvalidDataException("Investment protected history changed its owner, opening, time, preceding entitlement or income prefixes.");
            var response=ExecuteActivityActionResponse.Parser.ParseFrom(record.Response);
            Change(account,WorldService.ReadSavedWorld(account),Request(response.OpId,response.ActionKind,response.ActionId,response.TargetType),opening,DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs));
            states[entry.AccountId]=account.PrivilegeInvestment;times[entry.AccountId]=record.CommittedAtMs;
        }
        if(seen.Count!=operations.Count||data.Accounts.Any(account=>!Same(account.PrivilegeInvestment,states.GetValueOrDefault(account.AccountId))))
            throw new InvalidDataException("Investment account state does not match its complete signed receipt history.");
    }
    private static bool Same(PrivilegeInvestmentAccountState? a,PrivilegeInvestmentAccountState? b)=>
        JsonSerializer.Serialize(a)==JsonSerializer.Serialize(b);
    public static AccountRecord Before(PrivilegeInvestmentTransaction fact)
    {
        var account=JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)??throw new InvalidDataException("Investment before-account is absent.");
        ValidateAccountState(account.PrivilegeInvestment);return account;
    }
    private static void ValidateAccountState(PrivilegeInvestmentAccountState? state)
    {
        if(state is null)return;
        if(state.SourceSha256!=SourceSha256||state.OpeningAtMs<=0||state.Tiers is not {Count:>=1 and <=2}||
            !state.Tiers.Select(row=>row.TierId).SequenceEqual(state.Tiers.Select(row=>row.TierId).Distinct().Order()))
            throw new InvalidDataException("Investment account source, opening or tier set is invalid.");
        foreach(var tier in state.Tiers)
            if(tier.TierId is <1 or >2||tier.ActivatedAtMs<state.OpeningAtMs||
                tier.Multiplier!=Multiplier(state.OpeningAtMs,DateTimeOffset.FromUnixTimeMilliseconds(tier.ActivatedAtMs))||
                tier.ClaimedDays is null||tier.ClaimedDays.Any(day=>day is <1 or >7)||
                !tier.ClaimedDays.SequenceEqual(tier.ClaimedDays.Distinct().Order()))
                throw new InvalidDataException("Investment account has an invalid frozen tier, multiplier or claimed-day set.");
    }
    private static AccountRecord Clone(AccountRecord account)=>JsonSerializer.Deserialize<AccountRecord>(JsonSerializer.SerializeToUtf8Bytes(account))!;
    private static VoucherChainActivation Require(SaveData data,DateTimeOffset now)
    {
        var activation=VoucherChainMigration.RequireCurrent(data);
        var at=now.ToUnixTimeMilliseconds();
        if(at<activation.AtMs||data.Operations.Values.Any(row=>IsReceipt(row)&&row.CommittedAtMs>at))
            throw new InvalidDataException("Investment clock predates explicit enable anchor or protected history.");
        return activation;
    }
    private static uint MinimumVip(uint tier)=>tier==1?5u:8u;
    private static DateTime Date(long at)=>DateTimeOffset.FromUnixTimeMilliseconds(at).ToOffset(TimeSpan.FromHours(8)).Date;
    private static uint CurrentDay(long activated,DateTimeOffset now)=>checked((uint)Math.Min(7,(now.ToOffset(TimeSpan.FromHours(8)).Date-Date(activated)).Days+1));
    private static uint Multiplier(long opening,DateTimeOffset now)=>(now.ToOffset(TimeSpan.FromHours(8)).Date-Date(opening)).Days<7?2u:1u;
    private static CommandRejectedException Reject(ResultCode code,string text)=>new(code,text);
}
