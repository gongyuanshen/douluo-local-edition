using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
namespace LocalEdition.Server;

public sealed record SoulSpiritReceipt(string RuleVersion,string SourceSha256,byte[] Request,byte[] Response,byte[] Before,byte[] After,uint AccountLevel,int? Roll,PartnerInvestmentClaim[] Claims);
public sealed partial class SoulSpiritService(LocalStore store,TimeProvider clock,HeroDevelopmentService heroes,HeroGrowth growth,Func<int,int> draw)
{
    public const string Format=SoulSpiritCatalog.Version;
    private sealed record Preview(ulong AccountId,ulong HeroId,uint DefinitionId,long ExpiresAtMs,string RuleVersion,string SourceSha256,string Fingerprint);
    public ExecutePartnerDevelopmentResponse Execute(ulong accountId,ExecutePartnerDevelopmentRequest request)
    {
        ValidateRequest(request);
        if(request.Action==PartnerDevelopmentAction.SoulSpiritResetPreview)
        {
            var data=store.Read();FormationReceiptPolicy.RequireCurrent(data);
            var (_,world,hero,partners,_)=heroes.ReadRole(data,accountId,request.HeroInstanceId);
            growth.SoulSpirit.Eligible(hero,world.Profile.Baseline.Role.Level);ValidateState(data,accountId,world);
            var result=Response(request);
            if(hero.SoulSpirits.Count!=0)
            {
                var claims=Claims(data,accountId,hero.HeroInstanceId);var refund=Refunds(data,claims);
                if(claims.Length==0)throw new InvalidDataException("魂灵存在但缺完整实际投入，不能推算历史退款。");
                result.ResetRefunds.Add(refund);result.ResetCosts.Add(Fee());
                var preview=new Preview(accountId,hero.HeroInstanceId,hero.HeroDefinitionId,clock.GetUtcNow().AddMinutes(5).ToUnixTimeMilliseconds(),Format,SoulSpiritCatalog.SourceSha256,Fingerprint(hero,claims));
                var bytes=JsonSerializer.SerializeToUtf8Bytes(preview);result.ResetPreviewToken=Convert.ToBase64String(bytes.Concat(HMACSHA256.HashData(data.TicketSigningKey,bytes)).ToArray());
            }
            Reconcile(result,world,partners);return result;
        }
        var key=$"{accountId}/228/{Convert.ToHexString(request.OperationId.Span)}";var hash=Hash(request.ToByteArray());
        return store.Commit(data=>
        {
            FormationReceiptPolicy.RequireCurrent(data);
            if(data.Operations.TryGetValue(key,out var committed)&&committed.RequestSha256!=hash)throw Reject(ResultCode.RequestConflict,"魂灵操作编号已经用于其他请求。");
            var (account,world,hero,partners,_)=heroes.ReadRole(data,accountId,request.HeroInstanceId);
            if(committed is not null)
            {
                ValidateOperation(committed,request.OperationId);
                var old=JsonSerializer.Deserialize<SoulSpiritReceipt>(committed.Response)!;var result=ExecutePartnerDevelopmentResponse.Parser.ParseFrom(old.Response);
                if(HeroSummary.Parser.ParseFrom(old.After).HeroDefinitionId!=hero.HeroDefinitionId)throw Reject(ResultCode.RequestConflict,"魂灵目标定义已改变，请重新读取伙伴。");
                Reconcile(result,world,partners);result.Replayed=true;return result;
            }
            growth.SoulSpirit.Eligible(hero,world.Profile.Baseline.Role.Level);ValidateState(data,accountId,world);
            var capture=PartnerInvestmentLedger.Capture(account,hero.HeroInstanceId,world,partners);var before=hero.ToByteArray();var response=Response(request);int? roll=null;PartnerInvestmentClaim[] claims=[];
            if(request.Action==PartnerDevelopmentAction.SoulSpiritUpgrade)
            {
                SoulSpiritCatalog.RequireUnlocked(hero,request.Position);
                var state=hero.SoulSpirits.SingleOrDefault(x=>x.Position==request.Position);var level=state?.Level??0;
                if(level==6)throw Reject(ResultCode.UnsupportedCommand,"该魂灵位置已满六级，不能继续付费。");
                var row=growth.SoulSpirit.Levels[(request.Position,level+1)];var partner=growth.SoulSpirit.Partners[hero.HeroDefinitionId];
                Debit(world,4,row.ItemId,row.ItemCost);Debit(world,4,partner.Fragment,row.FragmentCost);Debit(world,52,0,row.Coins);
                roll=draw(100);if(roll is <0 or >=100)throw new InvalidDataException("魂灵随机源必须给出0到99的独立样本。");
                var experience=(uint)(roll<80?1:roll<95?2:3);response.PreviousLevel=level;response.ExperienceGained=experience;response.CriticalMultiplier=experience;
                Advance(hero,request.Position,experience,growth.SoulSpirit);
                var current=hero.SoulSpirits.Single(x=>x.Position==request.Position);response.Level=current.Level;response.Upgraded=current.Level>level;
                response.Milestone=hero.GoldAdvanced;response.QualityUpgrade=hero.GoldAdvanced&&!HeroSummary.Parser.ParseFrom(before).GoldAdvanced;
                response.ItemStacks.Add(new ItemStack{ItemId=row.ItemId});response.ItemStacks.Add(new ItemStack{ItemId=partner.Fragment});
            }
            else
            {
                var preview=ReadPreview(data,request.ResetPreviewToken);claims=Claims(data,accountId,hero.HeroInstanceId);
                if(preview.AccountId!=accountId||preview.HeroId!=hero.HeroInstanceId||preview.DefinitionId!=hero.HeroDefinitionId||preview.Fingerprint!=Fingerprint(hero,claims)||claims.Length==0||hero.SoulSpirits.Count==0)
                    throw Reject(ResultCode.RequestConflict,"魂灵状态或实际投入已改变，请重新获取消除预览。");
                Debit(world,95,0,1000);var refunds=Refunds(data,claims);foreach(var refund in refunds)Credit(world,refund);
                response.ResetRefunds.Add(refunds);response.ResetCosts.Add(Fee());response.ItemStacks.Add(refunds.Select(x=>new ItemStack{ItemId=x.DefinitionId}));
                hero.SoulSpirits.Clear();hero.GoldAdvanced=false;
            }
            growth.ApplyFormation(world,partners,HeartMethodService.Context(account,clock.GetUtcNow()));Reconcile(response,world,partners);
            account.World=world.ToByteArray();account.PartnerState=partners.ToByteArray();
            var audit=new SoulSpiritReceipt(Format,SoulSpiritCatalog.SourceSha256,request.ToByteArray(),response.ToByteArray(),before,hero.ToByteArray(),world.Profile.Baseline.Role.Level,roll,claims);
            var record=new OperationRecord{ReceiptFormat=Format,RequestSha256=hash,Response=JsonSerializer.SerializeToUtf8Bytes(audit),CommittedAtMs=clock.GetUtcNow().ToUnixTimeMilliseconds()};
            ValidateOperation(record,request.OperationId,requireProof:false);data.Operations.Add(key,record);
            PartnerInvestmentLedger.Seal(data,key,capture,request.Action==PartnerDevelopmentAction.SoulSpiritUpgrade?"SoulSpiritUpgrade":"SoulSpiritReset",Format,claims:claims,
                exactCosts:request.Action==PartnerDevelopmentAction.SoulSpiritResetConfirm?[new PartnerPaidCost(95,0,1000,false)]:null);
            return response;
        });
    }
    private static void Advance(HeroSummary hero,uint position,uint experience,SoulSpiritCatalog catalog)
    {
        var state=hero.SoulSpirits.SingleOrDefault(x=>x.Position==position);if(state is null){state=new HeroSoulSpiritState{Position=position};hero.SoulSpirits.Add(state);}
        state.Experience=checked(state.Experience+experience);
        while(state.Level<6&&state.Experience>=catalog.Levels[(position,state.Level+1)].Required){state.Experience-=catalog.Levels[(position,state.Level+1)].Required;state.Level++;}
        hero.GoldAdvanced=hero.SoulSpirits.Count==6&&hero.SoulSpirits.All(x=>x.Level==6);
    }
    internal static void ValidateRequest(ExecutePartnerDevelopmentRequest request)
    {
        if(request.Action is not(PartnerDevelopmentAction.SoulSpiritUpgrade or PartnerDevelopmentAction.SoulSpiritResetPreview or PartnerDevelopmentAction.SoulSpiritResetConfirm))throw Reject(ResultCode.UnsupportedCommand,"此操作不属于魂灵系统。");
        var expected=new ExecutePartnerDevelopmentRequest{OperationId=request.OperationId,Action=request.Action,HeroInstanceId=request.HeroInstanceId,Position=request.Position,ResetPreviewToken=request.ResetPreviewToken};
        if(!expected.Equals(request)||request.OperationId.Length!=16||request.HeroInstanceId<=1||
            (request.Action==PartnerDevelopmentAction.SoulSpiritUpgrade?request.Position is <1 or >6||request.ResetPreviewToken.Length!=0:request.Position!=0||(request.Action==PartnerDevelopmentAction.SoulSpiritResetConfirm?request.ResetPreviewToken.Length==0:request.ResetPreviewToken.Length!=0)))
            throw Reject(ResultCode.BadPayload,"魂灵请求身份、位置或无关字段无效。");
    }
    public static void ValidateOperation(OperationRecord record,ByteString operationId)=>ValidateOperation(record,operationId,true);
    private static void ValidateOperation(OperationRecord record,ByteString operationId,bool requireProof)
    {
        SoulSpiritReceipt audit;
        try{audit=JsonSerializer.Deserialize<SoulSpiritReceipt>(record.Response)??throw new InvalidDataException("Soul-spirit receipt is null.");}
        catch(JsonException error){throw new InvalidDataException("Soul-spirit receipt JSON is invalid.",error);}
        if(record.ReceiptFormat!=Format||audit.RuleVersion!=Format||audit.SourceSha256!=SoulSpiritCatalog.SourceSha256||audit.Request is not{Length:>0}||audit.Response is not{Length:>0}||audit.Before is not{Length:>0}||audit.After is not{Length:>0}||audit.Claims is null||record.RequestSha256!=Hash(audit.Request))throw new InvalidDataException("Soul-spirit receipt lost its exact source identity or payload.");
        var request=ExecutePartnerDevelopmentRequest.Parser.ParseFrom(audit.Request);var result=ExecutePartnerDevelopmentResponse.Parser.ParseFrom(audit.Response);var before=HeroSummary.Parser.ParseFrom(audit.Before);var after=HeroSummary.Parser.ParseFrom(audit.After);var catalog=SoulSpiritCatalog.Shared;
        try{ValidateRequest(request);catalog.Eligible(before,audit.AccountLevel);if(request.Action==PartnerDevelopmentAction.SoulSpiritUpgrade)SoulSpiritCatalog.RequireUnlocked(before,request.Position);}catch(CommandRejectedException error){throw new InvalidDataException("Soul-spirit receipt source eligibility is invalid.",error);}
        catalog.Validate(before);catalog.Validate(after);
        if(request.OperationId!=operationId||result.OperationId!=operationId||result.Action!=request.Action||request.Action==PartnerDevelopmentAction.SoulSpiritResetPreview||result.Replayed||before.HeroInstanceId!=request.HeroInstanceId||after.HeroInstanceId!=request.HeroInstanceId||before.HeroDefinitionId!=after.HeroDefinitionId||!result.HeroUpserts.Single(x=>x.HeroInstanceId==request.HeroInstanceId).Equals(after)||result.Formation is null||!result.Formation.Heroes.SequenceEqual(result.HeroUpserts)||result.RemovedHeroInstanceIds.Count!=0||result.Rewards.Count!=0||result.ResetPreviewToken.Length!=0)throw new InvalidDataException("Soul-spirit receipt action, target or authoritative formation differs.");
        var expected=before.Clone();
        if(request.Action==PartnerDevelopmentAction.SoulSpiritUpgrade)
        {
            var state=before.SoulSpirits.SingleOrDefault(x=>x.Position==request.Position);var level=state?.Level??0;
            if(level==6||audit.Roll is null or <0 or >=100||audit.Claims.Length!=0)throw new InvalidDataException("Soul-spirit upgrade lacks a valid single source roll or paid cursor.");
            var exp=(uint)(audit.Roll<80?1:audit.Roll<95?2:3);Advance(expected,request.Position,exp,catalog);
            if(result.ExperienceGained!=exp||result.CriticalMultiplier!=exp||result.PreviousLevel!=level||result.Level!=expected.SoulSpirits.Single(x=>x.Position==request.Position).Level||result.Upgraded!=(result.Level>level)||result.Milestone!=expected.GoldAdvanced||result.QualityUpgrade!=(expected.GoldAdvanced&&!before.GoldAdvanced)||result.ResetRefunds.Count!=0||result.ResetCosts.Count!=0)throw new InvalidDataException("Soul-spirit roll, level transition or gold result differs from source.");
        }
        else {if(audit.Roll is not null||audit.Claims.Length==0||before.SoulSpirits.Count==0||!result.ResetCosts.SequenceEqual(new[]{Fee()}))throw new InvalidDataException("Soul-spirit reset lost its actual input settlement or1000-diamond fee.");expected.SoulSpirits.Clear();expected.GoldAdvanced=false;}
        if(Cursor(expected)!=Cursor(after)||!StableCultivation(before,after))throw new InvalidDataException("Soul-spirit receipt changes an unrelated cultivation or source cursor.");
        if(requireProof)
        {
            var proof=record.PartnerInvestment??throw new InvalidDataException("Soul-spirit receipt has no independently anchored actual investment proof.");
            if(proof.SourceRule!=Format||proof.HeroInstanceId!=request.HeroInstanceId||proof.Kind!=(request.Action==PartnerDevelopmentAction.SoulSpiritUpgrade?"SoulSpiritUpgrade":"SoulSpiritReset")||!Same(proof.Claims,audit.Claims))throw new InvalidDataException("Soul-spirit investment proof differs from action/source/settlement.");
            var bw=EnterWorldResponse.Parser.ParseFrom(proof.WorldBefore);var aw=EnterWorldResponse.Parser.ParseFrom(proof.WorldAfter);
            if(bw.Profile.Baseline.Role.Level!=audit.AccountLevel||!All(bw).Single(x=>x.HeroInstanceId==request.HeroInstanceId).Equals(before)||!All(aw).Single(x=>x.HeroInstanceId==request.HeroInstanceId).Equals(after))throw new InvalidDataException("Soul-spirit actual before/after input differs from its receipt.");
            if(request.Action==PartnerDevelopmentAction.SoulSpiritUpgrade)
            {
                var level=before.SoulSpirits.SingleOrDefault(x=>x.Position==request.Position)?.Level??0;var row=catalog.Levels[(request.Position,level+1)];var partner=catalog.Partners[before.HeroDefinitionId];
                var source=new[]{new PartnerPaidCost(4,row.ItemId,row.ItemCost,true),new PartnerPaidCost(4,partner.Fragment,row.FragmentCost,true),new PartnerPaidCost(52,0,row.Coins,true)}.OrderBy(x=>x.RewardType==4?0:1).ThenBy(x=>x.DefinitionId).ToArray();
                if(!Same(source,proof.Costs))throw new InvalidDataException("Soul-spirit payment differs from the complete next source level row.");
            }
        }
    }
    public static void ValidateState(SaveData data,ulong accountId,EnterWorldResponse world)
    {
        var previous=new Dictionary<ulong,string>();
        var definitions=new Dictionary<ulong,uint>();
        var paid=new Dictionary<string,PartnerInvestmentProof>(StringComparer.Ordinal);
        var used=new Dictionary<(string Key,int Index),ulong>();
        foreach(var entry in data.FormationReceiptAudit?.CurrentReceipts??[])
        {
            var record=data.Operations[entry.OperationKey];if(entry.AccountId!=accountId)continue;
            if(record.ReceiptFormat==Format)
            {
                ValidateOperation(record,ByteString.CopyFrom(Convert.FromHexString(entry.OperationKey.Split('/')[2])));
                var audit=JsonSerializer.Deserialize<SoulSpiritReceipt>(record.Response)!;var before=HeroSummary.Parser.ParseFrom(audit.Before);var after=HeroSummary.Parser.ParseFrom(audit.After);
                if(definitions.TryGetValue(before.HeroInstanceId,out var identity)&&identity!=before.HeroDefinitionId)throw new InvalidDataException("Soul-spirit protected history changed the original partner definition.");definitions[before.HeroInstanceId]=before.HeroDefinitionId;
                if(Cursor(before)!=(previous.TryGetValue(before.HeroInstanceId,out var old)?old:Cursor(new HeroSummary())))throw new InvalidDataException("Soul-spirit history is incomplete; no historical investment may be inferred.");
                if(record.PartnerInvestment!.Kind=="SoulSpiritUpgrade")paid.Add(entry.OperationKey,record.PartnerInvestment);
                else
                {
                    var expected=paid.Where(x=>x.Value.HeroInstanceId==before.HeroInstanceId).SelectMany(x=>x.Value.Costs.Select((cost,index)=>new PartnerInvestmentClaim(x.Key,index,checked(cost.Quantity-used.GetValueOrDefault((x.Key,index))),cost.RewardType==52?"ConsumedWithoutRefund":"Refunded"))).Where(x=>x.Quantity>0).OrderBy(x=>x.OriginalOperationKey,StringComparer.Ordinal).ThenBy(x=>x.CostIndex).ToArray();
                    var result=ExecutePartnerDevelopmentResponse.Parser.ParseFrom(audit.Response);
                    if(!Same(expected,audit.Claims)||!result.ResetRefunds.SequenceEqual(Refunds(data,expected)))throw new InvalidDataException("Soul-spirit reset must settle every exact still-open paid component; soul coins are closed without refund.");
                }
                previous[before.HeroInstanceId]=Cursor(after);
            }
            else if(record.ReceiptFormat==BatchFormat)
            {
                ValidateBatchOperation(record,ByteString.CopyFrom(Convert.FromHexString(entry.OperationKey.Split('/')[2])));
                var audit=DeserializeBatchReceipt(record.Response);var before=HeroSummary.Parser.ParseFrom(audit.Before);var after=HeroSummary.Parser.ParseFrom(audit.After);
                if(definitions.TryGetValue(before.HeroInstanceId,out var identity)&&identity!=before.HeroDefinitionId)throw new InvalidDataException("Soul-spirit protected history changed the original partner definition.");definitions[before.HeroInstanceId]=before.HeroDefinitionId;
                if(Cursor(before)!=(previous.TryGetValue(before.HeroInstanceId,out var old)?old:Cursor(new HeroSummary())))throw new InvalidDataException("Soul-spirit history is incomplete; no historical investment may be inferred.");
                paid.Add(entry.OperationKey,record.PartnerInvestment!);
                previous[before.HeroInstanceId]=Cursor(after);
            }
            if(record.PartnerInvestment is{Kind:HeroMirrorService.Kind} mirror&&definitions.ContainsKey(mirror.HeroInstanceId))definitions[mirror.HeroInstanceId]=HeroMirrorService.Target(mirror);foreach(var claim in record.PartnerInvestment?.Claims??[])used[(claim.OriginalOperationKey,claim.CostIndex)]=checked(used.GetValueOrDefault((claim.OriginalOperationKey,claim.CostIndex))+claim.Quantity);
        }
        foreach(var hero in All(world))
        {
            SoulSpiritCatalog.Shared.Validate(hero);
            if(definitions.TryGetValue(hero.HeroInstanceId,out var identity)&&hero.HeroDefinitionId!=identity)throw new InvalidDataException("Current soul-spirit partner definition differs from its protected actual investment target.");
            if(Cursor(hero)!=(previous.GetValueOrDefault(hero.HeroInstanceId)??EmptyCursor))throw new InvalidDataException("Saved soul-spirit/gold state has no complete independently protected investment history.");
        }
    }
    private Preview ReadPreview(SaveData data,string token)
    {
        byte[] bytes;try{bytes=Convert.FromBase64String(token);}catch(FormatException){throw Reject(ResultCode.BadPayload,"魂灵预览编码无效。");}
        if(bytes.Length<=32||!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(data.TicketSigningKey,bytes.AsSpan(0,bytes.Length-32)),bytes.AsSpan(bytes.Length-32)))throw Reject(ResultCode.BadPayload,"魂灵预览签名无效。");
        Preview? preview;try{preview=JsonSerializer.Deserialize<Preview>(bytes.AsSpan(0,bytes.Length-32));}catch(JsonException){throw Reject(ResultCode.BadPayload,"魂灵预览内容无效。");}
        if(preview is null||preview.RuleVersion!=Format||preview.SourceSha256!=SoulSpiritCatalog.SourceSha256||preview.ExpiresAtMs<=clock.GetUtcNow().ToUnixTimeMilliseconds())throw Reject(ResultCode.RequestConflict,"魂灵预览已过期或规则已改变。");return preview;
    }
    private static PartnerInvestmentClaim[] Claims(SaveData data,ulong account,ulong hero)=>PartnerInvestmentLedger.Outstanding(data,account,hero,"SoulSpiritUpgrade",cost=>cost.RewardType==52?"ConsumedWithoutRefund":"Refunded").Concat(PartnerInvestmentLedger.Outstanding(data,account,hero,BatchKind,cost=>cost.RewardType==52?"ConsumedWithoutRefund":"Refunded")).OrderBy(x=>x.OriginalOperationKey,StringComparer.Ordinal).ThenBy(x=>x.CostIndex).ToArray();
    private static ResourceRewardSummary[] Refunds(SaveData data,PartnerInvestmentClaim[] claims)=>claims.Where(x=>x.Disposition=="Refunded").Select(x=>{var paid=data.Operations[x.OriginalOperationKey].PartnerInvestment!.Costs[x.CostIndex];if(paid.RewardType!=4)throw new InvalidDataException("Soul-spirit reset may return actual material/fragment components only.");return new ResourceRewardSummary{RewardType=4,DefinitionId=paid.DefinitionId,Quantity=x.Quantity};}).GroupBy(x=>x.DefinitionId).OrderBy(x=>x.Key).Select(x=>new ResourceRewardSummary{RewardType=4,DefinitionId=x.Key,Quantity=x.Aggregate(0uL,(sum,y)=>checked(sum+y.Quantity))}).ToArray();
    private static readonly string EmptyCursor=JsonSerializer.Serialize(new{GoldAdvanced=false,States=Array.Empty<object>()});
    private static string Cursor(HeroSummary hero)=>!hero.GoldAdvanced&&hero.SoulSpirits.Count==0?EmptyCursor:JsonSerializer.Serialize(new{hero.GoldAdvanced,States=hero.SoulSpirits.OrderBy(x=>x.Position).Select(x=>new{x.Position,x.Level,x.Experience})});
    private static bool StableCultivation(HeroSummary a,HeroSummary b)=>a.HeroInstanceId==b.HeroInstanceId&&a.HeroDefinitionId==b.HeroDefinitionId&&a.Level==b.Level&&a.Experience==b.Experience&&a.BreakthroughLevel==b.BreakthroughLevel&&a.AscensionLevel==b.AscensionLevel&&a.StarLevel==b.StarLevel&&a.DestinyLevel==b.DestinyLevel&&a.DestinyProgress==b.DestinyProgress&&a.DestinyDay==b.DestinyDay&&a.AwakeningLevel==b.AwakeningLevel&&a.AwakeningItemIds.SequenceEqual(b.AwakeningItemIds)&&a.Promotions.SequenceEqual(b.Promotions)&&a.SpecialTrainingLocked==b.SpecialTrainingLocked&&a.RecoveryBlocked==b.RecoveryBlocked;
    private static string Fingerprint(HeroSummary hero,PartnerInvestmentClaim[] claims)=>Hash(hero.ToByteArray().Concat(JsonSerializer.SerializeToUtf8Bytes(claims)).ToArray());
    private static ResourceRewardSummary Fee()=>new(){RewardType=95,Quantity=1000};
    private static ExecutePartnerDevelopmentResponse Response(ExecutePartnerDevelopmentRequest request)=>new(){OperationId=request.OperationId,Action=request.Action};
    private static void Reconcile(ExecutePartnerDevelopmentResponse result,EnterWorldResponse world,GetPartnerDevelopmentStateResponse partners){foreach(var item in result.ItemStacks)item.Quantity=world.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==item.ItemId)?.Quantity??0;result.CurrencyBalances.Clear();result.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(x=>x.Clone()));result.Formation=world.Formation.Baseline.Clone();result.Formation.Heroes.Add(All(world).OrderBy(x=>x.HeroInstanceId).Select(x=>x.Clone()));result.HeroUpserts.Clear();result.HeroUpserts.Add(result.Formation.Heroes.Select(x=>x.Clone()));result.States.Clear();result.States.Add(partners.States.OrderBy(x=>x.HeroInstanceId).Select(x=>x.Clone()));}
    private static void Debit(EnterWorldResponse world,uint type,uint id,ulong amount){if(type==4){var item=world.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==id);if(item is null||item.Quantity<amount)throw Reject(ResultCode.ItemNotEnough,$"魂灵需要物品{id}×{amount}。");item.Quantity-=amount;if(item.Quantity==0)world.Inventory.Baseline.Items.Remove(item);}else{var item=world.Wallet.Baseline.Currencies.Single(x=>x.CurrencyId==(type==52?2u:3u));if(item.Balance<amount)throw Reject(ResultCode.ItemNotEnough,$"魂灵需要货币{type}×{amount}。");item.Balance-=amount;}}
    private static void Credit(EnterWorldResponse world,ResourceRewardSummary reward){var item=world.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==reward.DefinitionId);if(item is null){item=new ItemStack{ItemId=reward.DefinitionId};world.Inventory.Baseline.Items.Add(item);}item.Quantity=checked(item.Quantity+reward.Quantity);}
    private static HeroSummary[] All(EnterWorldResponse world)=>world.Heroes.SelectMany(x=>x.BaselineChunk.Heroes).ToArray();
    private static bool Same<T>(T a,T b)=>JsonSerializer.SerializeToUtf8Bytes(a).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(b));
    private static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    private static CommandRejectedException Reject(ResultCode code,string message)=>new(code,message);
}