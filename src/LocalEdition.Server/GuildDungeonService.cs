using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GuildDungeonService(LocalStore store, TimeProvider clock, string catalogRoot,
    DungeonService? dungeon = null, Func<int,int>? draw = null)
{
    public const string Version = "local-guild-dungeon-v1";
    private readonly Lazy<GuildDungeonCatalog> catalog = new(() => new(catalogRoot));
    private readonly Lazy<AcquisitionRewards> rewards = new(() => new(catalogRoot));
    public static bool IsReceipt(OperationRecord record) => record.GuildDungeonReceipt is not null || record.ReceiptFormat == Version;
    public static GuildDungeonWorldState NewState(long at,string hash) => new()
        { Version=Version,SourceSha256=GuildDungeonCatalog.SourceSha256,ActivatedAtMs=at,ObservedAtMs=at,ActivationBeforeSha256=hash };
    public static string Day(DateTimeOffset now) => now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
    public static uint BaseAttempts(DateTimeOffset now)
    {
        var local=now.ToOffset(TimeSpan.FromHours(8));
        return local.Hour<10 ? 0 : checked((uint)(3+(Math.Min(local.Hour,21)-10)/2));
    }
    public static ulong Contribution(ulong minimum,ulong maximum,ulong damage,ulong maximumHp)
    {
        if(maximum<minimum || maximumHp==0 || damage>maximumHp) throw new InvalidDataException("Guild contribution requires source bounds and actual HP loss within the source maximum.");
        return checked(minimum+(ulong)((UInt128)(maximum-minimum)*damage/maximumHp));
    }
    private static string Key(ulong id,ushort command,ByteString op) => $"{id}/{command}/{Convert.ToHexString(op.Span)}";
    private static string Hash<T>(T value) => FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(value));
    private static CommandRejectedException Reject(ResultCode code,string message) => new(code,message);
    private static GuildDungeonWorldState Require(SaveData data) => data.GuildDungeon ?? throw Reject(ResultCode.ActivityUnavailable,"Guild dungeon requires explicit domain activation.");
    private static ulong Balance(EnterWorldResponse world,uint currency) => world.Wallet.Baseline.Currencies.Single(row=>row.CurrencyId==currency).Balance;
    private static uint EncounterKey(uint chapter,uint group) => checked(chapter*10+group);
    public static ulong Earned(SaveData data,ulong id,GuildExpectation expected,string? day=null) =>
        data.Operations.Values.Where(IsReceipt).Select(row=>row.GuildDungeonReceipt!).Where(row=>row.Command==235 && row.AccountId==id && row.Expected==expected && (day is null || row.BusinessDay==day))
            .Aggregate(0uL,(sum,row)=>checked(sum+row.Contribution+row.KillContribution));
    private static GuildDungeonAccountDay PlayerDay(GuildDungeonWorldState state,ulong id,string day)
    {
        if(!state.Accounts.TryGetValue(id,out var days)) { days=[];state.Accounts.Add(id,days); }
        if(!days.TryGetValue(day,out var player)) { player=new();days.Add(day,player); }
        return player;
    }
    private GuildDungeonDay GuildDay(SaveData data,GuildDungeonWorldState state,ulong id,string day,uint level,ulong sequence,
        GuildDungeonResetService.History? resetHistory=null)
    {
        if(!state.Guilds.TryGetValue(id,out var guild)) { guild=new();state.Guilds.Add(id,guild); }
        if(!guild.Days.TryGetValue(day,out var value))
        { var start=GuildDungeonResetService.DayStart(data,catalog.Value,id,guild.HighestChapter,level,day,sequence,resetHistory);value=new() { StartingChapter=start,ActiveChapter=start };guild.Days.Add(day,value); }
        return value;
    }
    private GuildDungeonEncounter Encounter(GuildDungeonDay day,uint chapter,uint group)
    {
        var key=EncounterKey(chapter,group);
        if(!day.Encounters.TryGetValue(key,out var value))
        { value=new() { Hp=catalog.Value.MaximumHp(chapter,group) };day.Encounters.Add(key,value); }
        return value;
    }
    private static bool Cleared(GuildDungeonDay day,uint chapter) => Enumerable.Range(1,4).All(group=>
        day.Encounters.TryGetValue(EncounterKey(chapter,(uint)group),out var encounter) && encounter.KilledAtSequence!=0);
    private void Advance(GuildDungeonWorldState state,ulong guildId,GuildDungeonDay day)
    {
        if(!Cleared(day,day.ActiveChapter)) return;
        var next=checked(day.ActiveChapter+1);
        if(!catalog.Value.Chapters.ContainsKey(next)) return;
        state.Guilds[guildId].HighestChapter=Math.Max(state.Guilds[guildId].HighestChapter,next);
        if(next<day.StartingChapter+3) day.ActiveChapter=next;
    }
    private static (GuildLevelRule Rule,ulong Experience) Gate(SaveData data,AccountRecord account,EnterWorldResponse world,GuildExpectation expected,long at)
    {
        var state=Require(data); GuildProtocol.Require(data,account.AccountId,expected);
        if(account.GuildDungeonRuleVersion!=Version || data.GuildResearch is null) throw new InvalidDataException("Role dungeon/research activation is incomplete.");
        if(at<state.ObservedAtMs || at<data.Guilds!.ObservedAtMs || (ulong)at<world.Ready.ServerTimeMs || data.GuildDungeonReset is { } reset && at<reset.ObservedAtMs) throw new InvalidDataException("Dungeon clock precedes a durable observation.");
        if(expected.GuildId==0 || !data.Guilds.Guilds[expected.GuildId].Members.ContainsKey(account.AccountId)) throw Reject((ResultCode)34,"A current actual guild membership is required.");
        if(world.Profile.Baseline.Role.Level<38)throw Reject((ResultCode)29,"Guild dungeon requires role38 and guild2.");
        var progress=GuildService.EconomyProgress(data,expected.GuildId);
        if(progress.Rule.Level<2)throw Reject((ResultCode)29,"Guild dungeon requires role38 and guild2.");
        return progress;
    }
    private static void Request(GuildDungeonBattleRequest request,GuildExpectation expected)
    {
        if(request.OpId.Length!=16 || request.Group is <1 or >4 || request.CheckpointId is <1 or >90 || GuildProtocol.Read(request)!=expected ||
            !request.Equals(GuildProtocol.Bind(new GuildDungeonBattleRequest { OpId=request.OpId,CheckpointId=request.CheckpointId,Group=request.Group },expected)))
            throw Reject(ResultCode.BadPayload,"Guild dungeon235 requires exact source chapter/group,16-byte op_id and captured membership.");
    }
    public BattleResult Start(ulong id,GuildDungeonBattleRequest request,GuildExpectation expected)
    {
        Request(request,expected); var raw=request.ToByteArray();var key=Key(id,235,request.OpId);var hash=FormationReceiptPolicy.Hash(raw);
        new GuildService(store,clock,catalogRoot).SettleNow();
        return store.CommitWithBattleEquipmentKeys(id,(data,equipmentKeys)=>
        {
            var state=Require(data);var account=WorldService.RequireAccount(data,id);var world=WorldService.ReadSavedWorld(account);var now=clock.GetUtcNow();var at=now.ToUnixTimeMilliseconds();
            var beforeProgress=Gate(data,account,world,expected,at);
            var guilds=new GuildService(store,clock,catalogRoot);
            if(data.Operations.TryGetValue(key,out var old))
            {
                ValidateCommitted(data,key,old);
                if(old.RequestSha256!=hash || old.GuildDungeonReceipt!.Expected!=expected) throw Reject(ResultCode.RequestConflict,"Guild dungeon op_id has different actual parameters.");
                var replay=BattleResult.Parser.ParseFrom(old.Response);var replayCommit=GuildDungeonBattleCommit.Parser.ParseFrom(replay.StateOps);replayCommit.Replayed=true;
                var replayEntry=guilds.Entry(data,id,beforeProgress);
                rewards.Value.Reconcile(replayCommit.Grant,world);
                replayCommit.JsonPayload=Mutation(data,id,expected,true,world,replayEntry,old.GuildDungeonReceipt);
                replayCommit.Grant=GuildResearchPublication.Stamp(replayCommit.Grant,replayEntry,id,world.Formation.Baseline.CombatPower);
                replay.StateOps=replayCommit.ToByteString();return replay;
            }
            if(now.ToOffset(TimeSpan.FromHours(8)).Hour is <10 or >=22) throw Reject(ResultCode.ActivityUnavailable,"Guild dungeon attack window is10:00–21:59.");
            var rule=catalog.Value.Chapter(request.CheckpointId);var level=beforeProgress.Rule.Level;
            if(level<rule.MinimumGuildLevel) throw Reject((ResultCode)29,"Source chapter guild level is not reached.");
            var before=Hash(state);var dayKey=Day(now);var player=PlayerDay(state,id,dayKey);var day=GuildDay(data,state,expected.GuildId,dayKey,level,state.NextSequence);Advance(state,expected.GuildId,day);
            if(request.CheckpointId!=day.ActiveChapter) throw Reject(ResultCode.ActivityUnavailable,"Only the current shared source chapter can be attacked.");
            var encounter=Encounter(day,request.CheckpointId,request.Group);
            if(encounter.KilledAtSequence!=0) throw Reject(ResultCode.RequestConflict,"This shared group is already defeated; no attack or reward was submitted.");
            if(player.Attempts>=BaseAttempts(now)+player.Purchased) throw Reject(ResultCode.ItemNotEnough,"Account business-day dungeon attempts are exhausted.");
            var beforeHp=encounter.Hp.ToArray();var sequence=state.NextSequence;var diamond=Balance(world,3);var contribution=Balance(world,57);var attempts=player.Attempts;
            var core=DungeonService.CoreContext(account);var title=TitleEffects.Capture(account,world,now);var research=GuildResearchEffects.Capture(data,id);
            var players=(dungeon ?? throw new InvalidOperationException("Dungeon battle engine is required for235.")).PrepareCurrentBattlePlayersWithEquipmentKeys(data,account,world,now,equipmentKeys);
            var run=DungeonBattleSimulation.Simulate(sequence,new BattleScenario(request.CheckpointId,Version) { BattleType=10,GuildDungeonFaction=request.Group },
                players.Concat(catalog.Value.CreateEnemies(request.CheckpointId,request.Group,beforeHp)).ToArray(),draw??RandomNumberGenerator.GetInt32);
            var hp=Enumerable.Range(7,6).Select(position=>run.FinalHealthByPosition.GetValueOrDefault((uint)position)).ToArray();
            var damage=checked(beforeHp.Aggregate(0uL,(sum,value)=>checked(sum+value))-hp.Aggregate(0uL,(sum,value)=>checked(sum+value)));
            if(run.Impacts.Where(impact=>impact.TargetActorId is >=7 and <=12).Aggregate(0uL,(sum,impact)=>checked(sum+impact.HpLoss))!=damage) throw new InvalidDataException("Guild damage audit differs from actual shared HP loss.");
            var killed=hp.All(value=>value==0);var reward=Contribution(rule.ContributionMin,rule.ContributionMax,damage,catalog.Value.MaximumHp(request.CheckpointId,request.Group).Aggregate(0uL,(sum,value)=>checked(sum+value)));
            var kill=killed?rule.LastHitContribution:0;var experience=killed?rule.Experience:0;
            encounter.Hp=hp;if(killed){ encounter.KilledAtSequence=sequence;encounter.LastAttacker=id; }
            player.Attempts++;player.Damage=checked(player.Damage+damage);state.NextSequence++;state.ObservedAtMs=at;
            DailyTaskService.EnsureDay(account,world,now);DailyTaskService.Record(account,DailyTaskService.GuildDungeonCounter,1);
            var grant=rewards.Value.Grant(account,world,now,[new ResourceRewardSummary { RewardType=57,Quantity=checked(reward+kill) }]);
            account.ObservedWorldInteractionAtMs=(ulong)at;account.World=world.ToByteArray();
            var receipt=new GuildDungeonReceipt(Version,GuildDungeonCatalog.SourceSha256,id,235,sequence,at,expected,data.GuildEconomy!.NextSequence,data.GuildResearch!.NextSequence,
                experience,before,"",raw,[],dayKey,request.CheckpointId,request.Group,world.Profile.Baseline.Role.Level,world.Profile.Baseline.VipLevel,
                beforeHp,hp,damage,reward,kill,attempts,player.Purchased,diamond,diamond,contribution,Balance(world,57),run.Actors,run.RandomDraws,core,title,research);
            var operation=new OperationRecord { ReceiptFormat=Version,GuildDungeonReceipt=receipt,RequestSha256=hash,Response=[],CommittedAtMs=at };
            data.Operations.Add(key,operation);
            Advance(state,expected.GuildId,day);
            // The pending 235 is now in the draft and can change XP; do not reuse the pre-battle level.
            var finalEntry=guilds.Entry(data,id);
            grant=GuildResearchPublication.Stamp(grant,finalEntry,id,world.Formation.Baseline.CombatPower);
            var commit=GuildProtocol.Bind(new GuildDungeonBattleCommit { JsonPayload=Mutation(data,id,expected,false,world,finalEntry,receipt),Grant=grant,Damage=damage,Won=killed,
                MemberContribution=checked(reward+kill),KillContribution=kill,IsLastAttack=killed,GuildExperience=experience,BattleBackground=rule.BattleBackground },expected);
            var script=run.Script.ToByteArray();using var stream=new MemoryStream();using(var zip=new GZipStream(stream,CompressionLevel.Optimal,true))zip.Write(script);
            var result=new BattleResult { BattleId=sequence,Compression=BattleScriptCompression.Gzip,FrozenScript=ByteString.CopyFrom(stream.ToArray()),
                FrozenScriptUncompressedSize=(uint)script.Length,FrozenScriptSha256=ByteString.CopyFrom(SHA256.HashData(script)),StateOps=commit.ToByteString(),
                Settlement=new() { Completion=run.Script.Completion,Rounds=run.Script.Rounds,Damage=damage } };
            operation.Response=result.ToByteArray();operation.GuildDungeonReceipt=receipt with { Response=operation.Response,AfterStateSha256=Hash(state) };
            FormationReceiptPolicy.AddCurrent(data,key,operation);return result;
        });
    }
}
