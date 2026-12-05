using System.Text.Json;
using DLHH.Protocol.Hero.V1;
using DLHH.Protocol.Growth.V1;
using DLHH.Protocol.World.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Boot.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class PartnerRecoveryService
{
    public PreviewHeroRecoveryResponse PreviewPublished(ulong accountId,PreviewHeroRecoveryRequest request)
    {
        if(PartnerRecoveryProtocol.IsEligibilityRequest(request))return EligibilityPublished(accountId,request.Mode);
        // Selection and unknown request fields remain errors, rather than a successful diagnostic view.
        RequireSelection(request.Mode,request.HeroInstanceIds);
        if(!request.Equals(new PreviewHeroRecoveryRequest{Mode=request.Mode,HeroInstanceIds={request.HeroInstanceIds}}))throw Reject(ResultCode.BadPayload,"Recovery preview has unknown fields.");
        var capture=store.ReadPublished(accountId,(data,stamp)=>
        {
            PartnerRecoveryMigration.RequireActive(data);
            var(account,world,_,_,_)=heroes.ReadRole(data,accountId);
            PreviewHeroRecoveryResponse body;string view;
            try
            {
                var preview=PreviewCore(data,accountId,request);
                body=preview.Response;var plan=preview.Plan;
                view=JsonSerializer.Serialize(new{CanConfirm=true,Reason="",Code=0,Mode=(int)request.Mode,Selected=request.HeroInstanceIds.ToArray(),Fee=plan.Cost,
                    CapacityBefore=All(world).Length,CapacityAfter=All(world).Length-plan.RemovedIds.Length+plan.CreatedHeroes.Length,Capacity=PartnerCatalog.MaximumOwnedCount,
                    Returns=plan.CreatedHeroes.Select(DLHH.Protocol.Formation.V1.HeroSummary.Parser.ParseFrom).Select(x=>new{Id=x.HeroInstanceId,Definition=x.HeroDefinitionId,x.Level,x.Experience,Body=plan.RemovedIds.Contains(x.HeroInstanceId)}),
                    AlreadySettled=plan.LevelMaterials.Select(x=>new{Id=x.Original.HeroInstanceId,Count=x.AlreadySettledCultivation.Length}),
                    Boundary="仅返尚未结清且可证明的真实投入。直接升级材料保留原实例与等级经验，吞入时已退培养不重复返还；不展开材料内部费用。"});
            }
            catch(CommandRejectedException error) when(error.ResultCode is ResultCode.RequestConflict or ResultCode.ItemResourceAtLimit or ResultCode.UnsupportedCommand or ResultCode.EquipmentWorn or ResultCode.SoulBoneWorn or ResultCode.SoulToolWorn or ResultCode.DivineWingLoadoutInvalid)
            {body=new();view=JsonSerializer.Serialize(new{CanConfirm=false,Reason=error.Message,Code=(int)error.ResultCode,Mode=(int)request.Mode,Selected=request.HeroInstanceIds.ToArray()});}
            return PreviewPublication(account,stamp,body,view);
        });
        return PreviewHeroRecoveryResponse.Parser.ParseFrom(capture.Payload.ToArray());
    }
    private PreviewHeroRecoveryResponse EligibilityPublished(ulong accountId,HeroRecoveryMode mode)
    {
        return PreviewHeroRecoveryResponse.Parser.ParseFrom(store.ReadRecoveryEligibility(this,accountId,mode));
    }

    internal byte[] EligibilityWire(SaveData data,WorldPublicationStamp stamp,HeroRecoveryMode mode)
    {
        PartnerRecoveryMigration.RequireActive(data);
        var(account,world,_,partners,_)=heroes.ReadRole(data,stamp.AccountId,usePublishedPaidHistory:true);
        var history=new PartnerInvestmentLedger.HistoryPrefix(PartnerInvestmentLedger.CurrentHistory(data));
        var rows=new List<object>();foreach(var hero in All(world).Where(x=>x.HeroInstanceId!=1))
        {
            try{_=Plan(history,account,world,partners,mode,[hero.HeroInstanceId]);rows.Add(new{Id=hero.HeroInstanceId,CanConfirm=true,Reason=""});}
            catch(CommandRejectedException error) when(error.ResultCode is ResultCode.RequestConflict or ResultCode.ItemResourceAtLimit or ResultCode.UnsupportedCommand or ResultCode.EquipmentWorn or ResultCode.SoulBoneWorn or ResultCode.SoulToolWorn or ResultCode.DivineWingLoadoutInvalid){rows.Add(new{Id=hero.HeroInstanceId,CanConfirm=false,Reason=error.Message});}
        }
        return PreviewPublication(account,stamp,new PreviewHeroRecoveryResponse(),JsonSerializer.Serialize(new{Intent="list-eligibility-v1",Mode=(int)mode,Rows=rows}));
    }
    public ConfirmHeroRecoveryResponse ConfirmPublished(ulong accountId,ConfirmHeroRecoveryRequest request)
    {
        if(request.OperationId.Length!=16||request.PreviewToken.Length<=32||!request.Equals(new ConfirmHeroRecoveryRequest{OperationId=request.OperationId,PreviewToken=request.PreviewToken}))throw Reject(ResultCode.BadPayload,"Partner recovery requires only a16-byte operation ID and a signed preview token.");
        var key=$"{accountId}/185/{Convert.ToHexString(request.OperationId.Span)}";
        var capture=store.CommitPublished(accountId,data=>ConfirmCore(data,accountId,request,key),(data,response,stamp)=>Publication(data,stamp,response,185,"{}"));
        return ConfirmHeroRecoveryResponse.Parser.ParseFrom(capture.Payload.ToArray());
    }
    private byte[] Publication(SaveData data,WorldPublicationStamp stamp,IMessage body,uint command,string view)
    {
        var at=DateTimeOffset.FromUnixTimeMilliseconds(clock.GetUtcNow().ToUnixTimeMilliseconds());
        var(account,world,_,partners,_)=heroes.ReadRole(data,stamp.AccountId,projectionTime:at);
        return StampPublication(account,stamp,body,command,view,at,world,partners);
    }
    private byte[] PreviewPublication(AccountRecord account,WorldPublicationStamp stamp,IMessage body,string view)
    {
        var at=DateTimeOffset.FromUnixTimeMilliseconds(clock.GetUtcNow().ToUnixTimeMilliseconds());
        // Both read-only callbacks already validated this unchanged captured account. Reparse its original
        // bytes so final-time formation/buff projection never reuses an earlier projected object.
        var world=EnterWorldResponse.Parser.ParseFrom(account.World!);
        var partners=GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState!);
        growth.ApplyFormation(world,partners,HeartMethodService.Context(account,at));
        return StampPublication(account,stamp,body,184,view,at,world,partners);
    }
    private byte[] StampPublication(AccountRecord account,WorldPublicationStamp stamp,IMessage body,uint command,string view,
        DateTimeOffset at,EnterWorldResponse world,GetPartnerDevelopmentStateResponse partners)
    {
        GrowthState state;string mode;
        ResourceRecovery.Settle(world,at);
        if(body is ConfirmHeroRecoveryResponse confirmed)
        {
            var current=confirmed.Clone();
            current.CurrencyBalances.Clear();current.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(x=>x.Clone()));
            body=current;
        }
        if(account.SoulCore is not null){state=SoulCoreService.ProjectState(account,world,at,growth.SoulCores,growth);mode=GrowthDomainProtocol.Version;}
        else{state=HeartMethodService.ProjectHeartState(account.HeartMethods,world,at.ToUnixTimeSeconds());state.DomainAura=growth.DomainAura.State(world,1);mode="heart-domain-aura-explicit-core-inactive-v1";}
        return PartnerRecoveryProtocol.Stamp(body,command,stamp,world,partners,state,view,mode,at);
    }
}
