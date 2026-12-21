using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record PartnerPaidCost(uint RewardType,uint DefinitionId,ulong Quantity,bool Refundable,
    byte[]? Hero=null,byte[]? Partner=null);
public sealed record PartnerInvestmentClaim(string OriginalOperationKey,int CostIndex,ulong Quantity,string Disposition);
public sealed record PartnerConsumedSnapshot(ulong HeroInstanceId,byte[] Hero,byte[] Partner,
    TrainingInvestment? Training,PromotionInvestment? Promotion,string[] UnknownHistory,HeartMethodProgress? HeartMethods=null);
public sealed record PartnerInvestmentProof(string Version,ulong AccountId,ulong HeroInstanceId,string Kind,string SourceRule,
    byte[] WorldBefore,byte[] WorldAfter,byte[] PartnersBefore,byte[] PartnersAfter,PartnerPaidCost[] Costs,
    PartnerInvestmentClaim[] Claims,PartnerConsumedSnapshot[] Consumed,string[] UnknownHistory,
    string HistoryBefore,string? HistoryAfter,string[] ExistingCultivationBefore);
public sealed record PartnerInvestmentCapture(ulong AccountId,ulong HeroInstanceId,byte[] World,byte[] Partners,
    string HistoryBefore,string[] ExistingCultivationBefore)
{
    internal uint ClearedDestinyDay { get; init; }
    internal byte[]? ClearedDestinyProjection { get; init; }
}
public sealed record PartnerRefundPlan(PartnerInvestmentClaim[] Claims,PartnerPaidCost[] Refunds,PartnerConsumedSnapshot[] Consumed);

// This is an extension of the existing independently anchored receipt registry, not another payment or signing system.
public static class PartnerInvestmentLedger
{
    public const string Version="partner-investment-proof-v3";
    public const string DevelopmentSource="07AA8F8EFD7B94337315EDA93D4C2EC16356ADBADC35BA88913C19D199EAB430";
    public static PartnerInvestmentCapture Capture(AccountRecord account,ulong heroId,EnterWorldResponse world,GetPartnerDevelopmentStateResponse partners)
    {
        var hero = PartnerDevelopmentService.GetSingleHero(PartnerDevelopmentService.IndexHeroesById(world), heroId);
        var state = PartnerDevelopmentService.GetSingleState(PartnerDevelopmentService.IndexStatesById(partners.States), heroId);
        var history = ObserveHistory(account, hero, state);
        return new(account.AccountId,heroId,world.ToByteArray(),partners.ToByteArray(),history.Hash,Domains(account,hero,state))
        { ClearedDestinyDay = history.ClearedDay, ClearedDestinyProjection = history.ClearedProjection };
    }

    public static void Seal(SaveData data,string key,PartnerInvestmentCapture capture,string kind,string sourceRule,
        PartnerInvestmentClaim[]? claims=null,PartnerConsumedSnapshot[]? consumed=null,PartnerPaidCost[]? exactCosts=null)
    {
        var operation=data.Operations[key];
        if(operation.PartnerInvestment is not null)throw new InvalidDataException("Partner investment cannot overwrite an existing proof.");
        var account=data.Accounts.Single(x=>x.AccountId==capture.AccountId);
        var before=EnterWorldResponse.Parser.ParseFrom(capture.World);var after=EnterWorldResponse.Parser.ParseFrom(account.World);
        var beforePartners=GetPartnerDevelopmentStateResponse.Parser.ParseFrom(capture.Partners);
        var afterPartners=GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState);
        var costs=exactCosts??Debits(before,after,capture.HeroInstanceId,beforePartners,kind is not ("Upgrade" or "Sell" or HeroMirrorService.Kind));
        var afterHeroesById = PartnerDevelopmentService.IndexHeroesById(after);
        var historyAfter = afterHeroesById.TryGetValue(capture.HeroInstanceId, out var afterHero)
            ? History(account, afterHero, PartnerDevelopmentService.GetSingleState(PartnerDevelopmentService.IndexStatesById(afterPartners.States), capture.HeroInstanceId))
            : null;
        operation.PartnerInvestment=new(Version,capture.AccountId,capture.HeroInstanceId,kind,sourceRule,capture.World,account.World!,
            capture.Partners,account.PartnerState!,costs,claims??[],consumed??[],
            UnknownHistory(CurrentHistory(data), capture.AccountId, capture.HeroInstanceId, capture.ExistingCultivationBefore,
                (capture.HistoryBefore, capture.ClearedDestinyDay, capture.ClearedDestinyProjection)),
            capture.HistoryBefore,historyAfter,capture.ExistingCultivationBefore);
        ValidateProof(data,key,operation);
        FormationReceiptPolicy.AddCurrent(data,key,operation);
    }

    public static PartnerRefundPlan Prepare(SaveData data,AccountRecord account,EnterWorldResponse world,
        GetPartnerDevelopmentStateResponse partners,IEnumerable<ulong> heroIds)
    {
        FormationReceiptPolicy.RequireCurrent(data);
        return PrepareHistory(new HistoryPrefix(CurrentHistory(data)),account,world,partners,heroIds);
    }

    internal static KeyValuePair<string,OperationRecord>[] CurrentHistory(SaveData data)=>
        data.FormationReceiptAudit!.CurrentReceipts.Select(x=>new KeyValuePair<string,OperationRecord>(x.OperationKey,data.Operations[x.OperationKey])).ToArray();

    // Only one exact prefix of the authenticated append order can feed these indexes.
    internal sealed class HistoryPrefix(KeyValuePair<string,OperationRecord>[] rows)
    {
        internal KeyValuePair<string,OperationRecord>[] Rows { get; }=rows;
        private ILookup<(string Key,int Index),ulong>? claimed;
        private ILookup<(ulong Account,ulong Hero),(KeyValuePair<string,OperationRecord> Row,int Index)>? investments;
        internal ulong Claimed(string key,int index)
        {
            claimed??=Rows.SelectMany(row=>Claims(row.Value)).ToLookup(claim=>(Key:claim.OriginalOperationKey,Index:claim.CostIndex),claim=>claim.Quantity);
            return claimed[(key,index)].Aggregate(0uL,(sum,quantity)=>checked(sum+quantity));
        }
        internal IEnumerable<KeyValuePair<string,OperationRecord>> InvestmentsFor(ulong accountId,ulong[] ids)
        {
            var lookup=investments??=Rows.Select((row,index)=>(Row:row,Index:index)).Where(entry=>entry.Row.Value.PartnerInvestment is not null)
                .ToLookup(entry=>(Account:entry.Row.Value.PartnerInvestment!.AccountId,Hero:entry.Row.Value.PartnerInvestment!.HeroInstanceId));
            return ids.Distinct().SelectMany(id=>lookup[(accountId,id)]).OrderBy(entry=>entry.Index).Select(entry=>entry.Row);
        }
    }
    internal static PartnerRefundPlan PrepareHistory(HistoryPrefix history,AccountRecord account,
        EnterWorldResponse world,GetPartnerDevelopmentStateResponse partners,IEnumerable<ulong> heroIds)
    {
        var ids=heroIds.ToArray();var claims=new List<PartnerInvestmentClaim>();var refunds=new List<PartnerPaidCost>();
        foreach(var (key,record) in history.InvestmentsFor(account.AccountId,ids))
        {
            var proof=record.PartnerInvestment!;
            for(var index=0;index<proof.Costs.Length;index++)
            {
                var cost=proof.Costs[index];if(!cost.Refundable)continue;
                var used=history.Claimed(key,index);var remaining=checked(cost.Quantity-used);if(remaining==0)continue;
                claims.Add(new(key,index,remaining,"Refunded"));refunds.Add(cost with{Quantity=remaining});
            }
        }
        var heroesById=PartnerDevelopmentService.IndexHeroesById(world);
        var statesById=PartnerDevelopmentService.IndexStatesById(partners.States);
        var snapshots=ids.Select(id=>
        {
            var hero=PartnerDevelopmentService.GetSingleHero(heroesById,id);var partner=PartnerDevelopmentService.GetSingleState(statesById,id);
            return new PartnerConsumedSnapshot(id,hero.ToByteArray(),partner.ToByteArray(),
                account.TrainingInvestments?.GetValueOrDefault(id),account.PromotionInvestments?.GetValueOrDefault(id),
                UnknownHistory(history.Rows, account.AccountId, id, Domains(account,hero,partner), ObserveHistory(account, hero, partner)),
                account.HeartMethods);
        }).ToArray();
        var restored=refunds.Where(x=>x.RewardType==1).Select(x=>HeroSummary.Parser.ParseFrom(x.Hero)).ToArray();
        if(restored.Select(x=>x.HeroInstanceId).Distinct().Count()!=restored.Length || restored.Any(x=>heroesById.ContainsKey(x.HeroInstanceId)))
            throw new InvalidDataException("An exact originally consumed partner instance is already owned or claimed twice.");
        if(heroesById.Count-ids.Length+restored.Length>PartnerCatalog.MaximumOwnedCount)
            throw new CommandRejectedException(ResultCode.ItemResourceAtLimit,$"The exact original-instance refund would exceed the{PartnerCatalog.MaximumOwnedCount} partner capacity; nothing was consumed.");
        return new(claims.ToArray(),refunds.ToArray(),snapshots);
    }

    public static void Apply(AccountRecord account,EnterWorldResponse world,GetPartnerDevelopmentStateResponse partners,PartnerRefundPlan plan)
    {
        foreach(var cost in plan.Refunds)
        {
            if(cost.RewardType==1)
            {
                world.Heroes[0].BaselineChunk.Heroes.Add(HeroSummary.Parser.ParseFrom(cost.Hero));
                partners.States.Add(PartnerDevelopmentState.Parser.ParseFrom(cost.Partner));
            }
            else if(cost.RewardType==4)
            {
                var item=world.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==cost.DefinitionId);
                if(item is null){item=new ItemStack{ItemId=cost.DefinitionId};world.Inventory.Baseline.Items.Add(item);}
                item.Quantity=checked(item.Quantity+cost.Quantity);
            }
            else
            {
                var currency=cost.RewardType==52?2u:cost.RewardType==95?3u:cost.RewardType;
                var row=world.Wallet.Baseline.Currencies.Single(x=>x.CurrencyId==currency);
                row.Balance=checked(row.Balance+cost.Quantity);
            }
        }
        foreach(var snapshot in plan.Consumed)
        {
            account.TrainingInvestments?.Remove(snapshot.HeroInstanceId);
            account.PromotionInvestments?.Remove(snapshot.HeroInstanceId);
        }
    }

    // Other lifecycle actions use exact per-component claims; e.g. reset returns materials and permanently closes its nonreturned coins.
    public static PartnerInvestmentClaim[] Outstanding(SaveData data,ulong accountId,ulong heroId,string kind,
        Func<PartnerPaidCost,string> disposition)
    {
        FormationReceiptPolicy.RequireCurrent(data);
        return data.Operations.Where(x=>x.Value.PartnerInvestment is { } p && p.AccountId==accountId && p.HeroInstanceId==heroId && p.Kind==kind)
        .SelectMany(x=>x.Value.PartnerInvestment!.Costs.Select((cost,index)=>(cost,index)).Where(x=>x.cost.Refundable)
            .Select(y=>new PartnerInvestmentClaim(x.Key,y.index,checked(y.cost.Quantity-Claimed(data,x.Key,y.index)),disposition(y.cost))))
        .Where(x=>x.Quantity>0).ToArray();
    }

    internal static void Validate(SaveData data)
    {
        if(data.Operations.Values.Any(x=>x.ReceiptFormat==FormationReceiptPolicy.PartnerRefundFormat&&x.PartnerInvestment is null))
            throw new InvalidDataException("A new refund-capable partner operation has no real independently anchored investment proof.");
        var recoveryTokens=new Dictionary<(ulong Owner,string TokenSha),string>();
        foreach(var (key,record) in data.Operations)
        {
            if(record.PartnerInvestment is not null)
            {
                // Even a disposal reads another operation only through its claims; current ownership is always checked below.
                var recordLocal = record.PartnerInvestment is { Claims.Length: 0 };
                if (!recordLocal || !SoulCoreContextAuditCache.IsVerifiedPartnerProof(data, key, record))
                {
                    ValidateProof(data,key,record);
                    if (recordLocal) SoulCoreContextAuditCache.RememberPartnerProof(data, key, record);
                }
            }
            if(record.PartnerRecovery is { } recovery&&!recoveryTokens.TryAdd((recovery.AccountId,recovery.TokenSha256),key))
                throw new InvalidDataException("Partner recovery preview was committed more than once for its actual owner.");
        }
        ILookup<(string Key,int Index),ulong>? claimsByCost=null;
        foreach(var (key,record) in data.Operations.Where(x=>x.Value.PartnerInvestment is not null))
            for(var index=0;index<record.PartnerInvestment!.Costs.Length;index++)
            {
                claimsByCost??=data.Operations.Values.SelectMany(Claims).ToLookup(claim=>(Key:claim.OriginalOperationKey,Index:claim.CostIndex),claim=>claim.Quantity);
                var claimed=claimsByCost[(key,index)].Aggregate(0uL,(sum,quantity)=>checked(sum+quantity));
                if(claimed>record.PartnerInvestment.Costs[index].Quantity)throw new InvalidDataException("Partner investment component was returned or closed more than once.");
            }
        ValidateCurrentOwnership(data);
        ActivityReceiptReadIndex.RecordPartnerRecovery(data,recoveryTokens);
    }

    private static void ValidateCurrentOwnership(SaveData data)
    {
        var expected=new Dictionary<(ulong AccountId,ulong HeroId),bool>();
        // Only the independently signed registry supplies chronological lifecycle evidence.
        foreach(var entry in data.FormationReceiptAudit?.CurrentReceipts??[])
        {
            if(data.Operations[entry.OperationKey].PartnerRecovery is {} recovery)
            {
                foreach(var id in recovery.Plan.RemovedIds)expected[(recovery.AccountId,id)]=false;
                foreach(var bytes in recovery.Plan.CreatedHeroes)expected[(recovery.AccountId,HeroSummary.Parser.ParseFrom(bytes).HeroInstanceId)]=true;
            }
            var proof=data.Operations[entry.OperationKey].PartnerInvestment;if(proof is null)continue;
            foreach(var snapshot in proof.Consumed)expected[(proof.AccountId,snapshot.HeroInstanceId)]=false;
            foreach(var cost in proof.Costs.Where(x=>x.RewardType==1))
                expected[(proof.AccountId,HeroSummary.Parser.ParseFrom(cost.Hero).HeroInstanceId)]=false;
            foreach(var claim in proof.Claims.Where(x=>x.Disposition=="Refunded"))
            {
                var cost=data.Operations[claim.OriginalOperationKey].PartnerInvestment!.Costs[claim.CostIndex];
                if(cost.RewardType==1)expected[(proof.AccountId,HeroSummary.Parser.ParseFrom(cost.Hero).HeroInstanceId)]=true;
            }
            expected[(proof.AccountId,proof.HeroInstanceId)]=proof.HistoryAfter is not null;
        }
        var ownedByAccount=new Dictionary<ulong,HashSet<ulong>>();
        foreach(var ((accountId,heroId),owned) in expected)
        {
            if(!ownedByAccount.TryGetValue(accountId,out var ownedIds))
            {
                if(data.Accounts.SingleOrDefault(x=>x.AccountId==accountId) is not { World: { } world })
                    throw new InvalidDataException($"Protected partner {accountId}/{heroId} ownership audit requires its saved account world.");
                ownedIds=All(EnterWorldResponse.Parser.ParseFrom(world)).Select(x=>x.HeroInstanceId).ToHashSet();
                ownedByAccount.Add(accountId,ownedIds);
            }
            var current=ownedIds.Contains(heroId);
            if(current!=owned)throw new InvalidDataException($"Protected partner{accountId}/{heroId} current ownership differs from its exact signed consumption/restoration chronology.");
        }
    }

    private static void ValidateProof(SaveData data,string key,OperationRecord record)
    {
        var proof=record.PartnerInvestment??throw new InvalidDataException("Partner proof is missing.");
        var parts=key.Split('/');
        if(proof.Version!=Version || parts.Length!=3 || parts[0]!=proof.AccountId.ToString(CultureInfo.InvariantCulture) || proof.HeroInstanceId<=1 ||
            string.IsNullOrWhiteSpace(proof.Kind)||string.IsNullOrWhiteSpace(proof.SourceRule)||proof.Costs is null||proof.Claims is null||proof.Consumed is null||proof.UnknownHistory is null||
            proof.ExistingCultivationBefore is null||proof.HistoryBefore is not{Length:64}||!proof.HistoryBefore.All(char.IsAsciiHexDigit)||
            proof.HistoryAfter is not null&&(proof.HistoryAfter.Length!=64||!proof.HistoryAfter.All(char.IsAsciiHexDigit)))
            throw new InvalidDataException("Partner investment proof identity, source or version is invalid.");
        var before=EnterWorldResponse.Parser.ParseFrom(proof.WorldBefore);var after=EnterWorldResponse.Parser.ParseFrom(proof.WorldAfter);
        var partners=GetPartnerDevelopmentStateResponse.Parser.ParseFrom(proof.PartnersBefore);
        _=GetPartnerDevelopmentStateResponse.Parser.ParseFrom(proof.PartnersAfter);
        if(!All(before).Any(x=>x.HeroInstanceId==proof.HeroInstanceId))throw new InvalidDataException("Partner proof target was not actually owned before its transaction.");
        var expectedSource=proof.Kind switch
        {
            PartnerStarService.Kind=>PartnerStarService.Version,PartnerStarRetirement.Kind=>PartnerStarRetirement.Version,HeroMirrorService.Kind=>HeroMirrorService.Version,
            HeroAwakeningService.ResetKind=>HeroAwakeningService.ResetVersion,
            "FengshenResetConfirm"=>PartnerDevelopmentService.FengshenResetFormat,
            "SoulStarUpgrade" or "SoulStarUpgradeLevel" or "SoulGridUpgrade" or "SoulGridWash"=>SoulDevelopmentService.InvestmentSource(record.Response),
            "Destiny" or "Breakthrough" or "FengshenUpgrade" or "AwakeningEquip" or "AwakeningAdvance" or "Upgrade" or "Sell"=>DevelopmentSource,
            "TrainingPropose" or "TrainingConfirm"=>TrainingCatalog.SourceSha256,
            "PromotionTalentUpgrade" or "PromotionResetConfirm"=>PromotionCatalog.SourceSha256,
            "HeartMethodOpen" or "HeartMethodUpgrade" or "HeartMethodBreakthrough" or "HeartMethodWash" or "HeartMethodWashPreview" or "HeartMethodWashReplace" or "HeartMethodWashDiscard" or "HeartMethodAutoWash" or "HeartMethodSwitchAttributes"=>HeartMethodCatalog.SourceSha256,
            "SoulSpiritUpgrade" or "SoulSpiritReset"=>"banxia-soul-spirit-gold-v1",
            SoulSpiritService.BatchKind=>SoulSpiritService.BatchFormat,
            _=>throw new InvalidDataException("Partner proof declares an unsupported cultivation kind.")
        };
        var expectedCommand=proof.Kind switch {PartnerStarService.Kind or PartnerStarRetirement.Kind or HeroAwakeningService.ResetKind or SoulSpiritService.BatchKind=>"259",HeroMirrorService.Kind=>"190","Destiny"=>"35","Breakthrough"=>"73","AwakeningEquip"=>"111","AwakeningAdvance"=>"115","HeartMethodOpen"=>"223",_ when proof.Kind.StartsWith("HeartMethod",StringComparison.Ordinal)=>"224",_=>"228"};
        if(proof.SourceRule!=expectedSource||parts[1]!=expectedCommand)throw new InvalidDataException("Partner proof source rule or command differs from its actual domain.");
        if(before.Profile.Baseline.Role.PlayerId!=proof.AccountId||after.Profile.Baseline.Role.PlayerId!=proof.AccountId)
            throw new InvalidDataException("Partner proof world belongs to a different account.");
        if (proof.Kind == PartnerStarRetirement.Kind) PartnerStarRetirement.Validate(key, record);
        else ValidateActor(record,proof,expectedCommand);
        if(proof.Kind is not ("Upgrade" or "Sell"))
        {
            var actual=Debits(before,after,proof.HeroInstanceId,partners,proof.Kind is not ("SoulSpiritReset" or "FengshenResetConfirm" or HeroMirrorService.Kind or HeroAwakeningService.ResetKind));
            if(!JsonSerializer.SerializeToUtf8Bytes(actual).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(proof.Costs)))
                throw new InvalidDataException("Partner proof costs differ from the actual original debit and consumed-instance snapshots.");
            if(proof.Kind is ("SoulSpiritReset" or "FengshenResetConfirm") && (proof.Costs.Length!=1||proof.Costs[0]!=new PartnerPaidCost(95,0,1000,false)))
                throw new InvalidDataException("Soul-spirit reset service fee differs from its approved1000-diamond nonrefundable contract.");
        }
        foreach(var cost in proof.Costs)
        {
            if(cost.Quantity==0||cost.RewardType==4&&cost.DefinitionId==0||cost.RewardType!=4&&cost.RewardType!=1&&cost.DefinitionId!=0||
                cost.RewardType is not (1 or 4 or 5 or 8 or 52 or 58 or 59 or 60 or 61 or 62 or 84 or 95))
                throw new InvalidDataException("Partner proof contains an invalid actual paid resource.");
            if(cost.RewardType==1)
            {
                var hero=HeroSummary.Parser.ParseFrom(cost.Hero);var state=PartnerDevelopmentState.Parser.ParseFrom(cost.Partner);
                if(cost.Quantity!=1||hero.HeroInstanceId<=1||hero.HeroInstanceId!=state.HeroInstanceId||hero.HeroDefinitionId!=cost.DefinitionId)
                    throw new InvalidDataException("Original partner-material refund lacks its exact identity and state.");
            }
            else if(cost.Hero is not null||cost.Partner is not null)throw new InvalidDataException("A stack/currency cost contains an unrelated partner snapshot.");
        }
        foreach(var claim in proof.Claims)
        {
            if(claim.Quantity==0||claim.Disposition is not ("Refunded" or "ConsumedWithoutRefund")||
                !data.Operations.TryGetValue(claim.OriginalOperationKey,out var original)||original.PartnerInvestment is not { } paid||
                paid.AccountId!=proof.AccountId||claim.CostIndex<0||claim.CostIndex>=paid.Costs.Length||!paid.Costs[claim.CostIndex].Refundable||
                claim.OriginalOperationKey==key)
                throw new InvalidDataException("Partner refund claim has no genuine unreturned owned cost component.");
            if(proof.Kind is "Upgrade" or "Sell" && !proof.Consumed.Any(x=>x.HeroInstanceId==paid.HeroInstanceId) ||
                proof.Kind is not ("Upgrade" or "Sell") && paid.HeroInstanceId!=proof.HeroInstanceId)
                throw new InvalidDataException("Partner refund claim was moved to a different consumed or reset instance.");
        }
        if(proof.Kind is "Upgrade" or "Sell")ValidateDisposal(data,record,proof,before,after,partners);if(proof.Kind==HeroMirrorService.Kind)HeroMirrorService.ValidateProof(proof);
    }

    private static void ValidateActor(OperationRecord record,PartnerInvestmentProof proof,string command)
    {
        ulong actor;
        if(command=="259")
        {
            if (proof.Kind == HeroAwakeningService.ResetKind) actor = HeroAwakeningService.ValidateResetActor(record);
            else if (proof.Kind == SoulSpiritService.BatchKind) actor = SoulSpiritService.ValidateBatchActor(record);
            else
            {
                var receipt=JsonSerializer.Deserialize<PartnerStarReceipt>(record.Response)??throw new InvalidDataException("Partner star receipt is null.");
                actor=PartnerStarService.Parse(Dlhh.FeatureView.V1.ExecuteFeatureActionRequest.Parser.ParseFrom(receipt.Request)).Id;
            }
        }
        else if(command is "35" or "73" or "228" or "223" or "224")
        {
            using var document=JsonDocument.Parse(record.Response);var root=document.RootElement;
            if(command=="35")actor=DLHH.Protocol.HeroDestiny.V1.AdvanceHeroDestinyResponse.Parser.ParseFrom(root.GetProperty("Response").GetBytesFromBase64()).Hero.HeroInstanceId;
            else if(command=="73")actor=DLHH.Protocol.HeroBreakthrough.V1.BreakthroughHeroRequest.Parser.ParseFrom(root.GetProperty("Request").GetBytesFromBase64()).HeroInstanceId;
            else if(command=="223")actor=DLHH.Protocol.Growth.V1.GetGrowthStateRequest.Parser.ParseFrom(root.GetProperty("Request").GetBytesFromBase64()).HeroInstanceId;
            else if(command=="224")actor=DLHH.Protocol.Growth.V1.ExecuteGrowthActionRequest.Parser.ParseFrom(root.GetProperty("Request").GetBytesFromBase64()).HeroInstanceId;
            else if(root.TryGetProperty("Request",out var requestBytes))
            {
                var request=ExecutePartnerDevelopmentRequest.Parser.ParseFrom(requestBytes.GetBytesFromBase64());
                actor=proof.Kind=="Sell"?request.TargetHeroInstanceIds.First():request.HeroInstanceId;
                if(proof.Kind is not("SoulSpiritUpgrade" or "SoulSpiritReset")&&request.Action.ToString()!=proof.Kind)
                    throw new InvalidDataException("Partner proof kind differs from its genuine original request action.");
            }
            else
            {
                var response=ExecutePartnerDevelopmentResponse.Parser.ParseFrom(root.GetProperty("Response").GetBytesFromBase64());
                actor=response.HeroUpserts.Single().HeroInstanceId;
                if(response.Action.ToString()!=proof.Kind)throw new InvalidDataException("Soul proof kind differs from its genuine response action.");
            }
        }
        else if(command=="190")actor=DLHH.Protocol.HeroMirror.V1.ConfirmHeroMirrorResponse.Parser.ParseFrom(record.Response).Hero.HeroInstanceId;else if(command=="111")actor=DLHH.Protocol.Awakening.V1.EquipHeroAwakeningSlotResponse.Parser.ParseFrom(record.Response).Mutation.Hero.HeroInstanceId;
        else actor=DLHH.Protocol.Awakening.V1.AdvanceHeroAwakeningResponse.Parser.ParseFrom(record.Response).Mutation.Hero.HeroInstanceId;
        if(actor!=proof.HeroInstanceId)throw new InvalidDataException("Partner investment was moved from the actual source actor to another instance.");
    }

    private static void ValidateDisposal(SaveData data,OperationRecord record,PartnerInvestmentProof proof,EnterWorldResponse before,
        EnterWorldResponse after,GetPartnerDevelopmentStateResponse partners)
    {
        using var document=JsonDocument.Parse(record.Response);
        var response=ExecutePartnerDevelopmentResponse.Parser.ParseFrom(document.RootElement.GetProperty("Response").GetBytesFromBase64());
        if(!response.RemovedHeroInstanceIds.SequenceEqual(proof.Consumed.Select(x=>x.HeroInstanceId))||proof.Consumed.Select(x=>x.HeroInstanceId).Distinct().Count()!=proof.Consumed.Length)
            throw new InvalidDataException("Disposal proof does not freeze every actually removed instance exactly once.");
        var beforeById=PartnerDevelopmentService.IndexHeroesById(before);
        var partnersById=PartnerDevelopmentService.IndexStatesById(partners.States);
        var afterById=PartnerDevelopmentService.IndexHeroesById(after);
        foreach(var snapshot in proof.Consumed)
        {
            if(!PartnerDevelopmentService.GetSingleHero(beforeById,snapshot.HeroInstanceId).ToByteArray().SequenceEqual(snapshot.Hero)||
                !PartnerDevelopmentService.GetSingleState(partnersById,snapshot.HeroInstanceId).ToByteArray().SequenceEqual(snapshot.Partner)||
                afterById.ContainsKey(snapshot.HeroInstanceId))throw new InvalidDataException("Disposal frozen identity/state differs from its exact owned original or remains owned.");
        }
        if(proof.Kind=="Sell"&&proof.Costs.Length!=0||proof.Kind=="Upgrade"&&
            (proof.Costs.Length!=1||proof.Costs[0]!=new PartnerPaidCost(52,0,response.ExperienceGained,false)))
            throw new InvalidDataException("Level upgrade costs must stay sourceEXP-only and nonrefundable; sale cannot invent a service fee.");
        var refunds=proof.Claims.Where(x=>x.Disposition=="Refunded").Select(x=>
        {var cost=data.Operations[x.OriginalOperationKey].PartnerInvestment!.Costs[x.CostIndex];return cost with{Quantity=x.Quantity};}).ToArray();
        var quoted=response.ResetRefunds.GroupBy(x=>(x.RewardType,x.DefinitionId)).ToDictionary(x=>x.Key,x=>x.Aggregate(0uL,(sum,row)=>checked(sum+row.Quantity)));
        var actual=refunds.GroupBy(x=>(x.RewardType,x.DefinitionId)).ToDictionary(x=>x.Key,x=>x.Aggregate(0uL,(sum,row)=>checked(sum+row.Quantity)));
        if(quoted.Count!=actual.Count||quoted.Any(x=>!actual.TryGetValue(x.Key,out var amount)||amount!=x.Value))throw new InvalidDataException("Displayed actual refunds differ from the exact unreturned source cost components.");
        var beforeItems=before.Inventory.Baseline.Items.ToLookup(x=>x.ItemId);
        var afterItems=after.Inventory.Baseline.Items.ToLookup(x=>x.ItemId);
        foreach(var id in before.Inventory.Baseline.Items.Concat(after.Inventory.Baseline.Items).Select(x=>x.ItemId).Distinct())
        {
            var previous=beforeItems[id].SingleOrDefault(x=>x.ItemId==id)?.Quantity??0;var current=afterItems[id].SingleOrDefault(x=>x.ItemId==id)?.Quantity??0;
            if(current!=checked(previous+actual.GetValueOrDefault((4u,id))))throw new InvalidDataException("Disposal item refund differs from the actual original cost; another item was debited or invented.");
        }
        foreach(var id in before.Wallet.Baseline.Currencies.Concat(after.Wallet.Baseline.Currencies).Select(x=>x.CurrencyId).Distinct())
        {
            var previous=before.Wallet.Baseline.Currencies.SingleOrDefault(x=>x.CurrencyId==id)?.Balance??0;var current=after.Wallet.Baseline.Currencies.SingleOrDefault(x=>x.CurrencyId==id)?.Balance??0;
            var type=id==2?52u:id==3?95u:id;
            var credit=actual.GetValueOrDefault((type,0u));var debit=proof.Kind=="Upgrade"&&id==2?response.ExperienceGained:0uL;
            if(proof.Kind=="Sell"&&id==2)credit=checked(credit+response.Rewards.Single(x=>x.RewardType==52).Quantity);
            if(current!=checked(previous-debit+credit))throw new InvalidDataException("Disposal currency credit/debit differs from sourceEXP and exact true refunds.");
        }
    }
    private static PartnerPaidCost[] Debits(EnterWorldResponse before,EnterWorldResponse after,ulong heroId,GetPartnerDevelopmentStateResponse partners,bool refundable)
    {
        var result=new List<PartnerPaidCost>();
        ILookup<uint,ItemStack>? items=null;
        foreach(var old in before.Inventory.Baseline.Items.OrderBy(x=>x.ItemId))
        {
            items??=after.Inventory.Baseline.Items.ToLookup(x=>x.ItemId);
            var current=items[old.ItemId].SingleOrDefault(x=>x.ItemId==old.ItemId)?.Quantity??0;
            if(current<old.Quantity)result.Add(new(4,old.ItemId,old.Quantity-current,refundable));
        }
        foreach(var old in before.Wallet.Baseline.Currencies.OrderBy(x=>x.CurrencyId))
        {
            var current=after.Wallet.Baseline.Currencies.SingleOrDefault(x=>x.CurrencyId==old.CurrencyId)?.Balance??0;
            if(current<old.Balance)result.Add(new(old.CurrencyId==2?52u:old.CurrencyId==3?95u:old.CurrencyId,0,old.Balance-current,refundable));
        }
        var afterHeroIds=All(after).Select(x=>x.HeroInstanceId).ToHashSet();
        var removedHeroes=All(before).Where(x=>x.HeroInstanceId!=heroId&&!afterHeroIds.Contains(x.HeroInstanceId)).OrderBy(x=>x.HeroInstanceId).ToArray();
        if(removedHeroes.Length>0)
        {
            var partnersById=PartnerDevelopmentService.IndexStatesById(partners.States);
            foreach(var hero in removedHeroes)
                result.Add(new(1,hero.HeroDefinitionId,1,refundable,hero.ToByteArray(),PartnerDevelopmentService.GetSingleState(partnersById,hero.HeroInstanceId).ToByteArray()));
        }
        return result.ToArray();
    }
    public static ulong ClaimedAmount(SaveData data,string key,int index)=>Claimed(data,key,index);
    private static ulong Claimed(SaveData data,string key,int index)=>data.Operations.Values
        .SelectMany(Claims).Where(x=>x.OriginalOperationKey==key&&x.CostIndex==index).Aggregate(0uL,(sum,x)=>checked(sum+x.Quantity));
    private static PartnerInvestmentClaim[] Claims(OperationRecord operation)=>
        operation.PartnerInvestment?.Claims??operation.PartnerRecovery?.Plan.Claims??[];
    private static string[] UnknownHistory(KeyValuePair<string,OperationRecord>[] entries,ulong accountId,ulong id,string[] currentDomains,
        (string Hash, uint ClearedDay, byte[]? ClearedProjection) current)
    {
        // The audit's signed append order is authoritative; dictionary order is not historical evidence.
        var history=entries.Select(x=>x.Value).ToArray();
        var lastReset=Array.FindLastIndex(history,operation=>operation.PartnerRecovery is {} recovery&&recovery.AccountId==accountId&&recovery.HistoriesAfter.ContainsKey(id));
        var prior=history.Skip(lastReset+1).Select(operation=>operation.PartnerInvestment)
            .Where(proof=>proof is not null&&proof.AccountId==accountId&&proof.HeroInstanceId==id).Select(proof=>proof!).ToArray();
        if(prior.Length==0)
        {
            if (lastReset >= 0)
            {
                var recovery = history[lastReset].PartnerRecovery!;
                return MatchesHistory(recovery.HistoriesAfter[id], recovery.WorldAfter, id, current)
                    ? [] : ["cultivation-history:unprotected-transition-after-restoration"];
            }
            return currentDomains.Select(domain=>domain+":historical-cost-unproven").Order(StringComparer.Ordinal).ToArray();
        }
        var result=prior.SelectMany(proof=>proof.UnknownHistory).ToList();
        if (!MatchesHistory(prior[^1].HistoryAfter, prior[^1].WorldAfter, id, current))
        {
            result.Add("cultivation-history:unprotected-transition");
            result.AddRange(currentDomains.Select(domain=>domain+":historical-cost-unproven"));
        }
        return result.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }
    private static bool MatchesHistory(string? expected, byte[] signedWorld, ulong id,
        (string Hash, uint ClearedDay, byte[]? ClearedProjection) current)
    {
        if (expected == current.Hash) return true;
        if (expected is null || current.ClearedProjection is null) return false;
        var prior = All(EnterWorldResponse.Parser.ParseFrom(signedWorld)).Single(x => x.HeroInstanceId == id);
        if (prior.DestinyProgress == 0 || !HeroDestinyService.IsBusinessDay(prior.DestinyDay) || prior.DestinyDay >= current.ClearedDay)
            return false;

        // Only the expired progress may differ from the last signed cultivation snapshot.
        var projection = JsonNode.Parse(current.ClearedProjection)!.AsObject();
        projection["DestinyProgress"] = prior.DestinyProgress;
        return FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(projection)) == expected;
    }

    private static (string Hash, uint ClearedDay, byte[]? ClearedProjection) ObserveHistory(AccountRecord account,
        HeroSummary hero, PartnerDevelopmentState state)
    {
        var projection = SerializeHistory(account, hero, state);
        var hash = FormationReceiptPolicy.Hash(projection);
        var day = hero.DestinyDay;
        if (hero.DestinyProgress != 0 || !HeroDestinyService.IsBusinessDay(day) ||
            account.ObservedWorldInteractionAtMs is not ulong observed ||
            day > HeroDestinyService.BusinessDay(DateTimeOffset.FromUnixTimeMilliseconds(checked((long)observed))))
            return (hash, 0, null);
        return (hash, day, projection);
    }

    internal static string[] Domains(AccountRecord account,EnterWorldResponse world,GetPartnerDevelopmentStateResponse partners,ulong id) =>
        Domains(account, All(world).Single(x=>x.HeroInstanceId==id), partners.States.Single(x=>x.HeroInstanceId==id));

    internal static string[] Domains(AccountRecord account, HeroSummary hero, PartnerDevelopmentState state)
    {
        var id=hero.HeroInstanceId;var domains=new List<string>();
        if(hero.BreakthroughLevel>0)domains.Add("breakthrough");
        if(hero.StarLevel>0)domains.Add("partner-star");
        if(hero.DestinyLevel>1||hero.DestinyProgress>0)domains.Add("destiny");
        if(hero.AwakeningLevel>0||hero.AwakeningItemIds.Any(x=>x!=0))domains.Add("awakening");
        if(hero.AscensionLevel>0)domains.Add("fengshen");
        if(hero.Promotions.Count>0||account.PromotionInvestments?.ContainsKey(id)==true)domains.Add("promotion");
        if(hero.GoldAdvanced||hero.SoulSpirits.Any(x=>x.Level>0||x.Experience>0))domains.Add("soul-spirit");
        if(state.SoulStars.Any(x=>x.Level>0||x.Experience>0)||state.SoulGrids.Count>0)domains.Add("soul-grid");
        if(account.TrainingInvestments?.ContainsKey(id)==true||state.TrainingPending is not null||state.TrainingAttack!=0||state.TrainingMaxHp!=0||state.TrainingDefense!=0||state.TrainingMagicDefense!=0)domains.Add("training");
        var method=account.HeartMethods is null?null:DLHH.Protocol.Growth.V1.GrowthState.Parser.ParseFrom(account.HeartMethods.State).HeartMethods.SingleOrDefault(x=>x.HeroInstanceId==id);
        if(method is not null&&(method.Level>0||method.BreakthroughLevel>0||method.WashPreview.Count>0))domains.Add("heart-method");
        return domains.Order(StringComparer.Ordinal).ToArray();
    }
    internal static string History(AccountRecord account,EnterWorldResponse world,GetPartnerDevelopmentStateResponse partners,ulong id) =>
        History(account, All(world).Single(x => x.HeroInstanceId == id), partners.States.Single(x => x.HeroInstanceId == id));
    internal static string History(AccountRecord account, HeroSummary hero, PartnerDevelopmentState state) =>
        FormationReceiptPolicy.Hash(SerializeHistory(account, hero, state));

    private static byte[] SerializeHistory(AccountRecord account, HeroSummary hero, PartnerDevelopmentState state)
    {
        var id = hero.HeroInstanceId;
        var method=account.HeartMethods is null?null:DLHH.Protocol.Growth.V1.GrowthState.Parser.ParseFrom(account.HeartMethods.State).HeartMethods.SingleOrDefault(x=>x.HeroInstanceId==id);
        // Derived combat stats, EXP levels and account-shared privileges are not instance cultivation payments.
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            hero.HeroInstanceId,hero.HeroDefinitionId,hero.BreakthroughLevel,hero.StarLevel,hero.DestinyLevel,hero.DestinyProgress,
            hero.AwakeningLevel,AwakeningItems=hero.AwakeningItemIds.ToArray(),hero.AscensionLevel,hero.GoldAdvanced,
            Promotions=hero.Promotions.Select(x=>x.ToByteArray()).ToArray(),SoulSpirits=hero.SoulSpirits.Select(x=>x.ToByteArray()).ToArray(),
            Partner=state.ToByteArray(),
            Training=account.TrainingInvestments?.GetValueOrDefault(id),Promotion=account.PromotionInvestments?.GetValueOrDefault(id),
            Heart=method is null?null:new{method.Level,method.BreakthroughLevel,Attributes=method.Attributes.Select(x=>new{x.Row,x.AttributeId}).ToArray(),
                Preview=method.WashPreview.Select(x=>new{x.Row,x.AttributeId}).ToArray(),Retained=account.HeartMethods!.PreviewRetainedRows.GetValueOrDefault(id)}
        });
    }
    private static HeroSummary[] All(EnterWorldResponse world)=>world.Heroes.SelectMany(x=>x.BaselineChunk.Heroes).ToArray();
}
