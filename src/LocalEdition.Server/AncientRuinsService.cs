using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.AncientRuins.V1;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class AncientRuinsService
{
    public const string ReceiptFormat="ancient-ruins-receipt-v1";
    private const int RankingCombatPowerField=8;
    private readonly LocalStore store;
    private readonly TimeProvider clock;
    private readonly AncientRuinsCatalog catalog;
    private readonly ArenaCatalog arena;
    private readonly AcquisitionRewards rewards;
    private readonly DungeonService battle;
    private readonly Func<int,int> draw,battleDraw;
    private readonly Lazy<(ulong Id,ulong Power)[]> seats;

    public AncientRuinsService(LocalStore store,TimeProvider clock,string catalogRoot,Func<int,int>? draw=null,Func<int,int>? battleDraw=null)
    {
        this.store=store;this.clock=clock;catalog=new(catalogRoot);arena=new(catalogRoot);rewards=new(catalogRoot);
        var growth=new HeroGrowth(Path.Combine(catalogRoot,"formation-catalog.json"),Path.Combine(catalogRoot,"partner-development-catalog.json"));
        battle=new(store,clock,new DungeonCatalog(catalogRoot),Path.Combine(catalogRoot,"ItemCatalog.bytes"),growth);
        this.draw=draw??RandomNumberGenerator.GetInt32;this.battleDraw=battleDraw??RandomNumberGenerator.GetInt32;
        seats=new(()=>Enumerable.Range(1,5000).Select(id=>((ulong)id,arena.NpcActors((ulong)id).Aggregate(0uL,(sum,a)=>checked(sum+a.Hero.CombatPower)))).ToArray());
    }

    public BattleResult Execute(ulong accountId,ExecuteAncientRuinsRequest request)
    {
        ValidateRequest(request);
        return store.CommitWithBattleEquipmentKeys(accountId,(data,equipmentKeys)=>{
            var account=Account(data,accountId);var world=World(account);Gate(world);
            var key=Key(accountId,request.OperationId);
            if(data.Operations.TryGetValue(key,out var saved)){
                ValidateOperationSource(saved);ValidateCommitted(saved,request.OperationId,271);
                if(saved.RequestSha256!=Hash(request.ToByteArray()))throw Reject(ResultCode.RequestConflict,"Ancient-ruins operation ID is already bound to different parameters.");
                var replay=BattleResult.Parser.ParseFrom(saved.Response);var commit=AncientRuinsCommit.Parser.ParseFrom(replay.StateOps);
                if(account.AncientRuins is null)throw new InvalidDataException("Committed ancient-ruins operation has no current domain.");
                commit.State=Project(account.AncientRuins,world);commit.Replayed=true;rewards.Reconcile(commit.Grant,world);replay.StateOps=commit.ToByteString();return replay;
            }
            var now=clock.GetUtcNow();ResourceRecovery.Settle(world,now);account.World=world.ToByteArray();var before=Copy(account);
            var rewardTape=new List<AncientRuinsDraw>();var battleTape=new List<AncientRuinsDraw>();
            var roleInputs=SoulCoreBattleRoleInputs.Capture(data,account);
            var result=Reduce(data,account,world,request,now,upper=>Sample(draw,rewardTape,upper),upper=>Sample(battleDraw,battleTape,upper),null,out var actors,equipmentKeys);
            account.World=world.ToByteArray();
            var receipt=new AncientRuinsReceipt{AccountId=accountId,AtMs=now.ToUnixTimeMilliseconds(),Request=request.ToByteArray(),Response=result.ToByteArray(),BeforeAccount=before,AfterAccount=Copy(account),RewardDraws=rewardTape.ToArray(),BattleDraws=battleTape.ToArray(),Actors=actors,RoleInputs=roleInputs};
            var operation=new OperationRecord{RequestSha256=Hash(receipt.Request),Response=receipt.Response,CommittedAtMs=receipt.AtMs,ReceiptFormat=ReceiptFormat,AncientRuinsReceipt=receipt};
            data.Operations.Add(key,operation);store.RegisterFinalReceipt(data,key,operation);return result;
        });
    }

    public ListAncientRuinsRankingsResponse ListRankings(ulong accountId,ListAncientRuinsRankingsRequest request)
    {
        if(!request.Equals(new ListAncientRuinsRankingsRequest()))throw Reject(ResultCode.BadPayload,"Ancient-ruins ranking query has unknown fields.");
        if(AncientRuinsRankingEntry.Descriptor.FindFieldByNumber(RankingCombatPowerField) is not null ||
            AncientRuinsRankingEntry.Descriptor.FindFieldByNumber(RankingTitleProtocol.AncientRuinsTitleField) is not null)
            throw new InvalidDataException("The installed ancient-ruins rank protocol already owns field 8 or 50110.");
        var now=clock.GetUtcNow();
        var data=store.Read();Gate(World(Account(data,accountId)));var result=new ListAncientRuinsRankingsResponse{BusinessDay=Day(now)};
        var rows=data.Accounts.Where(a=>a.AncientRuins is not null).OrderByDescending(a=>a.AncientRuins!.HighestScore).ThenBy(a=>a.AccountId).ToArray();
        var equipmentHistory=new SoulCoreBattleRoleInputs.BeforeCurrentAction(data);
        for(var index=0;index<rows.Length;index++){
            var row=rows[index];var world=World(row);var main=battle.PrepareCurrentBattlePlayersWithEquipmentKeys(data,row,world,now,equipmentHistory.EquipmentKeys(row.AccountId),dressPvp:true).Single(a=>a.HiddenWeapon is null&&a.Hero.HeroInstanceId==1);
            var entry=new AncientRuinsRankingEntry{Rank=checked((uint)index+1),PlayerId=row.AccountId,PlayerName=world.Profile.Baseline.Role.Name,AvatarId=world.Profile.Baseline.Role.AvatarId,Level=world.Profile.Baseline.Role.Level,Quality=main.DisplayQuality,HighestScore=row.AncientRuins!.HighestScore};
            WriteRankingCombatPower(entry,world.Formation.Baseline.CombatPower);
            RankingTitleProtocol.Bind(entry,TitleService.RankingTitleId(data,row,now));
            result.Entries.Add(entry);if(row.AccountId==accountId)result.Mine=entry.Clone();
        }
        return result;
    }

    private static void WriteRankingCombatPower(AncientRuinsRankingEntry entry,ulong power)
    {
        // The pinned APK Protocol has fields 1–7; preserve its ABI and append power only to the live ranking reply.
        var wire=new byte[CodedOutputStream.ComputeTagSize(RankingCombatPowerField)+CodedOutputStream.ComputeUInt64Size(power)];
        using var output=new CodedOutputStream(wire);
        output.WriteTag(RankingCombatPowerField,WireFormat.WireType.Varint);output.WriteUInt64(power);output.CheckNoSpaceLeft();
        entry.MergeFrom(wire);
    }

    private BattleResult Reduce(SaveData history,AccountRecord account,EnterWorldResponse world,ExecuteAncientRuinsRequest request,DateTimeOffset now,Func<int,int> rewardRandom,Func<int,int> combatRandom,SoulCoreBattleRoleInputs.HistorySelection? historyKeys,out DungeonBattleActorSnapshot[] actorInputs,IReadOnlyList<string>? equipmentKeys=null)
    {
        IReadOnlyList<BattleCombatant> Players()=>equipmentKeys is null
            ? battle.PrepareCurrentBattlePlayers(history,account,world,now,historyKeys,dressPvp:true)
            : battle.PrepareCurrentBattlePlayersWithEquipmentKeys(history,account,world,now,equipmentKeys,dressPvp:true);
        ValidateRequest(request);Gate(world);actorInputs=[];var state=account.AncientRuins;
        if(state is null){
            if(request.Action!=AncientRuinsAction.Enter)throw Reject(ResultCode.ActivityUnavailable,"Enter ancient ruins before issuing a round action.");
            _=Players();
            state=new(){BusinessDay=Day(now),BattleRemaining=AncientRuinsCatalog.BattleLimit,InitialCombatPower=world.Formation.Baseline.CombatPower};
            state.Guards=Nearest(state.InitialCombatPower).Select((id,index)=>CreateGuard(id,checked((uint)index+1))).ToArray();account.AncientRuins=state;
        }
        if(now.ToUnixTimeMilliseconds()<state.ObservedAtMs||Day(now)<state.BusinessDay)throw Reject(ResultCode.RequestConflict,"Ancient-ruins accepted time moved backwards.");
        if(Day(now)>state.BusinessDay){state.BusinessDay=Day(now);state.FreeResetUsed=0;state.PaidResetCount=0;}
        state.ObservedAtMs=now.ToUnixTimeMilliseconds();var grantList=new List<ResourceRewardSummary>();DungeonBattleRun? run=null;
        switch(request.Action){
            case AncientRuinsAction.Enter:break;
            case AncientRuinsAction.Challenge:{
                var guard=state.Guards.Single(g=>g.TargetId==request.TargetId);
                if(!guard.Unlocked||guard.Passed||state.BattleRemaining==0)throw Reject(ResultCode.ActivityUnavailable,"Ancient-ruins target is locked,passed or no challenge remains.");
                var players=Players().Select(a=>a with{InitialCurrentHp=null}).ToArray();
                var enemies=guard.Actors.Select(RestoreActor).Select((a,i)=>a with{InitialCurrentHp=guard.CurrentHealth[i]}).ToArray();
                state.BattleRemaining--;run=DungeonBattleSimulation.Simulate(BattleId(account.AccountId,request.OperationId),new BattleScenario(request.TargetId,AncientRuinsCatalog.Version){BattleType=18},players.Concat(enemies).ToArray(),combatRandom);actorInputs=run.Actors.ToArray();
                guard.CurrentHealth=guard.Actors.Select(a=>run.FinalHealthByPosition[a.Position]).ToArray();
                if(run.Script.Completion==BattleCompletionReason.Victory){
                    guard.Passed=true;state.Score=checked(state.Score+AncientRuinsCatalog.WinScore);state.HighestScore=Math.Max(state.HighestScore,state.Score);
                    foreach(var id in catalog.Unlocks[guard.TargetId])state.Guards.Single(g=>g.TargetId==id).Unlocked=true;
                    grantList.Add(new(){RewardType=75,Quantity=AncientRuinsCatalog.WinCurrency});grantList.Add(Choose(catalog.WinExtras,rewardRandom));
                }
                break;
            }
            case AncientRuinsAction.ClaimBox:{
                if(!state.Guards.Any(g=>g.TargetId>=10&&g.Passed)||state.ClaimedBoxes.Contains(request.BoxId))throw Reject(ResultCode.ActivityUnavailable,"Ancient treasure is locked or already claimed this round.");
                var box=catalog.Boxes.Single(b=>b.DefinitionId==request.BoxId);SpendDiamonds(world,box.DiamondCost);grantList.Add(Choose(box.Rewards,rewardRandom));state.ClaimedBoxes=[..state.ClaimedBoxes,request.BoxId];break;
            }
            case AncientRuinsAction.Reset:
                if(state.FreeResetUsed<AncientRuinsCatalog.FreeResetLimit)state.FreeResetUsed++;
                else{
                    if(state.PaidResetCount>=catalog.PaidResetLimit(world.Profile.Baseline.VipLevel))throw Reject(ResultCode.ActivityUnavailable,"Ancient-ruins source paid-reset allowance is exhausted.");
                    SpendDiamonds(world,AncientRuinsCatalog.PaidResetCost);state.PaidResetCount++;
                }
                // First-entry source guards remain frozen across manual resets; no rematching or scaling.
                state.BattleRemaining=AncientRuinsCatalog.BattleLimit;state.Score=0;state.ClaimedBoxes=[];
                foreach(var guard in state.Guards){guard.Passed=false;guard.Unlocked=catalog.InitiallyUnlocked.Contains(guard.TargetId);guard.CurrentHealth=guard.Actors.Select(a=>DLHH.Protocol.Formation.V1.HeroSummary.Parser.ParseFrom(a.HeroSnapshot).Health).ToArray();}
                break;
            default:throw Reject(ResultCode.BadPayload,"Unknown ancient-ruins action.");
        }
        state.Sequence=checked(state.Sequence+1);var grant=rewards.Grant(account,world,now,grantList);var commit=new AncientRuinsCommit{OperationId=request.OperationId,Action=request.Action,State=Project(state,world),Grant=grant,Won=run?.Script.Completion==BattleCompletionReason.Victory};
        var result=new BattleResult{StateOps=commit.ToByteString()};
        if(run is not null){
            var raw=run.Script.ToByteArray();using var buffer=new MemoryStream();using(var zip=new GZipStream(buffer,CompressionLevel.Optimal,true))zip.Write(raw);
            result.BattleId=run.Script.BattleId;result.Compression=BattleScriptCompression.Gzip;result.FrozenScript=ByteString.CopyFrom(buffer.ToArray());result.FrozenScriptSha256=ByteString.CopyFrom(SHA256.HashData(raw));result.FrozenScriptUncompressedSize=checked((uint)raw.Length);
            result.Settlement=new(){Completion=run.Script.Completion,Rounds=run.Script.Rounds,SkipAllowed=true};result.Settlement.Rewards.AddRange(grantList.Select(r=>new BattleSettlementReward{RewardType=r.RewardType,DefinitionId=r.DefinitionId,Quantity=r.Quantity}));
        }
        return result;
    }

    private AncientRuinsState Project(AncientRuinsAccountState state,EnterWorldResponse world)
    {
        var result=new AncientRuinsState{BusinessDay=state.BusinessDay,BattleRemaining=state.BattleRemaining,BattleLimit=AncientRuinsCatalog.BattleLimit,FreeResetUsed=state.FreeResetUsed,FreeResetLimit=AncientRuinsCatalog.FreeResetLimit,PaidResetCount=state.PaidResetCount,ResetLimit=AncientRuinsCatalog.FreeResetLimit+catalog.PaidResetLimit(world.Profile.Baseline.VipLevel),PaidResetCost=AncientRuinsCatalog.PaidResetCost,Score=state.Score,HighestScore=state.HighestScore,AncientCurrencyBalance=Money(world,75),DiamondBalance=Money(world,3)};
        result.Targets.Add(state.Guards.Select(g=>new AncientRuinsTarget{TargetId=g.TargetId,Player=ArenaPlayer.Parser.ParseFrom(g.Player),Status=g.Passed?2u:g.Unlocked?1u:0u,Unlocked=g.Unlocked,CurrentHealth={g.CurrentHealth}}));
        var open=state.Guards.Any(g=>g.TargetId>=10&&g.Passed);result.Boxes.Add(catalog.Boxes.Select(b=>new AncientRuinsBox{DefinitionId=b.DefinitionId,DiamondPrice=b.DiamondCost,Claimed=state.ClaimedBoxes.Contains(b.DefinitionId),Claimable=open&&!state.ClaimedBoxes.Contains(b.DefinitionId),Rewards={b.Rewards.Select(r=>new AncientRuinsRewardRange{RewardType=r.RewardType,DefinitionId=r.DefinitionId,MinimumQuantity=r.MinimumQuantity,MaximumQuantity=r.MaximumQuantity,Weight=checked((ulong)r.Weight)})}}));return result;
    }

    private ulong[] Nearest(ulong power)=>seats.Value.OrderBy(s=>s.Power>power?s.Power-power:power-s.Power).ThenBy(s=>s.Id).Take(12).Select(s=>s.Id).ToArray();
    private AncientRuinsGuard CreateGuard(ulong npcId,uint targetId)
    {
        var actors=arena.NpcActors(npcId).ToArray();var first=actors[0];var appearance=arena.MonsterAppearance(first.Hero.HeroDefinitionId);
        var player=new ArenaPlayer{PlayerId=npcId,Robot=true,Name=$"遗迹守卫·{npcId}",Level=ArenaCatalog.NpcLevel(npcId),CombatPower=actors.Aggregate(0uL,(sum,a)=>checked(sum+a.Hero.CombatPower)),ModelId=first.ModelId,AvatarId=appearance.Icon,Quality=first.DisplayQuality,ZoneId=1,ZoneName="本地区"};
        player.Lineup.Add(actors.Select(a=>new ArenaLineupMember{Position=a.Position-6,Hero=a.Hero.Clone(),ModelId=a.ModelId,AvatarId=arena.MonsterAppearance(a.Hero.HeroDefinitionId).Icon,Quality=a.DisplayQuality,Faction=a.Faction,DisplayName=arena.MonsterAppearance(a.Hero.HeroDefinitionId).Name,Occupation=arena.MonsterAppearance(a.Hero.HeroDefinitionId).Occupation,SkillIds={new[]{a.Skills.Normal.Id,a.Skills.Ultimate.Id}.Concat(a.Skills.Combined is null?[]:new[]{a.Skills.Combined.Id})}}));
        return new(){TargetId=targetId,NpcId=npcId,Player=player.ToByteArray(),Actors=actors.Select(FreezeNpc).ToArray(),CurrentHealth=actors.Select(a=>a.Hero.Health).ToArray(),Unlocked=catalog.InitiallyUnlocked.Contains(targetId)};
    }
    private static ResourceRewardSummary Choose(AncientRuinsWeightedReward[] rows,Func<int,int> random){var total=rows.Sum(r=>r.Weight);var pick=random(total);var boundary=0;var row=rows.First(r=>(boundary=checked(boundary+r.Weight))>pick);var quantity=row.MinimumQuantity;if(row.MaximumQuantity!=row.MinimumQuantity)quantity=checked(quantity+(uint)random(checked((int)(row.MaximumQuantity-row.MinimumQuantity+1))));return new(){RewardType=row.RewardType,DefinitionId=row.DefinitionId,Quantity=quantity};}
    private static int Sample(Func<int,int> random,List<AncientRuinsDraw> tape,int upper){var value=random(upper);if(value<0||value>=upper)throw new InvalidDataException("Ancient-ruins RNG is outside the requested source interval.");tape.Add(new(upper,value));return value;}
    private static void ValidateRequest(ExecuteAncientRuinsRequest r){if(r.OperationId.Length!=16||r.Action is not(AncientRuinsAction.Enter or AncientRuinsAction.Challenge or AncientRuinsAction.ClaimBox or AncientRuinsAction.Reset)||r.Action==AncientRuinsAction.Challenge&&(r.TargetId is <1 or >12||r.BoxId!=0)||r.Action==AncientRuinsAction.ClaimBox&&(r.TargetId!=0||r.BoxId is <1 or >5)||r.Action is AncientRuinsAction.Enter or AncientRuinsAction.Reset&&(r.TargetId!=0||r.BoxId!=0)||!r.Equals(new ExecuteAncientRuinsRequest{OperationId=r.OperationId,Action=r.Action,TargetId=r.TargetId,BoxId=r.BoxId}))throw Reject(ResultCode.BadPayload,"Ancient-ruins action requires its exact16-byte operation and native target/box selector.");}
    private static void SpendDiamonds(EnterWorldResponse world,ulong amount){var balance=world.Wallet.Baseline.Currencies.Single(c=>c.CurrencyId==3);if(balance.Balance<amount)throw Reject(ResultCode.ShopCurrencyNotEnough,"Ancient-ruins diamond price is not affordable.");balance.Balance-=amount;}
    private static AccountRecord Account(SaveData data,ulong id)=>data.Accounts.SingleOrDefault(a=>a.AccountId==id&&a.World is not null)??throw Reject(ResultCode.RoleRequired,"Ancient ruins requires an existing role.");
    private static EnterWorldResponse World(AccountRecord account)=>EnterWorldResponse.Parser.ParseFrom(account.World);
    private static void Gate(EnterWorldResponse world){if(world.Profile.Baseline.Role.Level<AncientRuinsCatalog.MinimumPlayerLevel)throw Reject(ResultCode.ActivityUnavailable,"Ancient ruins opens at player70.");}
    private static ulong Money(EnterWorldResponse world,uint currency)=>world.Wallet.Baseline.Currencies.SingleOrDefault(c=>c.CurrencyId==currency)?.Balance??0;
    private static uint Day(DateTimeOffset now){var local=now.ToOffset(TimeSpan.FromHours(8));return checked((uint)(local.Year*10000+local.Month*100+local.Day));}
    private static string Key(ulong id,ByteString operation)=>$"{id}/271/{Convert.ToHexString(operation.Span)}";
    private static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    private static AccountRecord Copy(AccountRecord value)=>JsonSerializer.Deserialize<AccountRecord>(JsonSerializer.SerializeToUtf8Bytes(value))??throw new InvalidDataException("Ancient-ruins account snapshot is null.");
    private static bool Same<T>(T a,T b)=>JsonSerializer.SerializeToUtf8Bytes(a).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(b));
    private static CommandRejectedException Reject(ResultCode code,string message)=>new(code,message);
    private static ulong BattleId(ulong account,ByteString operation){Span<byte> bytes=stackalloc byte[24];BinaryPrimitives.WriteUInt64LittleEndian(bytes,account);operation.Span.CopyTo(bytes[8..]);var id=BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(bytes));if(id==0)throw new InvalidDataException("Ancient-ruins battle identity is zero.");return id;}
}
