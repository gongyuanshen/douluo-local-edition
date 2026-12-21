using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Growth.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record SoulCoreDraw(int Upper,int Value);
public sealed record SoulCoreShopPublicationSource(string Version,string SourceSha256);
public sealed record SoulCoreActivationProof(string Kind,string? BackupPath,string? BeforeSaveSha256,byte[]? CreationRequest,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    SoulCoreGroupDupCurrencyProof? GroupDupCurrency=null);
public sealed record SoulCoreReceipt(string Version,string SourceSha256,ulong AccountId,ushort Command,string Kind,
    byte[] Request,ulong? ExpectedGeneration,SoulCoreProgress? Before,SoulCoreProgress After,byte[] WorldBefore,byte[] WorldAfter,
    byte[] PartnerBefore,HeartMethodProgress? HeartBefore,byte[] Response,SoulCoreDraw[] Draws,long AtMs,SoulCoreBattleEvidence? Battle=null,WorldPublicationStamp? Publication=null,SoulCoreActivationProof? Activation=null,SoulCoreBattleRoleInputs? BattleRoleInputs=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]TitleState? TitlesBefore=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]SoulCoreShopPublicationSource? ShopPublicationSource=null);

public sealed partial class SoulCoreService
{
    public const string FormationContextVersion="formation-heart-core-context-v1";
    public const string ReceiptFormat="soul-core-a2-receipt-v1";
    public const string BattleReceiptFormat="soul-core-a2-battle-receipt-v2";
    private readonly LocalStore _store;
    private readonly TimeProvider _clock;
    private readonly SoulCoreCatalog _catalog;
    private readonly SoulCoreRules _rules;
    private readonly Func<int,int> _draw;
    private readonly Func<int,int> _battleDraw;
    private readonly Lazy<DungeonService> _battlePlayers;
    private readonly AcquisitionRewards _rewards;
    private readonly Lazy<ShopService> _sourceShop;
    public SoulCoreService(LocalStore store,TimeProvider clock,string catalogRoot,Func<int,int>? draw=null,Func<int,int>? battleDraw=null)
        : this(store, clock, catalogRoot, new AcquisitionRewards(catalogRoot),
            new(() => new(store, clock, Path.Combine(catalogRoot,"ShopCatalog.bytes"), Path.Combine(catalogRoot,"ItemCatalog.bytes"))), draw, battleDraw) { }

    // The shop-owned core replays the same frozen catalogue editions from that shop, not its live offer overlay.
    internal SoulCoreService(LocalStore store,TimeProvider clock,string catalogRoot,AcquisitionRewards rewards,Lazy<ShopService> sourceShop,
        Func<int,int>? draw=null,Func<int,int>? battleDraw=null)
    {
        _store=store;_clock=clock;_catalog=rewards.Growth.SoulCores;_rewards=rewards;_rules=new(_catalog,_rewards);_draw=draw??RandomNumberGenerator.GetInt32;_battleDraw=battleDraw??RandomNumberGenerator.GetInt32;
        _sourceShop=sourceShop;
        _battlePlayers=new(()=>new(store,clock,new DungeonCatalog(catalogRoot),Path.Combine(catalogRoot,"ItemCatalog.bytes"),new HeroGrowth(Path.Combine(catalogRoot,"formation-catalog.json"),Path.Combine(catalogRoot,"partner-development-catalog.json")),_battleDraw));
    }
    internal void Initialize(SaveData data,AccountRecord account,DateTimeOffset now,SoulCoreActivationProof activation)
    {
        FormationReceiptPolicy.RequireCurrent(data);_ = WorldPublicationPolicy.RequireActive(data);
        if(account.SoulCore is not null)throw new InvalidDataException("SoulCore account is already explicitly initialized.");
        var world=WorldService.ReadSavedWorld(account);var before=world.ToByteArray();ResourceRecovery.Settle(world,now);
        var draws=new List<SoulCoreDraw>();int Sample(int upper)=>SampleAndRecord(upper,draws);
        account.SoulCore=_rules.Initialize(world,now,Sample,activation.GroupDupCurrency);_rules.Validate(account.SoulCore);RefreshFormation(account,world,now);
        account.World=world.ToByteArray();
        var id=ByteString.CopyFrom(Guid.NewGuid().ToByteArray());var request=new GetGrowthStateRequest();
        var response=new GetGrowthStateResponse{State=Project(account,world,now)};
        Add(data,account,223,id,"Initialize",request.ToByteArray(),null,null,before,account.PartnerState!,response.ToByteArray(),draws,now,activation:activation);
    }
    public bool IsActivated(ulong accountId)=>WorldService.RequireAccount(_store.Read(),accountId).SoulCore is not null;
    public GetGrowthStateResponse Read(ulong accountId,GetGrowthStateRequest request)
    {
        if(!request.Equals(new GetGrowthStateRequest()))throw Reject(ResultCode.BadPayload,"SoulCore read uses the original account-level hero0 request.");
        DateTimeOffset capturedAt=default;
        var captured=_store.CommitPublished(accountId,data=>
        {
            var account=WorldService.RequireAccount(data,accountId);var world=WorldService.ReadSavedWorld(account);RequireInitialized(account);
            var before=Copy(account.SoulCore!);var oldWorld=world.ToByteArray();var now=capturedAt=_clock.GetUtcNow();ResourceRecovery.Settle(world,now);
            var draws=new List<SoulCoreDraw>();var changed=_rules.Settle(account.SoulCore!,world,now,upper=>SampleAndRecord(upper,draws));
            if(changed)_rules.UpgradeToCurrent(account.SoulCore!);
            RefreshFormation(account,world,now);var response=new GetGrowthStateResponse{State=Project(account,world,now)};
            account.World=world.ToByteArray();
            if(changed){account.SoulCore!.Sequence++;Add(data,account,223,ByteString.CopyFrom(Guid.NewGuid().ToByteArray()),"Read",request.ToByteArray(),null,before,oldWorld,account.PartnerState!,response.ToByteArray(),draws,now);}
            return response;
        },(data,response,stamp)=>StampPublicationResponse(223,response.ToByteArray(),WorldService.RequireAccount(data,accountId),WorldService.ReadSavedWorld(WorldService.RequireAccount(data,accountId)),stamp,capturedAt));
        return GetGrowthStateResponse.Parser.ParseFrom(captured.Payload.Span);
    }
    public ExecuteGrowthActionResponse Execute(ulong accountId,ExecuteGrowthActionRequest request,ulong? expectedGeneration=null)
    {
        _rules.ValidateRequest(request,expectedGeneration);
        var key=Key(accountId,224,request.OpId);var requestHash=HashRequest(request.ToByteArray(),expectedGeneration);
        DateTimeOffset capturedAt=default;
        var captured=_store.CommitPublished(accountId,data=>
        {
            var account=WorldService.RequireAccount(data,accountId);var world=WorldService.ReadSavedWorld(account);RequireInitialized(account);
            var now=capturedAt=_clock.GetUtcNow();ResourceRecovery.Settle(world,now);
            if(data.Operations.TryGetValue(key,out var original))
            {
                if(original.ReceiptFormat!=ReceiptFormat||original.RequestSha256!=requestHash)throw Reject(ResultCode.RequestConflict,"SoulCore operation ID already belongs to different arguments or generation.");
                var old=original.SoulCoreReceipt!;ValidateFrozen(old,key);SettleReplayDay(data,account,world,now);
                var response=ActionResponse(account,world,now,true,request);account.World=world.ToByteArray();return response;
            }
            var before=Copy(account.SoulCore!);var oldWorld=world.ToByteArray();var partner=account.PartnerState!.ToArray();
            var draws=new List<SoulCoreDraw>();int Sample(int upper)=>SampleAndRecord(upper,draws);
            _rules.UpgradeToCurrent(account.SoulCore!);
            _rules.Settle(account.SoulCore!,world,now,Sample);
            _rules.Apply(account,world,account.SoulCore!,request,expectedGeneration,key,now,Sample);
            account.SoulCore!.Sequence++;_rules.Validate(account.SoulCore);RefreshFormation(account,world,now);account.World=world.ToByteArray();
            var result=ActionResponse(account,world,now,false,request);
            Add(data,account,224,request.OpId,"Action",request.ToByteArray(),expectedGeneration,before,oldWorld,partner,result.ToByteArray(),draws,now);return result;
        },(data,response,stamp)=>StampPublicationResponse(224,response.ToByteArray(),WorldService.RequireAccount(data,accountId),WorldService.ReadSavedWorld(WorldService.RequireAccount(data,accountId)),stamp,capturedAt));
        return ExecuteGrowthActionResponse.Parser.ParseFrom(captured.Payload.Span);
    }
    private ExecuteGrowthActionResponse ActionResponse(AccountRecord account,EnterWorldResponse world,DateTimeOffset now,bool replayed,ExecuteGrowthActionRequest request)
    {
        var response = Response(account, world, now, replayed);
        var isRebirth = DivineBlessing.IsRebirthRequest(request);
        if (request.Action == GrowthAction.GodspeedUpgrade || isRebirth)
        {
            DivineBlessing.Project(response.State, account, world, allowZero: isRebirth);
            var patchIds = isRebirth || request.Quantity == DivineBlessing.BreakSealItemId
                ? new uint[] { 40399, 40400, DivineBlessing.BreakSealItemId }
                : new uint[] { 40399, 40400 };
            foreach (var id in patchIds)
                response.ItemPatches.Add(new GrowthItemPatch { ItemId=id, Quantity=world.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==id)?.Quantity??0 });
        }
        return response;
    }
    private ExecuteGrowthActionResponse Response(AccountRecord account,EnterWorldResponse world,DateTimeOffset now,bool replayed)
    {
        var response=new ExecuteGrowthActionResponse{State=Project(account,world,now),Replayed=replayed,CombatState=HeartMethodService.Combat(world)};
        response.ItemPatches.Add(_catalog.Definitions.Keys.Order().Select(id=>new GrowthItemPatch{ItemId=id,Quantity=world.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==id)?.Quantity??0}));
        response.CurrencyPatches.Add(world.Wallet.Baseline.Currencies.Select(x=>new GrowthCurrencyPatch{CurrencyId=x.CurrencyId,Balance=x.Balance}));return response;
    }
    public GrowthState Project(AccountRecord account,EnterWorldResponse world,DateTimeOffset now)
    {
        return ProjectState(account,world,now,_catalog,_rewards.Growth,legacy:false);
    }
    internal static GrowthState ProjectState(AccountRecord account,EnterWorldResponse world,DateTimeOffset now,SoulCoreCatalog catalog,HeroGrowth growth,bool? legacy=null)
    {
        RequireInitialized(account);var progress=account.SoulCore!;
        var useLegacy=legacy??SoulCoreCatalog.IsLegacySource(progress.Version,progress.SourceSha256);
        var state=HeartMethodService.ProjectHeartState(account.HeartMethods,world,now.ToUnixTimeSeconds());
        state.DomainAura=growth.DomainAura.State(world,1);
        state.SoulCoreItems.Add(DefinitionIdsForProjection(catalog,useLegacy).Select(id=>new SoulCoreItem{DefinitionId=id,Quantity=checked((uint)(world.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==id)?.Quantity??0))}));
        state.SoulCoreCharts.Add(progress.Charts.OrderBy(x=>x.Key).Select(x=>new SoulCoreChart{ChartId=x.Key,ChapterId=catalog.Charts[x.Key].Chapter,Stars=x.Value}));
        state.SoulCoreBattleBaseId=progress.BattleBaseId;state.SoulCoreFightFigureCount=progress.FigureCount;state.SoulCoreAchievementIds.Add(progress.Achievements);
        state.Altar=new SoulCoreAltar{FreeDraws=now.ToUnixTimeMilliseconds()>=progress.NextFreeAtMs?1u:0u,GuaranteeRemain=4-checked((uint)(progress.TotalDraws%5)),SingleDrawDiamondCost=200,FiveDrawDiamondCost=888};
        state.Shop=new SoulCoreShop{Refreshes=progress.ManualRefreshUsed,RefreshLimit=checked(catalog.RefreshLimit(world.Profile.Baseline.VipLevel)+progress.PurchasedRefreshCount)};
        foreach(var offer in progress.Offers){state.Shop.OfferDefinitionIds.Add(offer.SourceId);state.Shop.Offers.Add(new SoulCoreShopOffer{DefinitionId=offer.SourceId,CurrencyId=offer.CurrencyId,Price=offer.Price,Purchased=offer.Purchased,RewardType=4,RewardDefinitionId=offer.DefinitionId,RewardQuantity=offer.Quantity});}
        state.Challenge=new SoulCoreChallenge{DefinitionId=progress.ChallengeSourceId,Refreshes=progress.TargetRefreshes,Challenges=progress.ChallengeAttempts,RefreshLimit=1,ChallengeLimit=catalog.ChallengeLimit(world.Profile.Baseline.VipLevel)};return state;
    }
    private void Add(SaveData data,AccountRecord account,ushort command,ByteString id,string kind,byte[] request,ulong? generation,SoulCoreProgress? before,byte[] worldBefore,byte[] partnerBefore,byte[] response,List<SoulCoreDraw> draws,DateTimeOffset now,SoulCoreBattleEvidence? battle=null,SoulCoreActivationProof? activation=null,SoulCoreBattleRoleInputs? battleInputs=null)
    {
        var key=Key(account.AccountId,command,id);
        var publication=CurrentStamp(data,account.AccountId);response=StampReceiptResponse(command,response,account,WorldService.ReadSavedWorld(account),publication,now);
        var receipt=new SoulCoreReceipt(SoulCoreCatalog.Version,SoulCoreCatalog.SourceSha256,account.AccountId,command,kind,request,generation,before,Copy(account.SoulCore!),worldBefore,account.World!,partnerBefore,account.HeartMethods,response,draws.ToArray(),now.ToUnixTimeMilliseconds(),battle,publication,activation,battleInputs,account.Titles,command==201?ShopPublications[^1]:null);
        if(kind!="Battle")ValidateFrozen(receipt,key,null,activation?.GroupDupCurrency);
        var record=new OperationRecord{ReceiptFormat=kind=="Battle"?BattleReceiptFormat:ReceiptFormat,SoulCoreReceipt=receipt,RequestSha256=HashRequest(request,generation),Response=response,CommittedAtMs=receipt.AtMs};
        data.Operations.Add(key,record);
        // A refreshed score shelf is necessarily a changed shop draft, audited before its publication.
        if (command == 201 && kind == "ScoreRead") _store.RegisterFinalReceipt(data,key,record);
        else FormationReceiptPolicy.AddCurrent(data,key,record);
        // A timed dress expiry can already be signed in this draft before the new battle;
        // validating after registering keeps CurrentReceipts consistent with the updated SoulCore progress.
        if(kind=="Battle")ValidateFrozen(receipt,key,data,activation?.GroupDupCurrency);
    }
    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit) =>
        ValidateSourceReceiptsCore(data,startupAudit,groupDupAlreadyValidated:false);

    // The owning cross startup has just validated GroupDup on this same secondary snapshot.
    internal void ValidateSecondaryGroupDupCarryovers(SaveData data)
    {
        if(data.Operations.Values.Any(record=>record.SoulCoreReceipt?.Activation?.Kind==SoulCoreMigrationGroupDupProof.Kind))
            ValidateSourceReceiptsCore(data,null,groupDupAlreadyValidated:true);
    }

    private void ValidateSourceReceiptsCore(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit, bool groupDupAlreadyValidated)
    {
        FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        var cutoffs=data.Operations.Where(row=>row.Value.SoulCoreReceipt?.Activation?.Kind==SoulCoreMigrationGroupDupProof.Kind)
            .ToDictionary(row=>row.Value.SoulCoreReceipt!.AccountId,row=>(string?)row.Key);
        var carryovers=cutoffs.Count==0?null:groupDupAlreadyValidated?SoulCoreMigrationGroupDupProof.Rebuild(data,cutoffs):VerifyGroupDupCarryovers(data,cutoffs);
        foreach(var (key,record)in data.Operations.Where(x=>IsReceipt(x.Value)))
        {
            var receipt=record.SoulCoreReceipt!;
            var carryover=receipt.Activation?.Kind==SoulCoreMigrationGroupDupProof.Kind?carryovers![receipt.AccountId]:null;
            ValidateFrozen(receipt,key,data,carryover);
        }
        foreach(var account in data.Accounts.Where(x=>x.SoulCore is not null))_rules.Validate(account.SoulCore!);
    }
    internal Dictionary<ulong,SoulCoreGroupDupCurrencyProof?> VerifyGroupDupCarryovers(SaveData data,IReadOnlyDictionary<ulong,string?> cutoffs)
    {
        if(data.GroupDup is not null)_battlePlayers.Value.GroupDup.ValidateSourceReceipts(data);
        else GroupDupService.ValidateState(data);
        return SoulCoreMigrationGroupDupProof.Rebuild(data,cutoffs);
    }
    private void ValidateFrozen(SoulCoreReceipt receipt,string key,SaveData? sourceHistory=null,SoulCoreGroupDupCurrencyProof? groupDupCurrency=null)
    {
        if (receipt.Kind == "Battle" && sourceHistory is null)
        {
            // Replay uses the authenticated pre-commit root, including the precise receipt prefix.
            _store.ReadUnsettledProjection(history => { ValidateFrozenCore(receipt, key, history); return true; });
            return;
        }
        ValidateFrozenCore(receipt, key, sourceHistory, groupDupCurrency);
    }

    private void ValidateFrozenCore(SoulCoreReceipt receipt,string key,SaveData? sourceHistory,SoulCoreGroupDupCurrencyProof? groupDupCurrency=null)
    {
        ValidateActivation(receipt);
        if(!SoulCoreCatalog.IsAcceptedSource(receipt.Version,receipt.SourceSha256))throw new InvalidDataException("SoulCore receipt carries an unknown source identity.");
        var legacy=SoulCoreCatalog.IsLegacySource(receipt.Version,receipt.SourceSha256);
        var shopPublication = ResolveShopPublication(receipt);
        var world=EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore);var now=DateTimeOffset.FromUnixTimeMilliseconds(receipt.AtMs);ResourceRecovery.Settle(world,now);
        var account=new AccountRecord{AccountId=receipt.AccountId,Username="frozen-source-execution",PasswordSalt=[],PasswordHash=[],ResumeCredential=[],RegistrationId=[],RegistrationRequestHash="",World=world.ToByteArray(),PartnerState=receipt.PartnerBefore,HeartMethods=receipt.HeartBefore,Titles=receipt.TitlesBefore};
        SoulCoreBattleRoleInputs.HistorySelection? historyKeys=null;
        if(receipt.Kind=="Battle")
        {
            historyKeys=(receipt.BattleRoleInputs??throw new InvalidDataException("Core battle role inputs were removed.")).Restore(account,sourceHistory!,key);
            account.DressState=DressService.ReadBattlePredecessor(sourceHistory!,key,receipt.AccountId,world);
        }
        byte[]? scoreResponse=null;
        var cursor=0;int Sample(int upper){if(cursor>=receipt.Draws.Length||receipt.Draws[cursor].Upper!=upper||receipt.Draws[cursor].Value<0||receipt.Draws[cursor].Value>=upper)throw new InvalidDataException("SoulCore frozen RNG bound, order or value differs.");return receipt.Draws[cursor++].Value;}
        if(receipt.Kind=="Initialize")
        {
            if(receipt.Activation!.GroupDupCurrency!=groupDupCurrency)
                throw new InvalidDataException("SoulCore frozen currency 87 does not match its authenticated GroupDup predecessor.");
            account.SoulCore=_rules.Initialize(world,now,Sample,groupDupCurrency,legacy);
        }
        else
        {
            account.SoulCore=Copy(receipt.Before!);if(!legacy)_rules.UpgradeToCurrent(account.SoulCore);if(receipt.Kind=="DayRead")_rules.SettleDay(account.SoulCore,world,now);else _rules.Settle(account.SoulCore,world,now,Sample);
            if(receipt.Kind=="ScoreBuy")scoreResponse=ApplyScorePurchase(account,world,DLHH.Protocol.Shop.V1.PurchaseShopItemRequest.Parser.ParseFrom(receipt.Request),now,_sourceShop.Value).ToByteArray();
            else if(receipt.Kind=="Action"){var request=ExecuteGrowthActionRequest.Parser.ParseFrom(receipt.Request);_rules.ValidateRequest(request,receipt.ExpectedGeneration);var preserveLegacy=request.Action==GrowthAction.GodspeedUpgrade&&DivineBlessing.IsLegacySavedWorld(receipt.WorldAfter);_rules.Apply(account,world,account.SoulCore,request,receipt.ExpectedGeneration,key,now,Sample,preserveLegacy);}
            else if(receipt.Kind=="Battle")ExecuteBattle(account,world,account.SoulCore,DLHH.Protocol.SoulCore.V1.StartSoulCoreChallengeRequest.Parser.ParseFrom(receipt.Request),receipt.ExpectedGeneration!.Value,now,Sample,receipt.Battle??throw new InvalidDataException("SoulCore battle evidence was removed."),sourceHistory!,historyKeys,scenarioVersion:receipt.Version);
            else if(receipt.Kind=="ScoreRead")
            {
                RecruitService.Settle(world.Shop.Baseline,now);
                scoreResponse=_sourceShop.Value.ProjectFrozenCoreShop(account,world,shopPublication).ToByteArray();
            }
            else if(receipt.Kind is not("Read" or "DayRead"))throw new InvalidDataException("SoulCore receipt kind is not an executable approved operation.");
            account.SoulCore.Sequence++;
        }
        _rules.Validate(account.SoulCore);
        // Shop/day producers retain their frozen formation and buff evaluation clock.
        if(receipt.Kind is "Initialize" or "Read" or "Action" or "Battle")RefreshFormation(account,world,now);
        if(cursor!=receipt.Draws.Length||!Bytes(account.SoulCore).SequenceEqual(Bytes(receipt.After))||!world.ToByteArray().SequenceEqual(receipt.WorldAfter))throw new InvalidDataException("SoulCore frozen complete state or actual wallet/inventory transition differs from source execution.");
        account.World=world.ToByteArray();
        var response=receipt.Command is 68 or 201?scoreResponse!:receipt.Command==261?BattleEnvelope(receipt.Battle!,BattleCommit(account,world,now,receipt.Battle!,false,legacy)).ToByteArray():receipt.Command==224?BuildReceiptActionResponseForRequest(account,world,now,false,ExecuteGrowthActionRequest.Parser.ParseFrom(receipt.Request),legacy).ToByteArray():new GetGrowthStateResponse{State=ProjectState(account,world,now,_catalog,_rewards.Growth,legacy)}.ToByteArray();
        response=StampReceiptResponseWithSource(receipt.Command,response,account,world,receipt.Publication??throw new InvalidDataException("SoulCore receipt is missing its actual publication capture."),now,receipt.SourceSha256);
        if(!response.SequenceEqual(receipt.Response))throw new InvalidDataException("SoulCore frozen original growth response differs from actual state and source.");
    }
    public static void ValidateContextHeader(SoulCoreCombatContext context)
    {if(!SoulCoreCatalog.IsAcceptedSource(context.Version,context.SourceSha256)||context.Charts is null||context.Achievements is null)throw new InvalidDataException("Frozen Core context has missing or different source identity.");}
    public static SoulCoreCombatContext? CombatContext(SoulCoreProgress? state)=>state is null?null:new(state.Version,state.SourceSha256,state.Sequence,state.Charts.ToDictionary(x=>x.Key,x=>x.Value),state.Achievements.ToArray(),state.BattleBaseId);
    private void RefreshFormation(AccountRecord account,EnterWorldResponse world,DateTimeOffset now)
    {
        var partners=GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState);
        _rewards.Growth.ApplyFormation(world,partners,HeartMethodService.Context(account,now));account.PartnerState=partners.ToByteArray();
    }
    private void SettleReplayDay(SaveData data,AccountRecord account,EnterWorldResponse world,DateTimeOffset now)
    {
        var before=Copy(account.SoulCore!);var worldBefore=world.ToByteArray();
        if(!_rules.SettleDay(account.SoulCore!,world,now))return;
        _rules.UpgradeToCurrent(account.SoulCore!);
        account.SoulCore!.Sequence++;account.World=world.ToByteArray();
        Add(data,account,223,ByteString.CopyFrom(Guid.NewGuid().ToByteArray()),"DayRead",new GetGrowthStateRequest().ToByteArray(),null,before,worldBefore,account.PartnerState!,new GetGrowthStateResponse{State=Project(account,world,now)}.ToByteArray(),[],now);
    }
    public static bool IsReceipt(OperationRecord record)=>record.ReceiptFormat is ReceiptFormat or BattleReceiptFormat||record.SoulCoreReceipt is not null;
    public static void ValidateState(SaveData data)
    {
        var registry=data.FormationReceiptAudit?.CurrentReceipts??[];
        var byOwner=registry.Select((row,position)=>(Row:row,Position:position)).ToLookup(entry=>entry.Row.AccountId);
        var foreignTimelines=new Dictionary<ulong,(int Position,SoulCoreProgress After)[]>();
        foreach(var account in data.Accounts)
        {
            uint[]? blessings = null;
            ulong[]? blessingBreakSeals = null;
            SoulCoreProgress? previous=null;
            SoulCoreReceipt? last=null;
            foreach(var (row,position) in byOwner[account.AccountId])
            {
                var record=data.Operations[row.OperationKey];
                if(record.PartnerRecovery is{} recovery&&(!Bytes(recovery.CultivationBefore.Core).SequenceEqual(Bytes(previous))||!Bytes(recovery.CultivationAfter.Core).SequenceEqual(Bytes(previous))))
                    throw new InvalidDataException("Partner recovery frozen Core input or retained shared Core progress differs from its actual protected predecessor.");
                if(record.ReceiptFormat==DivinityService.CoreContextReceiptFormat && !FrozenCoreBytes(data,row.OperationKey,record).SequenceEqual(Bytes(CombatContext(previous))))throw new InvalidDataException("Divinity frozen Core context differs from the actual preceding protected Core sequence.");
                if(record.ReceiptFormat is SoulToolService.CoreContextReceiptFormat or HiddenWeaponService.CoreContextReceiptFormat && !FrozenCoreBytes(data,row.OperationKey,record).SequenceEqual(Bytes(CombatContext(previous))))throw new InvalidDataException("Soul tool/hidden weapon frozen Core context differs from its actual protected predecessor.");
                if(record.ReceiptFormat==HeartMethodService.CoreContextReceiptFormat&&!FrozenCoreBytes(data,row.OperationKey,record).SequenceEqual(Bytes(CombatContext(previous))))throw new InvalidDataException("Heart frozen Core context differs from its actual protected predecessor.");
                if(record.ReceiptFormat==WorldBossService.ReceiptFormat && JsonSerializer.Deserialize<WorldBossOperationReceipt>(record.Response)!.SoulCoreBefore is {} bossCore && (previous is null||bossCore.AccountId!=account.AccountId||bossCore.Sequence!=previous.Sequence||!Bytes(bossCore.Core).SequenceEqual(Bytes(CombatContext(previous)))))throw new InvalidDataException("World-Boss frozen Core context differs from its actual protected predecessor.");
                if(record.ReceiptFormat is BeastService.CoreContextReceiptFormat or SoulBoneRobService.CoreContextReceiptFormat)
                {
                    var context=record.ReceiptFormat==BeastService.CoreContextReceiptFormat?JsonSerializer.Deserialize<BeastOperationReceipt>(record.Response)!.SoulCoreBefore:JsonSerializer.Deserialize<SoulBoneRobReceipt>(record.Response)!.SoulCoreBefore;
                    if(previous is null||context is null||context.AccountId!=account.AccountId||context.Sequence!=previous.Sequence||!Bytes(context.Core).SequenceEqual(Bytes(CombatContext(previous))))throw new InvalidDataException("Foreign source battle Core context differs from the actual preceding protected account generation.");
                }
                if(record.ReceiptFormat==SoulBoneRobService.PvpReceiptFormat)
                {
                    var pvp=JsonSerializer.Deserialize<SoulBoneRobReceipt>(record.Response)!.Pvp!;
                    if(pvp.BeforeAttackerAccount.Length!=0)ValidateFrozenAccountCore(JsonSerializer.Deserialize<AccountRecord>(pvp.BeforeAttackerAccount)!,position);
                    if(pvp.BeforeVictimAccount.Length!=0)ValidateFrozenAccountCore(JsonSerializer.Deserialize<AccountRecord>(pvp.BeforeVictimAccount)!,position);
                }
                if(record.ReceiptFormat==ArenaService.CoreContextReceiptFormat)
                {
                    var arena=record.ArenaReceipt!;ValidateFrozenAccountCore(arena.BeforeAccount,position);
                    if(arena.BeforeTarget is not null)ValidateFrozenAccountCore(arena.BeforeTarget,position);
                    ArenaService.ValidateCoreFormat(record);
                }
                if(record.ReceiptFormat==DungeonService.CoreContextReceiptFormat)
                {
                    var dungeon=JsonSerializer.Deserialize<SavedDungeonBattle>(record.Response)!;
                    if(previous is null||dungeon.SoulCoreBefore is not {} frozen||frozen.AccountId!=account.AccountId||frozen.Sequence!=previous.Sequence||!Bytes(frozen.Core).SequenceEqual(Bytes(CombatContext(previous))))throw new InvalidDataException("Dungeon Core context differs from its actual preceding protected Core generation.");
                    DungeonService.ValidateCoreOperation(record,33);
                }
                if(!IsReceipt(record))continue;
                var value=record.SoulCoreReceipt??throw new InvalidDataException("SoulCore registered receipt metadata was removed.");ValidateActivation(value);_ = ResolveShopPublication(value);
                if(value.Activation is{Kind:"NewRole",CreationRequest: {} created}&&(!DLHH.Protocol.Profile.V1.CreateRoleRequest.Parser.ParseFrom(created).CreationId.Span.SequenceEqual(account.CreationId)||FormationReceiptPolicy.Hash(created)!=account.CreationRequestHash))throw new InvalidDataException("Core new-role origin no longer matches the real committed creation identity.");
                if(value.Publication is null||value.Publication.AccountId!=account.AccountId||value.Publication.ActivationId.Length!=32||!value.Publication.ActivationId.All(char.IsAsciiHexDigit))throw new InvalidDataException("Core protected operation lacks its frozen actual publication identity.");
                if(record.ReceiptFormat!=(value.Kind=="Battle"?BattleReceiptFormat:ReceiptFormat)||!SoulCoreCatalog.IsAcceptedSource(value.Version,value.SourceSha256)||value.AccountId!=account.AccountId||value.Command!=row.Command||value.Command is not(68 or 201 or 223 or 224 or 261)||record.RequestSha256!=HashRequest(value.Request,value.ExpectedGeneration)||record.CommittedAtMs!=value.AtMs||!record.Response.SequenceEqual(value.Response)||!Bytes(previous).SequenceEqual(Bytes(value.Before))||value.After.Sequence!=(previous is null?0:checked(previous.Sequence+1))||previous is null&&value.Kind!="Initialize"||previous is not null&&value.Kind=="Initialize")throw new InvalidDataException("SoulCore protected receipt source, actor, sequence or original bytes differ.");
                if (value.Command == 224)
                {
                    var request = ExecuteGrowthActionRequest.Parser.ParseFrom(value.Request);
                    if(value.Kind!="Action"||Key(value.AccountId,224,request.OpId)!=row.OperationKey)throw new InvalidDataException("SoulCore action request and protected operation identity differ.");
                    DivineBlessing.Audit(request, value.Response, ref blessings, ref blessingBreakSeals);
                }
                if(value.Command==261&&(value.Kind!="Battle"||value.ExpectedGeneration is null or 0||value.Battle is null||value.BattleRoleInputs is null||Key(value.AccountId,261,DLHH.Protocol.SoulCore.V1.StartSoulCoreChallengeRequest.Parser.ParseFrom(value.Request).OpId)!=row.OperationKey)||value.Command!=261&&(value.Battle is not null||value.BattleRoleInputs is not null))throw new InvalidDataException("SoulCore battle source, generation, original request or complete trace is missing or relabeled.");
                if(value.Command==68&&(value.Kind!="ScoreBuy"||value.ExpectedGeneration is not null||!(SoulCoreCatalog.IsLegacySource(value.Version,value.SourceSha256)?SoulCoreCatalog.IsLegacyScoreOffer(DLHH.Protocol.Shop.V1.PurchaseShopItemRequest.Parser.ParseFrom(value.Request).OfferId):SoulCoreCatalog.IsScoreOffer(DLHH.Protocol.Shop.V1.PurchaseShopItemRequest.Parser.ParseFrom(value.Request).OfferId))||Key(value.AccountId,68,DLHH.Protocol.Shop.V1.PurchaseShopItemRequest.Parser.ParseFrom(value.Request).OpId)!=row.OperationKey))throw new InvalidDataException("SoulCore score purchase identity or actual source request differs.");
                if(value.Command==201&&(value.Kind!="ScoreRead"||value.Request.Length!=0||value.ExpectedGeneration is not null))throw new InvalidDataException("SoulCore source-shop read identity differs.");
                previous=value.After;last=value;
            }
            if(last is not null)
            {
                var world=WorldService.ReadSavedWorld(account);
                DivineBlessing.Match(world, blessings, blessingBreakSeals);
                foreach(var currencyId in new uint[]{87,89})
                    if(world.Wallet?.Baseline?.Currencies.Count(row=>row.CurrencyId==currencyId)!=1)
                        throw new InvalidDataException($"SoulCore role {account.AccountId} requires exactly one activated wallet currency {currencyId}.");
                var expected=EnterWorldResponse.Parser.ParseFrom(last.WorldAfter).Shop.Baseline.Purchases.Where(x=>SoulCoreCatalog.IsScoreOffer(x.OfferId)).OrderBy(x=>x.OfferId).Select(x=>x.ToByteArray()).ToArray();
                var actual=world.Shop.Baseline.Purchases.Where(x=>SoulCoreCatalog.IsScoreOffer(x.OfferId)).OrderBy(x=>x.OfferId).Select(x=>x.ToByteArray()).ToArray();
                if(!Bytes(expected).SequenceEqual(Bytes(actual)))throw new InvalidDataException("SoulCore live52 score-shop quotas differ from their actual protected purchase/day sequence.");
            }
            else if (account.World != null) DivineBlessing.Match(WorldService.ReadSavedWorld(account), null);
            if(!Bytes(previous).SequenceEqual(Bytes(account.SoulCore)))throw new InvalidDataException("SoulCore live progress differs from its complete independently protected committed sequence.");
        }

        void ValidateFrozenAccountCore(AccountRecord frozen,int beforePosition)
        {
            if(!foreignTimelines.TryGetValue(frozen.AccountId,out var timeline))
            {
                timeline=byOwner[frozen.AccountId]
                    .Select(entry=>(entry.Position,Core:data.Operations[entry.Row.OperationKey].SoulCoreReceipt))
                    .Where(entry=>entry.Core is not null).Select(entry=>(entry.Position,entry.Core!.After)).ToArray();
                foreignTimelines.Add(frozen.AccountId,timeline);
            }
            // The registry order is the authenticated chronology, including commits at identical wall times.
            var left=0;var right=timeline.Length;
            while(left<right)
            {
                var middle=left+(right-left)/2;
                if(timeline[middle].Position<beforePosition)left=middle+1;else right=middle;
            }
            var preceding=left==0?null:timeline[left-1].After;
            if(!Bytes(preceding).SequenceEqual(Bytes(frozen.SoulCore)))throw new InvalidDataException("Foreign-module frozen Core differs from the actual preceding protected source account sequence.");
        }
    }
    private static void ValidateActivation(SoulCoreReceipt receipt)
    {
        if(receipt.Kind!="Initialize"){if(receipt.Activation is not null)throw new InvalidDataException("Only actual Core initialization can carry activation provenance.");return;}
        var proof=receipt.Activation??throw new InvalidDataException("Core initialization has no explicit new-role or selected-backup provenance.");
        if(proof.Kind is "BackedMigration" or SoulCoreMigrationGroupDupProof.Kind)
        {
            if(proof.BackupPath is null||!Path.IsPathFullyQualified(proof.BackupPath)||proof.BeforeSaveSha256 is null||proof.BeforeSaveSha256.Length!=64||!proof.BeforeSaveSha256.All(char.IsAsciiHexDigit)||proof.CreationRequest is not null)
                throw new InvalidDataException("Core migration source backup identity is incomplete.");
            if(proof.Kind=="BackedMigration"?proof.GroupDupCurrency is not null:
                proof.GroupDupCurrency is not { Rule:SoulCoreMigrationGroupDupProof.Rule, SourceSha256:GroupDupCatalog.SourceSha256, AwardCount:>0, Balance:>0, AwardReceiptsSha256.Length:64 })
                throw new InvalidDataException("Core migration currency carryover provenance does not match the approved activation kind.");
        }
        else if(proof.Kind=="NewRole")
        {if(proof.BackupPath is not null||proof.BeforeSaveSha256 is not null||proof.CreationRequest is null||proof.GroupDupCurrency is not null)throw new InvalidDataException("Core new-role activation carries foreign or missing provenance.");var request=DLHH.Protocol.Profile.V1.CreateRoleRequest.Parser.ParseFrom(proof.CreationRequest);var role=EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore).Profile.Baseline.Role;if(request.CreationId.Length!=16||request.Name!=role.Name||request.Sex!=role.Sex)throw new InvalidDataException("Core new-role initialization differs from its actual role creation request.");}
        else throw new InvalidDataException("Core activation kind is not an explicitly approved source origin.");
    }
    internal static WorldPublicationStamp CurrentStamp(SaveData data,ulong accountId)
    {
        var state=data.PublicationState??throw new InvalidDataException("Core operation requires explicitly activated publication.");
        return new(state.ActivationId,state.CommitSequence,accountId);
    }
    internal byte[] StampReceiptResponse(uint command,byte[] response,AccountRecord account,EnterWorldResponse world,WorldPublicationStamp stamp,DateTimeOffset acceptedAt)
    {
        if(command==223)return GrowthDomainProtocol.StampReceipt(GetGrowthStateResponse.Parser.ParseFrom(response),account,world,stamp).ToByteArray();
        if(command==224)return GrowthDomainProtocol.StampReceipt(ExecuteGrowthActionResponse.Parser.ParseFrom(response),account,world,stamp).ToByteArray();
        if(command==261){var result=DLHH.Protocol.Battle.V1.BattleResult.Parser.ParseFrom(response);var commit=DLHH.Protocol.SoulCore.V1.SoulCoreBattleCommit.Parser.ParseFrom(result.StateOps);commit.Growth=GrowthDomainProtocol.StampReceipt(commit.Growth,account,world,stamp);result.StateOps=commit.ToByteString();return result.ToByteArray();}
        if(command is 68 or 201)
        {
            var growth=GrowthDomainProtocol.StampReceipt(new GetGrowthStateResponse{State=Project(account,world,acceptedAt)},account,world,stamp);
            if(command==68){var purchased=DLHH.Protocol.Shop.V1.PurchaseShopItemResponse.Parser.ParseFrom(response);purchased.Mutation=DLHH.Protocol.Shop.V1.ShopMutation.Parser.ParseFrom(SoulCoreShopProtocol.StampReceipt(purchased.Mutation,68,growth,account.AccountId));return purchased.ToByteArray();}
            return SoulCoreShopProtocol.StampReceipt(DLHH.Protocol.Shop.V1.GetShopConfigResponse.Parser.ParseFrom(response),201,growth,account.AccountId);
        }
        return response;
    }
    private int SampleAndRecord(int upper,List<SoulCoreDraw> draws){var value=_draw(upper);if(upper<=0||value<0||value>=upper)throw new InvalidDataException("SoulCore entropy returned an out-of-range source index.");draws.Add(new(upper,value));return value;}
    private static void RequireInitialized(AccountRecord account){if(account.SoulCore is null)throw Reject(ResultCode.RequestConflict,"SoulCore requires explicit backed-up source migration or new-role initialization; login cannot initialize it.");}
    internal static T Copy<T>(T value)=>JsonSerializer.Deserialize<T>(Bytes(value))!;
    private static byte[] FrozenCoreBytes(SaveData data, string key, OperationRecord record)
    {
        return SoulCoreContextAuditCache.Frozen(data, key, record, Decode);

        static byte[] Decode(OperationRecord value) => Bytes(value.ReceiptFormat switch
        {
            DivinityService.CoreContextReceiptFormat => DivinityService.FrozenCoreContext(value),
            SoulToolService.CoreContextReceiptFormat => SoulToolService.FrozenCoreContext(value),
            HiddenWeaponService.CoreContextReceiptFormat => HiddenWeaponService.FrozenCoreContext(value),
            HeartMethodService.CoreContextReceiptFormat => HeartMethodService.FrozenCoreContext(value),
            _ => throw new InvalidDataException("Unsupported frozen Core context receipt format.")
        });
    }

    private static byte[] Bytes<T>(T value)=>JsonSerializer.SerializeToUtf8Bytes(value);
    private static string HashRequest(byte[] request,ulong? generation)=>FormationReceiptPolicy.Hash(Bytes(new{Request=request,ExpectedGeneration=generation}));
    private static string Key(ulong account,ushort command,ByteString op)=>$"{account}/{command}/{Convert.ToHexString(op.Span)}";
    private static CommandRejectedException Reject(ResultCode code,string text)=>new(code,text);
}
