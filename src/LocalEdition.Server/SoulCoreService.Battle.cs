using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.SoulCore.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record SoulCoreBattleEvidence(ulong BattleId,uint SourceId,ulong Generation,uint FormationId,byte[] FrozenScript,
    IReadOnlyList<DungeonBattleActorSnapshot> Actors,IReadOnlyList<DungeonBattleDraw> Draws,IReadOnlyList<DungeonBattleImpact> Impacts,
    IReadOnlyList<DungeonBattleAttributeDraw> AttributeDraws,IReadOnlyList<DungeonBattleRandomDraw> RandomDraws,
    IReadOnlyList<DungeonBattleTargets> Targets,IReadOnlyList<DungeonBattleEffect> Effects,IReadOnlyDictionary<uint,ulong> FinalHealth);

public sealed partial class SoulCoreService
{
    public BattleResult Challenge(ulong accountId,StartSoulCoreChallengeRequest request,ulong expectedGeneration)
    {
        ValidateBattleRequest(request,expectedGeneration);var key=Key(accountId,261,request.OpId);var hash=HashRequest(request.ToByteArray(),expectedGeneration);
        DateTimeOffset capturedAt=default;
        var captured=_store.CommitPublished(accountId,data=>
        {
            var account=WorldService.RequireAccount(data,accountId);var world=WorldService.ReadSavedWorld(account);RequireInitialized(account);
            var now=capturedAt=_clock.GetUtcNow();ResourceRecovery.Settle(world,now);
            if(data.Operations.TryGetValue(key,out var old))
            {
                if(old.ReceiptFormat!=BattleReceiptFormat||old.RequestSha256!=hash)throw Reject(ResultCode.RequestConflict,"SoulCore battle operation belongs to different source target or generation.");
                var receipt=old.SoulCoreReceipt!;ValidateFrozen(receipt,key);SettleReplayDay(data,account,world,now);
                var result=BattleResult.Parser.ParseFrom(receipt.Response);var commit=SoulCoreBattleCommit.Parser.ParseFrom(result.StateOps);
                commit.Growth=Response(account,world,now,true);result.StateOps=commit.ToByteString();account.World=world.ToByteArray();return result;
            }
            var battleInputs=SoulCoreBattleRoleInputs.Capture(data,account);
            var before=Copy(account.SoulCore!);var worldBefore=world.ToByteArray();var partnersBefore=account.PartnerState!.ToArray();var draws=new List<SoulCoreDraw>();
            int Sample(int upper)=>SampleAndRecord(upper,draws);
            _rules.UpgradeToCurrent(account.SoulCore!);
            _rules.Settle(account.SoulCore!,world,now,Sample);
            var battle=_store.ReadUnsettledProjection(history =>
                ExecuteBattle(account,world,account.SoulCore!,request,expectedGeneration,now,Sample,null,history,usePublishedEquipmentIndex:true));
            account.SoulCore!.Sequence++;_rules.Validate(account.SoulCore);account.World=world.ToByteArray();
            var response=BattleEnvelope(battle,BattleCommit(account,world,now,battle,false));
            Add(data,account,261,request.OpId,"Battle",request.ToByteArray(),expectedGeneration,before,worldBefore,partnersBefore,response.ToByteArray(),draws,now,battle,battleInputs:battleInputs);return response;
        },(data,response,stamp)=>StampPublicationResponse(261,response.ToByteArray(),WorldService.RequireAccount(data,accountId),WorldService.ReadSavedWorld(WorldService.RequireAccount(data,accountId)),stamp,capturedAt));
        return BattleResult.Parser.ParseFrom(captured.Payload.Span);
    }
    private void ValidateBattleRequest(StartSoulCoreChallengeRequest request,ulong generation)
    {
        if(request.OpId.Length!=16||generation==0||!_catalog.Challenges.ContainsKey(request.DefinitionId)||!request.Equals(new StartSoulCoreChallengeRequest{OpId=request.OpId,DefinitionId=request.DefinitionId}))throw Reject(ResultCode.BadPayload,"SoulCore challenge needs the current exact source identity,16-byte operation and explicit generation.");
    }
    private SoulCoreBattleEvidence ExecuteBattle(AccountRecord account,EnterWorldResponse world,SoulCoreProgress state,StartSoulCoreChallengeRequest request,ulong generation,DateTimeOffset now,Func<int,int> sample,SoulCoreBattleEvidence? frozen,SaveData sourceHistory,SoulCoreBattleRoleInputs.HistorySelection? historyKeys=null,bool usePublishedEquipmentIndex=false,string? scenarioVersion=null)
    {
        ValidateBattleRequest(request,generation);
        if(request.DefinitionId!=state.ChallengeSourceId||generation!=state.ChallengeGeneration)throw Reject(ResultCode.RequestConflict,"SoulCore target generation has changed; read the actual target before battle.");
        if(state.ChallengeAttempts>=_catalog.ChallengeLimit(world.Profile.Baseline.VipLevel))throw Reject(ResultCode.RequestConflict,"SoulCore actual daily challenge attempts are exhausted.");
        // The live projection already owns the exact authenticated root; do not reread authority for its keys.
        var players=usePublishedEquipmentIndex
            ?_battlePlayers.Value.PrepareCurrentBattlePlayersWithEquipmentKeys(sourceHistory,account,world,now,
                ActivityReceiptReadIndex.PublishedEquipmentKeys(sourceHistory,account.AccountId))
            :_battlePlayers.Value.PrepareCurrentBattlePlayers(sourceHistory,account,world,now,historyKeys);
        var actors=players.Concat(new SoulCoreEnemies(_catalog).Actors(state.FormationId)).ToArray();
        var cursor=0;int Draw(int upper)
        {
            if(frozen is null){var value=_battleDraw(upper);if(value<0||value>=upper)throw new InvalidDataException("SoulCore actual battle entropy returned an out-of-range value.");return value;}
            if(cursor>=frozen.RandomDraws.Count||frozen.RandomDraws[cursor].UpperBound!=upper)throw new InvalidDataException("SoulCore frozen RNG tape order, bound or count differs from actual source simulation.");
            return frozen.RandomDraws[cursor++].Value;
        }
        var run=DungeonBattleSimulation.Simulate(BattleIdentity(account.AccountId,request.OpId),new BattleScenario(state.ChallengeSourceId,scenarioVersion??SoulCoreCatalog.Version){BattleType=21},actors,Draw);
        var actual=new SoulCoreBattleEvidence(run.Script.BattleId,state.ChallengeSourceId,state.ChallengeGeneration,state.FormationId,run.Script.ToByteArray(),run.Actors,run.Draws,run.Impacts,run.AttributeDraws,run.RandomDraws,run.Targets,run.Effects,run.FinalHealthByPosition.OrderBy(x=>x.Key).ToDictionary(x=>x.Key,x=>x.Value));
        if(frozen is not null&&(cursor!=frozen.RandomDraws.Count||!Bytes(actual).SequenceEqual(Bytes(frozen))))throw new InvalidDataException("SoulCore complete source actors, script, ordered effects/targets/draws or final health were modified.");
        state.ChallengeAttempts=checked(state.ChallengeAttempts+1);
        if(run.Script.Completion==BattleCompletionReason.Victory)
        {
            var rewards=_catalog.Challenges[state.ChallengeSourceId].Rewards;_rewards.Validate(rewards);_rewards.Grant(account,world,now,rewards);
            _rules.RefreshTarget(state,world.Profile.Baseline.Role.Level,sample);
        }
        return actual;
    }
    private SoulCoreBattleCommit BattleCommit(AccountRecord account,EnterWorldResponse world,DateTimeOffset now,SoulCoreBattleEvidence evidence,bool replayed,bool legacy=false)
    {
        var won=BattleFrozenScript.Parser.ParseFrom(evidence.FrozenScript).Completion==BattleCompletionReason.Victory;
        var result=new SoulCoreBattleCommit{Growth=legacy?LegacyResponse(account,world,now,replayed):Response(account,world,now,replayed),Victory=won};if(won)result.Rewards.Add(_catalog.Challenges[evidence.SourceId].Rewards.Select(x=>new SoulCoreBattleReward{RewardType=x.RewardType,DefinitionId=x.DefinitionId,Quantity=x.Quantity}));return result;
    }
    private static BattleResult BattleEnvelope(SoulCoreBattleEvidence evidence,SoulCoreBattleCommit commit)
    {
        var script=BattleFrozenScript.Parser.ParseFrom(evidence.FrozenScript);using var buffer=new MemoryStream();
        using(var gzip=new GZipStream(buffer,CompressionLevel.Optimal,true))gzip.Write(evidence.FrozenScript);
        return new BattleResult{BattleId=evidence.BattleId,Compression=BattleScriptCompression.Gzip,FrozenScript=ByteString.CopyFrom(buffer.ToArray()),FrozenScriptUncompressedSize=checked((uint)evidence.FrozenScript.Length),FrozenScriptSha256=ByteString.CopyFrom(SHA256.HashData(evidence.FrozenScript)),StateOps=commit.ToByteString(),Settlement=new BattleSettlement{Completion=script.Completion,Rounds=script.Rounds,SkipAllowed=false,Damage=script.Events.Last().Completed.TotalFriendDamage,Rewards={commit.Rewards.Select(x=>new BattleSettlementReward{RewardType=x.RewardType,DefinitionId=x.DefinitionId,Quantity=x.Quantity})}}};
    }
    private static ulong BattleIdentity(ulong accountId,ByteString operation)
    {
        Span<byte> input=stackalloc byte[30];BinaryPrimitives.WriteUInt64LittleEndian(input,accountId);BinaryPrimitives.WriteUInt16LittleEndian(input[8..],261);operation.Span.CopyTo(input[10..]);BinaryPrimitives.WriteUInt32LittleEndian(input[26..],1);
        var id=BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(input));return id!=0?id:throw new InvalidDataException("SoulCore exact operation produced a zero battle identity.");
    }
}
