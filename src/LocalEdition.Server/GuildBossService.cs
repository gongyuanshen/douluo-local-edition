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
public sealed partial class GuildBossService(LocalStore store,TimeProvider clock,string catalogRoot,DungeonService? dungeon=null,Func<int,int>? draw=null)
{
    public const string Version="GB-attack-v1";
    private readonly Lazy<GuildBossCatalog> catalog=new(()=>new(catalogRoot));
    private readonly Lazy<AcquisitionRewards> rewards=new(()=>new(catalogRoot));
    public static string Event(DateTimeOffset now)=>"boss-"+now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMdd",CultureInfo.InvariantCulture);
    public static ulong Contribution(ulong damage)=>Math.Max(1UL,damage/1000);
    public static bool IsReceipt(OperationRecord operation)=>operation.GuildBossReceipt is not null || operation.ReceiptFormat==Version;
    private static IEnumerable<GuildBossReceipt> Receipts(SaveData data)=>data.Operations.Values.Where(IsReceipt).Select(row=>row.GuildBossReceipt!);
    public static ulong Earned(SaveData data,ulong id,GuildExpectation expected,string? day=null)=>Receipts(data)
        .Where(row=>row.Command==167 && row.AccountId==id && row.Expected==expected && (day is null || row.BusinessDay==day)).Aggregate(0UL,(sum,row)=>checked(sum+row.Contribution));
    private static string Hash<T>(T value)=>FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(value));
    private static string Key(ulong id,ushort command,ByteString op)=>$"{id}/{command}/{Convert.ToHexString(op.Span)}";
    private static CommandRejectedException Reject(ResultCode code,string message)=>new(code,message);
    private static GuildBossWorldState Require(SaveData data)=>data.GuildBoss??throw Reject(ResultCode.ActivityUnavailable,"Guild Boss requires explicit backed-up domain activation.");
    public static GuildBossWorldState NewState(long at,string hash,byte[] seed)=>new() {Version=Version,SourceSha256=GuildBossCatalog.SourceSha256,PolicySha256=GuildBossCatalog.PolicySha256,
        ActivatedAtMs=at,ObservedAtMs=at,ActivationBeforeSha256=hash,ActivationSignature="",SeedHex=Convert.ToHexString(seed)};
    private static string Signature(SaveData data,GuildBossWorldState state)=>Convert.ToHexString(HMACSHA256.HashData(
        (data.FormationReceiptAuthority??throw new InvalidDataException("Boss activation requires independently loaded authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(new {state.Version,state.SourceSha256,state.PolicySha256,state.ActivatedAtMs,state.ActivationBeforeSha256,state.SeedHex})));
    internal static void SealActivation(SaveData data)=>Require(data).ActivationSignature=Signature(data,Require(data));
    private static bool Open(DateTimeOffset now)=>now.ToOffset(TimeSpan.FromHours(8)).Hour is >=6 and <22;
    private static GuildBossAccountDay PlayerDay(GuildBossWorldState state,ulong id,string day)
    {
        if(!state.Accounts.TryGetValue(id,out var days)){days=[];state.Accounts.Add(id,days);}
        if(!days.TryGetValue(day,out var player)){player=new();days.Add(day,player);}return player;
    }
    private static void Gate(SaveData data,AccountRecord account,EnterWorldResponse world,GuildExpectation expected,long at,bool allowUnjoined=false)
    {
        var state=Require(data);GuildProtocol.Require(data,account.AccountId,expected);
        if(account.GuildBossRuleVersion!=Version || data.GuildEconomy is null || data.GuildResearch is null || data.GuildDungeon is null)throw new InvalidDataException("Boss role and source income domains are not activated.");
        if(at<state.ObservedAtMs || at<data.Guilds!.ObservedAtMs || at<data.GuildEconomy.ObservedAtMs || at<data.GuildResearch.ObservedAtMs || at<data.GuildDungeon.ObservedAtMs || (ulong)at<world.Ready.ServerTimeMs || account.ObservedWorldInteractionAtMs>(ulong)at)throw new InvalidDataException("Boss clock precedes a durable observation.");
        if(!(allowUnjoined && expected.GuildId==0) && (expected.GuildId==0 || !data.Guilds.Guilds.TryGetValue(expected.GuildId,out var guild) || guild.DisbandedAtMs is not null || !guild.Members.ContainsKey(account.AccountId)))throw Reject((ResultCode)34,"Boss requires current actual guild membership.");
        if(world.Profile.Baseline.Role.Level<60)throw Reject((ResultCode)29,"Boss requires actual role level60.");
    }
    private static GuildExpectation Request(GuildBossTargetRequest request,ushort command)
    {
        if(request.Context is null)throw Reject(ResultCode.BadPayload,"Boss requires canonical command context.");
        var expected=GuildProtocol.Read(request.Context);
        if(request.Context.OpId.Length!=16 || (command==166 ? request.Quantity is <1 or >10 : request.Quantity!=1) ||
            !request.Equals(new GuildBossTargetRequest {Context=GuildProtocol.Bind(new GuildCommandContext {OpId=request.Context.OpId},expected),EventId=request.EventId,Quantity=request.Quantity}))
            throw Reject(ResultCode.BadPayload,"Boss166/167 requires exact event,16-byte op_id,canonical membership and quantity1..10/1.");
        return expected;
    }
    private static void CurrentEvent(string requested,DateTimeOffset now)
    {if(requested!=Event(now))throw Reject(ResultCode.ActivityUnavailable,"Only the current UTC+8 Boss event is available.");}
    public GuildBossMutationResponse Buy(ulong id,GuildBossTargetRequest request)=>(GuildBossMutationResponse)Execute(id,request,166);
    public BattleResult Start(ulong id,GuildBossTargetRequest request)=>(BattleResult)Execute(id,request,167);
    private IMessage Execute(ulong id,GuildBossTargetRequest request,ushort command)
    {
        var expected=Request(request,command);var raw=request.ToByteArray();var key=Key(id,command,request.Context.OpId);var hash=FormationReceiptPolicy.Hash(raw);
        new GuildService(store,clock,catalogRoot).SettleNow();
        return store.CommitWithBattleEquipmentKeys<IMessage>(id,(data,equipmentKeys)=>
        {
            var state=Require(data);var account=WorldService.RequireAccount(data,id);var world=WorldService.ReadSavedWorld(account);var now=clock.GetUtcNow();var at=now.ToUnixTimeMilliseconds();
            Gate(data,account,world,expected,at);CurrentEvent(request.EventId,now);
            if(data.Operations.ContainsKey($"{id}/168/{Convert.ToHexString(request.Context.OpId.Span)}"))throw Reject(ResultCode.RequestConflict,"Boss op_id already belongs to a rank reward claim.");
            if(data.Operations.ContainsKey(Key(id,command==166?(ushort)167:(ushort)166,request.Context.OpId)))throw Reject(ResultCode.RequestConflict,"Boss op_id already belongs to the other Boss command.");
            if(data.Operations.TryGetValue(key,out var old))
            {
                ValidateCommitted(data,key,old);if(old.RequestSha256!=hash || old.GuildBossReceipt!.Expected!=expected)throw Reject(ResultCode.RequestConflict,"Boss op_id has different exact parameters.");
                var current=State(data,id,expected,now);
                if(command==166){var replay=GuildBossMutationResponse.Parser.ParseFrom(old.Response);replay.Replayed=true;replay.State=current;replay.Grant=Reconcile(replay.Grant);return replay;}
                var battle=BattleResult.Parser.ParseFrom(old.Response);var commit=GuildBossBattleCommit.Parser.ParseFrom(battle.StateOps);commit.Replayed=true;commit.State=current;commit.Grant=Reconcile(commit.Grant);battle.StateOps=commit.ToByteString();return battle;
                ResourceGrantCommit Reconcile(ResourceGrantCommit grant){rewards.Value.Reconcile(grant,world);return GuildResearchPublication.Stamp(grant,new GuildService(store,clock,catalogRoot).Entry(data,id),id,world.Formation.Baseline.CombatPower);}
            }
            if(!Open(now))throw Reject(ResultCode.ActivityUnavailable,"Boss attacks and purchases require UTC+8 06:00–21:59.");
            var before=Hash(state);var day=GuildDungeonService.Day(now);var player=PlayerDay(state,id,day);var attempts=player.Attempts;var purchased=player.Purchased;var sequence=state.NextSequence;
            var boss=GuildBossCatalog.SelectBoss(day,Convert.FromHexString(state.SeedHex));var numerator=GuildBossCatalog.DamageMultiplierNumerator(now);
            IReadOnlyList<DungeonBattleActorSnapshot>? actors=null;IReadOnlyList<DungeonBattleRandomDraw>? draws=null;SoulCoreDungeonContext? core=null;TitleCombatContext? title=null;GuildResearchEffectContext? research=null;
            DungeonBattleRun? run=null;ulong damage=0;ulong contribution=0;ulong[] hp=[];
            if(command==166)
            {
                if(request.Quantity>10-player.Purchased)throw Reject((ResultCode)188,"Boss account-day purchase limit10 is exhausted.");
            }
            else
            {
                if(player.Attempts>=3+player.Purchased)throw Reject(ResultCode.ItemNotEnough,"Boss account-day attempts are exhausted.");
                core=DungeonService.CoreContext(account);title=TitleEffects.Capture(account,world,now);research=GuildResearchEffects.Capture(data,id);
                var players=(dungeon??throw new InvalidOperationException("Boss167 requires the real battle engine.")).PrepareCurrentBattlePlayersWithEquipmentKeys(data,account,world,now,equipmentKeys);
                run=DungeonBattleSimulation.Simulate(sequence,new BattleScenario(boss,GuildBossCatalog.Version) {BattleType=24,GuildBossDamageNumerator=numerator},players.Concat(catalog.Value.CreateEnemies(boss)).ToArray(),draw??RandomNumberGenerator.GetInt32);
                actors=run.Actors;draws=run.RandomDraws;hp=Enumerable.Range(7,6).Select(position=>run.FinalHealthByPosition.GetValueOrDefault((uint)position)).ToArray();
                damage=Damage(catalog.Value.MaximumHp(boss),hp);contribution=Contribution(damage);
                if(run.Impacts.Where(row=>row.TargetActorId is >=7 and <=12).Aggregate(0UL,(sum,row)=>checked(sum+row.HpLoss))!=damage)throw new InvalidDataException("Boss actual six-enemy HP loss differs from battle audit.");
            }
            var input=new GuildDungeonChapterGrantInput(world.ToByteArray(),account.PartnerState!,account.NextHeroInstanceId,account.NextEquipmentInstanceId,account.HeartMethods,account.SoulCore,account.Titles);
            if(command==166)
            {
                var wallet=world.Wallet.Baseline.Currencies.Single(row=>row.CurrencyId==3);var cost=checked(50UL*request.Quantity);
                if(wallet.Balance<cost)throw Reject((ResultCode)32,"Boss purchase requires its actual50-diamond price per attempt.");wallet.Balance-=cost;player.Purchased=checked(player.Purchased+request.Quantity);
            }
            else player.Attempts=checked(player.Attempts+1);
            var grant=rewards.Value.Grant(account,world,now,command==167?[new ResourceRewardSummary {RewardType=57,Quantity=contribution}]:[]);
            state.NextSequence=checked(sequence+1);state.ObservedAtMs=at;account.ObservedWorldInteractionAtMs=(ulong)at;account.World=world.ToByteArray();
            var receipt=new GuildBossReceipt(Version,GuildBossCatalog.SourceSha256,GuildBossCatalog.PolicySha256,id,command,sequence,at,expected,data.Guilds!.NextSequence,data.GuildEconomy!.NextSequence,data.GuildResearch!.NextSequence,data.GuildDungeon!.NextSequence,
                day,boss,world.Profile.Baseline.Role.Level,world.Profile.Baseline.VipLevel,attempts,purchased,before,Hash(state),raw,[],input,FormationReceiptPolicy.Hash(account.World),FormationReceiptPolicy.Hash(account.PartnerState!),account.NextHeroInstanceId,account.NextEquipmentInstanceId,damage,contribution,hp,numerator,actors,draws,core,title,research);
            var operation=new OperationRecord {ReceiptFormat=Version,GuildBossReceipt=receipt,RequestSha256=hash,Response=[],CommittedAtMs=at};data.Operations.Add(key,operation);
            grant=GuildResearchPublication.Stamp(grant,new GuildService(store,clock,catalogRoot).Entry(data,id),id,world.Formation.Baseline.CombatPower);
            IMessage response;
            if(command==166)response=GuildProtocol.Bind(new GuildBossMutationResponse {State=State(data,id,expected,now),Grant=grant},expected);
            else
            {
                var commit=GuildProtocol.Bind(new GuildBossBattleCommit {State=State(data,id,expected,now),Grant=grant,Damage=damage,Won=hp.All(value=>value==0)},expected);
                var script=run!.Script.ToByteArray();using var stream=new MemoryStream();using(var zip=new GZipStream(stream,CompressionLevel.Optimal,true))zip.Write(script);
                response=new BattleResult {BattleId=sequence,Compression=BattleScriptCompression.Gzip,FrozenScript=ByteString.CopyFrom(stream.ToArray()),FrozenScriptUncompressedSize=(uint)script.Length,FrozenScriptSha256=ByteString.CopyFrom(SHA256.HashData(script)),StateOps=commit.ToByteString(),Settlement=new() {Completion=run.Script.Completion,Rounds=run.Script.Rounds,Damage=damage}};
            }
            operation.Response=response.ToByteArray();operation.GuildBossReceipt=receipt with {Response=operation.Response};store.RegisterFinalReceipt(data,key,operation);return response;
        });
    }
    private static ulong Damage(ulong[] before,ulong[] after)
    {
        if(before.Length!=6 || after.Length!=6 || before.Where((hp,index)=>after[index]>hp).Any())throw new InvalidDataException("Boss final HP is outside its six full source enemies.");
        return before.Select((hp,index)=>hp-after[index]).Aggregate(0UL,(sum,hp)=>checked(sum+hp));
    }
}
