using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Dungeon.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.SeaTrial.V1;
using DLHH.Protocol.Stage.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SeaTrialService
{
    private readonly LocalStore _store;
    private readonly TimeProvider _clock;
    private readonly DungeonCatalog _dungeons;
    private readonly HeroGrowth _growth;
    private readonly DungeonService _battle;
    private readonly AcquisitionRewards _rewards;
    private readonly Func<int,int> _draw;
    private readonly DailyTaskService _tasks;
    public SeaTrialCatalog Catalog { get; }
    public static IReadOnlyList<uint> BaseStageIds { get; } = Enumerable.Range(1,8).SelectMany(chapter => Enumerable.Range(1,8).Select(stage => checked(600000u + (uint)chapter * 100 + (uint)stage))).ToArray();
    public static IReadOnlyList<uint> StageIds { get; } = BaseStageIds.Concat(SeaTrialChapter9Extension.StageIds).ToArray();
    public static bool IsStage(uint id) => StageIds.Contains(id);
    public static bool IsChapter(uint id) => id is >= 17001 and <= 17008 or SeaTrialChapter9Extension.ChapterId;
    public static bool IsShopChapter(uint id) => id is >= 17001 and <= 17008;

    public SeaTrialService(LocalStore store, TimeProvider clock, DungeonCatalog dungeons, HeroGrowth growth,
        DungeonService battle, Func<int,int> draw)
    {
        _store=store;_clock=clock;_dungeons=dungeons;_growth=growth;_battle=battle;_draw=draw;
        Catalog=new(dungeons.CatalogRoot,dungeons.Enemies);_rewards=new(dungeons.CatalogRoot);
        _tasks=new(store,clock,dungeons.CatalogRoot);
        if(!Catalog.Stages.Select(row=>row.Id).SequenceEqual(StageIds))
            throw new InvalidDataException("Trial permanent source stage identities differ from the approved round1.");
    }

    public static void Initialize(AccountRecord account, EnterWorldResponse world, SeaTrialCatalog catalog, DateTimeOffset now)
    {
        if(account.SeaTrial is not null || world.StageProgress.SelectMany(block=>block.BaselineChunk.Chapters).Any(row=>IsChapter(row.ChapterId)))
            throw new InvalidDataException("Unknown existing trial progress cannot be inferred or overwritten during explicit activation.");
        account.SeaTrial=new(){Version=SeaTrialCatalog.Version,SourceSha256=SeaTrialCatalog.ManifestSha256,ActivatedAtMs=now.ToUnixTimeMilliseconds()};
        var date=now.ToOffset(TimeSpan.FromHours(8));var day=checked((uint)(date.Year*10000+date.Month*100+date.Day));
        foreach(var group in catalog.Stages.GroupBy(row=>row.ChapterId))
            world.StageProgress[0].BaselineChunk.Chapters.Add(new ChapterStageProgress{ChapterId=group.Key,AttemptBusinessDay=day,
                Checkpoints={group.Select(row=>new CheckpointStageProgress{StageId=row.Id})}});
    }

    public GetDungeonChapterViewResponse View(ulong accountId,GetDungeonChapterViewRequest request)
    {
        if(!IsChapter(request.ChapterId))throw Reject(ResultCode.BadPayload,"Trial chapter must be one of the supported SeaTrial chapters.");
        var captured=_store.ReadPublished(accountId,(data,stamp)=>
        {
            var (account,world)=Read(data,accountId);ValidateState(data,account,world);
            var viewWorld=world;
            if(request.ChapterId==SeaTrialChapter9Extension.ChapterId&&!HasChapter(world,SeaTrialChapter9Extension.ChapterId))
            {
                viewWorld=world.Clone();
                EnsureChapter17010(viewWorld,_clock.GetUtcNow());
            }
            var result=new GetDungeonChapterViewResponse{ChapterId=request.ChapterId,StageProgress={viewWorld.StageProgress.Select(row=>row.Clone())}};
            var stage=Catalog.Stages.Where(row=>row.ChapterId==request.ChapterId).OrderBy(row=>row.Order).Last();
            if(Catalog.Boxes.TryGetValue(stage.Id,out var boxReward))
                result.Boxes.Add(new DungeonBoxRule{Kind=DungeonBoxKind.Checkpoint,ChapterId=stage.ChapterId,StageId=stage.Id,
                    Rewards={Summary(boxReward)}});
            result.RewardPreviews.Add(Catalog.Stages.Where(row=>row.ChapterId==request.ChapterId).Select(row=>
            {
                var preview=new DungeonStageRewardPreview{StageId=row.Id,Experience=checked((ulong)viewWorld.Profile.Baseline.Role.Level*20)};
                LocalEdition.PlayerActions.SeaTrialObjectiveRewardWire.Publish(preview,row.Targets.Select(Summary).ToArray());
                return preview;
            }));
            return SeaTrialProtocol.Stamp(result,180,viewWorld,stamp);
        });
        return GetDungeonChapterViewResponse.Parser.ParseFrom(captured.Payload.Span);
    }

    public BattleResult Battle(ulong accountId,StartDungeonBattleRequest request)
    {
        Operation(request.OpId);
        if(!IsStage(request.StageId)||!request.Equals(new StartDungeonBattleRequest{OpId=request.OpId,StageId=request.StageId}))
            throw Reject(ResultCode.BadPayload,"Trial battle requires an exact source stage,16-byte operation and no unknown request fields.");
        var key=Key(accountId,33,request.OpId);var hash=RequestHash(request);
        var captured=_store.CommitPublished(accountId,data=>
        {
            var (account,world)=Read(data,accountId);ValidateState(data,account,world);
            var now=_clock.GetUtcNow();ResourceRecovery.Settle(world,now);
            if(data.Operations.TryGetValue(key,out var prior))
            {
                if (DailyDungeonService.IsReceipt(prior)) throw Reject(ResultCode.RequestConflict, "Dungeon operation ID already belongs to another request.");
                var old=RequireReceipt(prior,key,hash,33);
                var result=BattleResult.Parser.ParseFrom(old.Response);var commit=DungeonBattleCommit.Parser.ParseFrom(result.StateOps);
                Reconcile(commit,world,old.Battle!.StageId);commit.Replayed=true;result.StateOps=commit.ToByteString();
                account.World=world.ToByteArray();return result;
            }
            var before=Copy(account.SeaTrial!);var beforeWorld=world.ToByteArray();var beforePartners=account.PartnerState!.ToArray();
            var heart=account.HeartMethods is null?null:Copy(account.HeartMethods);var inputs=SoulCoreBattleRoleInputs.Capture(data,account);
            var prepared=Play(data,account,world,request,now,null,null,_store.ReadBattleEquipmentKeysInDraft(data, accountId));
            account.World=world.ToByteArray();
            var response=Envelope(prepared.Evidence,prepared.Commit);
            var receipt=new SeaTrialReceipt(SeaTrialCatalog.Version,SeaTrialCatalog.ManifestSha256,accountId,33,now.ToUnixTimeMilliseconds(),
                request.ToByteArray(),response.ToByteArray(),before,Copy(account.SeaTrial!),beforeWorld,account.World,beforePartners,account.PartnerState!,heart,inputs,
                prepared.Evidence,prepared.Power,prepared.Name,CoreBefore:account.SoulCore is null?null:SoulCoreService.Copy(account.SoulCore),TitlesBefore:account.Titles);
            Save(data,key,hash,receipt);return response;
        },(data,result,stamp)=>SeaTrialProtocol.Stamp(result,33,WorldService.ReadSavedWorld(WorldService.RequireAccount(data,accountId)),stamp));
        return BattleResult.Parser.ParseFrom(captured.Payload.Span);
    }

    private (SeaTrialBattleEvidence Evidence,DungeonBattleCommit Commit,ulong Power,string Name) Play(SaveData source,AccountRecord account,EnterWorldResponse world,
        StartDungeonBattleRequest request,DateTimeOffset now,SeaTrialBattleEvidence? frozen,SoulCoreBattleRoleInputs.HistorySelection? history,
        IReadOnlyList<string>? equipmentKeys = null, FormationReceiptPolicy.StartupAudit? startupAudit = null)
    {
        var stage=Catalog.Stages.Single(row=>row.Id==request.StageId);
        if(stage.ChapterId==SeaTrialChapter9Extension.ChapterId)EnsureChapter17010(world,now);
        var checkpoint=Checkpoint(world,stage.Id);
        if(checkpoint.PassedStarMask==7)throw Reject(ResultCode.ActivityUnavailable,"本轮三项目标已经全部达成，不能继续挑战。");
        var previousChapter=SeaTrialChapter9Extension.PreviousChapter(stage.ChapterId);
        if(stage.PreviousStageId is { } previous&&Checkpoint(world,previous).PassedStarMask==0 ||
            previousChapter is { } prevChapter&&!ChapterPassed(world,prevChapter))
            throw Reject(ResultCode.ActivityUnavailable,"试炼前关或前章尚未实际通过。");
        var stamina=world.Wallet.Baseline.Currencies.Single(row=>row.CurrencyId==5);
        if(stamina.Balance<10)throw Reject(ResultCode.ShopCurrencyNotEnough,"Trial real challenge requires10 stamina.");
        var players=equipmentKeys is null
            ? _battle.PrepareCurrentBattlePlayers(source,account,world,now,history,startupAudit:startupAudit)
            : _battle.PrepareCurrentBattlePlayersWithEquipmentKeys(source,account,world,now,equipmentKeys);
        var power=world.Formation.Baseline.CombatPower;var name=world.Profile.Baseline.Role.Name;
        stamina.Balance-=10;
        var cursor=0;
        int Draw(int upper)
        {
            if(frozen is not null)
            {
                if(cursor>=frozen.RandomDraws.Count||frozen.RandomDraws[cursor].UpperBound!=upper)
                    throw new InvalidDataException("Trial frozen RNG bound/order differs from the actual engine.");
                return frozen.RandomDraws[cursor++].Value;
            }
            var value=_draw(upper);if(value<0||value>=upper)throw new InvalidDataException("Trial actual RNG returned an out-of-range sample.");return value;
        }
        var run=DungeonBattleSimulation.Simulate(BattleId(account.AccountId,request.OpId),new BattleScenario(stage.Id,SeaTrialCatalog.Version){BattleType=7},players.Concat(Catalog.Enemies(stage.Id)).ToArray(),Draw);
        var evidence=new SeaTrialBattleEvidence(run.Script.BattleId,stage.Id,run.Script.ToByteArray(),run.Actors,run.Draws,run.Impacts,run.AttributeDraws,run.RandomDraws,run.Targets,run.Effects,run.FinalHealthByPosition.OrderBy(row=>row.Key).ToDictionary(row=>row.Key,row=>row.Value));
        if(frozen is not null&&(cursor!=frozen.RandomDraws.Count||!Bytes(evidence).SequenceEqual(Bytes(frozen))))
            throw new InvalidDataException("Trial source actors, full script, damage, effects, RNG or final health were modified.");
        var won=run.Script.Completion==BattleCompletionReason.Victory;
        uint expected;
        if(!won)expected=0u;
        else if(SeaTrialChapter9Extension.IsStage(stage.Id))
        {
            var friends=players.Where(row=>row.Position is >=1 and <=6).ToArray();
            var alive=friends.Count(row=>run.FinalHealthByPosition[row.Position]>0);
            var totalHp=friends.Aggregate(0uL,(sum,row)=>checked(sum+run.FinalHealthByPosition[row.Position]));
            var totalMaxHp=friends.Aggregate(0uL,(sum,row)=>checked(sum+row.Hero.Health));
            var maxEnemyStun=run.EnemyStunnedRoundsByPosition.Count==0?0u:run.EnemyStunnedRoundsByPosition.Values.Max();
            expected=SeaTrialChapter9Extension.EvaluateStarMask(stage.Id,run.Script.Rounds,alive,friends.Length-alive,totalHp,totalMaxHp,maxEnemyStun);
        }
        else expected=1u|(run.Script.Rounds<=5?2u:0u)|(players.Where(row=>row.Position is >=1 and <=6).All(row=>run.FinalHealthByPosition[row.Position]>0)?4u:0u);
        if(run.Script.PassedStarMask!=expected)throw new InvalidDataException("Trial actual engine targets disagree with real rounds/final survivors.");
        var newMask=expected&~checkpoint.PassedStarMask;var oldMask=checkpoint.PassedStarMask;
        checkpoint.UsedCount=checked(checkpoint.UsedCount+1);checkpoint.PassedStarMask|=expected;
        var rewards=stage.Targets.Where((_,index)=>(newMask&(1u<<index))!=0).Select(row=>row.Clone()).ToArray();
        _rewards.Grant(account,world,now,rewards);
        var experience=won?checked((ulong)world.Profile.Baseline.Role.Level*20):0;
        var partners=GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState!);
        if(won)PlayerProgression.AddExperience(world,partners,_dungeons,_growth,experience,HeartMethodService.Context(account,now),account);
        account.PartnerState=partners.ToByteArray();ResourceRecovery.AfterMutation(world);
        var commit=new DungeonBattleCommit{ChapterId=stage.ChapterId,StageType=7,PassedStarMask=expected,FirstWin=oldMask==0&&won,BaseExperience=experience,
            Rewards={rewards.Select(Summary)}};
        Reconcile(commit,world,stage.Id);
        return(evidence,commit,power,name);
    }

    private static BattleResult Envelope(SeaTrialBattleEvidence evidence,DungeonBattleCommit commit)
    {
        var script=BattleFrozenScript.Parser.ParseFrom(evidence.Script);using var memory=new MemoryStream();
        using(var gzip=new GZipStream(memory,CompressionLevel.Optimal,true))gzip.Write(evidence.Script);
        return new(){BattleId=evidence.BattleId,Compression=BattleScriptCompression.Gzip,FrozenScript=ByteString.CopyFrom(memory.ToArray()),
            FrozenScriptUncompressedSize=checked((uint)evidence.Script.Length),FrozenScriptSha256=ByteString.CopyFrom(SHA256.HashData(evidence.Script)),StateOps=commit.ToByteString(),
            Settlement=new(){Completion=script.Completion,Rounds=script.Rounds,SkipAllowed=true,Damage=script.Events.Last().Completed.TotalFriendDamage,
                Rewards={commit.Rewards.Select(row=>new BattleSettlementReward{RewardType=row.RewardType,DefinitionId=row.DefinitionId,Quantity=row.Quantity})}}};
    }
    internal void Reconcile(DungeonBattleCommit commit,EnterWorldResponse world,uint stageId)
    {
        commit.ChapterProgress=Chapter(world,Catalog.Stages.Single(row=>row.Id==stageId).ChapterId).Clone();commit.ChapterProgresses.Clear();
        commit.ChapterProgresses.Add(world.StageProgress.SelectMany(row=>row.BaselineChunk.Chapters).Where(row=>IsChapter(row.ChapterId)).Select(row=>row.Clone()));
        commit.CurrencyBalances.Clear();commit.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(row=>new CurrencyBalanceSet{CurrencyId=row.CurrencyId,Balance=row.Balance}));
        commit.ItemStacks.Clear();commit.ItemStacks.Add(world.Inventory.Baseline.Items.Select(row=>row.Clone()));
        commit.HeroUpserts.Clear();commit.HeroUpserts.Add(world.Heroes.SelectMany(row=>row.BaselineChunk.Heroes).Select(row=>row.Clone()));
        commit.PlayerLevel=world.Profile.Baseline.Role.Level;commit.ExperienceBalance=world.Profile.Baseline.Experience;
        commit.RequiredExperience=commit.PlayerLevel==180?0:_dungeons.Experience.Levels.Single(row=>row.Level==commit.PlayerLevel+1).EffectiveExperience;
        commit.StaminaBalance=world.Wallet.Baseline.Currencies.Single(row=>row.CurrencyId==5).Balance;commit.ProtagonistUpsert=world.Heroes.SelectMany(row=>row.BaselineChunk.Heroes).Single(row=>row.HeroInstanceId==1).Clone();
        commit.FormationCombatPower=world.Formation.Baseline.CombatPower;
    }
    internal static bool HasChapter(EnterWorldResponse world,uint id)=>world.StageProgress.SelectMany(row=>row.BaselineChunk.Chapters).Any(row=>row.ChapterId==id);
    internal static void EnsureChapter17010(EnterWorldResponse world,DateTimeOffset now)
    {
        if(HasChapter(world,SeaTrialChapter9Extension.ChapterId))return;
        var date=now.ToOffset(TimeSpan.FromHours(8));
        var day=checked((uint)(date.Year*10000+date.Month*100+date.Day));
        world.StageProgress[0].BaselineChunk.Chapters.Add(new ChapterStageProgress
        {
            ChapterId=SeaTrialChapter9Extension.ChapterId,
            AttemptBusinessDay=day,
            Checkpoints={SeaTrialChapter9Extension.StageIds.Select(id=>new CheckpointStageProgress{StageId=id})}
        });
    }
    internal static ChapterStageProgress Chapter(EnterWorldResponse world,uint id)=>world.StageProgress.SelectMany(row=>row.BaselineChunk.Chapters).Single(row=>row.ChapterId==id);
    internal static CheckpointStageProgress Checkpoint(EnterWorldResponse world,uint id)=>world.StageProgress.SelectMany(row=>row.BaselineChunk.Chapters).SelectMany(row=>row.Checkpoints).Single(row=>row.StageId==id);
    internal static bool ChapterPassed(EnterWorldResponse world,uint id)=>Chapter(world,id).Checkpoints.All(row=>(row.PassedStarMask&1)!=0);
    internal static DungeonRewardSummary Summary(ResourceRewardSummary row)=>new(){RewardType=row.RewardType,DefinitionId=row.DefinitionId,Quantity=row.Quantity};
    private static byte[] Bytes<T>(T value)=>JsonSerializer.SerializeToUtf8Bytes(value);
    private static T Copy<T>(T value)=>JsonSerializer.Deserialize<T>(Bytes(value))!;
    internal static string Key(ulong account,ushort command,ByteString operation)=>$"{account}/{command}/{Convert.ToHexString(operation.Span)}";
    private static string RequestHash(IMessage message)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(SeaTrialCatalog.Version+"/round1/").Concat(message.ToByteArray()).ToArray()));
    private static void Operation(ByteString value){if(value.Length!=16)throw Reject(ResultCode.BadPayload,"Trial requires a16-byte operation identity.");}
    private static CommandRejectedException Reject(ResultCode code,string message)=>new(code,message);
    internal static ulong BattleId(ulong account,ByteString operation)
    {
        Span<byte> bytes=stackalloc byte[26];BinaryPrimitives.WriteUInt64LittleEndian(bytes,account);BinaryPrimitives.WriteUInt16LittleEndian(bytes[8..],33);operation.Span.CopyTo(bytes[10..]);
        var result=BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(bytes));return result!=0?result:throw new InvalidDataException("Trial actual operation produced zero battle identity.");
    }
}
