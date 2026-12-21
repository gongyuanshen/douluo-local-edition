using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Growth.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record SoulCorePaidMaterials(string OperationKey, uint ChartId, uint FromStar, uint ToStar,
    Dictionary<uint,uint> Materials, bool Refunded);
public sealed record SoulCoreOffer(uint SourceId, uint CurrencyId, ulong Price, uint DefinitionId, ulong Quantity, bool Purchased);
public sealed record SoulCoreCombatContext(string Version,string SourceSha256,ulong Sequence,
    Dictionary<uint,uint> Charts,uint[] Achievements,uint BattleBaseId);
public sealed class SoulCoreProgress
{
    public required string Version {get;set;}
    public required string SourceSha256 {get;set;}
    public ulong Sequence {get;set;}
    public Dictionary<uint,uint> Charts {get;set;}=[];
    public List<SoulCorePaidMaterials> UpgradeInvestments {get;set;}=[];
    public uint FigureCount {get;set;}
    public List<uint> Achievements {get;set;}=[];
    public uint BattleBaseId {get;set;}=1001;
    public ulong TotalDraws {get;set;}
    public long NextFreeAtMs {get;set;}
    public required string Day {get;set;}
    public uint ManualRefreshUsed {get;set;}
    public uint PurchasedRefreshCount {get;set;}
    public uint ChallengeAttempts {get;set;}
    public uint TargetRefreshes {get;set;}
    public ulong ShopGeneration {get;set;}
    public long ShopSlotMs {get;set;}
    public List<SoulCoreOffer> Offers {get;set;}=[];
    public ulong ChallengeGeneration {get;set;}
    public uint ChallengeSourceId {get;set;}
    public uint ChallengeBand {get;set;}
    public uint FormationId {get;set;}
}

// This object only executes approved source rules. Its caller owns the atomic save and protected receipt.
public sealed class SoulCoreRules(SoulCoreCatalog catalog, AcquisitionRewards rewards)
{
    public const uint BuyRefreshAction=23;
    public static string Day(DateTimeOffset now)=>now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMdd",System.Globalization.CultureInfo.InvariantCulture);
    public static long Slot(DateTimeOffset now)
    {
        var local=now.ToOffset(TimeSpan.FromHours(8));
        var day=new DateTimeOffset(local.Year,local.Month,local.Day,0,0,0,TimeSpan.FromHours(8));
        return local.Hour switch{<9=>day.AddDays(-1).AddHours(21).ToUnixTimeMilliseconds(),<12=>day.AddHours(9).ToUnixTimeMilliseconds(),<18=>day.AddHours(12).ToUnixTimeMilliseconds(),<21=>day.AddHours(18).ToUnixTimeMilliseconds(),_=>day.AddHours(21).ToUnixTimeMilliseconds()};
    }
    public SoulCoreProgress Initialize(EnterWorldResponse world,DateTimeOffset now,Func<int,int> sample) =>
        Initialize(world,now,sample,null);

    internal SoulCoreProgress Initialize(EnterWorldResponse world,DateTimeOffset now,Func<int,int> sample,SoulCoreGroupDupCurrencyProof? carryover,bool legacy=false)
    {
        if(world.Shop.Baseline.Purchases.Any(x=>SoulCoreCatalog.IsScoreOffer(x.OfferId)&&(x.Purchased!=0||x.TotalPurchased!=0)))throw new InvalidDataException("SoulCore activation cannot synthesize provenance for previous nonzero score-store purchases.");
        var wallet=world.Wallet.Baseline.Currencies;
        if(carryover is null)
        {
            if(wallet.Any(x=>x.CurrencyId is 87 or 89))
                throw new InvalidDataException("SoulCore activation cannot infer the provenance of pre-existing87/89 wallets.");
            wallet.Add(new CurrencyBalance{CurrencyId=87});
        }
        else if(wallet.Any(x=>x.CurrencyId==89)||carryover.Balance==0||
            !wallet.Where(x=>x.CurrencyId==87).Select(x=>x.Balance).SequenceEqual([carryover.Balance]))
            throw new InvalidDataException("SoulCore activation wallet differs from its verified GroupDup87 carryover.");
        wallet.Add(new CurrencyBalance{CurrencyId=89});
        var result=new SoulCoreProgress{Version=legacy?SoulCoreCatalog.LegacyVersion:SoulCoreCatalog.Version,SourceSha256=legacy?SoulCoreCatalog.LegacySourceSha256:SoulCoreCatalog.SourceSha256,Day=Day(now),ShopSlotMs=Slot(now)};
        RefreshShop(result,sample);RefreshTarget(result,world.Profile.Baseline.Role.Level,sample);return result;
    }
    internal void UpgradeToCurrent(SoulCoreProgress state)
    {
        if(SoulCoreCatalog.IsCurrentSource(state.Version,state.SourceSha256))return;
        if(!SoulCoreCatalog.IsLegacySource(state.Version,state.SourceSha256))throw new InvalidDataException("SoulCore state carries an unknown source identity.");
        state.Version=SoulCoreCatalog.Version;
        state.SourceSha256=SoulCoreCatalog.SourceSha256;
        state.FigureCount=ExpectedFigureCount(state);
    }
    internal uint ExpectedFigureCount(SoulCoreProgress state)
    {
        if(SoulCoreCatalog.IsLegacySource(state.Version,state.SourceSha256))
            return checked((uint)state.Charts.Sum(x=>catalog.Charts[x.Key].Materials.Values.Sum(v=>(long)v)));
        var peakByChart=state.UpgradeInvestments.GroupBy(x=>x.ChartId).ToDictionary(g=>g.Key,g=>g.Max(x=>x.ToStar));
        long total=0;
        foreach(var (chartId,currentStar) in state.Charts)
        {
            var mats=catalog.Charts[chartId].Materials.Values.Sum(v=>(long)v);
            var peak=Math.Max(currentStar,peakByChart.GetValueOrDefault(chartId));
            total=checked(total+mats*(peak+1L));
        }
        return checked((uint)total);
    }
    public bool SettleDay(SoulCoreProgress state,EnterWorldResponse world,DateTimeOffset now)
    {
        var day=Day(now);
        if(string.CompareOrdinal(day,state.Day)<0)throw new InvalidDataException("SoulCore business day moved backwards.");
        if(day==state.Day)return false;
        state.Day=day;state.ManualRefreshUsed=0;state.PurchasedRefreshCount=0;state.ChallengeAttempts=0;state.TargetRefreshes=0;
        foreach(var purchase in world.Shop.Baseline.Purchases.Where(x=>SoulCoreCatalog.IsScoreOffer(x.OfferId)))purchase.Purchased=0;
        return true;
    }
    public bool Settle(SoulCoreProgress state,EnterWorldResponse world,DateTimeOffset now,Func<int,int> sample)
    {
        var changed=SettleDay(state,world,now);
        if(Slot(now)<state.ShopSlotMs)throw new InvalidDataException("SoulCore source slot moved backwards.");
        if(Slot(now)>state.ShopSlotMs){state.ShopSlotMs=Slot(now);RefreshShop(state,sample);changed=true;}
        return changed;
    }
    public void RefreshTarget(SoulCoreProgress state,uint level,Func<int,int> sample)
    {
        var candidates=catalog.Challenges.Keys.Order().Where(x=>x!=state.ChallengeSourceId).ToArray();
        var id=candidates[sample(candidates.Length)];var band=SoulCoreCatalog.Band(level);
        state.ChallengeSourceId=id;state.ChallengeBand=band;state.FormationId=catalog.Challenges[id].Prefix*100+band;state.ChallengeGeneration=checked(state.ChallengeGeneration+1);
    }
    private void RefreshShop(SoulCoreProgress state,Func<int,int> sample)
    {
        var remaining=catalog.ShopOffers.Values.OrderBy(x=>x.SourceId).ToList();state.Offers.Clear();
        for(var slot=0;slot<6;slot++)
        {
            var value=sample(remaining.Sum(x=>x.Weight));var index=0;
            while(value>=remaining[index].Weight)value-=remaining[index++].Weight;
            var selected=remaining[index];remaining.RemoveAt(index);
            state.Offers.Add(new(selected.SourceId,selected.CurrencyId,selected.Price,selected.DefinitionId,selected.Quantity,false));
        }
        state.ShopGeneration=checked(state.ShopGeneration+1);
    }
    public void Apply(AccountRecord account,EnterWorldResponse world,SoulCoreProgress state,ExecuteGrowthActionRequest request,
        ulong? expectedGeneration,string operationKey,DateTimeOffset now,Func<int,int> sample,bool preserveLegacyBlessingSource=false)
    {
        var action=(uint)request.Action;
        void Debit(uint id,ulong amount)
        {
            var balance=world.Wallet.Baseline.Currencies.Single(x=>x.CurrencyId==id);
            if(balance.Balance<amount)throw Reject(ResultCode.ShopCurrencyNotEnough,"SoulCore exact source currency is insufficient.");balance.Balance-=amount;
        }
        void Credit(uint id,ulong amount)
        {
            var balance=world.Wallet.Baseline.Currencies.Single(x=>x.CurrencyId==id);
            balance.Balance=checked(balance.Balance+amount);
        }
        void Spend(uint id,ulong amount)
        {
            var row=world.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==id);
            if(row is null||row.Quantity<amount)throw Reject(ResultCode.ItemNotEnough,"SoulCore exact material multiset is insufficient.");
            row.Quantity-=amount;if(row.Quantity==0)world.Inventory.Baseline.Items.Remove(row);
        }
        void GrantItem(uint id,ulong amount)
        {
            if(amount==0)return;
            var row=world.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==id);
            if(row is null){row=new ItemStack{ItemId=id};world.Inventory.Baseline.Items.Add(row);}
            row.Quantity=checked(row.Quantity+amount);
        }
        void Grant(params ResourceRewardSummary[] values){rewards.Validate(values);rewards.Grant(account,world,now,values);}
        switch(action)
        {
            case (uint)GrowthAction.GodspeedUpgrade:
                DivineBlessing.Upgrade(account, world, request, Debit, Spend, preserveLegacyBlessingSource); break;
            case 2:
            {
                var legacy=SoulCoreCatalog.IsLegacySource(state.Version,state.SourceSha256);
                var chart=catalog.Charts[request.ChartId];var chapter=catalog.Chapters[chart.Chapter];
                if(legacy&&chapter.Id>5)throw Reject(ResultCode.BadPayload,"Legacy SoulCore source does not include chapters above 5.");
                if(world.Profile.Baseline.Role.Level<chapter.MinimumLevel||chapter.Id>1&&state.Charts.Keys.Count(id=>catalog.Charts[id].Chapter==chapter.Id-1)<chapter.PreviousActive)
                    throw Reject(ResultCode.RequestConflict,"SoulCore chapter level or previous50 active-chart gate is unmet.");
                var active=state.Charts.TryGetValue(chart.Id,out var star);
                if(active&&star==SoulCoreCatalog.MaxChartStars)throw Reject(ResultCode.RequestConflict,$"SoulCore chart is already at its maximum of {SoulCoreCatalog.MaxChartStars} stars.");
                var mats=checked((uint)chart.Materials.Values.Sum(x=>(long)x));
                var previousPeak=active&&!legacy?state.UpgradeInvestments.Where(x=>x.ChartId==chart.Id).Select(x=>x.ToStar).DefaultIfEmpty(0u).Max():0u;
                foreach(var (id,count)in chart.Materials)Spend(id,count);
                state.Charts[chart.Id]=active?star+1:0;
                if(active)
                {
                    state.UpgradeInvestments.Add(new(operationKey,chart.Id,star,star+1,chart.Materials.ToDictionary(x=>x.Key,x=>x.Value),false));
                    if(!legacy&&star+1>previousPeak)state.FigureCount=checked(state.FigureCount+mats*(star+1-previousPeak));
                }
                else state.FigureCount=checked(state.FigureCount+mats);
                break;
            }
            case 3:
            {
                var unit=catalog.Definitions[request.DefinitionId].Decompose;
                if(unit==0)throw Reject(ResultCode.RequestConflict,"新增金/彩神核暂未开放分解收益，无法分解。");
                Spend(request.DefinitionId,request.Quantity);
                Grant(new ResourceRewardSummary{RewardType=87,Quantity=checked(unit*request.Quantity)});break;
            }
            case 4:
            {
                var rule=catalog.Bases[request.DefinitionId];
                if(rule.Chapter!=0&&state.Charts.Keys.Count(id=>catalog.Charts[id].Chapter==rule.Chapter)<rule.Required)
                    throw Reject(ResultCode.RequestConflict,"SoulCore battle base has not met its actual chapter activation gate.");
                state.BattleBaseId=rule.Id;break;
            }
            case 5:
            {
                var free=request.Quantity==1&&now.ToUnixTimeMilliseconds()>=state.NextFreeAtMs;
                if(!free)Debit(3,request.Quantity==5?888uL:200uL);
                for(var index=0;index<request.Quantity;index++)
                {
                    var guaranteed=checked(state.TotalDraws+1)%5==0;
                    var pool=catalog.AltarEntries.Where(x=>(x.Pool>=4)==guaranteed).ToArray();
                    var value=sample(pool.Sum(x=>x.Weight));var selected=0;
                    while(value>=pool[selected].Weight)value-=pool[selected++].Weight;
                    Grant(new ResourceRewardSummary{RewardType=4,DefinitionId=pool[selected].DefinitionId,Quantity=pool[selected].Quantity},new(){RewardType=52,Quantity=10000},new(){RewardType=89,Quantity=50});
                    state.TotalDraws=checked(state.TotalDraws+1);
                }
                if(free)state.NextFreeAtMs=checked(now.ToUnixTimeMilliseconds()+86400000);break;
            }
            case 6:
                if(state.ManualRefreshUsed>=checked(catalog.RefreshLimit(world.Profile.Baseline.VipLevel)+state.PurchasedRefreshCount))throw Reject(ResultCode.RequestConflict,"SoulCore manual refresh quota is exhausted.");
                state.ManualRefreshUsed++;RefreshShop(state,sample);break;
            case 7:
            {
                if(expectedGeneration!=state.ShopGeneration)throw Reject(ResultCode.RequestConflict,"SoulCore offer generation is missing or stale; read the current offers.");
                var index=state.Offers.FindIndex(x=>x.SourceId==request.DefinitionId);
                if(index<0||state.Offers[index].Purchased)throw Reject(ResultCode.RequestConflict,"SoulCore offer is absent or already purchased in this generation.");
                var offer=state.Offers[index];Debit(offer.CurrencyId,offer.Price);
                Grant(new ResourceRewardSummary{RewardType=4,DefinitionId=offer.DefinitionId,Quantity=offer.Quantity});state.Offers[index]=offer with{Purchased=true};break;
            }
            case 8:
                if(state.TargetRefreshes>0)Debit(3,100);state.TargetRefreshes=checked(state.TargetRefreshes+1);RefreshTarget(state,world.Profile.Baseline.Role.Level,sample);break;
            case 21:
            {
                if(!state.Charts.TryGetValue(request.ChartId,out var star)||star==0)throw Reject(ResultCode.RequestConflict,"Only a previously activated chart above0 can be reset.");
                var paid=state.UpgradeInvestments.Where(x=>x.ChartId==request.ChartId&&!x.Refunded).ToArray();
                if(paid.Length!=star||!paid.Select(x=>x.FromStar).SequenceEqual(Enumerable.Range(0,checked((int)star)).Select(x=>(uint)x)))throw new InvalidDataException("SoulCore reset has no complete actual unrefunded investment chain.");
                Debit(3,5);
                Grant(paid.SelectMany(x=>x.Materials).GroupBy(x=>x.Key).Select(x=>new ResourceRewardSummary{RewardType=4,DefinitionId=x.Key,Quantity=checked((ulong)x.Sum(v=>(long)v.Value))}).ToArray());
                for(var i=0;i<state.UpgradeInvestments.Count;i++)if(state.UpgradeInvestments[i].ChartId==request.ChartId&&!state.UpgradeInvestments[i].Refunded)state.UpgradeInvestments[i]=state.UpgradeInvestments[i] with{Refunded=true};
                state.Charts[request.ChartId]=0;break;
            }
            case 22:
                if(SoulCoreCatalog.IsLegacySource(state.Version,state.SourceSha256)&&request.DefinitionId>SoulCoreCatalog.LegacyAchievementCount)throw Reject(ResultCode.BadPayload,"Legacy SoulCore source supports achievements 1..42 only.");
                if(request.DefinitionId!=state.Achievements.Count+1||state.FigureCount<catalog.Achievements[request.DefinitionId].Required)throw Reject(ResultCode.RequestConflict,"SoulCore achievement must be the next unclaimed actual figure threshold.");
                state.Achievements.Add(request.DefinitionId);break;
            case BuyRefreshAction:
                if (request.GroupId != 0)
                {
                    DivineBlessing.Rebirth(account, world, request, Debit, Credit, GrantItem);
                    break;
                }
                if(state.ManualRefreshUsed<checked(catalog.RefreshLimit(world.Profile.Baseline.VipLevel)+state.PurchasedRefreshCount)||request.Quantity>65535-state.PurchasedRefreshCount)throw Reject(ResultCode.RequestConflict,"SoulCore extra refresh purchase requires exhausted quota and total at most65535.");
                Debit(87,checked(50uL*request.Quantity));state.PurchasedRefreshCount+=request.Quantity;break;
            default:throw new InvalidDataException("Validated SoulCore action changed.");
        }
        ResourceRecovery.AfterMutation(world);
    }
    public void ValidateRequest(ExecuteGrowthActionRequest request,ulong? generation)
    {
        var expected=new ExecuteGrowthActionRequest{OpId=request.OpId,Action=request.Action};
        switch((uint)request.Action)
        {
            case (uint)GrowthAction.GodspeedUpgrade:
                expected.GroupId=request.GroupId;expected.DefinitionId=request.DefinitionId;
                if(request.Quantity!=0)expected.Quantity=request.Quantity;
                DivineBlessing.ValidateRequest(request); break;
            case 2:case 21:
                expected.ChartId=request.ChartId;expected.ChapterId=request.ChapterId;
                if(!catalog.Charts.TryGetValue(request.ChartId,out var chart)||chart.Chapter!=request.ChapterId)throw Reject(ResultCode.BadPayload,"SoulCore exact chart and chapter identity differs.");break;
            case 3:
                expected.DefinitionId=request.DefinitionId;expected.Quantity=request.Quantity;
                if(request.Quantity==0||!catalog.Definitions.ContainsKey(request.DefinitionId))throw Reject(ResultCode.BadPayload,"SoulCore decomposition needs a known core and positive quantity.");break;
            case 4:expected.DefinitionId=request.DefinitionId;if(!catalog.Bases.ContainsKey(request.DefinitionId))throw Reject(ResultCode.BadPayload,"SoulCore battle base is unknown.");break;
            case 5:expected.Quantity=request.Quantity;if(request.Quantity is not(1 or 5))throw Reject(ResultCode.BadPayload,"SoulCore altar supports exact single or five draws.");break;
            case 6:case 8:break;
            case 7:expected.DefinitionId=request.DefinitionId;if(!catalog.ShopOffers.ContainsKey(request.DefinitionId)||generation is null)throw Reject(ResultCode.BadPayload,"SoulCore purchase requires a real source offer and explicit generation.");break;
            case 22:expected.DefinitionId=request.DefinitionId;if(!catalog.Achievements.ContainsKey(request.DefinitionId))throw Reject(ResultCode.BadPayload,"SoulCore achievement is outside the complete source rows.");break;
            case BuyRefreshAction:
                if (request.GroupId != 0)
                {
                    expected.GroupId = request.GroupId;
                    DivineBlessing.ValidateRebirthRequest(request);
                    break;
                }
                expected.Quantity=request.Quantity;if(request.Quantity==0||request.Quantity>65535)throw Reject(ResultCode.BadPayload,"SoulCore bought refresh count is outside1..65535.");break;
            default:throw Reject(ResultCode.UnsupportedCommand,"SoulCore action1/9 and unrelated growth actions are not execution routes.");
        }
        if(!expected.Equals(request)||request.OpId.Length!=16||generation is not null&&(uint)request.Action!=7)throw Reject(ResultCode.BadPayload,"SoulCore request has unregistered fields, generation or operation identity.");
    }
    public void Validate(SoulCoreProgress state)
    {
        if(!SoulCoreCatalog.IsAcceptedSource(state.Version,state.SourceSha256))throw new InvalidDataException("SoulCore persisted source, sequence, quota, achievements or generation is invalid.");
        var legacy=SoulCoreCatalog.IsLegacySource(state.Version,state.SourceSha256);
        var maxAchievements=legacy?SoulCoreCatalog.LegacyAchievementCount:SoulCoreCatalog.CurrentAchievementCount;
        if(state.Day.Length!=8||!state.Day.All(char.IsAsciiDigit)||state.ShopGeneration==0||state.ChallengeGeneration==0||state.ShopSlotMs<=0||state.NextFreeAtMs<0||state.PurchasedRefreshCount>65535||state.Offers.Count!=6||state.Offers.Select(x=>x.SourceId).Distinct().Count()!=6||state.Achievements.Count>maxAchievements||!state.Achievements.SequenceEqual(Enumerable.Range(1,state.Achievements.Count).Select(x=>(uint)x)))throw new InvalidDataException("SoulCore persisted source, sequence, quota, achievements or generation is invalid.");
        if(state.Charts.Any(x=>!catalog.Charts.ContainsKey(x.Key)||x.Value>SoulCoreCatalog.MaxChartStars||(legacy&&catalog.Charts[x.Key].Chapter>5))||state.FigureCount!=ExpectedFigureCount(state)||state.Achievements.Any(x=>state.FigureCount<catalog.Achievements[x].Required)||!catalog.Bases.TryGetValue(state.BattleBaseId,out var basis)||basis.Chapter!=0&&state.Charts.Keys.Count(id=>catalog.Charts[id].Chapter==basis.Chapter)<basis.Required)throw new InvalidDataException("SoulCore source charts, figure points or base eligibility differs.");
        foreach(var offer in state.Offers){var exact=catalog.ShopOffers[offer.SourceId];if(offer.CurrencyId!=exact.CurrencyId||offer.Price!=exact.Price||offer.DefinitionId!=exact.DefinitionId||offer.Quantity!=exact.Quantity)throw new InvalidDataException("SoulCore frozen offer differs from its full source row.");}
        if(!catalog.Challenges.TryGetValue(state.ChallengeSourceId,out var target)||state.ChallengeBand is<8 or>20||state.FormationId!=target.Prefix*100+state.ChallengeBand)throw new InvalidDataException("SoulCore target generation source formation differs.");
        foreach(var paid in state.UpgradeInvestments)if(!state.Charts.ContainsKey(paid.ChartId)||paid.ToStar!=paid.FromStar+1||paid.FromStar>=SoulCoreCatalog.MaxChartStars||!Same(paid.Materials,catalog.Charts[paid.ChartId].Materials))throw new InvalidDataException("SoulCore upgrade investment differs from real source materials.");
        // Preserve investment order without rescanning up to 6,690 paid rows for every chart.
        var active=state.UpgradeInvestments.Where(x=>!x.Refunded).ToLookup(x=>x.ChartId,x=>x.FromStar);
        foreach(var chart in state.Charts)
            if(!active[chart.Key].SequenceEqual(Enumerable.Range(0,checked((int)chart.Value)).Select(x=>(uint)x)))
                throw new InvalidDataException("SoulCore active stars have no complete actual investment sequence.");
    }
    public IReadOnlyDictionary<string,decimal> Attributes(SoulCoreProgress state)=>state.Charts.SelectMany(x=>catalog.Charts[x.Key].Properties[x.Value]).Concat(state.Achievements.SelectMany(x=>catalog.Achievements[x].Properties)).GroupBy(x=>x.Key).ToDictionary(x=>x.Key,x=>x.Sum(v=>v.Value));
    private static bool Same(IReadOnlyDictionary<uint,uint> a,IReadOnlyDictionary<uint,uint> b)=>a.Count==b.Count&&a.All(x=>b.TryGetValue(x.Key,out var value)&&x.Value==value);
    private static CommandRejectedException Reject(ResultCode code,string text)=>new(code,text);
}
