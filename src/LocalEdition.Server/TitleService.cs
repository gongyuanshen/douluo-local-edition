using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Title.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
namespace LocalEdition.Server;

public sealed partial class TitleService(LocalStore store,TimeProvider clock,string catalogRoot)
{
    public const string LegacyReceiptFormat="title-operation-v1";
    public const string ReceiptFormat="title-operation-v2-effects";
    private readonly Lazy<HeroGrowth> _growth=new(()=>new(Path.Combine(catalogRoot,"formation-catalog.json"),Path.Combine(catalogRoot,"partner-development-catalog.json")));
    public static bool IsReceipt(OperationRecord record)=>record.ReceiptFormat is ReceiptFormat or LegacyReceiptFormat;
    public static TitleStateTransition? FrozenTransition(OperationRecord operation)
    {
        if(IsReceipt(operation))
        {var receipt=operation.TitleReceipt??throw new InvalidDataException("Title transition has no actual frozen receipt.");return new(Copy(receipt.Before),Copy(receipt.After),receipt.AtMs);}
        if(operation.ReceiptFormat==BadgeReceiptFormat)
        {var receipt=operation.TitleBadgeReceipt??throw new InvalidDataException("Badge transition has no actual frozen receipt.");return new(Copy(receipt.Before),Copy(receipt.After),receipt.AtMs);}
        return null;
    }
    private readonly TitleRulesCatalog _rules=new();
    public OperateTitleResponse Operate(ulong accountId,OperateTitleRequest request)
    {
        ValidateRequest(request,_rules);
        var hash=FormationReceiptPolicy.Hash(request.ToByteArray());var key=$"{accountId}/72/{Convert.ToHexString(request.OpId.Span)}";
        var capture=store.CommitPublished(accountId,data=>
        {
            RequireActive(data);var account=WorldService.RequireAccount(data,accountId);RequireInitialized(account);
            if(data.Operations.TryGetValue(key,out var old))
            {
                if(!IsReceipt(old)||old.RequestSha256!=hash)throw Reject(ResultCode.RequestConflict,"Title op ID already has different arguments.");
                ValidateReceipt(key,old);var replay=OperateTitleResponse.Parser.ParseFrom(old.Response);replay.Replayed=true;return replay;
            }
            var now=clock.GetUtcNow();var before=Copy(account.Titles!);var world=WorldService.ReadSavedWorld(account);var worldBefore=world.ToByteArray();
            var inputs=new TitleGrowthInputs(account.PartnerState!.ToArray(),account.HeartMethods,SoulCoreService.CombatContext(account.SoulCore));
            var (after,response)=Apply(before,world,request,now,_rules);
            ApplyGrowth(world,accountId,after,inputs,now);response.Formation=world.Formation.Baseline.Clone();
            account.Titles=after;account.World=world.ToByteArray();
            var publication=data.PublicationState??throw new InvalidDataException("Title transaction requires actual shared publication.");
            var receipt=new TitleReceipt(ReceiptFormat,_rules.SourceSha256,_rules.PolicySha256,accountId,request.ToByteArray(),before,Copy(after),worldBefore,account.World,response.ToByteArray(),now.ToUnixTimeMilliseconds(),new(publication.ActivationId,publication.CommitSequence,accountId)){Growth=inputs};
            var record=new OperationRecord{ReceiptFormat=ReceiptFormat,TitleReceipt=receipt,RequestSha256=hash,Response=response.ToByteArray(),CommittedAtMs=receipt.AtMs};
            ValidateReceipt(key,record);ValidateSourceReceipt(receipt);data.Operations.Add(key,record);FormationReceiptPolicy.AddCurrent(data,key,record);return response;
        },(data,response,stamp)=>Publish(data,accountId,response,72,stamp));
        return OperateTitleResponse.Parser.ParseFrom(capture.Payload.Span);
    }
    public TitleBaseline Read(ulong accountId)
    {
        var capture=store.ReadPublished(accountId,(data,_)=>{RequireActive(data);var account=WorldService.RequireAccount(data,accountId);RequireInitialized(account);return Project(account.Titles!,clock.GetUtcNow(),_rules).ToByteArray();});
        return TitleBaseline.Parser.ParseFrom(capture.Payload.Span);
    }
    public static TitleBaseline Project(TitleState state,DateTimeOffset now,TitleRulesCatalog? rules=null)
    {
        rules??=new();var baseline=TitleBaseline.Parser.ParseFrom(state.RawBaseline);
        baseline.ActiveTitleId=EffectiveTitleId(baseline,now);
        baseline.Definitions.Clear();baseline.Definitions.Add(rules.Definitions);baseline.MinimumPlayerLevel=40;return baseline;
    }
    internal static void InitializeNewRole(SaveData data,AccountRecord account)
    {
        if(data.FormationReceiptAudit?.Titles is null)return;
        if(account.Titles is not null)throw new InvalidDataException("New role already has title state.");
        account.Titles=new(TitleRulesCatalog.Version,WorldService.ReadSavedWorld(account).Title.Baseline.ToByteArray());
    }
    internal static void RefreshWorld(SaveData data,AccountRecord account,EnterWorldResponse world,DateTimeOffset now)
    {
        if(data.FormationReceiptAudit?.Titles is null)return;
        RequireInitialized(account);world.Title.Baseline=Project(account.Titles!,now);
        world.Profile.Baseline.Role.AvatarId=EffectiveAvatarId(account.Titles!,world,now);
    }
    private static (TitleState,OperateTitleResponse) Apply(TitleState before,EnterWorldResponse world,OperateTitleRequest request,DateTimeOffset now,TitleRulesCatalog rules)
    {
        if(world.Profile.Baseline.Role.Level<40)throw Reject(ResultCode.RequestConflict,"Titles require player level40.");
        var at=checked((ulong)now.ToUnixTimeMilliseconds());if(at==0)throw new InvalidDataException("Title activation requires positive time.");
        var raw=TitleBaseline.Parser.ParseFrom(before.RawBaseline);var definition=rules.Get(request.TitleId);var owned=raw.Titles.SingleOrDefault(x=>x.TitleId==request.TitleId);var response=new OperateTitleResponse();
        switch(request.Operation)
        {
            case TitleOperation.Activate:
                if(owned is not null&&Usable(owned,at))throw Reject(ResultCode.RequestConflict,"This title is already valid; activation cannot renew it.");
                var token=world.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==definition.CommodityId);
                if(token is null||token.Quantity==0)throw Reject(ResultCode.RequestConflict,"The required title token is absent.");
                token.Quantity--;response.ItemPatch=new(){ItemId=token.ItemId,Quantity=token.Quantity};if(token.Quantity==0)world.Inventory.Baseline.Items.Remove(token);
                var activated=new PlayerTitleState{TitleId=request.TitleId,ActivatedAtMs=at,UseExpiresAtMs=definition.EffectiveDays==999?0:checked(at+definition.EffectiveDays*86400000UL)};
                if(owned is not null)raw.Titles.Remove(owned);raw.Titles.Add(activated);response.TitleUpsert=activated.Clone();break;
            case TitleOperation.Equip:
                if(owned is null||!Usable(owned,at))throw Reject(ResultCode.RequestConflict,"Only an owned usable title can be equipped.");
                if(raw.ActiveTitleId==request.TitleId)throw Reject(ResultCode.RequestConflict,"This title is already equipped.");
                raw.ActiveTitleId=request.TitleId;break;
            case TitleOperation.Unequip:
                if(raw.ActiveTitleId!=request.TitleId)throw Reject(ResultCode.RequestConflict,"Unequip title differs from the actual selected title.");
                raw.ActiveTitleId=0;break;
        }
        var after=before with {RawBaseline=raw.ToByteArray()};world.Title.Baseline=Project(after,now,rules);
        response.ActiveTitleId=world.Title.Baseline.ActiveTitleId;response.Formation=world.Formation.Baseline.Clone();return(after,response);
    }
    public static void ValidateReceipt(string key,OperationRecord record)
    {
        var rules=new TitleRulesCatalog();var receipt=record.TitleReceipt??throw new InvalidDataException("Title receipt evidence is absent.");var request=OperateTitleRequest.Parser.ParseFrom(receipt.Request);ValidateRequest(request,rules);
        if(!IsReceipt(record)||receipt.Version!=record.ReceiptFormat||(receipt.Version==ReceiptFormat)!=(receipt.Growth is not null)||receipt.SourceSha256!=rules.SourceSha256||receipt.PolicySha256!=rules.PolicySha256||receipt.AccountId==0||key!=$"{receipt.AccountId}/72/{Convert.ToHexString(request.OpId.Span)}"||record.RequestSha256!=FormationReceiptPolicy.Hash(receipt.Request)||record.CommittedAtMs!=receipt.AtMs||receipt.AtMs<=0||receipt.Publication.AccountId!=receipt.AccountId||!WorldPublicationPolicy.IsActivationId(receipt.Publication.ActivationId)||receipt.Publication.CommitSequence==0)throw new InvalidDataException("Title receipt identity,source,time or publication differs.");
        var world=EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore);if(world.Profile.Baseline.Role.PlayerId!=receipt.AccountId)throw new InvalidDataException("Title receipt world belongs to a different account.");
        var (after,response)=Apply(receipt.Before,world,request,DateTimeOffset.FromUnixTimeMilliseconds(receipt.AtMs),rules);
        if(receipt.Growth is not null)
        {
            // Source-derived panels are checked by ValidateSourceReceipt using the
            // exact frozen cultivation/heart/Core inputs, never today's state.
            var projected=EnterWorldResponse.Parser.ParseFrom(receipt.WorldAfter);
            if(!world.Heroes.SelectMany(x=>x.BaselineChunk.Heroes).Select(x=>x.HeroInstanceId).SequenceEqual(projected.Heroes.SelectMany(x=>x.BaselineChunk.Heroes).Select(x=>x.HeroInstanceId)))throw new InvalidDataException("Title growth changed actual roster membership.");
            world.Heroes.Clear();world.Heroes.Add(projected.Heroes.Select(x=>x.Clone()));world.Formation=projected.Formation.Clone();response.Formation=projected.Formation.Baseline.Clone();
        }
        if(!Bytes(after).SequenceEqual(Bytes(receipt.After))||!world.ToByteArray().SequenceEqual(receipt.WorldAfter)||!response.ToByteArray().SequenceEqual(receipt.Response)||!receipt.Response.SequenceEqual(record.Response))throw new InvalidDataException("Title receipt differs from actual frozen debit and state execution.");
    }
    public static void ValidateState(SaveData data)
    {
        var activation=data.FormationReceiptAudit?.Titles;
        if(activation is null){if(data.Accounts.Any(x=>x.Titles is not null)||data.Operations.Values.Any(x=>x.TitleReceipt is not null||x.ReceiptFormat==ReceiptFormat))throw new InvalidDataException("Title data exists without explicit signed activation.");return;}
        TitleMigration.ValidateActivation(activation);
        foreach(var account in data.Accounts)
        {
            if(account.World is null){if(account.Titles is not null)throw new InvalidDataException("Title state has no role.");continue;}
            var imported=activation.Accounts.SingleOrDefault(x=>x.AccountId==account.AccountId);
            var prior=new TitleState(TitleRulesCatalog.Version,imported?.RawBaseline??new TitleBaseline().ToByteArray());
            foreach(var row in data.FormationReceiptAudit!.CurrentReceipts.Where(x=>x.AccountId==account.AccountId))
            {
                var record=data.Operations[row.OperationKey];
                if(record.TitleContext is{} frozen){TitleEffects.ValidateOperationContext(record);if(!Bytes(TitleEffects.Capture(account.AccountId,prior,DateTimeOffset.FromUnixTimeMilliseconds(frozen.CapturedAtMs)) with{VipShareRatioBasisPoints=frozen.VipShareRatioBasisPoints}).SequenceEqual(Bytes(frozen)))throw new InvalidDataException("Frozen title context differs from actual protected predecessor.");}
                if(record.SeaTrialReceipt?.TitlesBefore is{} trialTitle&&!Bytes(trialTitle).SequenceEqual(Bytes(prior)))throw new InvalidDataException("Trial frozen title ownership differs from actual protected predecessor.");
                if(record.SoulCoreReceipt?.TitlesBefore is{} coreTitle&&!Bytes(coreTitle).SequenceEqual(Bytes(prior)))throw new InvalidDataException("Core frozen title ownership differs from actual protected predecessor.");
                if(record.RecruitU06Receipt?.TitlesBefore is{} recruitTitle&&!Bytes(recruitTitle).SequenceEqual(Bytes(prior)))throw new InvalidDataException("Recruit U06 frozen title ownership differs from actual protected predecessor.");
                if(record.PartnerRecovery?.TitlesBefore is{} recoveryTitle&&!Bytes(recoveryTitle).SequenceEqual(Bytes(prior)))throw new InvalidDataException("Partner recovery frozen title ownership differs from actual protected predecessor.");
                if(record.TitleEconomy is{} income){TitleEffects.Validate(income.Context);if(!Bytes(TitleEffects.Capture(account.AccountId,prior,DateTimeOffset.FromUnixTimeMilliseconds(income.Context.CapturedAtMs)) with{VipShareRatioBasisPoints=income.Context.VipShareRatioBasisPoints}).SequenceEqual(Bytes(income.Context)))throw new InvalidDataException("Title economic context differs from actual preceding protected ownership and badge.");}
                if(record.ReceiptFormat==BadgeReceiptFormat)
                {ValidateBadgeReceipt(row.OperationKey,record);if(!Bytes(prior).SequenceEqual(Bytes(record.TitleBadgeReceipt!.Before)))throw new InvalidDataException("Badge receipt predecessor differs from actual protected ownership.");prior=record.TitleBadgeReceipt.After;continue;}
                if(!IsReceipt(record))continue;ValidateReceipt(row.OperationKey,record);
                if(!Bytes(prior).SequenceEqual(Bytes(record.TitleReceipt!.Before)))throw new InvalidDataException("Title receipt predecessor differs from protected actual ownership.");prior=record.TitleReceipt.After;
            }
            if(!Bytes(prior).SequenceEqual(Bytes(account.Titles)))throw new InvalidDataException("Current title ownership differs from protected imported/committed history.");
        }
    }
    private void ApplyGrowth(EnterWorldResponse world,ulong accountId,TitleState state,TitleGrowthInputs inputs,DateTimeOffset now)
    {
        NightMarketBuffEffects.Evaluate(world, now);
        var context=HeartMethodService.Context(inputs.HeartMethods,now,inputs.SoulCore);
        context=new(context?.State??new DLHH.Protocol.Growth.V1.GrowthState()){SoulCore=context?.SoulCore,Title=TitleEffects.Capture(accountId,state,now,world.Profile.Baseline.VipLevel)};
        _growth.Value.ApplyFormation(world,DLHH.Protocol.PartnerDevelopment.V1.GetPartnerDevelopmentStateResponse.Parser.ParseFrom(inputs.Partners),context);
    }
    public void ValidateSourceReceipts(SaveData data)
    {foreach(var row in data.Operations){if(IsReceipt(row.Value)){ValidateReceipt(row.Key,row.Value);ValidateSourceReceipt(row.Value.TitleReceipt!);}else if(row.Value.ReceiptFormat==BadgeReceiptFormat){ValidateBadgeReceipt(row.Key,row.Value);ValidateBadgeSource(row.Value.TitleBadgeReceipt!);}}}
    private void ValidateSourceReceipt(TitleReceipt receipt)
    {
        if(receipt.Version==LegacyReceiptFormat)return;
        var world=EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore);var now=DateTimeOffset.FromUnixTimeMilliseconds(receipt.AtMs);
        var (after,response)=Apply(receipt.Before,world,OperateTitleRequest.Parser.ParseFrom(receipt.Request),now,_rules);
        ApplyGrowth(world,receipt.AccountId,after,receipt.Growth!,now);response.Formation=world.Formation.Baseline.Clone();
        if(!world.ToByteArray().SequenceEqual(receipt.WorldAfter)||!response.ToByteArray().SequenceEqual(receipt.Response))throw new InvalidDataException("Title actual formation differs from frozen source growth execution.");
    }
    private static void ValidateRequest(OperateTitleRequest request,TitleRulesCatalog rules)
    {if(request.OpId.Length!=16||request.Operation is not(TitleOperation.Activate or TitleOperation.Equip or TitleOperation.Unequip)||!rules.Contains(request.TitleId))throw Reject(ResultCode.BadPayload,"Title request requires a16byte op ID,known definition,and actual native operation1/2/3.");}
    private static bool Usable(PlayerTitleState state,ulong at)=>state.UseExpiresAtMs==0||at<state.UseExpiresAtMs;
    private static void RequireActive(SaveData data){if(data.FormationReceiptAudit?.Titles is null)throw Reject(ResultCode.RequestConflict,"Titles require explicit backed-up policy migration.");}
    private static void RequireInitialized(AccountRecord account){if(account.World is null)throw Reject(ResultCode.RoleRequired,"Titles require a created role.");if(account.Titles is null)throw new InvalidDataException("Activated title policy has missing account state.");}
    private static byte[] Bytes<T>(T value)=>JsonSerializer.SerializeToUtf8Bytes(value);
    private static TitleState Copy(TitleState value)=>value with{RawBaseline=value.RawBaseline.ToArray(),Badges=value.Badges is{} badge?new(badge.OwnedIds.ToArray(),badge.EquippedId):null,Profile=CopyProfile(value.Profile)};
    private static CommandRejectedException Reject(ResultCode result,string message)=>new(result,message);
}
