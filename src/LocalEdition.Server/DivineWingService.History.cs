using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.DivineWing.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class DivineWingService
{
    public static void ValidateInvestments(AccountRecord account,EnterWorldResponse world)=>ValidateInvestments(account,world,legacy42:false);

    private static void ValidateInvestments(AccountRecord account,EnterWorldResponse world,bool legacy42)
    {
        if(world.DivineWings.Count!=1||world.DivineWings[0].BaselineChunk is null||world.DivineWings[0].BaselineChunk.ChunkCount!=1||world.DivineWings[0].BaselineChunk.ChunkIndex!=0)
            throw new InvalidDataException("Divine-wing world requires its one complete original baseline chunk.");
        var items=Items(world);var source=Catalog.Source;var ids=items.Select(x=>x.DivineWingInstanceId).ToArray();
        if(ids.Any(x=>x==0)||ids.Distinct().Count()!=ids.Length||items.Where(x=>x.OwnerHeroInstanceId!=0).Select(x=>x.OwnerHeroInstanceId).Distinct().Count()!=items.Count(x=>x.OwnerHeroInstanceId!=0))
            throw new InvalidDataException("Divine-wing instances or worn hero identities are duplicated.");
        var state=account.DivineWingState;
        if(state is null)
        {
            if(items.Length!=0)throw new InvalidDataException("Unknown nonempty legacy divine-wing state has no actual paid history; it cannot be initialized or guessed.");
            return;
        }
        if(state.Version!=Version||state.NextInstanceId==0||state.Investments is null||state.Actions is null||
            !state.Investments.Keys.Order().SequenceEqual(ids.Order())||ids.Any(id=>id>=state.NextInstanceId))
            throw new InvalidDataException("Divine-wing allocation cursor, instance set or actual investment state is invalid.");
        var heroIds=world.Heroes.SelectMany(x=>x.BaselineChunk.Heroes).Where(x=>!PartnerCatalog.IsMaterialDefinition(x.HeroDefinitionId)).Select(x=>x.HeroInstanceId).ToHashSet();
        foreach(var item in items)
        {
            if(!Catalog.ContainsDefinition(item.DivineWingDefinitionId)||item.OwnerHeroInstanceId!=0&&!heroIds.Contains(item.OwnerHeroInstanceId)||
                item.StrengthenLevel>source.StrengthenLevels.Max(x=>x.Level)||item.BreakthroughLevel>item.StrengthenLevel/10||
                item.BreakthroughLevel!=(item.StrengthenLevel/10)&&!NeedsBreakthrough(item)||
                NeedsBreakthrough(item)&&item.BreakthroughLevel+1!=item.StrengthenLevel/10)
                throw new InvalidDataException("Divine-wing identity, owner or cultivation cursor is invalid.");
            var definition=Catalog.Definition(item.DivineWingDefinitionId);
            if(legacy42&&definition.Quality>7)
                throw new InvalidDataException("Legacy 4.2 divine-wing receipt cannot reference a tier-8 definition.");
            var maxRefine=legacy42?DivineWingSourceCatalog.StandardRefineLevel:Catalog.MaxRefineLevel(definition.Quality);
            var unlocked=Catalog.InlayRule(item.DivineWingDefinitionId).UnlockedSlotCount;
            var slotCountValid=legacy42
                ? item.GemDefinitionIds.Count==DivineWingSourceCatalog.LegacySlotCount
                : item.GemDefinitionIds.Count>=Math.Max(DivineWingSourceCatalog.LegacySlotCount,checked((int)unlocked))&&
                  item.GemDefinitionIds.Count<=DivineWingSourceCatalog.MaximumSlotCount;
            if(item.RefineLevel>maxRefine||!slotCountValid)
                throw new InvalidDataException("Divine-wing refine cursor or gem slot count is invalid.");
            if(item.EclosionLevel>definition.Quality||item.EclosionLevel==definition.Quality&&item.EclosionExperience!=0||
                item.EclosionLevel<definition.Quality&&item.EclosionExperience>=Catalog.EclosionRule(definition.Series,item.EclosionLevel+1).MaximumExperience||
                item.RefineLevel<maxRefine&&item.RefineExperience>=Catalog.RefineRule(item.RefineLevel+1).ExperienceByQuality[checked((int)definition.Quality-1)])
                throw new InvalidDataException("Divine-wing experience exceeds its actual next-level or quality boundary.");
            if(item.GemDefinitionIds.Where((id,index)=>id!=0&&((uint)index>=unlocked||!source.Gems.Any(x=>x.DefinitionId==id))).Any()||
                item.GemDefinitionIds.Where(x=>x!=0).Select(x=>Catalog.Gem(x).Type).Distinct().Count()!=item.GemDefinitionIds.Count(x=>x!=0))
                throw new InvalidDataException("Divine-wing gems contain a locked, unknown or duplicate-type slot.");
            var investment=state.Investments[item.DivineWingInstanceId];
            if(investment is null||investment.Costs is null||!source.Definitions.Any(x=>x.FragmentItemId==investment.OriginalFragmentItemId&&x.FragmentComposeCount==investment.OriginalFragmentQuantity&&x.FragmentComposeCount!=0)||
                investment.Costs.Any(x=>x is null||x.Quantity==0||x.Kind is not("Strengthen" or "Breakthrough" or "Refine" or "Eclose" or "AdvanceQuality")||
                    x.RewardType is not(4 or 52 or 95)||x.RewardType!=4&&x.DefinitionId!=0))
                throw new InvalidDataException("Divine-wing initial body or real cultivation payment records are malformed.");
            var expected=item.Clone();
            if(legacy42)Catalog.ApplyLegacy42(expected);else Catalog.Apply(expected);
            expected.HasRecoverableInvestment=investment.Costs.Any(Refundable);
            if(!expected.Equals(item))
            {
                if(legacy42||definition.Quality>7||item.RefineLevel>DivineWingSourceCatalog.StandardRefineLevel||item.GemDefinitionIds.Count!=DivineWingSourceCatalog.LegacySlotCount)
                    throw new InvalidDataException("Divine-wing source attributes or actual-investment marker differ.");
                var legacyExpected=item.Clone();Catalog.ApplyLegacy42(legacyExpected);
                legacyExpected.HasRecoverableInvestment=investment.Costs.Any(Refundable);
                if(!legacyExpected.Equals(item))
                    throw new InvalidDataException("Divine-wing source attributes or actual-investment marker differ.");
            }
        }
        foreach(var (key,action) in state.Actions)
        {
            var parts=key.Split('/');
            if(parts.Length!=2||parts[0] is not("88" or "89")||parts[1].Length!=32||!parts[1].All(char.IsAsciiHexDigit)||action is null||
                action.InstanceId==0||action.InstanceId>=state.NextInstanceId||action.Processed is null||action.Processed.Length!=(parts[0]=="88"?1:4)||
                (parts[0]=="88"?action.Mode is not(1 or 2):action.Mode!=0)||action.Fingerprint is null||action.Fingerprint.Length!=64||!action.Fingerprint.All(char.IsAsciiHexDigit)||action.Terminal&&!action.Sealed)
                throw new InvalidDataException("Divine-wing cumulative action state is malformed.");
        }
    }

    public static void ValidateOperationSource(OperationRecord operation,ushort? command=null)
    {
        if(operation.ReceiptFormat!=Version)return;
        var receipt=JsonSerializer.Deserialize<DivineWingReceipt>(operation.Response)??throw new InvalidDataException("Divine-wing receipt is null.");
        _=ReadReceipt(operation,receipt.AccountId,command??receipt.Command);
    }
    private static DivineWingReceipt ReadReceipt(OperationRecord operation,ulong accountId,ushort command)
    {
        var receipt=JsonSerializer.Deserialize<DivineWingReceipt>(operation.Response)??throw new InvalidDataException("Divine-wing receipt is null.");
        var commandAllowed=command is (>=86 and <=96 and not 94) or FeatureActionCommand or ConvertGemCommand;
        var isLegacy=DivineWingSourceCatalog.IsLegacyReceiptSources(receipt.SourceSha256,receipt.PolicySha256);
        if(operation.ReceiptFormat!=Version||receipt.Version!=Version||
            !DivineWingSourceCatalog.IsAcceptedReceiptSources(receipt.SourceSha256,receipt.PolicySha256)||
            (isLegacy&&command is FeatureActionCommand or ConvertGemCommand)||
            receipt.AccountId!=accountId||receipt.Command!=command||!commandAllowed||Hash(receipt.Request)!=operation.RequestSha256||receipt.CommittedAtMs!=operation.CommittedAtMs||
            receipt.WorldBefore is null||receipt.WorldAfter is null||receipt.StateBefore is null||receipt.StateAfter is null||receipt.Draws is null)
            throw new InvalidDataException("Divine-wing frozen source, account, command, request or time identity differs.");
        return receipt;
    }
    public static void ValidateCommitted(SaveData data,OperationRecord operation,ByteString operationId,ulong accountId,ushort command)
    {
        var receipt=ReadReceipt(operation,accountId,command);
        var legacy42=DivineWingSourceCatalog.IsLegacyReceiptSources(receipt.SourceSha256,receipt.PolicySha256);
        var before=EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore);var after=EnterWorldResponse.Parser.ParseFrom(receipt.WorldAfter);
        if(before.Profile.Baseline.Role.PlayerId!=accountId||after.Profile.Baseline.Role.PlayerId!=accountId)throw new InvalidDataException("Divine-wing frozen world belongs to another account.");
        var account=ReceiptAccount(accountId,before,JsonSerializer.Deserialize<DivineWingState>(receipt.StateBefore));
        ValidateInvestments(account,before,legacy42);RequireOpen(before);
        if(command is FeatureActionCommand or ConvertGemCommand)
        {
            if(legacy42||receipt.Draws.Length!=0)
                throw new InvalidDataException("Divine-wing gem-conversion receipt carries invalid legacy source or random trace.");
            uint sourceId,targetId;
            if(command==FeatureActionCommand)
            {
                var featureRequest=ExecuteFeatureActionRequest.Parser.ParseFrom(receipt.Request);
                (sourceId,targetId)=ParseGemConvertFeatureRequest(featureRequest,[]);
                if(!featureRequest.OperationId.Equals(operationId))
                    throw new InvalidDataException("Divine-wing gem-conversion signed operation ID differs from its feature request.");
            }
            else
            {
                var wireRequest=ConvertDivineWingGemWireRequest.ParseFrom(receipt.Request);
                (sourceId,targetId)=ValidateGemConvertWireRequest(wireRequest);
                if(!wireRequest.OperationId.Equals(operationId))
                    throw new InvalidDataException("Divine-wing gem-conversion signed operation ID differs from its CMD 288 request.");
            }
            var (gemLevel,diamondCost)=ApplyBagGemConvert(before,sourceId,targetId);
            Refresh(before,account,legacy42:false);
            NightMarketBuffEffects.Evaluate(before,DateTimeOffset.FromUnixTimeMilliseconds(receipt.CommittedAtMs));
            if(!StateBytes(account.DivineWingState).SequenceEqual(receipt.StateAfter)||!EconomicWorld(before).SequenceEqual(EconomicWorld(after)))
                throw new InvalidDataException("Divine-wing gem-conversion frozen transition or inventory/wallet delta differs from exact execution.");
            byte[] expectedResponseBytes=command==FeatureActionCommand
                ? BuildGemConvertFeatureResponse(sourceId,targetId,gemLevel,diamondCost,after,replayed:false).ToByteArray()
                : BuildGemConvertWireResponse(after,replayed:false,EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore).Inventory.Baseline.Items.Select(x=>x.ItemId)).ToByteArray();
            if(!expectedResponseBytes.SequenceEqual(receipt.Response))
                throw new InvalidDataException("Divine-wing gem-conversion frozen response differs from its actual paid transition.");
            account.World=after.ToByteArray();ValidateInvestments(account,after,legacy42:false);
            return;
        }
        var request=ParseRequest(command,receipt.Request);
        ValidateRequest(command,request,legacy42);
        if(OperationKey(accountId,command,request)!=$"{accountId}/{command}/{Convert.ToHexString(operationId.Span)}")throw new InvalidDataException("Divine-wing signed operation key differs from its actual request/action.");
        var drawIndex=0;
        int Draw(int upper)
        {
            if(drawIndex>=receipt.Draws.Length||receipt.Draws[drawIndex].Upper!=upper||receipt.Draws[drawIndex].Value<0||receipt.Draws[drawIndex].Value>=upper)
                throw new InvalidDataException("Divine-wing frozen random trace does not match the source sampling population.");
            return receipt.Draws[drawIndex++].Value;
        }
        var result=Apply(command,request,account,before,DateTimeOffset.FromUnixTimeMilliseconds(receipt.CommittedAtMs),Draw,data.TicketSigningKey,legacy42);
        Refresh(before,account,legacy42);CompleteAction(command,request,account,before);
        NightMarketBuffEffects.Evaluate(before,DateTimeOffset.FromUnixTimeMilliseconds(receipt.CommittedAtMs));
        if(drawIndex!=receipt.Draws.Length||!StateBytes(account.DivineWingState).SequenceEqual(receipt.StateAfter)||!EconomicWorld(before).SequenceEqual(EconomicWorld(after)))
            throw new InvalidDataException("Divine-wing frozen paid transition, random result or real investment differs from exact source execution.");
        Reconcile(Mutation(result),after,false,EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore).Inventory.Baseline.Items.Select(x=>x.ItemId));
        if(!result.ToByteArray().SequenceEqual(receipt.Response))throw new InvalidDataException("Divine-wing frozen response differs from its actual paid transition and complete state mutation.");
        account.World=after.ToByteArray();ValidateInvestments(account,after,legacy42);
    }
    public static void ValidateHistory(SaveData data)
    {
        foreach(var account in data.Accounts.Where(x=>x.World is not null))ValidateHistory(data,account,EnterWorldResponse.Parser.ParseFrom(account.World));
    }
    public static void ValidateHistory(SaveData data,AccountRecord account,EnterWorldResponse world)
    {
        ValidateInvestments(account,world);var state=StateBytes(null);byte[]? lastWorld=null;var lastLegacy42=false;var found=false;
        var history=data.FormationReceiptAudit?.CurrentReceipts??[];
        foreach(var entry in history.Where(x=>x.AccountId==account.AccountId))
        {
            var operation=data.Operations[entry.OperationKey];if(operation.ReceiptFormat!=Version)continue;
            var receipt=ReadReceipt(operation,account.AccountId,entry.Command);
            if(!receipt.StateBefore.SequenceEqual(state)||lastWorld is not null&&!WingsMatch(lastWorld,lastLegacy42,receipt.WorldBefore))
                throw new InvalidDataException("Divine-wing signed paid history has a missing predecessor or an unexplained instance transition.");
            var parts=entry.OperationKey.Split('/');ValidateCommitted(data,operation,ByteString.CopyFrom(Convert.FromHexString(parts[2])),account.AccountId,entry.Command);
            state=receipt.StateAfter;lastWorld=receipt.WorldAfter;lastLegacy42=DivineWingSourceCatalog.IsLegacyReceiptSources(receipt.SourceSha256,receipt.PolicySha256);found=true;
        }
        if(!state.SequenceEqual(StateBytes(account.DivineWingState))||found&&!WingsMatch(lastWorld!,lastLegacy42,world.ToByteArray())||!found&&Items(world).Length!=0)
            throw new InvalidDataException("Current divine-wing state is not the terminal state of its actual signed payment history.");
    }
    private static bool WingsMatch(byte[] previousWorld,bool previousWasLegacy42,byte[] nextWorld)
    {
        var nextWings=WingsOnly(nextWorld);
        if(WingsOnly(previousWorld).SequenceEqual(nextWings))return true;
        if(!previousWasLegacy42)return false;
        var reprojected=new EnterWorldResponse();
        foreach(var block in EnterWorldResponse.Parser.ParseFrom(previousWorld).DivineWings)
        {
            var copy=block.Clone();
            foreach(var item in copy.BaselineChunk.DivineWings)Catalog.Apply(item);
            reprojected.DivineWings.Add(copy);
        }
        return reprojected.ToByteArray().SequenceEqual(nextWings);
    }
    private static AccountRecord ReceiptAccount(ulong id,EnterWorldResponse world,DivineWingState? state)=>new()
    {
        AccountId=id,Username="frozen-wing-transition",PasswordSalt=[],PasswordHash=[],ResumeCredential=[],RegistrationId=[],RegistrationRequestHash="",
        World=world.ToByteArray(),DivineWingState=state
    };
    private static byte[] EconomicWorld(EnterWorldResponse world)
    {
        var copy=world.Clone();copy.Heroes.Clear();copy.Formation.Baseline=FormationHiddenWeaponPower.Attach(copy.Formation.Baseline,null,0);return copy.ToByteArray();
    }
    private static byte[] WingsOnly(byte[] world)
    {var copy=new EnterWorldResponse();copy.DivineWings.Add(EnterWorldResponse.Parser.ParseFrom(world).DivineWings.Select(x=>x.Clone()));return copy.ToByteArray();}
    private static IMessage ParseRequest(ushort command,byte[] bytes)=>command switch
    {
        86=>ComposeDivineWingRequest.Parser.ParseFrom(bytes),87=>ChangeDivineWingLoadoutRequest.Parser.ParseFrom(bytes),88=>AdvanceDivineWingStrengthRequest.Parser.ParseFrom(bytes),
        89=>RefineDivineWingRequest.Parser.ParseFrom(bytes),90=>EcloseDivineWingRequest.Parser.ParseFrom(bytes),91=>AdvanceDivineWingQualityRequest.Parser.ParseFrom(bytes),
        92=>InlayDivineWingGemRequest.Parser.ParseFrom(bytes),93=>ComposeDivineWingGemRequest.Parser.ParseFrom(bytes),95=>ConfirmDivineWingLifecycleRequest.Parser.ParseFrom(bytes),
        96=>DecomposeDivineWingGemRequest.Parser.ParseFrom(bytes),_=>throw new InvalidDataException("Unsupported divine-wing receipt command.")
    };
    private static void ValidateRequest(ushort command,IMessage request,bool legacy42=false)
    {
        if(OperationId(request).Length!=16)throw Reject(ResultCode.BadPayload,"神翼操作或累计动作标识必须为16字节。");
        var maxSlot=legacy42?(uint)DivineWingSourceCatalog.LegacySlotCount:(uint)DivineWingSourceCatalog.MaximumSlotCount;
        var valid=command switch
        {
            86=>request is ComposeDivineWingRequest x&&x.Count>0&&Catalog.Source.Definitions.Any(d=>d.FragmentItemId==x.FragmentItemId&&d.FragmentComposeCount!=0),
            87=>request is ChangeDivineWingLoadoutRequest x&&x.DivineWingInstanceId!=0&&x.HeroInstanceId!=0&&x.Operation is DivineWingLoadoutOperation.Equip or DivineWingLoadoutOperation.Unequip,
            88=>request is AdvanceDivineWingStrengthRequest x&&x.DivineWingInstanceId!=0&&x.DesiredTotal>0&&x.DesiredTotal<=Catalog.Source.StrengthenLevels.Count&&x.Mode is DivineWingStrengthMode.Strengthen or DivineWingStrengthMode.Breakthrough,
            89=>request is RefineDivineWingRequest x&&x.DivineWingInstanceId!=0&&x.DesiredMaterialTotals.Count==4&&x.DesiredMaterialTotals.Any(n=>n!=0),
            90=>request is EcloseDivineWingRequest x&&x.DivineWingInstanceId!=0,
            91=>request is AdvanceDivineWingQualityRequest x&&x.DivineWingInstanceId!=0,
            92=>request is InlayDivineWingGemRequest x&&x.DivineWingInstanceId!=0&&x.Slot>=1&&x.Slot<=maxSlot&&(x.GemDefinitionId==0||Catalog.Source.Gems.Any(g=>g.DefinitionId==x.GemDefinitionId)),
            93=>request is ComposeDivineWingGemRequest x&&x.BatchCount is >0 and <=int.MaxValue&&
                (x.Mode==DivineWingGemComposeMode.Slotted&&x.DivineWingInstanceId!=0&&x.Slot>=1&&x.Slot<=maxSlot&&x.BatchCount==1&&x.Materials.Count==0||
                 x.Mode==DivineWingGemComposeMode.Inventory&&x.DivineWingInstanceId==0&&x.Slot==0&&x.Materials.Count>0&&
                 x.Materials.All(g=>g.Count>0&&Catalog.Source.Gems.Any(d=>d.DefinitionId==g.GemDefinitionId))&&x.Materials.Select(g=>g.GemDefinitionId).Distinct().Count()==x.Materials.Count&&
                 x.Materials.Aggregate(0uL,(total,g)=>checked(total+g.Count))==checked((ulong)x.BatchCount*Catalog.Source.InventoryGemComposeInputCount)),
            95=>request is ConfirmDivineWingLifecycleRequest x&&x.PreviewToken.Length>32&&x.Kind is DivineWingLifecycleKind.Recycle or DivineWingLifecycleKind.Rebirth or DivineWingLifecycleKind.Mirror,
            96=>request is DecomposeDivineWingGemRequest x&&x.Count>0&&Catalog.Source.Gems.Any(g=>g.DefinitionId==x.GemDefinitionId),
            _=>false
        };
        if(!valid)throw Reject(ResultCode.BadPayload,"神翼请求必须使用原协议的完整目标、模式、数量及合法资源身份。");
    }
}
