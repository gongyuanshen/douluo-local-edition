using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Equipment.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record EquipmentPaidReceipt(string Format,string PolicySha256,ulong AccountId,ushort Command,
    string RuleVersion,string SourceSha256,byte[] Request,byte[] Response,byte[] WorldBefore,byte[] WorldAfter,
    byte[] InvestmentBefore,byte[] InvestmentAfter,byte[] CursorsBefore,byte[] CursorsAfter);

public sealed partial class EquipmentService
{
    public const string PaidHistoryFormat="equipment-actual-paid-history-v3";
    public const string PaidHistoryPolicySha256="0D7AE51473079E8F40BC2D37C38630B54483310245060C9F981E654B2E37385D";
    internal static bool IsPaidHistoryCommand(ushort command)=>command is 37 or 39 or 119 or 120;
    private sealed record PaidCapture(byte[] World,byte[] Investments,byte[] Cursors);
    internal sealed class PaidState(ulong id,bool origin)
    {public ulong Id=id;public bool Origin=origin;public int Produced;public int Consumed;public int Current;}
    private static PaidCapture CapturePaid(AccountRecord account,EnterWorldResponse world)=>new(world.ToByteArray(),JsonSerializer.SerializeToUtf8Bytes(account.EquipmentInvestments??[]),JsonSerializer.SerializeToUtf8Bytes(account.EquipmentPaidCursors??[]));
    private static void MarkPaid(AccountRecord account,ulong id)
    {account.EquipmentPaidCursors??=[];account.EquipmentPaidCursors[id]=checked(account.EquipmentPaidCursors.GetValueOrDefault(id)+1);}
    private static void SavePaid(SaveData data,AccountRecord account,string key,string hash,IMessage request,IMessage response,PaidCapture before,
        string version,string source,long committedAtMs)=>data.Operations.Add(key,new OperationRecord{
            RequestSha256=hash,CommittedAtMs=committedAtMs,EquipmentRuleVersion=version,EquipmentSourceSha256=source,ReceiptFormat=PaidHistoryFormat,
            Response=JsonSerializer.SerializeToUtf8Bytes(new EquipmentPaidReceipt(PaidHistoryFormat,PaidHistoryPolicySha256,account.AccountId,
                ushort.Parse(key.Split('/')[1],System.Globalization.CultureInfo.InvariantCulture),version,source,request.ToByteArray(),response.ToByteArray(),before.World,worldBytes(account),before.Investments,
                JsonSerializer.SerializeToUtf8Bytes(account.EquipmentInvestments??[]),before.Cursors,JsonSerializer.SerializeToUtf8Bytes(account.EquipmentPaidCursors??[])))});
    private static byte[] worldBytes(AccountRecord account)=>account.World??throw new InvalidDataException("Equipment receipt has no committed world.");
    private static byte[] PaidResponse(OperationRecord operation)=>operation.ReceiptFormat==PaidHistoryFormat?ReadPaid(operation).Response:operation.Response;
    private static EquipmentPaidReceipt ReadPaid(OperationRecord operation)=>JsonSerializer.Deserialize<EquipmentPaidReceipt>(operation.Response)??throw new InvalidDataException("Equipment actual payment receipt is null.");
    private static Dictionary<ulong,EquipmentInvestment> PaidInvestments(byte[] bytes)=>JsonSerializer.Deserialize<Dictionary<ulong,EquipmentInvestment>>(bytes)??throw new InvalidDataException("Equipment actual payment investment snapshot is null.");
    private static Dictionary<ulong,ulong> PaidCursors(byte[] bytes)=>JsonSerializer.Deserialize<Dictionary<ulong,ulong>>(bytes)??throw new InvalidDataException("Equipment actual payment cursor snapshot is null.");

    public static void ValidatePaidHistory(SaveData data)
    {
        var operationsByOwner=data.Operations.Where(row=>row.Value.ReceiptFormat==PaidHistoryFormat)
            .Select(row=>(Row:row,OwnerEnd:row.Key.IndexOf('/'))).Where(row=>row.OwnerEnd>=0)
            .ToLookup(row=>row.Row.Key[..row.OwnerEnd],row=>row.Row,StringComparer.Ordinal);
        foreach(var account in data.Accounts.Where(row=>row.World is not null))
            ValidatePaidHistory(data,account,EnterWorldResponse.Parser.ParseFrom(account.World),EquipmentCatalog.HistorySource.Value,
                operationsByOwner[account.AccountId.ToString()],null);
    }
    internal static void ValidatePaidHistory(SaveData data,AccountRecord account,EnterWorldResponse world,EquipmentCatalog catalog,SoulCoreBattleRoleInputs.HistorySelection? historyKeys=null)
    {
        var prefix=account.AccountId+"/";
        ValidatePaidHistory(data,account,world,catalog,historyKeys is null
            ?data.Operations.Where(row=>row.Key.StartsWith(prefix,StringComparison.Ordinal)&&row.Value.ReceiptFormat==PaidHistoryFormat)
            :PaidOperationsForSelection(data,prefix,historyKeys),historyKeys);
        if (historyKeys is null) BattleInputAudit.Log.EquipmentSelection(data.Operations.Count, false);
    }
    internal static void ValidatePaidHistoryWithCommittedKeys(SaveData data,AccountRecord account,EnterWorldResponse world,EquipmentCatalog catalog,IReadOnlyList<string> committedKeys,
        BattlePaidHistory? battleHistory = null)
    {
        var prefix=account.AccountId+"/";
        ValidatePaidHistory(data,account,world,catalog,committedKeys.Select(key=>RequireSelectedPaidOperation(data,prefix,key)),null,battleHistory);
        BattleInputAudit.Log.EquipmentSelection(committedKeys.Count, true);
    }
    private static KeyValuePair<string,OperationRecord>[] PaidOperationsForSelection(SaveData data,string prefix,SoulCoreBattleRoleInputs.HistorySelection history)
    {
        var keys=history.OrderedEquipmentKeys;
        var operations=new KeyValuePair<string,OperationRecord>[keys.Length];
        for(var index=0;index<keys.Length;index++)operations[index]=RequireSelectedPaidOperation(data,prefix,keys[index]);
        return operations;
    }
    private static KeyValuePair<string,OperationRecord> RequireSelectedPaidOperation(SaveData data,string prefix,string key)
    {
        if(!key.StartsWith(prefix,StringComparison.Ordinal)||!data.Operations.TryGetValue(key,out var operation)||operation.ReceiptFormat!=PaidHistoryFormat)
            throw new InvalidDataException("Equipment selection no longer refers to its authenticated original owner and operation keys.");
        return new(key,operation);
    }
    private static void ValidatePaidHistory(SaveData data,AccountRecord account,EnterWorldResponse world,EquipmentCatalog catalog,
        IEnumerable<KeyValuePair<string,OperationRecord>> matchingOperations,SoulCoreBattleRoleInputs.HistorySelection? historyKeys,
        BattlePaidHistory? battleHistory = null)
    {
        ValidateInvestmentShape(account,world);ValidateInvestments(account,world,catalog);
        var operations=matchingOperations.ToArray();
        var ledger=historyKeys?.EquipmentHistoryScope is { } scope
            ?scope.Read(data,catalog,account.AccountId,operations):battleHistory is not null && operations.Length != 0 ? battleHistory.Read(data,catalog,account.AccountId,operations)
            :ReadPaidLedger(data,operations,catalog);
        // Each frozen world closes against its own copy. Current counts must never enter the reusable paid prefix.
        var states=ledger.States.ToDictionary(row=>row.Key,row=>new PaidState(row.Value.Id,row.Value.Origin){Produced=row.Value.Produced,Consumed=row.Value.Consumed},StringComparer.Ordinal);
        var origins=new Dictionary<ulong,string>(ledger.Origins);
        foreach(var item in AllEquipment(world))
            states[PaidStateKey(states,origins,item,account.EquipmentInvestments?.GetValueOrDefault(item.EquipmentInstanceId),account.EquipmentPaidCursors?.GetValueOrDefault(item.EquipmentInstanceId)??0)].Current++;
        var actualCursors=account.EquipmentPaidCursors??[];
        if(!actualCursors.OrderBy(row=>row.Key).SequenceEqual(ledger.Cursors.OrderBy(row=>row.Key)))throw new InvalidDataException("Equipment current and consumed audit cursors differ from their actual committed lifecycle receipts.");
        var invalid=states.Values.FirstOrDefault(row=>row.Produced>1 || row.Consumed+row.Current!=1 || row.Produced==0&&!row.Origin);
        if(invalid is not null)
            throw new InvalidDataException($"Equipment actual payment history for account{account.AccountId}/instance{invalid.Id} is inconsistent: produced={invalid.Produced}, consumed={invalid.Consumed}, current={invalid.Current}, legacyOrigin={invalid.Origin}.");
    }
    internal sealed record PaidLedger(Dictionary<string,PaidState> States,Dictionary<ulong,ulong> Cursors,Dictionary<ulong,string> Origins);
    private static PaidLedger ReadPaidLedger(SaveData data,KeyValuePair<string,OperationRecord>[] operations,EquipmentCatalog catalog)
    {
        var states=new Dictionary<string,PaidState>(StringComparer.Ordinal);var finalCursors=new Dictionary<ulong,ulong>();var origins=new Dictionary<ulong,string>();
        AccountRecord? owner=null;
        foreach(var (key,operation) in operations)
        {
            var (before,after,beforeAccount,afterAccount,targets)=ReplayPaidOperation(data,key,operation,catalog,ref owner);
            var prior=beforeAccount.EquipmentInvestments!;var next=afterAccount.EquipmentInvestments!;
            var priorCursors=beforeAccount.EquipmentPaidCursors!;var nextCursors=afterAccount.EquipmentPaidCursors!;
            var oldItems=AllEquipment(before).ToDictionary(row=>row.EquipmentInstanceId);
            var newItems=AllEquipment(after).ToDictionary(row=>row.EquipmentInstanceId);
            foreach(var item in oldItems.Values)ObservePaidOrigin(origins,item,prior.GetValueOrDefault(item.EquipmentInstanceId),priorCursors.GetValueOrDefault(item.EquipmentInstanceId));
            foreach(var item in newItems.Values)ObservePaidOrigin(origins,item,next.GetValueOrDefault(item.EquipmentInstanceId),nextCursors.GetValueOrDefault(item.EquipmentInstanceId));
            foreach(var id in targets)
            {
                states[PaidStateKey(states,origins,oldItems[id],prior.GetValueOrDefault(id),priorCursors.GetValueOrDefault(id))].Consumed++;
                if(newItems.TryGetValue(id,out var current))states[PaidStateKey(states,origins,current,next.GetValueOrDefault(id),nextCursors[id])].Produced++;
                finalCursors[id]=Math.Max(finalCursors.GetValueOrDefault(id),nextCursors[id]);
            }
        }
        return new(states,finalCursors,origins);
    }
    private static string PaidStateKey(EquipmentInstance item,EquipmentInvestment? investment,ulong cursor)
    {
        // Owner changes and display attributes are recomposed by existing consumers, not paid investment.
        var copy=item.Clone();copy.OwnerHeroInstanceId=0;copy.Attributes=null;
        return Convert.ToHexString(SHA256.HashData(copy.ToByteArray().Concat(InvestmentKey(investment)).Concat(BitConverter.GetBytes(cursor)).ToArray()));
    }
    private static bool PaidOrigin(EquipmentInstance item,EquipmentInvestment? investment,ulong cursor)=>cursor==0 && (investment?.LateSteps.Count??0)==0 &&
        EquipmentLateState.Read(item)==new EquipmentLateState(item.EquipmentDefinitionId,0,0,0,0,0,0,0,0);
    private static void ObservePaidOrigin(Dictionary<ulong,string> origins,EquipmentInstance item,EquipmentInvestment? investment,ulong cursor)
    {
        if(!PaidOrigin(item,investment,cursor))return;
        var key=PaidStateKey(item,investment,cursor);
        if(origins.TryGetValue(item.EquipmentInstanceId,out var previous)&&previous!=key)
            throw new InvalidDataException($"Equipment instance{item.EquipmentInstanceId} claims conflicting legacy origins despite its complete actual payment before-state snapshots.");
        origins[item.EquipmentInstanceId]=key;
    }
    private static string PaidStateKey(Dictionary<string,PaidState> states,Dictionary<ulong,string> origins,EquipmentInstance item,EquipmentInvestment? investment,ulong cursor)
    {
        var key=PaidStateKey(item,investment,cursor);ObservePaidOrigin(origins,item,investment,cursor);
        states.TryAdd(key,new(item.EquipmentInstanceId,PaidOrigin(item,investment,cursor)));return key;
    }
    private static byte[] InvestmentKey(EquipmentInvestment? investment)=>JsonSerializer.SerializeToUtf8Bytes(investment is null?null:new{
        investment.SoulCoins,Materials=investment.RefineMaterials.OrderBy(row=>row.Key).ToArray(),investment.LateRuleVersion,investment.LateSourceSha256,
        Steps=investment.LateSteps.Select(row=>new{row.Before,row.After,row.Type,row.Option,row.Draw,row.StrengthenLevel,row.RefineLevel,row.Rebirth,
            Currencies=row.Currencies.OrderBy(cost=>cost.Key).ToArray(),Items=row.Items.OrderBy(cost=>cost.Key).ToArray()}).ToArray()});

    internal static void ValidatePaidOperation(SaveData data,string key,OperationRecord operation,EquipmentCatalog catalog)
    {
        AccountRecord? owner=null;
        _=ReplayPaidOperation(data,key,operation,catalog,ref owner);
    }

    private static (EnterWorldResponse Before,EnterWorldResponse After,AccountRecord Prior,AccountRecord Next,ulong[] Targets)
        ReplayPaidOperation(SaveData data,string key,OperationRecord operation,EquipmentCatalog catalog,ref AccountRecord? owner)
    {
        var parts=key.Split('/');var receipt=ReadPaid(operation);
        if(parts.Length!=3 || !ulong.TryParse(parts[0],out var accountId) || !ushort.TryParse(parts[1],out var command) || !IsPaidHistoryCommand(command) ||
            receipt.Format!=PaidHistoryFormat || receipt.PolicySha256!=PaidHistoryPolicySha256 || receipt.AccountId!=accountId || receipt.Command!=command ||
            receipt.RuleVersion!=operation.EquipmentRuleVersion || receipt.SourceSha256!=operation.EquipmentSourceSha256 ||
            operation.ReceiptFormat!=PaidHistoryFormat || receipt.Request is not{Length:>0} || receipt.Response is not{Length:>0} ||
            receipt.WorldBefore is not{Length:>0} || receipt.WorldAfter is not{Length:>0} || receipt.InvestmentBefore is null || receipt.InvestmentAfter is null || receipt.CursorsBefore is null || receipt.CursorsAfter is null ||
            Convert.ToHexString(SHA256.HashData(receipt.Request))!=operation.RequestSha256)
            throw new InvalidDataException("Equipment actual payment receipt lost exact account/command/source/request identity.");
        var before=EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore);var after=EnterWorldResponse.Parser.ParseFrom(receipt.WorldAfter);
        if(before.Profile.Baseline.Role.PlayerId!=accountId || after.Profile.Baseline.Role.PlayerId!=accountId)
            throw new InvalidDataException("Equipment payment snapshots belong to another account.");
        // The actor can be a historical snapshot; use the actual source owner once for its entire prefix.
        owner??=data.Accounts.Single(row=>row.AccountId==accountId);
        if(owner.AccountId!=accountId)throw new InvalidDataException("Equipment paid history mixed authenticated owners.");
        var prior=PaidAccount(owner,receipt.InvestmentBefore,receipt.CursorsBefore);
        var next=PaidAccount(owner,receipt.InvestmentAfter,receipt.CursorsAfter);
        ValidateInvestmentShape(prior,before);ValidateInvestments(prior,before,catalog);ValidateInvestmentShape(next,after);ValidateInvestments(next,after,catalog);
        var expected=before.Clone();var expectedAccount=PaymentAccount(owner,new(prior.EquipmentInvestments!),new(prior.EquipmentPaidCursors!));
        var (operationId,targets)=command is 39 or 120
            ?ValidatePaidGrowth(receipt,expectedAccount,expected,after,next.EquipmentInvestments!,catalog)
            :ValidatePaidRecovery(data,operation,receipt,expectedAccount,expected,after,catalog);
        if(operationId.Length!=16 || parts[2]!=Convert.ToHexString(operationId.Span))throw new InvalidDataException("Equipment payment request operation differs from its real ledger key.");
        if(!expected.Wallet.Equals(after.Wallet)||!expected.Inventory.Equals(after.Inventory)||!AllEquipment(expected).SequenceEqual(AllEquipment(after)) ||
            !InvestmentMapsEqual(expectedAccount.EquipmentInvestments!,next.EquipmentInvestments!) || !expectedAccount.EquipmentPaidCursors!.OrderBy(row=>row.Key).SequenceEqual(next.EquipmentPaidCursors!.OrderBy(row=>row.Key)))
            throw new InvalidDataException("Equipment payment receipt does not close its exact full before/after costs, instances and investments.");
        return (before,after,prior,next,targets);
    }
    private static bool InvestmentMapsEqual(Dictionary<ulong,EquipmentInvestment> left,Dictionary<ulong,EquipmentInvestment> right)=>
        left.Keys.ToHashSet().SetEquals(right.Keys)&&left.All(row=>InvestmentKey(row.Value).AsSpan().SequenceEqual(InvestmentKey(right[row.Key])));
    private static AccountRecord PaidAccount(AccountRecord owner,byte[] investments,byte[] cursors)
    {
        var map=PaidInvestments(investments);var ordinals=PaidCursors(cursors);
        if(ordinals.Any(row=>row.Key==0||row.Value==0))throw new InvalidDataException("Equipment paid cursors require real nonzero instance and commit ordinals.");
        return PaymentAccount(owner,map,ordinals);
    }
    private static AccountRecord PaymentAccount(AccountRecord owner,Dictionary<ulong,EquipmentInvestment> investments,Dictionary<ulong,ulong> cursors)=>
        new(){AccountId=owner.AccountId,Username=owner.Username,PasswordSalt=owner.PasswordSalt,PasswordHash=owner.PasswordHash,
            ResumeCredential=owner.ResumeCredential,RegistrationId=owner.RegistrationId,RegistrationRequestHash=owner.RegistrationRequestHash,
            EquipmentInvestments=investments,EquipmentPaidCursors=cursors};

    private static (ByteString OperationId,ulong[] Targets) ValidatePaidGrowth(EquipmentPaidReceipt receipt,AccountRecord account,
        EnterWorldResponse expected,EnterWorldResponse after,Dictionary<ulong,EquipmentInvestment> investmentsAfter,EquipmentCatalog catalog)
    {
        var response=AdvanceEquipmentGrowthResponse.Parser.ParseFrom(receipt.Response);var playerLevel=expected.Profile.Baseline.Role.Level;
        AdvanceEquipmentGrowthRequest? request=null;RefineEquipmentBatchRequest? refine=null;ulong id;ByteString operationId;
        if(receipt.Command==39){request=AdvanceEquipmentGrowthRequest.Parser.ParseFrom(receipt.Request);id=request.EquipmentInstanceId;operationId=request.ActionId;}
        else{refine=RefineEquipmentBatchRequest.Parser.ParseFrom(receipt.Request);id=refine.EquipmentInstanceId;operationId=refine.OperationId;}
        var item=RequireEquipment(AllEquipment(expected),id);var original=item.Clone();
        // Growth edits only this investment. Removal/rebirth edits its own map or appends to a new trail.
        if(account.EquipmentInvestments!.TryGetValue(id,out var prior))account.EquipmentInvestments[id]=new(){
            SoulCoins=prior.SoulCoins,RefineMaterials=new(prior.RefineMaterials),LateSteps=[..prior.LateSteps],
            LateRuleVersion=prior.LateRuleVersion,LateSourceSha256=prior.LateSourceSha256};
        var investment=BeginInvestment(account,item);uint applied=0,critical=0,gain;
        var costCoins=new Dictionary<uint,ulong>();var costItems=new Dictionary<uint,ulong>();
        void Add(Dictionary<uint,ulong> target,uint identity,ulong quantity){target[identity]=checked(target.GetValueOrDefault(identity)+quantity);}
        if(request?.GrowthType is EquipmentGrowthType.Star or EquipmentGrowthType.Quench or EquipmentGrowthType.Advance or EquipmentGrowthType.GodQuench)
        {
            if(receipt.RuleVersion!=EquipmentCatalog.LateVersion || receipt.SourceSha256!=EquipmentCatalog.LateManifestSha256 ||
                request.GrowthType==EquipmentGrowthType.Star&&request.DesiredTotal is not(1 or 10) || request.GrowthType==EquipmentGrowthType.Quench&&request.DesiredTotal is not(1 or 5) ||
                request.GrowthType is EquipmentGrowthType.Advance or EquipmentGrowthType.GodQuench&&request.DesiredTotal!=1 ||
                request.GrowthType==EquipmentGrowthType.Quench&&playerLevel<60 || request.GrowthType==EquipmentGrowthType.GodQuench&&playerLevel<120)
                throw new InvalidDataException("Equipment payment request violates its exact late source gate or batch contract.");
            var steps=investmentsAfter[id].LateSteps.Skip(investment.LateSteps.Count).ToArray();
            if(steps.Length==0 || steps.Length>request.DesiredTotal)throw new InvalidDataException("Equipment paid steps do not match actual requested attempts.");
            foreach(var step in steps)
            {
                var state=EquipmentLateState.Read(item);var plan=EquipmentLateRules.Plan(catalog,state,request.GrowthType,request.Option,step.Draw);
                var paid=new EquipmentLateStep(state,plan.After,request.GrowthType,request.Option,step.Draw,item.Level,item.RefineLevel,false,plan.Currencies,plan.Items);
                if(!JsonSerializer.SerializeToUtf8Bytes(paid).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(step)))throw new InvalidDataException("Equipment paid step differs from request, exact source recipe or actual RNG.");
                foreach(var cost in plan.Currencies)Add(costCoins,cost.Key,cost.Value);foreach(var cost in plan.Items)Add(costItems,cost.Key,cost.Value);
                PayHistory(expected,plan.Currencies,plan.Items);plan.After.Apply(item,catalog);investment.LateSteps.Add(paid);applied++;if(plan.Critical)critical++;
                if(applied<steps.Length&&(item.StarLevel>original.StarLevel||item.QuenchLevel>original.QuenchLevel||item.JewelLevel>original.JewelLevel))throw new InvalidDataException("Equipment paid batch continued beyond its first approved source gain.");
            }
            if(applied<request.DesiredTotal && !(item.StarLevel>original.StarLevel||item.QuenchLevel>original.QuenchLevel||item.JewelLevel>original.JewelLevel))
            {
                var next=EquipmentLateRules.Plan(catalog,EquipmentLateState.Read(item),request.GrowthType,request.Option,0);
                if(CanPayHistory(expected,next.Currencies,next.Items))throw new InvalidDataException("Equipment paid batch stopped before its approved resource or gain boundary.");
            }
            investment.LateRuleVersion=EquipmentCatalog.LateVersion;investment.LateSourceSha256=EquipmentCatalog.LateManifestSha256;
            gain=request.GrowthType switch{EquipmentGrowthType.Star=>item.StarLevel-original.StarLevel,EquipmentGrowthType.Quench=>item.JewelLevel-original.JewelLevel,
                EquipmentGrowthType.Advance when request.Option==7=>item.AdvanceLevel-original.AdvanceLevel,EquipmentGrowthType.Advance=>item.DuanjinLevel-original.DuanjinLevel,_=>item.GodQuenchLevel-original.GodQuenchLevel};
            if(response.PreviousEquipmentDefinitionId!=original.EquipmentDefinitionId || response.QualityUpgraded!=(catalog.Definition(item.EquipmentDefinitionId).Quality!=original.Quality) || response.StageComplete!=(item.EquipmentDefinitionId!=original.EquipmentDefinitionId))throw new InvalidDataException("Equipment evolution payment response changed the actual linked definition.");
        }
        else if(request is not null)
        {
            if(response.PreviousEquipmentDefinitionId!=0||response.QualityUpgraded||response.StageComplete)throw new InvalidDataException("Basic strengthening response invents a late definition evolution.");
            if(request.GrowthType!=EquipmentGrowthType.Strengthen || request.Option!=0 || request.DesiredTotal==0 || receipt.RuleVersion!=EquipmentCatalog.Version || receipt.SourceSha256!=EquipmentCatalog.CatalogSha256)throw new InvalidDataException("Equipment basic paid request has incompatible source selectors.");
            var maximum=Math.Min(playerLevel*2,catalog.MaximumStrengthenLevel);
            while(applied<request.DesiredTotal&&item.Level<maximum)
            {
                var cost=catalog.StrengthenCost(item.Level+1,item.Quality);var coins=expected.Wallet.Baseline.Currencies.Single(row=>row.CurrencyId==2);if(coins.Balance<cost)break;
                coins.Balance-=cost;investment.SoulCoins=checked(investment.SoulCoins+cost);item.RecycleSoulCoins=investment.SoulCoins;item.Level++;applied++;
            }
            gain=applied;
        }
        else
        {
            if(response.PreviousEquipmentDefinitionId!=0||response.QualityUpgraded||response.StageComplete)throw new InvalidDataException("Basic refinement response invents a late definition evolution.");
            var counts=refine!.MaterialCounts;var total=counts.Aggregate(0uL,(sum,value)=>checked(sum+value));
            if(counts.Count is not(4 or 5)||total is 0 or >uint.MaxValue||playerLevel<30||item.RefineLevel>=80 ||
                receipt.RuleVersion!=(counts.Count==5?EquipmentRefinementSource.Version:EquipmentCatalog.Version) || receipt.SourceSha256!=(counts.Count==5?EquipmentRefinementSource.ManifestSha256:EquipmentCatalog.CatalogSha256))throw new InvalidDataException("Equipment refinement payment violates its fixed source slots or source gate.");
            for(var index=0;index<counts.Count;index++)if(counts[index]>0)
            {var material=catalog.RefineMaterials[index];Add(costItems,material.ItemId,counts[index]);investment.RefineMaterials[material.ItemId]=checked(investment.RefineMaterials.GetValueOrDefault(material.ItemId)+counts[index]);item.RefineExperience=checked(item.RefineExperience+material.Experience*counts[index]);}
            PayHistory(expected,costCoins,costItems);
            while(item.RefineLevel<80&&item.RefineExperience>=catalog.RefineRequiredExperience(item.RefineLevel+1,item.Quality)){item.RefineExperience-=catalog.RefineRequiredExperience(item.RefineLevel+1,item.Quality);item.RefineLevel++;}
            applied=(uint)total;gain=item.RefineLevel-original.RefineLevel;
        }
        MarkPaid(account,id);catalog.Apply(item);
        if(applied==0 || response.ActionId!=operationId || response.Replayed || response.ProcessedTotal!=applied||response.AppliedTotal!=applied||response.CumulativeCriticalHits!=critical||response.CumulativeLevelGain!=gain||!response.Equipment.Equals(item)||
            !response.CurrencyBalances.SequenceEqual(after.Wallet.Baseline.Currencies) || !response.ItemStacks.Select(row=>row.ItemId).ToHashSet().SetEquals(catalog.GrowthMaterialIds) || response.ItemStacks.Count!=catalog.GrowthMaterialIds.Count ||
            response.ItemStacks.Any(row=>row.Quantity!=(after.Inventory.Baseline.Items.SingleOrDefault(value=>value.ItemId==row.ItemId)?.Quantity??0)))throw new InvalidDataException("Equipment paid growth response differs from actual steps, materials or final source state.");
        return (operationId,[id]);
    }
    private static bool CanPayHistory(EnterWorldResponse world,Dictionary<uint,ulong> currencies,Dictionary<uint,ulong> items)=>
        currencies.All(row=>world.Wallet.Baseline.Currencies.SingleOrDefault(value=>value.CurrencyId==row.Key)?.Balance>=row.Value)&&items.All(row=>(world.Inventory.Baseline.Items.SingleOrDefault(value=>value.ItemId==row.Key)?.Quantity??0)>=row.Value);
    private static void PayHistory(EnterWorldResponse world,Dictionary<uint,ulong> currencies,Dictionary<uint,ulong> items)
    {
        if(!CanPayHistory(world,currencies,items))throw new InvalidDataException("Equipment payment receipt spends resources absent from its actual before state.");
        foreach(var row in currencies)world.Wallet.Baseline.Currencies.Single(value=>value.CurrencyId==row.Key).Balance-=row.Value;
        foreach(var row in items){var stack=world.Inventory.Baseline.Items.Single(value=>value.ItemId==row.Key);stack.Quantity-=row.Value;if(stack.Quantity==0)world.Inventory.Baseline.Items.Remove(stack);}
    }
    private static RecoveryPreview PaidPreview(SaveData data,EquipmentPaidReceipt receipt,ConfirmEquipmentRecoveryRequest request)
    {
        if(request.PreviewToken.Length<=32)throw new InvalidDataException("Equipment paid recovery preview is incomplete.");var payload=request.PreviewToken.Span[..^32];
        if(!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(data.TicketSigningKey,payload),request.PreviewToken.Span[^32..]))throw new InvalidDataException("Equipment paid recovery preview signature changed.");
        var preview=JsonSerializer.Deserialize<RecoveryPreview>(payload)??throw new InvalidDataException("Equipment recovery preview is null.");
        if(preview.AccountId!=receipt.AccountId || preview.RuleVersion!=receipt.RuleVersion || preview.SourceSha256!=receipt.SourceSha256)throw new InvalidDataException("Equipment paid recovery preview belongs to another account or source.");return preview;
    }
    private static (ByteString OperationId,ulong[] Targets) ValidatePaidRecovery(SaveData data,OperationRecord operation,EquipmentPaidReceipt receipt,
        AccountRecord account,EnterWorldResponse expected,EnterWorldResponse after,EquipmentCatalog catalog)
    {
        if(receipt.Command==37)
        {
            var request=SellEquipmentRequest.Parser.ParseFrom(receipt.Request);RequireSelection(request.EquipmentInstanceIds);var selected=SelectUnworn(expected,request.EquipmentInstanceIds);
            RequireRecoveryReceiptSource(receipt,account,selected);
            var response=SellEquipmentResponse.Parser.ParseFrom(receipt.Response);ulong coins=0;
            foreach(var item in selected)coins=checked(coins+catalog.Recycle(item.Quality).BoundSoulCoins+item.RecycleSoulCoins);
            expected.Wallet.Baseline.Currencies.Single(row=>row.CurrencyId==2).Balance=checked(expected.Wallet.Baseline.Currencies.Single(row=>row.CurrencyId==2).Balance+coins);
            RemoveRecovered(account,expected,selected);
            foreach(var item in selected)MarkPaid(account,item.EquipmentInstanceId);
            if(response.Replayed || !response.RemovedEquipmentInstanceIds.SequenceEqual(selected.Select(row=>row.EquipmentInstanceId)) || !response.CurrencyBalances.SequenceEqual(after.Wallet.Baseline.Currencies))throw new InvalidDataException("Equipment sale payment response differs from its exact owned bodies and refund.");
            return (request.OperationId,request.EquipmentInstanceIds.ToArray());
        }
        var confirm=ConfirmEquipmentRecoveryRequest.Parser.ParseFrom(receipt.Request);var preview=PaidPreview(data,receipt,confirm);RequireRecoverySelection(preview.Mode,preview.Items.Select(row=>row.InstanceId),historical:true);
        if(!IsRecoveryConfirmationTime(preview,operation.CommittedAtMs,historical:true))
            throw new InvalidDataException("Equipment actual recovery committed outside its authenticated preview time window.");
        var items=SelectUnworn(expected,preview.Items.Select(row=>row.InstanceId));
        RequireRecoveryReceiptSource(receipt,account,items);
        if(!items.Select(item=>Fingerprint(account,item)).SequenceEqual(preview.Items))throw new InvalidDataException("Equipment recovery paid state differs from its signed exact preview.");
        var refunds=RecoveryRefunds(catalog,account,preview.Mode,items);var cost=checked((ulong)items.Length*(preview.Mode==EquipmentRecoveryMode.Rebirth?catalog.RebirthDiamondCost:catalog.DecomposeDiamondCost));
        PayHistory(expected,new(){[3]=cost},[]);
        var retained=items.ToDictionary(row=>row.EquipmentInstanceId,row=>account.EquipmentInvestments!.GetValueOrDefault(row.EquipmentInstanceId));RemoveRecovered(account,expected,items);
        foreach(var item in items)MarkPaid(account,item.EquipmentInstanceId);
        var created=new List<EquipmentInstance>();
        if(preview.Mode==EquipmentRecoveryMode.Rebirth)foreach(var old in items.Where(row=>row.Quality is 2 or 7 or 8))
        {var body=RestoreBody(old,retained[old.EquipmentInstanceId],account,catalog);expected.Equipment[0].BaselineChunk.Equipment.Add(body);created.Add(body);}
        foreach(var refund in refunds)
        {
            if(refund.Kind==EquipmentRecoveryResourceKind.Currency){var row=expected.Wallet.Baseline.Currencies.SingleOrDefault(value=>value.CurrencyId==refund.DefinitionId);if(row is null){row=new(){CurrencyId=refund.DefinitionId};expected.Wallet.Baseline.Currencies.Add(row);}row.Balance=checked(row.Balance+refund.Quantity);}
            else if(refund.Kind==EquipmentRecoveryResourceKind.Item){var row=expected.Inventory.Baseline.Items.SingleOrDefault(value=>value.ItemId==refund.DefinitionId);if(row is null){row=new(){ItemId=refund.DefinitionId};expected.Inventory.Baseline.Items.Add(row);}row.Quantity=checked(row.Quantity+refund.Quantity);}
        }
        var result=ConfirmEquipmentRecoveryResponse.Parser.ParseFrom(receipt.Response);
        if(result.Replayed || !result.RemovedEquipmentInstanceIds.SequenceEqual(items.Select(row=>row.EquipmentInstanceId)) || !result.CreatedEquipment.SequenceEqual(created) || !result.Refunds.SequenceEqual(refunds) ||
            !result.CurrencyBalances.SequenceEqual(after.Wallet.Baseline.Currencies) || !result.ItemStacks.Select(row=>row.ItemId).SequenceEqual(refunds.Where(row=>row.Kind==EquipmentRecoveryResourceKind.Item).Select(row=>row.DefinitionId)) ||
            result.ItemStacks.Any(row=>row.Quantity!=after.Inventory.Baseline.Items.Single(value=>value.ItemId==row.ItemId).Quantity))throw new InvalidDataException("Equipment actual recovery result differs from its paid single-consumption source contract.");
        return (confirm.OperationId,preview.Items.Select(row=>row.InstanceId).ToArray());
    }
    private static void RequireRecoveryReceiptSource(EquipmentPaidReceipt receipt,AccountRecord account,EquipmentInstance[] items)
    {
        var late=HasLateInvestment(account,items);
        if(receipt.RuleVersion!=(late?EquipmentCatalog.LateVersion:EquipmentCatalog.RecoveryVersion)||receipt.SourceSha256!=(late?EquipmentCatalog.LateManifestSha256:EquipmentCatalog.RecoveryManifestSha256))
            throw new InvalidDataException("Equipment lifecycle receipt is not bound to its exact actual basic or late investment source.");
    }
}
