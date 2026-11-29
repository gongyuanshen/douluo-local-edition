using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.SoulTool.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record SoulToolMaterialAudit(ulong InstanceId,uint DefinitionId,uint Level,ulong Experience,ulong RefundableCoins);
public sealed record SoulToolExtraDraw(uint Milestone,int GroupIndex);
public sealed class SoulToolInvestment
{
    public required uint DefinitionId { get; set; }
    public List<SoulToolMaterialAudit> Materials { get; set; }=[];
    public List<SoulToolExtraDraw> ExtraDraws { get; set; }=[];
}
public sealed record SoulToolFrozenReceipt(string Version,string SourceSha256,string PolicySha256,ulong AccountId,ushort Command,
    byte[] Request,byte[] Response,byte[] WorldBefore,byte[] InvestmentBefore,byte[] InvestmentAfter,
    string? FormationContextVersion=null,byte[]? PartnersBefore=null,HeartMethodProgress? HeartMethodBefore=null,long? HeartMethodAtSeconds=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]SoulCoreCombatContext? SoulCoreBefore=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]TitleCombatContext? TitleBefore=null);
public sealed record SoulToolPreview(ulong AccountId,ulong ExpiresAtMs,string Version,string SourceSha256,string PolicySha256,string[] Fingerprints,ulong[] Ids);

public sealed partial class SoulToolService(LocalStore store,TimeProvider clock,HeroDevelopmentService heroes,HeroGrowth growth,Func<int,int>? random=null)
{
    public const string Version="local-soul-tool-v1";
    public const string HeartContextReceiptFormat="local-soul-tool-v2-heart-context";
    public const string CoreContextReceiptFormat="local-soul-tool-v3-core-context";
    public const string FormationContextVersion="formation-heart-context-v1";
    public const int MaximumOwnedCount=1500; // Banxia BagMgr.lua registers the soul-tool bag at 1500; no expansion rule is enabled locally.
    public static bool IsReceiptFormat(string? format)=>format is Version or HeartContextReceiptFormat or CoreContextReceiptFormat;
    private readonly Func<int,int> _draw=random??RandomNumberGenerator.GetInt32;
    private static SoulToolSourceCatalog Catalog=>SoulToolSourceCatalog.Shared;
    public static IReadOnlyList<SoulToolInstance> GrantSoulTools(AccountRecord account,EnterWorldResponse world,uint definitionId,ulong quantity)
    {
        _=Catalog.Definition(definitionId);
        if(quantity==0)throw new InvalidDataException("Soul tool instance grant quantity is invalid.");
        ValidateInvestments(account,world);
        var owned=world.SoulTools.Sum(block=>block.BaselineChunk.SoulTools.Count);
        if(owned>=MaximumOwnedCount || quantity>(ulong)(MaximumOwnedCount-owned))
            throw Reject(ResultCode.ItemResourceAtLimit,$"Soul tool grant exceeds the {MaximumOwnedCount}-instance bag capacity.");
        account.SoulToolInvestments??=[];
        account.NextSoulToolInstanceId??=1;
        var created=new List<SoulToolInstance>();
        for(ulong index=0;index<quantity;index++)
        {
            var id=account.NextSoulToolInstanceId.Value;account.NextSoulToolInstanceId=checked(id+1);
            var item=new SoulToolInstance {SoulToolInstanceId=id,SoulToolDefinitionId=definitionId};
            world.SoulTools[0].BaselineChunk.SoulTools.Add(item);
            account.SoulToolInvestments.Add(id,new SoulToolInvestment {DefinitionId=definitionId});created.Add(item.Clone());
        }
        return created;
    }
    public ChangeSoulToolPlacementResponse ChangePlacement(ulong accountId,ChangeSoulToolPlacementRequest request)
    {
        RequireOperation(request.OperationId);
        if(request.HeroInstanceId==0 || request.Position is <1 or >9 ||
            request.Operation is not (SoulToolPlacementOperation.Equip or SoulToolPlacementOperation.Unequip) ||
            request.Operation==SoulToolPlacementOperation.Equip && request.SoulToolInstanceId==0 ||
            request.Operation==SoulToolPlacementOperation.Unequip && request.SoulToolInstanceId!=0)
            throw Reject(ResultCode.BadPayload,"Soul tool placement requires its exact operation/hero/typed-slot/instance parameters.");
        return store.Commit(data=>
        {
            FormationReceiptPolicy.RequireCurrent(data);
            var (account,world,hero,partners,_)=heroes.ReadRole(data,accountId,request.HeroInstanceId, soulToolAuditAlreadyChecked: true);
            if(PartnerCatalog.IsWhiteMaterialDefinition(hero.HeroDefinitionId))throw Reject(ResultCode.UnsupportedCommand,"Experience-material partners cannot wear or cultivate soul tool inscriptions.");
            var old=Replay(data,accountId,82,request.OperationId,request);
            if(old is not null){var replay=ChangeSoulToolPlacementResponse.Parser.ParseFrom(old.Response);ReconcileReplay(data,accountId,replay.Mutation,world);return replay;}
            var at=clock.GetUtcNow();
            var heartBefore=account.HeartMethods is null?null:JsonSerializer.Deserialize<HeartMethodProgress>(JsonSerializer.SerializeToUtf8Bytes(account.HeartMethods))!;
            NightMarketBuffEffects.Evaluate(world, at);
            var context=HeartMethodService.Context(heartBefore,at,SoulCoreService.CombatContext(account.SoulCore),TitleEffects.Capture(account,world,at));
            growth.ApplyFormation(world,partners,context);
            var before=world.ToByteArray();var investments=InvestmentBytes(account);
            var block=world.SoulTools[0];
            if(request.Operation==SoulToolPlacementOperation.Equip)
            {
                var item=Owned(world,request.SoulToolInstanceId);
                if(Catalog.Definition(item.SoulToolDefinitionId).Position!=(request.Position-1)/3+1)
                    throw Reject(ResultCode.SoulToolSlotMismatch,"The source soul tool type does not match this three-slot group.");
                foreach(var placement in block.Placements.Where(p=>p.SoulToolInstanceId==item.SoulToolInstanceId || p.HeroInstanceId==request.HeroInstanceId && p.Position==request.Position).ToArray())block.Placements.Remove(placement);
                block.Placements.Add(new SoulToolPlacement {HeroInstanceId=request.HeroInstanceId,Position=request.Position,SoulToolInstanceId=item.SoulToolInstanceId});
            }
            else
            {
                var previous=block.Placements.SingleOrDefault(p=>p.HeroInstanceId==request.HeroInstanceId && p.Position==request.Position)
                    ??throw Reject(ResultCode.SoulToolNotFound,"This soul tool slot is already empty.");
                block.Placements.Remove(previous);
            }
            growth.ApplyFormation(world,partners,context);
            var response=new ChangeSoulToolPlacementResponse {Mutation=new SoulToolMutation()};Reconcile(response.Mutation,world,false);
            Save(data,account,world,82,request.OperationId,request,response,before,investments,partners.ToByteArray(),heartBefore,at);return response;
        });
    }
    public StrengthenSoulToolResponse Strengthen(ulong accountId,StrengthenSoulToolRequest request)
    {
        RequireOperation(request.OperationId);RequireIds(request.MaterialSoulToolInstanceIds);
        if(request.SoulToolInstanceId==0 || request.MaterialSoulToolInstanceIds.Contains(request.SoulToolInstanceId))throw Reject(ResultCode.SoulToolMaterialInvalid,"Soul tool cannot consume itself.");
        return store.Commit(data=>
        {
            FormationReceiptPolicy.RequireCurrent(data);
            var (account,world,_,partners,_)=heroes.ReadRole(data,accountId, soulToolAuditAlreadyChecked: true);
            var old=Replay(data,accountId,83,request.OperationId,request);
            if(old is not null){var replay=StrengthenSoulToolResponse.Parser.ParseFrom(old.Response);ReconcileReplay(data,accountId,replay.Mutation,world);return replay;}
            var target=Owned(world,request.SoulToolInstanceId);
            if(target.StrengthenLevel==SoulToolSourceCatalog.MaxLevel)throw Reject(ResultCode.SoulToolMaxed,"This soul tool is already level15.");
            var materials=request.MaterialSoulToolInstanceIds.Select(id=>Unworn(world,id)).ToArray();
            var experience=materials.Aggregate(0uL,(sum,item)=>checked(sum+Catalog.MaterialExperience(item)));
            var cost=checked(experience*1000);var coins=world.Wallet.Baseline.Currencies.Single(c=>c.CurrencyId==2);
            if(coins.Balance<cost)throw Reject(ResultCode.SoulToolCurrencyNotEnough,"The whole submitted soul tool batch requires its exact experience×1000 soul coins.");
            var at=clock.GetUtcNow();
            var heartBefore=account.HeartMethods is null?null:JsonSerializer.Deserialize<HeartMethodProgress>(JsonSerializer.SerializeToUtf8Bytes(account.HeartMethods))!;
            NightMarketBuffEffects.Evaluate(world, at);
            var context=HeartMethodService.Context(heartBefore,at,SoulCoreService.CombatContext(account.SoulCore),TitleEffects.Capture(account,world,at));
            growth.ApplyFormation(world,partners,context);
            var before=world.ToByteArray();var investments=InvestmentBytes(account);var previous=target.StrengthenLevel;
            var investment=account.SoulToolInvestments![target.SoulToolInstanceId];
            foreach(var item in materials)investment.Materials.Add(new SoulToolMaterialAudit(item.SoulToolInstanceId,item.SoulToolDefinitionId,item.StrengthenLevel,item.StrengthenExperience,Refund(account.SoulToolInvestments[item.SoulToolInstanceId])));
            coins.Balance-=cost;target.StrengthenExperience=checked(target.StrengthenExperience+experience);
            var quality=Catalog.Definition(target.SoulToolDefinitionId).Quality;
            while(target.StrengthenLevel<SoulToolSourceCatalog.MaxLevel && target.StrengthenExperience>=Catalog.RequiredExperience(quality,target.StrengthenLevel+1))
            {
                target.StrengthenExperience-=Catalog.RequiredExperience(quality,target.StrengthenLevel+1);target.StrengthenLevel++;
                if(target.StrengthenLevel%5==0)
                {
                    var groups=Catalog.ExtraPool(quality);var selected=_draw(groups.Count);
                    if(selected<0 || selected>=groups.Count)throw new InvalidDataException("Soul tool RNG returned an out-of-range source group index.");
                    investment.ExtraDraws.Add(new(target.StrengthenLevel,selected));
                }
            }
            target.ExtraAttributes=BuildExtra(quality,investment.ExtraDraws);
            foreach(var material in materials){world.SoulTools[0].BaselineChunk.SoulTools.Remove(material);account.SoulToolInvestments.Remove(material.SoulToolInstanceId);}
            growth.ApplyFormation(world,partners,context);
            var response=new StrengthenSoulToolResponse {GainedExperience=experience,SoulCoinCost=cost,LevelGain=target.StrengthenLevel-previous,
                TargetMaxed=target.StrengthenLevel==SoulToolSourceCatalog.MaxLevel,GrantedExtraAttributeCount=target.StrengthenLevel/5-previous/5,
                Mutation=new SoulToolMutation {RemovedSoulToolInstanceIds={materials.Select(i=>i.SoulToolInstanceId)}}};
            Reconcile(response.Mutation,world,false);Save(data,account,world,83,request.OperationId,request,response,before,investments,partners.ToByteArray(),heartBefore,at);return response;
        });
    }
    public PreviewSoulToolDecomposeResponse PreviewDecompose(ulong accountId,PreviewSoulToolDecomposeRequest request)
    {
        RequireIds(request.SoulToolInstanceIds);
        if(request.SoulToolInstanceIds.Count>5)throw Reject(ResultCode.SoulToolMaterialInvalid,"The original soul tool decomposition interface accepts at most five instances.");
        var data=store.Read();var (account,world,_,_,_)=heroes.ReadRole(data,accountId);
        var items=request.SoulToolInstanceIds.Select(id=>Unworn(world,id)).ToArray();
        var expires=checked((ulong)clock.GetUtcNow().AddMinutes(5).ToUnixTimeMilliseconds());
        var preview=new SoulToolPreview(accountId,expires,Version,SoulToolSourceCatalog.SourceSha256,SoulToolSourceCatalog.PolicySha256,items.Select(i=>Fingerprint(account,i)).ToArray(),items.Select(i=>i.SoulToolInstanceId).ToArray());
        var payload=JsonSerializer.SerializeToUtf8Bytes(preview);var signature=HMACSHA256.HashData(data.TicketSigningKey,payload);
        return new PreviewSoulToolDecomposeResponse {PreviewToken=ByteString.CopyFrom(payload.Concat(signature).ToArray()),ExpiresAtMs=expires,
            Rewards={new SoulToolRewardSummary {RewardType=52,Quantity=items.Aggregate(0uL,(sum,i)=>checked(sum+Refund(account.SoulToolInvestments![i.SoulToolInstanceId])))}}};
    }
    public ConfirmSoulToolDecomposeResponse ConfirmDecompose(ulong accountId,ConfirmSoulToolDecomposeRequest request)
    {
        RequireOperation(request.OperationId);
        if(request.PreviewToken.Length<=32)throw Reject(ResultCode.SoulToolPreviewInvalid,"Soul tool preview token is absent.");
        return store.Commit(data=>
        {
            FormationReceiptPolicy.RequireCurrent(data);
            var (account,world,_,partners,_)=heroes.ReadRole(data,accountId, soulToolAuditAlreadyChecked: true);
            var old=Replay(data,accountId,85,request.OperationId,request);
            if(old is not null){var replay=ConfirmSoulToolDecomposeResponse.Parser.ParseFrom(old.Response);ReconcileReplay(data,accountId,replay.Mutation,world);return replay;}
            var payload=request.PreviewToken.Span[..^32];
            if(!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(data.TicketSigningKey,payload),request.PreviewToken.Span[^32..]))throw Reject(ResultCode.SoulToolPreviewInvalid,"Soul tool preview signature differs.");
            var preview=JsonSerializer.Deserialize<SoulToolPreview>(payload)??throw new InvalidDataException("Signed soul tool preview is malformed.");
            if(preview.AccountId!=accountId || preview.ExpiresAtMs<=checked((ulong)clock.GetUtcNow().ToUnixTimeMilliseconds()) || preview.Version!=Version || preview.SourceSha256!=SoulToolSourceCatalog.SourceSha256 || preview.PolicySha256!=SoulToolSourceCatalog.PolicySha256)
                throw Reject(ResultCode.SoulToolPreviewInvalid,"Soul tool preview account, expiry or published rule changed.");
            var selected=preview.Ids.Select(id=>Unworn(world,id)).ToArray();
            if(!selected.Select(i=>Fingerprint(account,i)).SequenceEqual(preview.Fingerprints))throw Reject(ResultCode.SoulToolStateChanged,"Soul tool ownership/cultivation/investment changed after preview.");
            var at=clock.GetUtcNow();
            var heartBefore=account.HeartMethods is null?null:JsonSerializer.Deserialize<HeartMethodProgress>(JsonSerializer.SerializeToUtf8Bytes(account.HeartMethods))!;
            NightMarketBuffEffects.Evaluate(world, at);
            var context=HeartMethodService.Context(heartBefore,at,SoulCoreService.CombatContext(account.SoulCore),TitleEffects.Capture(account,world,at));
            growth.ApplyFormation(world,partners,context);
            var before=world.ToByteArray();var investments=InvestmentBytes(account);
            var refund=selected.Aggregate(0uL,(sum,i)=>checked(sum+Refund(account.SoulToolInvestments![i.SoulToolInstanceId])));
            var coins=world.Wallet.Baseline.Currencies.Single(c=>c.CurrencyId==2);coins.Balance=checked(coins.Balance+refund);
            foreach(var item in selected){world.SoulTools[0].BaselineChunk.SoulTools.Remove(item);account.SoulToolInvestments!.Remove(item.SoulToolInstanceId);}
            growth.ApplyFormation(world,partners,context);
            var response=new ConfirmSoulToolDecomposeResponse {Mutation=new SoulToolMutation {RemovedSoulToolInstanceIds={selected.Select(i=>i.SoulToolInstanceId)}},
                Rewards={new SoulToolRewardSummary {RewardType=52,Quantity=refund}}};
            Reconcile(response.Mutation,world,false);Save(data,account,world,85,request.OperationId,request,response,before,investments,partners.ToByteArray(),heartBefore,at);return response;
        });
    }
    public static void ValidateInvestments(AccountRecord account,EnterWorldResponse world)
    {
        Catalog.ValidateWorld(world);var items=world.SoulTools.SelectMany(b=>b.BaselineChunk.SoulTools).ToArray();
        if(account.SoulToolInvestments is null)
        {
            if(items.Length!=0 || account.NextSoulToolInstanceId is not null)throw new InvalidDataException("Soul tool state lacks actual allocation and investment records.");
            return;
        }
        if(account.NextSoulToolInstanceId is null or 0 || account.SoulToolInvestments.Count!=items.Length || items.Any(i=>i.SoulToolInstanceId>=account.NextSoulToolInstanceId || !account.SoulToolInvestments.ContainsKey(i.SoulToolInstanceId)))
            throw new InvalidDataException("Soul tool owned instances/actual investment/allocation cursor differ.");
        foreach(var item in items)
        {
            var investment=account.SoulToolInvestments[item.SoulToolInstanceId];var quality=Catalog.Definition(item.SoulToolDefinitionId).Quality;
            var gained=investment.Materials.Aggregate(0uL,(sum,m)=>checked(sum+MaterialExperience(m)));
            if(investment.Materials.Any(m=>m.InstanceId==0 || m.InstanceId>=account.NextSoulToolInstanceId || items.Any(live=>live.SoulToolInstanceId==m.InstanceId)) ||
                investment.Materials.Select(m=>m.InstanceId).Distinct().Count()!=investment.Materials.Count ||
                investment.DefinitionId!=item.SoulToolDefinitionId || gained!=checked(Catalog.CumulativeExperience(quality,item.StrengthenLevel)+item.StrengthenExperience) ||
                !investment.ExtraDraws.Select(d=>d.Milestone).SequenceEqual(Enumerable.Range(1,(int)item.StrengthenLevel/5).Select(n=>(uint)n*5)) ||
                investment.ExtraDraws.Any(d=>d.GroupIndex<0 || d.GroupIndex>=Catalog.ExtraPool(quality).Count) ||
                !(item.ExtraAttributes??new SoulToolAttributes()).Equals(BuildExtra(quality,investment.ExtraDraws)))
                throw new InvalidDataException("Soul tool saved level/extra attributes differ from actual submitted materials and source draws.");
            _=Refund(investment);
        }
    }
    private static SoulToolAttributes BuildExtra(uint quality,IEnumerable<SoulToolExtraDraw> draws)
    {
        var values=new Dictionary<string,decimal>();
        foreach(var draw in draws)foreach(var (key,value) in Catalog.ExtraPool(quality)[draw.GroupIndex])values[key]=values.GetValueOrDefault(key)+value;
        uint Rate(string key)=>checked((uint)(values.GetValueOrDefault(key)*10000));
        return new SoulToolAttributes {Attack=checked((ulong)values.GetValueOrDefault("atk")),Health=checked((ulong)values.GetValueOrDefault("maxhp")),
            PhysicalDefense=checked((ulong)values.GetValueOrDefault("def")),MagicDefense=checked((ulong)values.GetValueOrDefault("mdef")),
            AttackBasisPoints=Rate("atkpercent"),HealthBasisPoints=Rate("maxhppercent"),PhysicalDefenseBasisPoints=Rate("defpercent"),MagicDefenseBasisPoints=Rate("mdefpercent"),
            HitBasisPoints=Rate("hit"),DodgeBasisPoints=Rate("dodge"),CriticalBasisPoints=Rate("crichance"),AntiCriticalBasisPoints=Rate("anticrichance"),DamageReduceBasisPoints=Rate("hurtsub")};
    }
    private static ulong MaterialExperience(SoulToolMaterialAudit material)=>Catalog.MaterialExperience(new SoulToolInstance {SoulToolInstanceId=material.InstanceId,SoulToolDefinitionId=material.DefinitionId,StrengthenLevel=material.Level,StrengthenExperience=material.Experience});
    private static ulong Refund(SoulToolInvestment investment)=>investment.Materials.Aggregate(0uL,(sum,m)=>checked(sum+checked(MaterialExperience(m)*1000)+m.RefundableCoins));
    private static SoulToolInstance Owned(EnterWorldResponse world,ulong id)=>world.SoulTools.SelectMany(b=>b.BaselineChunk.SoulTools).SingleOrDefault(i=>i.SoulToolInstanceId==id)??throw Reject(ResultCode.SoulToolNotFound,"Selected soul tool instance is not currently owned.");
    private static SoulToolInstance Unworn(EnterWorldResponse world,ulong id)
    {
        var item=Owned(world,id);if(world.SoulTools.SelectMany(b=>b.Placements).Any(p=>p.SoulToolInstanceId==id))throw Reject(ResultCode.SoulToolWorn,"A currently worn soul tool cannot be consumed or decomposed.");return item;
    }
    private static void RequireIds(IEnumerable<ulong> identities)
    {
        var ids=identities.ToArray();if(ids.Length==0 || ids.Any(i=>i==0) || ids.Distinct().Count()!=ids.Length)throw Reject(ResultCode.SoulToolMaterialInvalid,"Soul tool selection must contain distinct nonzero real instance IDs.");
    }
    private static void RequireOperation(ByteString id){if(id.Length!=16)throw Reject(ResultCode.BadPayload,"Soul tool mutation requires an operation16.");}
    private static string Key(ulong accountId,ushort command,ByteString id)=>$"{accountId}/{command}/{Convert.ToHexString(id.Span)}";
    private static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    private static byte[] InvestmentBytes(AccountRecord account)=>JsonSerializer.SerializeToUtf8Bytes(account.SoulToolInvestments);
    private static string Fingerprint(AccountRecord account,SoulToolInstance item)=>Hash(item.ToByteArray().Concat(JsonSerializer.SerializeToUtf8Bytes(account.SoulToolInvestments![item.SoulToolInstanceId])).ToArray());
    private SoulToolFrozenReceipt? Replay(SaveData data,ulong accountId,ushort command,ByteString id,IMessage request)
    {
        if(!data.Operations.TryGetValue(Key(accountId,command,id),out var saved))return null;
        if(saved.RequestSha256!=Hash(request.ToByteArray()))throw Reject(ResultCode.RequestConflict,"Soul tool operation ID was committed with different parameters.");
        var receipt=JsonSerializer.Deserialize<SoulToolFrozenReceipt>(saved.Response)??throw new InvalidDataException("Soul tool frozen receipt is malformed.");
        if(!IsReceiptFormat(saved.ReceiptFormat) || receipt.Version!=Version || receipt.SourceSha256!=SoulToolSourceCatalog.SourceSha256 || receipt.PolicySha256!=SoulToolSourceCatalog.PolicySha256 || receipt.AccountId!=accountId || receipt.Command!=command || !receipt.Request.SequenceEqual(request.ToByteArray()))
            throw new InvalidDataException("Soul tool receipt/source/request identity differs.");
        ValidateCommittedBody(data,saved,id,accountId,command,receipt);ValidateSourceReceipt(receipt);
        return receipt;
    }
    private void Save(SaveData data,AccountRecord account,EnterWorldResponse world,ushort command,ByteString id,IMessage request,IMessage response,byte[] before,byte[] investments,byte[] partnersBefore,HeartMethodProgress? heartBefore,DateTimeOffset at)
    {
        ValidateInvestments(account,world);account.World=world.ToByteArray();
        var receipt=new SoulToolFrozenReceipt(Version,SoulToolSourceCatalog.SourceSha256,SoulToolSourceCatalog.PolicySha256,account.AccountId,command,request.ToByteArray(),response.ToByteArray(),before,investments,InvestmentBytes(account),account.SoulCore is null?FormationContextVersion:SoulCoreService.FormationContextVersion,partnersBefore,heartBefore,at.ToUnixTimeSeconds(),SoulCoreService.CombatContext(account.SoulCore),TitleEffects.Capture(account,WorldService.ReadSavedWorld(account),at));
        var key = Key(account.AccountId, command, id);
        var history = ActivityReceiptReadIndex.SoulToolKeys(data)
            ?? throw new InvalidDataException("Soul tool mutation has no authenticated pre-operation ledger.");
        var record = new OperationRecord {ReceiptFormat=account.SoulCore is null?HeartContextReceiptFormat:CoreContextReceiptFormat,RequestSha256=Hash(request.ToByteArray()),Response=JsonSerializer.SerializeToUtf8Bytes(receipt),TitleContext=receipt.TitleBefore,CommittedAtMs=at.ToUnixTimeMilliseconds()};
        data.Operations.Add(key, record);
        store.RegisterFinalReceipt(data, key, record);
        ValidateHistoryInTransaction(data, account, world, (history.GetValueOrDefault(account.AccountId) ?? []).Append(key));
        ValidateSourceReceipt(receipt);
    }
    private static void Reconcile(SoulToolMutation mutation,EnterWorldResponse world,bool replayed)
    {
        mutation.SoulToolUpserts.Clear();mutation.SoulToolUpserts.Add(world.SoulTools.SelectMany(b=>b.BaselineChunk.SoulTools).Select(i=>i.Clone()));
        mutation.Placements.Clear();mutation.Placements.Add(world.SoulTools.SelectMany(b=>b.Placements).Select(p=>p.Clone()));
        mutation.CurrencyBalances.Clear();mutation.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(c=>c.Clone()));
        mutation.AffectedHeroes.Clear();mutation.AffectedHeroes.Add(world.Heroes.SelectMany(b=>b.BaselineChunk.Heroes).Select(h=>h.Clone()));
        mutation.FormationCombatPower=world.Formation.Baseline.CombatPower;mutation.Replayed=replayed;
    }
    internal static SoulCoreCombatContext? FrozenCoreContext(OperationRecord record)=>JsonSerializer.Deserialize<SoulToolFrozenReceipt>(record.Response)!.SoulCoreBefore;
    public static void ValidateOperationSource(OperationRecord operation,ushort command)
    {
        if(command is 82 or 83 or 85 && !IsReceiptFormat(operation.ReceiptFormat) || command is not (82 or 83 or 85) && IsReceiptFormat(operation.ReceiptFormat))
            throw new InvalidDataException("Soul tool receipt format is missing or attached to an incompatible command.");
    }
    public static void ValidateCommitted(SaveData data,OperationRecord operation,ByteString operationId,ulong accountId,ushort command) =>
        ValidateCommitted(data, operation, operationId, accountId, command, null);

    internal static void ValidateCommitted(SaveData data, OperationRecord operation, ByteString operationId,
        ulong accountId, ushort command, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        ValidateCommittedBody(data,operation,operationId,accountId,command);
    }
    private static (FrozenToolState Before, FrozenToolState After, SoulToolPreview? Preview) ValidateCommittedBody(
        SaveData data,OperationRecord operation,ByteString operationId,ulong accountId,ushort command,
        SoulToolFrozenReceipt? parsed = null)
    {
        if(operation.ReceiptFormat==Version)
            FormationReceiptPolicy.RequireLegacy(data,Key(accountId,command,operationId),operation);
        ValidateOperationSource(operation,command);
        var receipt=parsed??JsonSerializer.Deserialize<SoulToolFrozenReceipt>(operation.Response)??throw new InvalidDataException("Malformed soul tool receipt.");
        if(receipt.Version!=Version || receipt.SourceSha256!=SoulToolSourceCatalog.SourceSha256 || receipt.PolicySha256!=SoulToolSourceCatalog.PolicySha256 || receipt.AccountId!=accountId || receipt.Command!=command || Hash(receipt.Request)!=operation.RequestSha256)
            throw new InvalidDataException("Frozen soul tool source/owner/request hash differs.");
        using var frozenJson=JsonDocument.Parse(operation.Response);
        var hasFormationFields=new[]{"FormationContextVersion","PartnersBefore","HeartMethodBefore","HeartMethodAtSeconds"}
            .All(field=>frozenJson.RootElement.TryGetProperty(field,out _));
        var hasCoreField=frozenJson.RootElement.TryGetProperty("SoulCoreBefore",out _);
        if(operation.ReceiptFormat==CoreContextReceiptFormat)
        {
            if(!hasFormationFields||!hasCoreField||receipt.SoulCoreBefore is null||receipt.FormationContextVersion!=SoulCoreService.FormationContextVersion||receipt.PartnersBefore is null or{Length:0}||receipt.HeartMethodAtSeconds!=operation.CommittedAtMs/1000)throw new InvalidDataException("Soul tool new Core format lacks its complete actual formation context.");
            SoulCoreService.ValidateContextHeader(receipt.SoulCoreBefore);
        }
        else if(hasCoreField || (operation.ReceiptFormat==HeartContextReceiptFormat?
            !hasFormationFields || receipt.FormationContextVersion!=FormationContextVersion || receipt.PartnersBefore is null or {Length:0} || receipt.HeartMethodAtSeconds!=operation.CommittedAtMs/1000:
            receipt.FormationContextVersion is not null || receipt.PartnersBefore is not null || receipt.HeartMethodBefore is not null || receipt.HeartMethodAtSeconds is not null))
            throw new InvalidDataException("Soul tool legacy format cannot carry Core fields or a different frozen formation context.");
        var world=EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore);
        if(world.Profile.Baseline.Role.PlayerId!=accountId)throw new InvalidDataException("Frozen soul tool predecessor owner differs.");
        var key=Key(accountId,command,operationId);
        if(world.SoulTools.Count==0 || world.SoulTools.Any(block=>block.BaselineChunk is null))
            throw new InvalidDataException($"Frozen soul tool receipt {key} lacks its predecessor tool baseline.");
        var before=ReadFrozenTools(world.SoulTools.SelectMany(block=>block.BaselineChunk.SoulTools),receipt.InvestmentBefore,"predecessor",key);
        Catalog.ValidateWorld(world);
        var worn=world.SoulTools.SelectMany(block=>block.Placements).Select(row=>row.SoulToolInstanceId).ToHashSet();
        SoulToolInstance UnwornBefore(ulong tool)
        {
            var item=RequireFrozenTool(before,tool,"predecessor",key);
            if(worn.Contains(tool))throw new InvalidDataException($"Frozen soul tool receipt {key} selects worn predecessor instance {tool} for removal.");
            return item;
        }
        FrozenToolState ReadAfter(SoulToolMutation? value) => ReadFrozenTools(
            (value??throw new InvalidDataException($"Frozen soul tool receipt {key} lacks its response mutation.")).SoulToolUpserts,
            receipt.InvestmentAfter,"response upsert",key);
        ulong BeforeCoins() => RequireFrozenRow(world.Wallet?.Baseline?.Currencies ??
            throw new InvalidDataException($"Frozen soul tool receipt {key} lacks its predecessor wallet baseline."),
            row=>row.CurrencyId==2,"predecessor wallet currency 2",key).Balance;
        ulong ResponseCoins(SoulToolMutation value) => RequireFrozenRow(value.CurrencyBalances,
            row=>row.CurrencyId==2,"response wallet currency 2",key).Balance;
        FrozenToolState after;
        SoulToolPreview? preview=null;
        SoulToolMutation mutation;ByteString id;
        switch(command)
        {
            case 82:
                var placement=ChangeSoulToolPlacementRequest.Parser.ParseFrom(receipt.Request);id=placement.OperationId;
                mutation=ChangeSoulToolPlacementResponse.Parser.ParseFrom(receipt.Response).Mutation;
                after=ReadAfter(mutation);
                _=RequireFrozenRow(world.Heroes.SelectMany(block=>block.BaselineChunk.Heroes),
                    hero=>hero.HeroInstanceId==placement.HeroInstanceId,$"predecessor hero {placement.HeroInstanceId}",key);
                _=BeforeCoins();_=ResponseCoins(mutation);
                if(placement.Operation==SoulToolPlacementOperation.Equip)
                    _=RequireFrozenTool(before,placement.SoulToolInstanceId,"predecessor",key);
                if(!receipt.InvestmentBefore.SequenceEqual(receipt.InvestmentAfter) || mutation.RemovedSoulToolInstanceIds.Count!=0)
                    throw new InvalidDataException("A soul tool placement changed paid investment or destroyed an instance.");
                break;
            case 83:
                var strengthen=StrengthenSoulToolRequest.Parser.ParseFrom(receipt.Request);id=strengthen.OperationId;
                var response=StrengthenSoulToolResponse.Parser.ParseFrom(receipt.Response);mutation=response.Mutation;
                after=ReadAfter(mutation);
                var previous=RequireFrozenTool(before,strengthen.SoulToolInstanceId,"predecessor",key);
                var quality=Catalog.Definition(previous.SoulToolDefinitionId).Quality;
                var materials=strengthen.MaterialSoulToolInstanceIds.Select(UnwornBefore).ToArray();
                if(previous.StrengthenLevel==SoulToolSourceCatalog.MaxLevel || materials.Length==0 ||
                    materials.Select(item=>item.SoulToolInstanceId).Distinct().Count()!=materials.Length || materials.Any(item=>item.SoulToolInstanceId==previous.SoulToolInstanceId))
                    throw new InvalidDataException("Frozen soul tool strengthen selected an already capped target or invalid material identities.");
                var experience=materials.Aggregate(0uL,(sum,item)=>checked(sum+Catalog.MaterialExperience(item)));
                var target=RequireFrozenTool(after,previous.SoulToolInstanceId,"response upsert",key);
                if(response.GainedExperience!=experience || response.SoulCoinCost!=checked(experience*1000) ||
                    Catalog.CumulativeExperience(quality,target.StrengthenLevel)+target.StrengthenExperience!=Catalog.CumulativeExperience(quality,previous.StrengthenLevel)+previous.StrengthenExperience+experience ||
                    !mutation.RemovedSoulToolInstanceIds.SequenceEqual(strengthen.MaterialSoulToolInstanceIds) ||
                    response.LevelGain!=target.StrengthenLevel-previous.StrengthenLevel || response.GrantedExtraAttributeCount!=target.StrengthenLevel/5-previous.StrengthenLevel/5 || response.TargetMaxed!=(target.StrengthenLevel==15))
                    throw new InvalidDataException("Frozen soul tool strengthen experience/cost/removal/milestones differ from source execution.");
                var previousInvestment=before.Investments[previous.SoulToolInstanceId];
                var targetInvestment=after.Investments[previous.SoulToolInstanceId];
                var expected=previousInvestment.Materials.Concat(materials.Select(item=>new SoulToolMaterialAudit(item.SoulToolInstanceId,item.SoulToolDefinitionId,item.StrengthenLevel,item.StrengthenExperience,Refund(before.Investments[item.SoulToolInstanceId]))));
                if(!targetInvestment.Materials.SequenceEqual(expected))throw new InvalidDataException("Frozen soul tool nested real investment differs from consumed predecessor materials.");
                RequireFrozenSurvivors(before,after,strengthen.MaterialSoulToolInstanceIds,key);
                if(!targetInvestment.ExtraDraws.Take(previousInvestment.ExtraDraws.Count).SequenceEqual(previousInvestment.ExtraDraws) ||
                    after.Investments.Where(pair=>pair.Key!=previous.SoulToolInstanceId).Any(pair=>
                        !JsonSerializer.SerializeToUtf8Bytes(before.Investments[pair.Key]).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(pair.Value)) ||
                        !before.Items[pair.Key].Equals(after.Items[pair.Key])))
                    throw new InvalidDataException("Frozen soul tool strengthening changed prior draws or unrelated instances/investments.");
                var beforeCoins=BeforeCoins();
                if(beforeCoins<response.SoulCoinCost || ResponseCoins(mutation)!=beforeCoins-response.SoulCoinCost)throw new InvalidDataException("Frozen soul tool wallet cost differs.");
                break;
            case 85:
                var confirm=ConfirmSoulToolDecomposeRequest.Parser.ParseFrom(receipt.Request);id=confirm.OperationId;
                if(confirm.PreviewToken.Length<=32)throw new InvalidDataException("Committed soul tool preview has no signed payload.");
                var result=ConfirmSoulToolDecomposeResponse.Parser.ParseFrom(receipt.Response);mutation=result.Mutation;
                after=ReadAfter(mutation);
                preview=JsonSerializer.Deserialize<SoulToolPreview>(confirm.PreviewToken.Span[..^32])??throw new InvalidDataException("Frozen soul tool preview payload differs.");
                var refund=preview.Ids.Aggregate(0uL,(sum,tool)=>
                {
                    _=UnwornBefore(tool);
                    return checked(sum+Refund(before.Investments[tool]));
                });
                RequireFrozenSurvivors(before,after,preview.Ids,key);
                if(after.Investments.Any(pair=>
                    !JsonSerializer.SerializeToUtf8Bytes(pair.Value).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(before.Investments[pair.Key])) ||
                    !before.Items[pair.Key].Equals(after.Items[pair.Key])))
                    throw new InvalidDataException("Frozen soul tool decomposition changed an unselected instance or actual investment.");
                if(!mutation.RemovedSoulToolInstanceIds.SequenceEqual(preview.Ids) || result.Rewards.Count!=1 || result.Rewards[0].RewardType!=52 || result.Rewards[0].DefinitionId!=0 || result.Rewards[0].Quantity!=refund ||
                    ResponseCoins(mutation)!=checked(BeforeCoins()+refund))
                    throw new InvalidDataException("Frozen soul tool decomposition differs from actual source investment refunds.");
                break;
            default:throw new InvalidDataException("Unsupported soul tool frozen command.");
        }
        if(id!=operationId || id.Length!=16 || mutation is null || mutation.Replayed || mutation.FormationCombatPower==0 || mutation.AffectedHeroes.Count==0)
            throw new InvalidDataException("Frozen soul tool operation identity/current power shape differs.");
        var remaining=world.SoulTools[0].BaselineChunk.SoulTools;
        remaining.Clear();remaining.Add(mutation.SoulToolUpserts.Select(i=>i.Clone()));world.SoulTools[0].Placements.Clear();world.SoulTools[0].Placements.Add(mutation.Placements.Select(p=>p.Clone()));
        Catalog.ValidateWorld(world);
        foreach(var item in remaining)
        {
            var investment=after.Investments[item.SoulToolInstanceId];var quality=Catalog.Definition(item.SoulToolDefinitionId).Quality;
            if(investment.DefinitionId!=item.SoulToolDefinitionId || !BuildExtra(quality,investment.ExtraDraws).Equals(item.ExtraAttributes??new SoulToolAttributes()))throw new InvalidDataException("Frozen soul tool source draw attributes differ.");
        }
        return (before,after,preview);
    }
    private static CommandRejectedException Reject(ResultCode code,string message)=>new(code,message);
}
