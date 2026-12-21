using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Hero.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record PartnerRecoveryPreview(string Version,ulong AccountId,HeroRecoveryMode Mode,ulong[] HeroIds,ulong ExpiresAtMs,string Fingerprint);
public sealed record PartnerRecoveryPlan(ulong[] RemovedIds,PartnerInvestmentClaim[] Claims,PartnerPaidCost[] Refunds,
    byte[][] CreatedHeroes,byte[][] CreatedPartners,ulong Cost,PartnerLevelMaterialReturn[] LevelMaterials);
public sealed record PartnerLevelMaterialReturn(string ConsumingOperationKey,PartnerConsumedSnapshot Original,byte[] ReturnedHero,byte[] ReturnedPartner,PartnerInvestmentClaim[] AlreadySettledCultivation);
public sealed record PartnerRecoveryReceipt(string Version,ulong AccountId,byte[] Request,byte[] Response,string TokenSha256,
    PartnerRecoveryPlan Plan,byte[] WorldBefore,byte[] WorldAfter,byte[] PartnersBefore,byte[] PartnersAfter,
    PartnerRecoveryCultivation CultivationBefore,PartnerRecoveryCultivation CultivationAfter,Dictionary<ulong,string> HistoriesAfter,string[] AccountOperationKeysBefore)
{
    // Outside Cultivation so legacy preview fingerprints and null receipt JSON retain their exact bytes.
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TitleState? TitlesBefore {get;init;}
}
public sealed record PartnerRecoveryCultivation(Dictionary<ulong,TrainingInvestment>? Training,Dictionary<ulong,PromotionInvestment>? Promotion,
    HeartMethodProgress? Heart,SoulCoreProgress? Core)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ForbiddenAccountState? Forbidden {get;init;}
}

public sealed partial class PartnerRecoveryService(LocalStore store,TimeProvider clock,HeroDevelopmentService heroes,HeroGrowth growth)
{
    private readonly Lazy<AcquisitionRewards> rewards=new(()=>new(growth.CatalogRoot));
    public const string Version="personal-partner-recovery-v1";
    private const string PreviewVersion="personal-partner-recovery-preview-v2";
    public PreviewHeroRecoveryResponse Preview(ulong accountId,PreviewHeroRecoveryRequest request)
    =>PreviewCore(store.Read(),accountId,request).Response;
    private (PreviewHeroRecoveryResponse Response,PartnerRecoveryPlan Plan) PreviewCore(SaveData data,ulong accountId,PreviewHeroRecoveryRequest request)
    {
        var expected=new PreviewHeroRecoveryRequest{Mode=request.Mode,HeroInstanceIds={request.HeroInstanceIds}};
        if(!expected.Equals(request))throw Reject(ResultCode.BadPayload,"Recovery preview contains fields outside its mode and instance selection.");
        RequireSelection(request.Mode,request.HeroInstanceIds);
        PartnerRecoveryMigration.RequireActive(data);
        var(account,world,_,partners,_)=heroes.ReadRole(data,accountId);
        var plan=Plan(new(PartnerInvestmentLedger.CurrentHistory(data)),account,world,partners,request.Mode,request.HeroInstanceIds.ToArray());
        return SignPlan(data,account,world,partners,request.Mode,plan,PreviewVersion);
    }
    private (PreviewHeroRecoveryResponse Response,PartnerRecoveryPlan Plan) SignPlan(SaveData data,AccountRecord account,EnterWorldResponse world,
        GetPartnerDevelopmentStateResponse partners,HeroRecoveryMode mode,PartnerRecoveryPlan plan,string version)
    {
        var expiry=checked((ulong)clock.GetUtcNow().AddMinutes(5).ToUnixTimeMilliseconds());
        var quote=new PartnerRecoveryPreview(version,account.AccountId,mode,plan.RemovedIds,expiry,
            Fingerprint(version,account,world,partners,plan,OperationKeys(data,account.AccountId,plan,version)));
        var payload=JsonSerializer.SerializeToUtf8Bytes(quote);
        return (new(){PreviewToken=ByteString.CopyFrom([..payload,..HMACSHA256.HashData(data.TicketSigningKey,payload)]),ExpiresAtMs=expiry,
            Costs={Reward(95,0,plan.Cost)},Refunds={plan.Refunds.GroupBy(x=>(x.RewardType,x.DefinitionId)).Select(x=>Reward(x.Key.RewardType,x.Key.DefinitionId,x.Aggregate(0uL,(sum,y)=>checked(sum+y.Quantity))))}},plan);
    }
    public ConfirmHeroRecoveryResponse Confirm(ulong accountId,ConfirmHeroRecoveryRequest request)
    {
        if(request.OperationId.Length!=16||request.PreviewToken.Length<=32||!request.Equals(new ConfirmHeroRecoveryRequest{OperationId=request.OperationId,PreviewToken=request.PreviewToken}))throw Reject(ResultCode.BadPayload,"Partner recovery requires only a16-byte operation ID and a signed preview token.");
        var key=$"{accountId}/185/{Convert.ToHexString(request.OperationId.Span)}";
        return store.Commit(data=>ConfirmCore(data,accountId,request,key));
    }
    private ConfirmHeroRecoveryResponse ConfirmCore(SaveData data,ulong accountId,ConfirmHeroRecoveryRequest request,string key)
    {
            PartnerRecoveryMigration.RequireActive(data);
            var tokenHash=FormationReceiptPolicy.Hash(request.PreviewToken.ToByteArray());
            if(data.Operations.TryGetValue(key,out var existing))
            {
                if(existing.RequestSha256!=FormationReceiptPolicy.Hash(request.ToByteArray())||existing.PartnerRecovery is null)throw Reject(ResultCode.RequestConflict,"Operation ID already belongs to a different recovery.");
                return Replay(data,existing.PartnerRecovery);
            }
            var byToken=ActivityReceiptReadIndex.PartnerRecovery(data)
                ??throw new InvalidDataException("Current partner recovery audit did not publish its exact preview identities.");
            if(byToken.TryGetValue((accountId,tokenHash),out var priorKey))
                return Replay(data,data.Operations[priorKey].PartnerRecovery!);
            var now=clock.GetUtcNow();var quote=ReadQuote(data,accountId,request.PreviewToken,now);
            var(account,world,_,partners,_)=heroes.ReadRole(data,accountId,projectionTime:now);
            var plan=Plan(new(PartnerInvestmentLedger.CurrentHistory(data)),account,world,partners,quote.Mode,quote.HeroIds,quote.Version);
            var operationKeys=OperationKeys(data,accountId,plan,quote.Version);
            if(quote.Fingerprint!=Fingerprint(quote.Version,account,world,partners,plan,operationKeys))throw Reject(ResultCode.RequestConflict,"Partner recovery state, placement, investment or capacity changed; preview again.");
            var worldBefore=world.ToByteArray();var partnersBefore=partners.ToByteArray();var cultivationBefore=CaptureCultivation(account);
            var titlesBefore=JsonSerializer.Deserialize<TitleState>(JsonSerializer.SerializeToUtf8Bytes(account.Titles));
            var response=Apply(account,world,partners,plan,now,key);
            var receipt=new PartnerRecoveryReceipt(Version,accountId,request.ToByteArray(),response.ToByteArray(),tokenHash,plan,worldBefore,account.World!,partnersBefore,account.PartnerState!,
                cultivationBefore,CaptureCultivation(account),plan.CreatedHeroes.Select(HeroSummary.Parser.ParseFrom).ToDictionary(x=>x.HeroInstanceId,x=>PartnerInvestmentLedger.History(account,world,partners,x.HeroInstanceId)),operationKeys){TitlesBefore=titlesBefore};
            var record=new OperationRecord{ReceiptFormat=Version,RequestSha256=FormationReceiptPolicy.Hash(request.ToByteArray()),Response=response.ToByteArray(),PartnerRecovery=receipt,CommittedAtMs=now.ToUnixTimeMilliseconds()};
            data.Operations.Add(key,record);FormationReceiptPolicy.AddCurrent(data,key,record);return response;
    }
    private ConfirmHeroRecoveryResponse Apply(AccountRecord account,EnterWorldResponse world,GetPartnerDevelopmentStateResponse partners,PartnerRecoveryPlan plan,DateTimeOffset now,string key)
    {
            var diamonds=RequireDiamonds(world,key,"before recovery");
            if(diamonds.Balance<plan.Cost)throw Reject(ResultCode.ItemNotEnough,"Partner recovery requires its actual diamond fee.");
            diamonds.Balance-=plan.Cost;
            PartnerDevelopmentService.Remove(world,partners,plan.RemovedIds);
            foreach(var id in plan.RemovedIds){account.TrainingInvestments?.Remove(id);account.PromotionInvestments?.Remove(id);}
            if(account.HeartMethods is {} methods)
            {
                var state=DLHH.Protocol.Growth.V1.GrowthState.Parser.ParseFrom(methods.State);
                var removed=state.HeartMethods.Where(x=>plan.RemovedIds.Contains(x.HeroInstanceId)).ToArray();
                foreach(var row in removed)state.HeartMethods.Remove(row);
                foreach(var id in plan.RemovedIds)methods.PreviewRetainedRows.Remove(id);
                if(removed.Length>0)methods.Sequence=checked(methods.Sequence+1);
                methods.State=state.ToByteArray();
            }
            var grants=plan.Refunds.Where(x=>x.RewardType!=1).Select(x=>new DLHH.Protocol.Resource.V1.ResourceRewardSummary{RewardType=x.RewardType,DefinitionId=x.DefinitionId,Quantity=x.Quantity}).ToArray();
            rewards.Value.Validate(grants);account.PartnerState=partners.ToByteArray();rewards.Value.Grant(account,world,now,grants);
            world.Heroes[0].BaselineChunk.Heroes.Add(plan.CreatedHeroes.Select(HeroSummary.Parser.ParseFrom));
            partners.States.Add(plan.CreatedPartners.Select(PartnerDevelopmentState.Parser.ParseFrom));
            growth.ApplyFormation(world,partners,HeartMethodService.Context(account,now));
            account.World=world.ToByteArray();account.PartnerState=partners.ToByteArray();
            var response=new ConfirmHeroRecoveryResponse{RemovedHeroInstanceIds={plan.RemovedIds},
                CreatedHeroes={plan.CreatedHeroes.Select(x=>RequireTarget(world,HeroSummary.Parser.ParseFrom(x).HeroInstanceId,key,"after recovery").Clone())},
                CurrencyBalances={world.Wallet.Baseline.Currencies.Select(x=>x.Clone())},
                ItemStacks={plan.Refunds.Where(x=>x.RewardType==4).Select(x=>x.DefinitionId).Distinct().Select(id=>new DLHH.Protocol.Inventory.V1.ItemStack{ItemId=id,
                    Quantity=RequireRow(world.Inventory.Baseline.Items.Where(item=>item.ItemId==id),key,$"after recovery refunded item {id}").Quantity})}};
            return response;
    }
    private PartnerRecoveryPlan Plan(PartnerInvestmentLedger.HistoryPrefix prefix,AccountRecord account,EnterWorldResponse world,GetPartnerDevelopmentStateResponse partners,HeroRecoveryMode mode,ulong[] ids,string version=PreviewVersion)
    {
        RequireSelection(mode,ids);
        var heroesById=PartnerDevelopmentService.IndexHeroesById(world);
        var statesById=PartnerDevelopmentService.IndexStatesById(partners.States);
        var disposable=new PartnerDevelopmentService.DisposableIndex(world);
        foreach(var id in ids)
        {
            disposable.RequireDisposable(account,id);
            if(!heroesById.TryGetValue(id,out var hero))throw Reject(ResultCode.BadPayload,"Recovery target is absent.");
            var state=PartnerDevelopmentService.GetSingleState(statesById,id);
            var definition=growth.Partners.ByDefinition(hero.HeroDefinitionId);
            if(version==BatchFeature && (mode!=HeroRecoveryMode.Rebirth || definition.Color is not (5 or 6) ||
                !PartnerDevelopmentService.Pristine(hero,state,account) ||
                PartnerInvestmentLedger.Domains(account,hero,state).Length!=0))
                throw Reject(ResultCode.RequestConflict,"批量重生仅限未培养的橙色、红色伙伴。");
            if(definition.Color<2||mode==HeroRecoveryMode.Decompose&&definition.ExperienceType==1)throw Reject(ResultCode.UnsupportedCommand,"Recovery source quality or experience-material qualification is not met.");
            if(hero.RecoveryBlocked||hero.SpecialTrainingLocked)throw Reject(ResultCode.RequestConflict,"The partner has an actual recovery lock.");
            if(mode==HeroRecoveryMode.Rebirth&&definition.Color is not(5 or 6)&&PartnerDevelopmentService.Pristine(hero,state,account))
                throw Reject(ResultCode.UnsupportedCommand,"This source partner has no cultivation to reset.");
        }

        var paid=PartnerInvestmentLedger.PrepareHistory(prefix,account,world,partners,ids);
        if(paid.Consumed.Any(x=>x.UnknownHistory.Length!=0))throw Reject(ResultCode.RequestConflict,"Recovery history is unproved: "+string.Join(";",paid.Consumed.SelectMany(x=>x.UnknownHistory)));
        var refunds=paid.Refunds.ToList();var claims=paid.Claims.ToList();var materialReturns=new List<PartnerLevelMaterialReturn>();
        var created=refunds.Where(x=>x.RewardType==1).Select(x=>x.Hero!).ToList();var states=refunds.Where(x=>x.RewardType==1).Select(x=>x.Partner!).ToList();
        foreach(var id in ids)
        {
            var hero=PartnerDevelopmentService.GetSingleHero(heroesById,id);var definition=growth.Partners.ByDefinition(hero.HeroDefinitionId);
            AddLevelRefunds(prefix,account,hero,refunds,claims,created,states,materialReturns);
            if(mode==HeroRecoveryMode.Decompose)
            {
                var value=PartnerRecoveryCatalog.Source.Value.Bodies[definition.Color];
                refunds.Add(new(61,0,value.PartnerSoul,false));refunds.Add(new(52,0,value.Coins,false));if(value.BonusItem!=0)refunds.Add(new(4,value.BonusItem,value.BonusQuantity,false));
            }
            else if(definition.FragmentId!=0&&hero.StarLevel==0)refunds.Add(new(4,definition.FragmentId,definition.FragmentsPerHero,false));
            else
            {
                var body=growth.Partners.CreateHero(hero.HeroDefinitionId,id);created.Add(body.ToByteArray());states.Add(new PartnerDevelopmentState{HeroInstanceId=id}.ToByteArray());
                refunds.Add(new(1,hero.HeroDefinitionId,1,false,body.ToByteArray(),states[^1]));
            }
        }
        if(version==BatchFeature && claims.Count!=0)throw Reject(ResultCode.RequestConflict,"有培养投入的伙伴请单人重生。");
        var restored=created.Select(HeroSummary.Parser.ParseFrom).ToArray();
        var selectedSet=ids.ToHashSet();
        if(restored.Select(x=>x.HeroInstanceId).Distinct().Count()!=restored.Length||restored.Any(x=>heroesById.ContainsKey(x.HeroInstanceId)&&!selectedSet.Contains(x.HeroInstanceId)))
            throw Reject(ResultCode.RequestConflict,"An original material instance is already owned or selected twice.");
        if(heroesById.Count-ids.Length+restored.Length>PartnerCatalog.MaximumOwnedCount)throw Reject(ResultCode.ItemResourceAtLimit,$"All exact recovery returns exceed{PartnerCatalog.MaximumOwnedCount} partner slots; nothing was consumed.");
        return new(ids,claims.ToArray(),refunds.ToArray(),created.ToArray(),states.ToArray(),mode==HeroRecoveryMode.Rebirth?PartnerRecoveryCatalog.Source.Value.RebirthCost:PartnerRecoveryCatalog.Source.Value.DecomposeCost,materialReturns.ToArray());
    }
    private void AddLevelRefunds(PartnerInvestmentLedger.HistoryPrefix history,AccountRecord account,HeroSummary target,List<PartnerPaidCost> refunds,List<PartnerInvestmentClaim> claims,List<byte[]> created,List<byte[]> states,List<PartnerLevelMaterialReturn> materialReturns)
    {
        var initial=growth.Partners.CreateHero(target.HeroDefinitionId,target.HeroInstanceId);uint level=initial.Level;ulong experience=initial.Experience;
        for(var position=0;position<history.Rows.Length;position++)
        {
            var row=history.Rows[position];var operation=row.Value;
            if(operation.PartnerRecovery is {} recovery&&recovery.AccountId==account.AccountId&&recovery.Plan.CreatedHeroes.Select(HeroSummary.Parser.ParseFrom).SingleOrDefault(x=>x.HeroInstanceId==target.HeroInstanceId) is{} restored)
            {level=restored.Level;experience=restored.Experience;continue;}
            if(operation.PartnerInvestment is not{} proof||proof.AccountId!=account.AccountId||proof.HeroInstanceId!=target.HeroInstanceId||proof.Kind!="Upgrade")continue;
            var predecessor=ReadRecoveryWorld(proof.WorldBefore,row.Key,"before upgrade");
            var before=RequireTarget(predecessor,target.HeroInstanceId,row.Key,"before upgrade");
            var after=RequireTarget(ReadRecoveryWorld(proof.WorldAfter,row.Key,"after upgrade"),target.HeroInstanceId,row.Key,"after upgrade");
            if(before.Level!=level||before.Experience!=experience)throw Reject(ResultCode.RequestConflict,"Level history has an unproved transition.");
            level=after.Level;experience=after.Experience;
            var cost=RequireRow(proof.Costs,row.Key,$"upgrade cost for partner {target.HeroInstanceId}");var used=history.Claimed(row.Key,0);
            if(used==cost.Quantity)continue;
            if(used!=0)throw new InvalidDataException("A level operation was partially settled without a source rule.");
            claims.Add(new(row.Key,0,cost.Quantity,"Refunded"));refunds.Add(cost);
            PartnerInvestmentLedger.HistoryPrefix? materialPrefix=null;
            GetPartnerDevelopmentStateResponse? predecessorPartners=null;
            ILookup<ulong,PartnerInvestmentClaim>? claimsByMaterial=null;
            foreach(var material in proof.Consumed)
            {
                if(material.UnknownHistory.Length!=0)throw Reject(ResultCode.RequestConflict,"Consumed upgrade material has unknown cultivation history.");
                var old=HeroSummary.Parser.ParseFrom(material.Hero);var returned=growth.Partners.CreateHero(old.HeroDefinitionId,old.HeroInstanceId);
                materialPrefix??=new(history.Rows[..position]);
                ValidateMaterialLevelHistory(materialPrefix.Rows,account.AccountId,old);
                var atConsumption=new AccountRecord{AccountId=account.AccountId,Username="frozen-original-material",PasswordSalt=[],PasswordHash=[],ResumeCredential=[],RegistrationId=[],RegistrationRequestHash="",
                    TrainingInvestments=material.Training is null?null:new(){[material.HeroInstanceId]=material.Training},PromotionInvestments=material.Promotion is null?null:new(){[material.HeroInstanceId]=material.Promotion},HeartMethods=material.HeartMethods};
                predecessorPartners??=GetPartnerDevelopmentStateResponse.Parser.ParseFrom(proof.PartnersBefore);
                var settled=PartnerInvestmentLedger.PrepareHistory(materialPrefix,atConsumption,predecessor,predecessorPartners,[material.HeroInstanceId]);
                if(claimsByMaterial is null)
                {
                    var operations=materialPrefix.Rows.ToDictionary(entry=>entry.Key,entry=>entry.Value,StringComparer.Ordinal);
                    claimsByMaterial=proof.Claims.ToLookup(claim=>operations[claim.OriginalOperationKey].PartnerInvestment!.HeroInstanceId);
                }
                var actualClaims=claimsByMaterial[material.HeroInstanceId].ToArray();
                if(settled.Consumed.Single().UnknownHistory.Length!=0||!JsonSerializer.SerializeToUtf8Bytes(settled.Claims).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(actualClaims)))
                    throw Reject(ResultCode.RequestConflict,"The direct material's cultivation was not completely proved and settled by its actual swallowing transaction.");
                returned.Level=old.Level;returned.Experience=old.Experience;
                // Ordinary upgrade materials are source-pristine. Cultivated EXP's nonlevel inputs were already settled by this exact Upgrade proof.
                var state=new PartnerDevelopmentState{HeroInstanceId=old.HeroInstanceId};
                created.Add(returned.ToByteArray());states.Add(state.ToByteArray());refunds.Add(new(1,old.HeroDefinitionId,1,false,returned.ToByteArray(),state.ToByteArray()));
                materialReturns.Add(new(row.Key,material,returned.ToByteArray(),state.ToByteArray(),actualClaims));
            }
        }
        if(target.Level!=level||target.Experience!=experience)throw Reject(ResultCode.RequestConflict,"Current level or experience cannot be proved by actual upgrade receipts.");
    }
    private void ValidateMaterialLevelHistory(KeyValuePair<string,OperationRecord>[] history,ulong accountId,HeroSummary target)
    {
        var expected=growth.Partners.CreateHero(target.HeroDefinitionId,target.HeroInstanceId);
        foreach(var row in history)
        {
            if(row.Value.PartnerRecovery is{} recovery&&recovery.AccountId==accountId&&recovery.Plan.CreatedHeroes.Select(HeroSummary.Parser.ParseFrom).SingleOrDefault(x=>x.HeroInstanceId==target.HeroInstanceId) is{} restored)
                {expected.Level=restored.Level;expected.Experience=restored.Experience;}
            if(row.Value.PartnerInvestment is not{} proof||proof.AccountId!=accountId||proof.HeroInstanceId!=target.HeroInstanceId||proof.Kind!="Upgrade")continue;
            var before=RequireTarget(ReadRecoveryWorld(proof.WorldBefore,row.Key,"before material upgrade"),target.HeroInstanceId,row.Key,"before material upgrade");
            var after=RequireTarget(ReadRecoveryWorld(proof.WorldAfter,row.Key,"after material upgrade"),target.HeroInstanceId,row.Key,"after material upgrade");
            if(before.Level!=expected.Level||before.Experience!=expected.Experience)throw Reject(ResultCode.RequestConflict,"A directly restored material has an unproved original level transition.");
            expected.Level=after.Level;expected.Experience=after.Experience;
        }
        if(expected.Level!=target.Level||expected.Experience!=target.Experience)throw Reject(ResultCode.RequestConflict,"A directly restored material's remaining level cultivation lacks actual payment evidence.");
    }
    private static HeroSummary[] All(EnterWorldResponse world)=>world.Heroes.SelectMany(x=>x.BaselineChunk.Heroes).ToArray();
    private static void RequireSelection(HeroRecoveryMode mode,IEnumerable<ulong> values)
    {var ids=values.ToArray();if(mode is not(HeroRecoveryMode.Decompose or HeroRecoveryMode.Rebirth)||ids.Length<1||ids.Length>(mode==HeroRecoveryMode.Rebirth?1:5)||ids.Any(x=>x<=1)||ids.Distinct().Count()!=ids.Length)throw Reject(ResultCode.BadPayload,"Recovery requires distinct owned non-protagonist IDs:1–5 decompose or one rebirth.");}
    private static HeroRecoveryReward Reward(uint type,uint definition,ulong quantity)=>new(){Kind=type==1?HeroRecoveryResourceKind.Hero:type==4?HeroRecoveryResourceKind.Item:HeroRecoveryResourceKind.Currency,DefinitionId=type is 1 or 4?definition:type==52?2u:type==95?3u:type,Quantity=quantity};
    private static HashSet<ulong> Affected(PartnerRecoveryPlan plan)=>plan.RemovedIds
        .Concat(plan.CreatedHeroes.Select(bytes=>HeroSummary.Parser.ParseFrom(bytes).HeroInstanceId)).ToHashSet();
    private static string[] OperationKeys(SaveData data,ulong accountId,PartnerRecoveryPlan plan,string version)=>version==Version
        ?data.Operations.Keys.Where(x=>x.StartsWith(accountId+"/",StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray()
        :PartnerDisposalPreviewScope.OperationKeys(data,accountId,Affected(plan));
    private static string Fingerprint(string version,AccountRecord account,EnterWorldResponse world,GetPartnerDevelopmentStateResponse partners,PartnerRecoveryPlan plan,string[] operationKeys)=>
        version==Version?LegacyFingerprint(account,world,partners,plan,operationKeys):FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(new{
            plan,Targets=PartnerDisposalPreviewScope.Targets(account,world,partners,plan.RemovedIds),Capacity=PartnerDisposalPreviewScope.OwnedCount(world),RelevantOperations=operationKeys}));
    private static string LegacyFingerprint(AccountRecord account,EnterWorldResponse world,GetPartnerDevelopmentStateResponse partners,PartnerRecoveryPlan plan,string[] operationKeys)
    {
        var removedSet=plan.RemovedIds.ToHashSet();
        return FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(new{plan,Targets=All(world).Where(x=>removedSet.Contains(x.HeroInstanceId)).Select(x=>x.ToByteArray()).ToArray(),Partners=partners.States.Where(x=>removedSet.Contains(x.HeroInstanceId)).Select(x=>x.ToByteArray()).ToArray(),Formation=world.Formation.ToByteArray(),Equipment=world.Equipment.Select(x=>x.ToByteArray()).ToArray(),Bones=world.SoulBones.Select(x=>x.ToByteArray()).ToArray(),Tools=world.SoulTools.Select(x=>x.ToByteArray()).ToArray(),Ids=All(world).Select(x=>x.HeroInstanceId).Order().ToArray(),Cultivation=CaptureCultivation(account),ExistingOperationKeys=operationKeys}));
    }
    private static PartnerRecoveryCultivation CaptureCultivation(AccountRecord account)=>JsonSerializer.Deserialize<PartnerRecoveryCultivation>(JsonSerializer.SerializeToUtf8Bytes(
        new PartnerRecoveryCultivation(account.TrainingInvestments,account.PromotionInvestments,account.HeartMethods,account.SoulCore){Forbidden=account.Forbidden}))!;
    private static AccountRecord FrozenAccount(PartnerRecoveryReceipt receipt)=>new(){AccountId=receipt.AccountId,Username="frozen-partner-recovery-source",PasswordSalt=[],PasswordHash=[],ResumeCredential=[],RegistrationId=[],RegistrationRequestHash="",
        World=receipt.WorldBefore,PartnerState=receipt.PartnersBefore,TrainingInvestments=receipt.CultivationBefore.Training,PromotionInvestments=receipt.CultivationBefore.Promotion,HeartMethods=receipt.CultivationBefore.Heart,SoulCore=receipt.CultivationBefore.Core,Forbidden=receipt.CultivationBefore.Forbidden,Titles=receipt.TitlesBefore};
    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        var history=PartnerInvestmentLedger.CurrentHistory(data);
        for(var index=0;index<history.Length;index++)
        {
            var (key,record)=history[index];if(record.PartnerRecovery is not{} saved)continue;
            // Clone only the recorded finite cultivation inputs. Never create a new signing authority or invent a receipt prefix.
            var receipt=JsonSerializer.Deserialize<PartnerRecoveryReceipt>(JsonSerializer.SerializeToUtf8Bytes(saved))!;
            var request=ConfirmHeroRecoveryRequest.Parser.ParseFrom(receipt.Request);ValidateCommitted(data,record,request.OperationId,receipt.AccountId);
            var quote=JsonSerializer.Deserialize<PartnerRecoveryPreview>(request.PreviewToken.Span[..^32])!;
            var account=FrozenAccount(receipt);var world=ReadRecoveryWorld(receipt.WorldBefore,key,"before recovery");var partners=ReadRecoveryPartners(receipt.PartnersBefore,key,"before recovery");
            var plan=Plan(new(history[..index]),account,world,partners,quote.Mode,quote.HeroIds,quote.Version);
            if(!JsonSerializer.SerializeToUtf8Bytes(plan).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(receipt.Plan))||quote.Fingerprint!=Fingerprint(quote.Version,account,world,partners,plan,receipt.AccountOperationKeysBefore))
                throw new InvalidDataException("Recovery plan differs from exact source bodies, original unpaid inputs, direct material snapshots or frozen preview.");
            var response=Apply(account,world,partners,plan,DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs),key);
            var histories=plan.CreatedHeroes.Select(HeroSummary.Parser.ParseFrom).ToDictionary(x=>x.HeroInstanceId,x=>PartnerInvestmentLedger.History(account,world,partners,x.HeroInstanceId));
            if(!response.ToByteArray().SequenceEqual(receipt.Response)||!account.World!.SequenceEqual(receipt.WorldAfter)||!account.PartnerState!.SequenceEqual(receipt.PartnersAfter)||
                !JsonSerializer.SerializeToUtf8Bytes(CaptureCultivation(account)).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(receipt.CultivationAfter))||
                !JsonSerializer.SerializeToUtf8Bytes(histories).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(receipt.HistoriesAfter)))
                throw new InvalidDataException("Recovery result differs from the actual debit/refund/instance restoration and complete attribute recomputation.");
        }
    }
    private PartnerRecoveryPreview ReadQuote(SaveData data,ulong accountId,ByteString token,DateTimeOffset now)
    {
        var bytes=token.Span;var payload=bytes[..^32];if(!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(data.TicketSigningKey,payload),bytes[^32..]))throw Reject(ResultCode.BadPayload,"Recovery preview signature is invalid.");
        var quote=JsonSerializer.Deserialize<PartnerRecoveryPreview>(payload)??throw new InvalidDataException("Authenticated recovery quote is null.");
        if(quote.Version is not(Version or PreviewVersion or BatchFeature)||quote.AccountId!=accountId||quote.ExpiresAtMs<=(ulong)now.ToUnixTimeMilliseconds())throw Reject(ResultCode.RequestConflict,"Recovery preview belongs to another account or expired.");return quote;
    }
    private ConfirmHeroRecoveryResponse Replay(SaveData data,PartnerRecoveryReceipt receipt)
    {
        var(_,world,_,_,_)=heroes.ReadRole(data,receipt.AccountId);var owned=All(world).ToDictionary(x=>x.HeroInstanceId);
        var result=ConfirmHeroRecoveryResponse.Parser.ParseFrom(receipt.Response);result.Replayed=true;
        var originallyCreated=result.CreatedHeroes.Select(x=>x.HeroInstanceId).ToArray();
        result.CreatedHeroes.Clear();result.CreatedHeroes.Add(originallyCreated.Where(owned.ContainsKey).Select(id=>owned[id].Clone()));
        result.RemovedHeroInstanceIds.Add(originallyCreated.Where(id=>!owned.ContainsKey(id)&&!result.RemovedHeroInstanceIds.Contains(id)));
        result.CurrencyBalances.Clear();result.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(x=>x.Clone()));
        foreach(var item in result.ItemStacks)item.Quantity=world.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==item.ItemId)?.Quantity??0;
        return result;
    }
    internal static void ValidateCommitted(SaveData data,OperationRecord record,ByteString operationId,ulong accountId)
    {
        var receipt=record.PartnerRecovery??throw new InvalidDataException("Partner recovery receipt is missing.");
        var request=ConfirmHeroRecoveryRequest.Parser.ParseFrom(receipt.Request);
        var response=ConfirmHeroRecoveryResponse.Parser.ParseFrom(receipt.Response);
        if(receipt.Version!=Version||receipt.AccountId!=accountId||request.OperationId!=operationId||request.PreviewToken.Length<=32||
            receipt.TokenSha256!=FormationReceiptPolicy.Hash(request.PreviewToken.ToByteArray())||record.RequestSha256!=FormationReceiptPolicy.Hash(receipt.Request)||
            !record.Response.SequenceEqual(receipt.Response)||response.Replayed)
            throw new InvalidDataException("Partner recovery identity, request or result differs from its original committed operation.");
        var token=request.PreviewToken.Span;var payload=token[..^32];
        if(!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(data.TicketSigningKey,payload),token[^32..]))
            throw new InvalidDataException("Committed partner recovery has an invalid preview signature.");
        var quote=JsonSerializer.Deserialize<PartnerRecoveryPreview>(payload)??throw new InvalidDataException("Committed recovery preview is null.");
        RequireSelection(quote.Mode,quote.HeroIds);
        if(quote.Version is not(Version or PreviewVersion or BatchFeature)||quote.AccountId!=accountId||quote.ExpiresAtMs<=(ulong)record.CommittedAtMs||
            receipt.Plan.Cost!=(quote.Mode==HeroRecoveryMode.Rebirth?PartnerRecoveryCatalog.Source.Value.RebirthCost:PartnerRecoveryCatalog.Source.Value.DecomposeCost)||!quote.HeroIds.SequenceEqual(receipt.Plan.RemovedIds)||
            !response.RemovedHeroInstanceIds.SequenceEqual(receipt.Plan.RemovedIds))
            throw new InvalidDataException("Committed partner recovery mode, fee, expiry or target selection differs from the approved preview.");
        var operationKey=$"{accountId}/185/{Convert.ToHexString(operationId.Span)}";
        var keys=receipt.AccountOperationKeysBefore;
        if(!keys.SequenceEqual(keys.Distinct().Order(StringComparer.Ordinal))||keys.Any(x=>!x.StartsWith(accountId+"/",StringComparison.Ordinal)||!data.Operations.ContainsKey(x)||x==operationKey))
            throw new InvalidDataException("Recovery preview operation cursor does not contain distinct genuine original owned operations.");
        ValidateFrozenSnapshots(receipt,operationKey);
        if(quote.Version is PreviewVersion or BatchFeature)
        {
            var affected=Affected(receipt.Plan);
            if(keys.Any(key=>!PartnerDisposalPreviewScope.Touches(key,data.Operations[key],affected)))
                throw new InvalidDataException($"Partner recovery receipt {operationKey} contains an unrelated quote operation.");
        }
        foreach(var claim in receipt.Plan.Claims)
        {
            if(claim.Disposition!="Refunded"||claim.Quantity==0||!data.Operations.TryGetValue(claim.OriginalOperationKey,out var original)||
                original.PartnerInvestment is not{} paid||paid.AccountId!=accountId||!receipt.Plan.RemovedIds.Contains(paid.HeroInstanceId)||
                claim.CostIndex<0||claim.CostIndex>=paid.Costs.Length||
                !paid.Costs[claim.CostIndex].Refundable&&paid.Kind!="Upgrade")
                throw new InvalidDataException("Partner recovery refund has no owned actual cultivation or level cost.");
        }
    }
    private static CommandRejectedException Reject(ResultCode code,string message)=>new(code,message);
}
