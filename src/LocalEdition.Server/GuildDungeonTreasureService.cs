using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
namespace LocalEdition.Server;
public sealed partial class GuildDungeonTreasureService(LocalStore store,TimeProvider clock,string catalogRoot)
{
    public const string Version="GD-treasure-v1";
    private readonly Lazy<AcquisitionRewards> rewards=new(()=>new(catalogRoot));
    private readonly Lazy<GuildDungeonCatalog> catalog=new(()=>new(catalogRoot));
    public static GuildDungeonTreasureWorldState NewState(long at,string hash,byte[] seed)=>new()
    {
        Version=Version,SourceSha256=GuildDungeonCatalog.SourceSha256,ActivatedAtMs=at,ObservedAtMs=at,
        ActivationBeforeSha256=hash,SeedHex=Convert.ToHexString(seed),ActivationSignature=""
    };
    public static bool IsReceipt(OperationRecord record)=>record.GuildDungeonTreasureReceipt is not null || record.ReceiptFormat==Version;
    private static string Hash<T>(T value)=>FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(value));
    private static string Key(ulong id,ByteString op)=>$"{id}/234/{Convert.ToHexString(op.Span)}";
    private static string PoolKey(ulong guild,string day,uint chapter,uint group)=>FormattableString.Invariant($"{guild}/{day}/{chapter}/{group}");
    private static string ClaimKey(ulong id,string day,uint chapter,uint group)=>FormattableString.Invariant($"{id}/{day}/{chapter}/{group}");
    private static CommandRejectedException Reject(ResultCode code,string message)=>new(code,message);
    private static GuildDungeonTreasureWorldState Require(SaveData data)=>data.GuildDungeonTreasure??throw Reject(ResultCode.ActivityUnavailable,"Dungeon treasure requires explicit backed-up activation.");
    private static string ActivationSignature(SaveData data,GuildDungeonTreasureWorldState state)=>Convert.ToHexString(HMACSHA256.HashData(
        (data.FormationReceiptAuthority??throw new InvalidDataException("Treasure activation requires independently loaded receipt authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(new { state.Version,state.SourceSha256,state.ActivatedAtMs,state.ActivationBeforeSha256,state.SeedHex })));
    internal static void SealActivation(SaveData data)=>Require(data).ActivationSignature=ActivationSignature(data,Require(data));
    public static bool Claimed(SaveData data,ulong id,string day,uint chapter,uint group)=>data.GuildDungeonTreasure?.Claims.ContainsKey(ClaimKey(id,day,chapter,group))==true;
    public static ulong Earned(SaveData data,ulong id,GuildExpectation expected,string? day=null)=>
        data.Operations.Values.Where(IsReceipt).Select(row=>row.GuildDungeonTreasureReceipt!)
            .Where(row=>row.AccountId==id && row.Expected==expected && (day is null || row.BusinessDay==day))
            .Aggregate(0uL,(sum,row)=>checked(sum+GuildFeatureActionResponse.Parser.ParseFrom(row.Response).Grant.Rewards.Where(reward=>reward.RewardType==57).Aggregate(0uL,(income,reward)=>checked(income+reward.Quantity))));
    public static bool Killed(SaveData data,ulong guild,string day,uint chapter,uint group,ulong dungeonBound,ulong economyBound,ulong researchBound)=>
        data.Operations.Values.Where(GuildDungeonService.IsReceipt).Select(operation=>operation.GuildDungeonReceipt!)
            .Count(row=>row.Sequence<dungeonBound && row.EconomyNextSequence<=economyBound && row.ResearchNextSequence<=researchBound && row.Command==235 &&
                row.Expected.GuildId==guild && row.BusinessDay==day && row.Chapter==chapter && row.Group==group && row.AfterHp.All(hp=>hp==0))==1;
    public static GuildDungeonTreasureDraw Select(GuildDungeonTreasureWorldState state,string poolKey,ulong sequence,IReadOnlyList<uint> used)
    {
        uint[] initial=[1,2,5,10,30];
        if(state.SeedHex is not { Length:64 } || state.SeedHex!=state.SeedHex.ToUpperInvariant() || !state.SeedHex.All(char.IsAsciiHexDigit) || sequence==0 ||
            used.Count!=5 || used.Where((count,index)=>count>initial[index]).Any())throw new InvalidDataException("Treasure draw requires exact signed32-byte seed,positive sequence and five source inventory counts.");
        var total=checked(48u-used.Aggregate(0u,(sum,value)=>checked(sum+value)));
        if(total==0)throw Reject(ResultCode.RequestConflict,"The actual finite treasure pool is exhausted.");
        var cutoff=(1uL<<32)/total*total;uint attempt=0;var seed=Convert.FromHexString(state.SeedHex);
        while(true)
        {
            var input=string.Join("|",Version,GuildDungeonCatalog.SourceSha256,poolKey,sequence.ToString(CultureInfo.InvariantCulture),attempt.ToString(CultureInfo.InvariantCulture));
            var sample=BinaryPrimitives.ReadUInt32BigEndian(HMACSHA256.HashData(seed,Encoding.UTF8.GetBytes(input)));
            if(sample<cutoff)
            {
                var ticket=sample%total;uint cumulative=0;
                for(var index=0;index<5;index++) { cumulative=checked(cumulative+initial[index]-used[index]);if(ticket<cumulative)return new(sample,attempt,ticket,checked((uint)index+1)); }
                throw new InvalidDataException("Treasure remaining-ticket selection has no source tier.");
            }
            attempt=checked(attempt+1);
        }
    }
    private static void Request(GuildFeatureActionRequest request,GuildExpectation expected)
    {
        if(request.OpId.Length!=16 || request.Kind!=GuildFeatureActionKind.OpenDungeonEgg || request.Quantity!=1 || request.TargetId is <1 or >90 || request.Group is <1 or >4 || request.Position is <1 or >48 ||
            GuildProtocol.Read(request)!=expected || !request.Equals(GuildProtocol.Bind(new GuildFeatureActionRequest
                { OpId=request.OpId,Kind=request.Kind,TargetId=request.TargetId,Group=request.Group,Position=request.Position,Quantity=1 },expected)))
            throw Reject(ResultCode.BadPayload,"Treasure234 requires chapter1..90,group1..4,position1..48,quantity1,zero style,16-byte op_id and captured membership.");
    }
    private static void Gate(SaveData data,AccountRecord account,EnterWorldResponse world,GuildExpectation expected,long at)
    {
        var state=Require(data);GuildProtocol.Require(data,account.AccountId,expected);
        if(account.GuildDungeonTreasureRuleVersion!=Version || data.GuildEconomy is null || data.GuildResearch is null || data.GuildDungeon is null)
            throw new InvalidDataException("Treasure role and required guild domains are not explicitly activated.");
        if(at<state.ObservedAtMs || at<data.Guilds!.ObservedAtMs || at<data.GuildEconomy.ObservedAtMs || at<data.GuildResearch.ObservedAtMs || at<data.GuildDungeon.ObservedAtMs || (ulong)at<world.Ready.ServerTimeMs)
            throw new InvalidDataException("Treasure clock precedes an actual durable observation.");
        if(expected.GuildId==0 || !data.Guilds.Guilds.TryGetValue(expected.GuildId,out var guild) || guild.DisbandedAtMs is not null || !guild.Members.ContainsKey(account.AccountId))throw Reject((ResultCode)34,"Treasure requires current actual membership.");
        if(world.Profile.Baseline.Role.Level<38)throw Reject((ResultCode)29,"Treasure requires actual player level38.");
    }
    private static void Apply(GuildDungeonTreasureWorldState state,GuildDungeonTreasureReceipt r)
    {
        var poolKey=PoolKey(r.Expected.GuildId,r.BusinessDay,r.Chapter,r.Group);
        if(!state.Pools.TryGetValue(poolKey,out var pool)) { pool=new();state.Pools.Add(poolKey,pool); }
        pool.Positions.Add(r.Position,r.Sequence);pool.Used[checked((int)r.Draw.Tier-1)]++;
        state.Claims.Add(ClaimKey(r.AccountId,r.BusinessDay,r.Chapter,r.Group),r.Sequence);state.NextSequence=checked(r.Sequence+1);state.ObservedAtMs=r.AtMs;
    }
    public GuildFeatureActionResponse Open(ulong id,GuildFeatureActionRequest request,GuildExpectation expected)
    {
        Request(request,expected);var raw=request.ToByteArray();var key=Key(id,request.OpId);var requestHash=FormationReceiptPolicy.Hash(raw);
        return store.Commit(data=>
        {
            var state=Require(data);var account=WorldService.RequireAccount(data,id);var world=WorldService.ReadSavedWorld(account);var now=clock.GetUtcNow();var at=now.ToUnixTimeMilliseconds();
            Gate(data,account,world,expected,at);
            if(data.Operations.TryGetValue(key,out var old))
            {
                if(!IsReceipt(old))throw Reject(ResultCode.RequestConflict,"This234 op_id already belongs to another guild operation.");
                ValidateCommitted(data,key,old);
                if(old.RequestSha256!=requestHash || old.GuildDungeonTreasureReceipt!.Expected!=expected)throw Reject(ResultCode.RequestConflict,"Treasure op_id has different exact parameters.");
                var replay=GuildFeatureActionResponse.Parser.ParseFrom(old.Response);replay.Replayed=true;
                replay.JsonPayload=Mutation(data,id,expected,true,old.GuildDungeonTreasureReceipt!,replay.Grant.Rewards);
                rewards.Value.Reconcile(replay.Grant,world);
                replay.Grant=GuildResearchPublication.Stamp(replay.Grant,new GuildService(store,clock,catalogRoot).Entry(data,id),id,world.Formation.Baseline.CombatPower);return replay;
            }
            var level=GuildService.EconomyLevel(data,expected.GuildId).Level;var rule=catalog.Value.Chapter(request.TargetId);var day=GuildDungeonService.Day(now);
            if(level<Math.Max(2u,rule.MinimumGuildLevel))throw Reject((ResultCode)29,"Treasure requires guild2 and the source chapter guild level.");
            if(now.ToOffset(TimeSpan.FromHours(8)).Hour<10)throw Reject(ResultCode.ActivityUnavailable,"Treasure collection is open from10:00 through23:59 UTC+8.");
            if(Claimed(data,id,day,request.TargetId,request.Group))throw Reject(ResultCode.RequestConflict,"This account already opened this day/chapter/group across all memberships.");
            if(!Killed(data,expected.GuildId,day,request.TargetId,request.Group,data.GuildDungeon!.NextSequence,data.GuildEconomy!.NextSequence,data.GuildResearch!.NextSequence))throw Reject(ResultCode.RequestConflict,"Current guild/day/group has no unique real235 kill.");
            var poolKey=PoolKey(expected.GuildId,day,request.TargetId,request.Group);var pool=state.Pools.GetValueOrDefault(poolKey);
            if(pool?.Positions.ContainsKey(request.Position)==true)throw Reject(ResultCode.RequestConflict,"The selected public treasure position is already opened.");
            var draw=Select(state,poolKey,state.NextSequence,pool?.Used??new uint[5]);var row=catalog.Value.TreasurePool(request.TargetId,request.Group)[checked((int)draw.Tier-1)].Reward;rewards.Value.Validate([row]);
            var before=Hash(state);var input=new GuildDungeonChapterGrantInput(world.ToByteArray(),account.PartnerState!,account.NextHeroInstanceId,account.NextEquipmentInstanceId,account.HeartMethods,account.SoulCore,account.Titles);
            var grant=rewards.Value.Grant(account,world,now,[row]);var sequence=state.NextSequence;
            account.ObservedWorldInteractionAtMs=(ulong)at;account.World=world.ToByteArray();
            var receipt=new GuildDungeonTreasureReceipt(Version,GuildDungeonCatalog.SourceSha256,id,234,sequence,at,expected,
                data.GuildEconomy!.NextSequence,data.GuildResearch!.NextSequence,data.GuildDungeon.NextSequence,world.Profile.Baseline.Role.Level,level,day,
                request.TargetId,request.Group,request.Position,draw,before,"",raw,[],input,FormationReceiptPolicy.Hash(account.World),FormationReceiptPolicy.Hash(account.PartnerState!),account.NextHeroInstanceId,account.NextEquipmentInstanceId);
            Apply(state,receipt);receipt=receipt with { AfterStateSha256=Hash(state) };
            var response=GuildProtocol.Bind(new GuildFeatureActionResponse { Grant=grant },expected);
            // Current contribution projections must see this real income before publishing the completed response.
            var record=new OperationRecord { ReceiptFormat=Version,GuildDungeonTreasureReceipt=receipt with { Response=response.ToByteArray() },RequestSha256=requestHash,Response=[],CommittedAtMs=at };
            data.Operations.Add(key,record);
            response.Grant=GuildResearchPublication.Stamp(grant,new GuildService(store,clock,catalogRoot).Entry(data,id),id,world.Formation.Baseline.CombatPower);
            response.JsonPayload=Mutation(data,id,expected,false,receipt,[row]);var bytes=response.ToByteArray();record.Response=bytes;record.GuildDungeonTreasureReceipt=receipt with { Response=bytes };
            FormationReceiptPolicy.AddCurrent(data,key,record);return response;
        });
    }
}
