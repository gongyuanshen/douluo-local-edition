using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.RoleInfo.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
namespace LocalEdition.Server;

public sealed partial class TitleService
{
    public const string BadgeReceiptFormat="title-badge-operation-v1";
    private static readonly uint[] BadgeTokens=[52001,52002,52003,950204,950205];
    private static readonly uint[] BadgeRatios=[1000,2000,5000,7500,10000];
    private static readonly string[] BadgeNames=["GM7勋章","GM8勋章","GM9勋章","称号传承徽章IV","称号传承徽章V"];
    internal static uint BadgeRatioForId(uint id)=>id==0?0:id<=5?BadgeRatios[id-1]:throw new InvalidDataException("Unknown title inheritance badge.");
    internal static uint BadgeRatio(TitleBadgeState? state)
    {
        if(state is null)return 0; // Explicit imported title-only predecessor, no badge ownership.
        if(state.OwnedIds is null||!state.OwnedIds.SequenceEqual(state.OwnedIds.Distinct().Order())||state.OwnedIds.Any(x=>x is <1 or >5)||state.EquippedId!=0&&!state.OwnedIds.Contains(state.EquippedId))throw new InvalidDataException("Badge ownership or selected identity is invalid.");
        return BadgeRatioForId(state.EquippedId);
    }
    public GetRoleInfoResponse ReadBadges(ulong accountId)
    {
        var result=store.CommitPublished(accountId,data=>
        {
            RequireActive(data);var account=WorldService.RequireAccount(data,accountId);RequireInitialized(account);var now=clock.GetUtcNow();
            var world=WorldService.ReadSavedWorld(account);ResourceRecovery.Settle(world,now);
            world.Title.Baseline=Project(account.Titles!,now);
            world.Profile.Baseline.Role.AvatarId=EffectiveAvatarId(account.Titles!,world,now);
            ApplyGrowth(world,accountId,account.Titles!,new(account.PartnerState!,account.HeartMethods,SoulCoreService.CombatContext(account.SoulCore)),now);
            account.World=world.ToByteArray();return new GetRoleInfoResponse{View=BadgeView(account.Titles!,world,now)};
        },(data,response,stamp)=>Publish(data,accountId,response,265,stamp));
        return GetRoleInfoResponse.Parser.ParseFrom(result.Payload.Span);
    }
    public ExecuteRoleInfoActionResponse OperateBadge(ulong accountId,ExecuteRoleInfoActionRequest request)
    {
        ValidateBadgeRequest(request);var hash=FormationReceiptPolicy.Hash(request.ToByteArray());var key=$"{accountId}/266/{Convert.ToHexString(request.OperationId.Span)}";
        var captured=store.CommitPublished(accountId,data=>
        {
            RequireActive(data);var account=WorldService.RequireAccount(data,accountId);RequireInitialized(account);
            if(data.Operations.TryGetValue(key,out var old))
            {if(old.ReceiptFormat!=BadgeReceiptFormat||old.RequestSha256!=hash)throw Reject(ResultCode.RequestConflict,"Badge op was already committed with different arguments.");ValidateBadgeReceipt(key,old);ValidateBadgeSource(old.TitleBadgeReceipt!);var replay=ExecuteRoleInfoActionResponse.Parser.ParseFrom(old.Response);replay.Replayed=true;return replay;}
            if(request.Action=="rename")EnsureRoleNameAvailable(data,request.Name);
            var now=clock.GetUtcNow();var world=WorldService.ReadSavedWorld(account);ResourceRecovery.Settle(world,now);var before=Copy(account.Titles!);var raw=world.ToByteArray();
            var inputs=new TitleGrowthInputs(account.PartnerState!.ToArray(),account.HeartMethods,SoulCoreService.CombatContext(account.SoulCore));
            var(after,response)=ApplyBadge(before,world,request,now);ApplyGrowth(world,accountId,after,inputs,now);
            response.View=BadgeView(after,world,now);response.Formation=world.Formation.Baseline.Clone();account.Titles=after;account.World=world.ToByteArray();
            var publication=data.PublicationState??throw new InvalidDataException("Badge transaction has no shared publication identity.");
            var receipt=new TitleBadgeReceipt(BadgeReceiptFormat,_rules.SourceSha256,_rules.PolicySha256,accountId,request.ToByteArray(),before,Copy(after),raw,account.World,response.ToByteArray(),now.ToUnixTimeMilliseconds(),new(publication.ActivationId,publication.CommitSequence,accountId),inputs);
            var operation=new OperationRecord{ReceiptFormat=BadgeReceiptFormat,TitleBadgeReceipt=receipt,RequestSha256=hash,Response=receipt.Response,CommittedAtMs=receipt.AtMs};
            ValidateBadgeReceipt(key,operation);ValidateBadgeSource(receipt);data.Operations.Add(key,operation);FormationReceiptPolicy.AddCurrent(data,key,operation);return response;
        },(data,response,stamp)=>Publish(data,accountId,response,266,stamp));
        return ExecuteRoleInfoActionResponse.Parser.ParseFrom(captured.Payload.Span);
    }
    private static(TitleState,ExecuteRoleInfoActionResponse) ApplyBadge(TitleState before,EnterWorldResponse world,ExecuteRoleInfoActionRequest request,DateTimeOffset now)
    {
        BadgeRatio(before.Badges);ValidateProfileState(before.Profile);
        if(IsRoleProfileAction(request.Action))return ApplyRoleProfile(before,world,request,now);
        var owned=(before.Badges?.OwnedIds??[]).ToList();var current=before.Badges?.EquippedId??0;
        var response=new ExecuteRoleInfoActionResponse{OperationId=request.OperationId,Action=request.Action};
        switch(request.Action)
        {
            case "badge_activate":
                var token=BadgeTokens[request.DefinitionId-1];var stack=world.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==token);
                if(stack is null||stack.Quantity==0)throw Reject(ResultCode.RequestConflict,"Badge activation requires its real matching token.");
                stack.Quantity--;response.ItemId=token;response.ItemQuantity=stack.Quantity;if(stack.Quantity==0)world.Inventory.Baseline.Items.Remove(stack);
                if(owned.Contains(request.DefinitionId)){var diamonds=world.Wallet.Baseline.Currencies.Single(x=>x.CurrencyId==3);diamonds.Balance=checked(diamonds.Balance+500);}
                else owned.Add(request.DefinitionId);
                break;
            case "badge_equip":
                if(!owned.Contains(request.DefinitionId)||current==request.DefinitionId)throw Reject(ResultCode.RequestConflict,"Badge must be actually owned and not already equipped.");current=request.DefinitionId;break;
            case "badge_unequip":
                if(current!=request.DefinitionId)throw Reject(ResultCode.RequestConflict,"Badge is not actually equipped.");current=0;break;
        }
        var after=before with{Badges=new(owned.Order().ToArray(),current)};world.Profile.Baseline.Role.AvatarId=EffectiveAvatarId(after,world,now);world.Title.Baseline=Project(after,now);ResourceRecovery.AfterMutation(world);
        response.View=BadgeView(after,world,now);response.Formation=world.Formation.Baseline.Clone();return(after,response);
    }
    private static RoleInfoView BadgeView(TitleState state,EnterWorldResponse world,DateTimeOffset now,bool includeRoleProfileCatalog=true)
    {
        BadgeRatio(state.Badges);ValidateProfileState(state.Profile);var profile=world.Profile.Baseline;var role=profile.Role;
        var view=new RoleInfoView{ServerTimeMs=checked((ulong)now.ToUnixTimeMilliseconds()),Name=role.Name,Sex=(uint)role.Sex,AvatarId=role.AvatarId,Level=role.Level,VipLevel=profile.VipLevel,Experience=profile.Experience,
            BattlePower=world.Formation.Baseline.CombatPower,
            ActiveTitleId=Project(state,now).ActiveTitleId,CurrentBadgeId=state.Badges?.EquippedId??0};
        view.OwnedBadgeIds.Add(state.Badges?.OwnedIds??[]);
        for(uint id=1;id<=5;id++)view.Badges.Add(new RoleInfoBadgeDefinition{DefinitionId=id,Name=BadgeNames[id-1],CommodityDefinitionId=BadgeTokens[id-1],IconId=id<=3?50000+id:50003,Description=$"实际上阵伙伴继承已装备称号的{BadgeRatios[id-1]/100m}%战斗属性"});
        foreach(var currency in world.Wallet.Baseline.Currencies)view.Balances.Add(new RoleInfoBalance{RewardType=currency.CurrencyId switch{2=>52u,3=>95u,_=>currency.CurrencyId},Balance=currency.Balance});
        foreach(var (id,max,interval) in new(uint,ulong,uint)[]{(5,100,360),(8,30,1800),(9,10,3600)})
        {
            var currency=world.Wallet.Baseline.Currencies.SingleOrDefault(x=>x.CurrencyId==id);if(currency is null){if(id==9)continue;throw new InvalidDataException("Actual recoverable wallet is missing.");}
            view.Recoveries.Add(new RoleInfoRecovery{RewardType=id,Current=currency.Balance,Maximum=max,IntervalSeconds=interval,NextRecoveryAtMs=currency.Balance>=max?0:checked(currency.RecoveryAnchorMs+interval*1000UL)});
        }
        if(includeRoleProfileCatalog)PopulateRoleProfileView(view,state,world,now);
        return view;
    }
    private static void ValidateBadgeRequest(ExecuteRoleInfoActionRequest request)
    {
        if(IsRoleProfileAction(request.Action)){ValidateRoleProfileRequest(request);return;}
        if(request.OperationId.Length!=16||request.DefinitionId is <1 or >5||request.Action is not("badge_activate" or "badge_equip" or "badge_unequip")||!request.Equals(new ExecuteRoleInfoActionRequest{OperationId=request.OperationId,DefinitionId=request.DefinitionId,Action=request.Action}))throw Reject(ResultCode.BadPayload,"Badge command requires its exact operation, known badge and published action.");
    }
    private static bool IsLegacyBadgeOnlyResponse(ExecuteRoleInfoActionRequest request,ExecuteRoleInfoActionResponse stored,TitleBadgeReceipt r)=>
        request.Action is "badge_activate" or "badge_equip" or "badge_unequip"&&
        r.Before.Profile is null&&r.After.Profile is null&&
        stored.View is{Avatars.Count:0,AvatarFrames.Count:0,AvatarUnlocks.Count:0,RenameCosts.Count:0,AvatarFrameId:0,RenameCount:0};
    public static void ValidateBadgeReceipt(string key,OperationRecord operation)
    {
        var r=operation.TitleBadgeReceipt??throw new InvalidDataException("Badge operation has no frozen receipt.");var rules=new TitleRulesCatalog();var request=ExecuteRoleInfoActionRequest.Parser.ParseFrom(r.Request);ValidateBadgeRequest(request);
        if(operation.ReceiptFormat!=BadgeReceiptFormat||r.Version!=BadgeReceiptFormat||r.SourceSha256!=rules.SourceSha256||r.PolicySha256!=rules.PolicySha256||r.AtMs<=0||operation.CommittedAtMs!=r.AtMs||operation.RequestSha256!=FormationReceiptPolicy.Hash(r.Request)||!operation.Response.SequenceEqual(r.Response)||key!=$"{r.AccountId}/266/{Convert.ToHexString(request.OperationId.Span)}"||r.Publication.AccountId!=r.AccountId||!WorldPublicationPolicy.IsActivationId(r.Publication.ActivationId)||r.Publication.CommitSequence==0||r.Growth is null)throw new InvalidDataException("Badge receipt identity, actual policy, publication or frozen growth is invalid.");
        var stored=ExecuteRoleInfoActionResponse.Parser.ParseFrom(r.Response);var includeRoleProfileCatalog=!IsLegacyBadgeOnlyResponse(request,stored,r);
        var world=EnterWorldResponse.Parser.ParseFrom(r.WorldBefore);if(world.Profile.Baseline.Role.PlayerId!=r.AccountId)throw new InvalidDataException("Badge frozen world belongs to another account.");
        var(after,response)=ApplyBadge(r.Before,world,request,DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs));
        var projected=EnterWorldResponse.Parser.ParseFrom(r.WorldAfter);if(!world.Heroes.SelectMany(x=>x.BaselineChunk.Heroes).Select(x=>(x.HeroInstanceId,x.HeroDefinitionId)).SequenceEqual(projected.Heroes.SelectMany(x=>x.BaselineChunk.Heroes).Select(x=>(x.HeroInstanceId,x.HeroDefinitionId))))throw new InvalidDataException("Badge operation changed roster identities.");
        world.Heroes.Clear();world.Heroes.Add(projected.Heroes.Select(x=>x.Clone()));world.Formation=projected.Formation.Clone();response.Formation=world.Formation.Baseline.Clone();response.View=BadgeView(after,world,DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs),includeRoleProfileCatalog);
        if(!Bytes(after).SequenceEqual(Bytes(r.After))||!world.ToByteArray().SequenceEqual(r.WorldAfter)||!response.ToByteArray().SequenceEqual(r.Response))throw new InvalidDataException("Badge receipt does not prove its actual debit, compensation and ownership transition.");
    }
    private void ValidateBadgeSource(TitleBadgeReceipt r)
    {
        var request=ExecuteRoleInfoActionRequest.Parser.ParseFrom(r.Request);var stored=ExecuteRoleInfoActionResponse.Parser.ParseFrom(r.Response);var includeRoleProfileCatalog=!IsLegacyBadgeOnlyResponse(request,stored,r);
        var world=EnterWorldResponse.Parser.ParseFrom(r.WorldBefore);var now=DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs);var(after,response)=ApplyBadge(r.Before,world,request,now);
        ApplyGrowth(world,r.AccountId,after,r.Growth,now);response.Formation=world.Formation.Baseline.Clone();response.View=BadgeView(after,world,now,includeRoleProfileCatalog);
        if(!world.ToByteArray().SequenceEqual(r.WorldAfter)||!response.ToByteArray().SequenceEqual(r.Response))throw new InvalidDataException("Badge projected formation differs from its exact frozen source growth.");
    }
}
