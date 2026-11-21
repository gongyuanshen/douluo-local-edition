using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GuildTimedShopService(LocalStore store,TimeProvider clock,string catalogRoot)
{
    public const string Version=GuildTimedShopCatalog.Version;
    private readonly Lazy<AcquisitionRewards> rewards=new(()=>new(catalogRoot));
    public static GuildTimedShopWorldState NewState(long at,string hash,byte[] seed) => new()
    {
        Version=Version,SourceSha256=GuildTimedShopCatalog.SourceSha256,ActivatedAtMs=at,ObservedAtMs=at,
        ActivationBeforeSha256=hash,SeedHex=Convert.ToHexString(seed),ActivationSignature=""
    };
    public static bool IsReceipt(OperationRecord record)=>record.GuildTimedShopReceipt is not null || record.ReceiptFormat==Version;
    public static bool IsActionRequest(GuildFeatureActionRequest request)=>request.Kind==GuildFeatureActionKind.PurchaseTimedShop;
    private static string Hash<T>(T value)=>FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(value));
    private static string Key(ulong id,ByteString op)=>$"{id}/234/{Convert.ToHexString(op.Span)}";
    private static string CountKey(ulong id,long window,uint source)=>FormattableString.Invariant($"{id}/{window}/{source}");
    private static CommandRejectedException Reject(ResultCode code,string message)=>new(code,message);
    private static GuildTimedShopWorldState Require(SaveData data)=>data.GuildTimedShop ?? throw Reject(ResultCode.ActivityUnavailable,"Timed guild shop requires explicit backed-up activation.");
    private static byte[] ActivationPayload(GuildTimedShopWorldState state)=>JsonSerializer.SerializeToUtf8Bytes(new
        { state.Version,state.SourceSha256,state.ActivatedAtMs,state.ActivationBeforeSha256,state.SeedHex });
    private static string ActivationSignature(SaveData data,GuildTimedShopWorldState state)=>Convert.ToHexString(HMACSHA256.HashData(
        (data.FormationReceiptAuthority??throw new InvalidDataException("Timed shop seed requires the independently loaded receipt authority.")).SigningKey,ActivationPayload(state)));
    internal static void SealActivation(SaveData data) { var state=Require(data);state.ActivationSignature=ActivationSignature(data,state); }

    public static GuildTimedShopWindow Window(DateTimeOffset now)
    {
        var local=now.ToOffset(TimeSpan.FromHours(8));var date=DateOnly.FromDateTime(local.DateTime);
        var slot=local.Hour<9?3:local.Hour<12?0:local.Hour<18?1:local.Hour<21?2:3;
        if(local.Hour<9)date=date.AddDays(-1);
        var sequence=checked(((long)date.DayNumber-new DateOnly(1970,1,1).DayNumber)*4+slot+1);
        _=RuntimeId(sequence,100);
        var start=new DateTimeOffset(date.Year,date.Month,date.Day,new[]{9,12,18,21}[slot],0,0,TimeSpan.FromHours(8));
        var next=slot==3?start.Date.AddDays(1).AddHours(9):start.Date.AddHours(new[]{12,18,21}[slot]);
        return new(sequence,start.ToUnixTimeSeconds(),new DateTimeOffset(next,TimeSpan.FromHours(8)).ToUnixTimeSeconds());
    }
    public static uint RuntimeId(long window,uint source)
    {
        var id=checked(window*128+source);
        if(window<=0 || source is <1 or >100 || id is <=0 or >int.MaxValue)throw new InvalidDataException("Timed offer window/source cannot be represented by the target positive Int32 quotation ID.");
        return (uint)id;
    }
    public static GuildTimedShopDraw[] Select(GuildTimedShopWorldState state,ulong guildId,long window)
    {
        if(guildId==0 || state.SeedHex is not { Length:64 } || state.SeedHex!=state.SeedHex.ToUpperInvariant() || !state.SeedHex.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Timed shop sampling requires an actual guild and exact uppercase32-byte seed.");
        _=RuntimeId(window,100);
        return GuildTimedShopCatalog.Shared.Offers.Values.GroupBy(row=>row.Group).OrderBy(group=>group.Key).Select(group=>
        {
            var rows=group.OrderBy(row=>row.Id).ToArray();var total=rows.Aggregate(0uL,(sum,row)=>checked(sum+row.Weight));
            if(total is 0 or >uint.MaxValue)throw new InvalidDataException("Timed group weights must fit a positive UInt32 range.");
            var cutoff=(1uL<<32)/total*total;uint attempt=0;
            while(true)
            {
                var input=string.Join("|",Version,GuildTimedShopCatalog.SourceSha256,state.SeedHex,guildId.ToString(CultureInfo.InvariantCulture),
                    window.ToString(CultureInfo.InvariantCulture),group.Key.ToString(CultureInfo.InvariantCulture),attempt.ToString(CultureInfo.InvariantCulture));
                var sample=BinaryPrimitives.ReadUInt32BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
                if(sample<cutoff)
                {
                    var value=(ulong)sample%total;ulong cumulative=0;
                    foreach(var row in rows) { cumulative=checked(cumulative+row.Weight);if(value<cumulative)return new GuildTimedShopDraw(group.Key,row.Id,sample,attempt); }
                    throw new InvalidDataException("Source weighted selection has no matching positive row.");
                }
                attempt=checked(attempt+1);
            }
        }).ToArray();
    }
    private static void Request(GuildFeatureActionRequest request,GuildExpectation expected)
    {
        if(request.OpId.Length!=16 || !IsActionRequest(request) || request.Quantity!=1 || request.TargetId==0 || request.TargetId>int.MaxValue ||
            GuildProtocol.Read(request)!=expected || !request.Equals(GuildProtocol.Bind(new GuildFeatureActionRequest
                { OpId=request.OpId,Kind=request.Kind,TargetId=request.TargetId,Quantity=1 },expected)))
            throw Reject(ResultCode.BadPayload,"Timed234 requires one exact Int32 quote,quantity1,16-byte op_id and captured membership.");
    }
    private static void Gate(SaveData data,AccountRecord account,EnterWorldResponse world,GuildExpectation expected,long at)
    {
        var state=Require(data);GuildProtocol.Require(data,account.AccountId,expected);
        if(account.GuildTimedShopRuleVersion!=Version || data.GuildEconomy is null || data.GuildResearch is null || data.GuildDungeon is null)
            throw new InvalidDataException("Timed shop role and required guild domains are not explicitly activated.");
        if(at<state.ObservedAtMs || at<data.Guilds!.ObservedAtMs || at<data.GuildEconomy.ObservedAtMs || at<data.GuildResearch.ObservedAtMs || at<data.GuildDungeon.ObservedAtMs || (ulong)at<world.Ready.ServerTimeMs)
            throw new InvalidDataException("Timed shop clock precedes an actual durable observation.");
        if(expected.GuildId==0 || !data.Guilds.Guilds.TryGetValue(expected.GuildId,out var guild) || guild.DisbandedAtMs is not null || !guild.Members.ContainsKey(account.AccountId))
            throw Reject((ResultCode)34,"Timed shop requires current actual guild membership.");
        if(world.Profile.Baseline.Role.Level<38)throw Reject((ResultCode)29,"Timed guild shop requires actual player level38.");
    }
    public GuildFeatureActionResponse FeatureAction(ulong id,GuildFeatureActionRequest request,GuildExpectation expected)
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
                if(old.RequestSha256!=requestHash || old.GuildTimedShopReceipt!.Expected!=expected)throw Reject(ResultCode.RequestConflict,"Timed shop op_id has different exact parameters.");
                var replay=GuildFeatureActionResponse.Parser.ParseFrom(old.Response);replay.Replayed=true;replay.JsonPayload=Mutation(data,id,expected,true);
                rewards.Value.Reconcile(replay.Grant,world);
                replay.Grant=GuildResearchPublication.Stamp(replay.Grant,new GuildService(store,clock,catalogRoot).Entry(data,id),id,world.Formation.Baseline.CombatPower);return replay;
            }
            var window=Window(now);var source=request.TargetId%128;
            if(request.TargetId/128!=window.Sequence)throw Reject(ResultCode.RequestConflict,"Timed shop quotation expired; read the current window before purchasing.");
            var draws=Select(state,expected.GuildId,window.Sequence);
            if(!draws.Any(draw=>draw.SourceId==source))throw Reject(ResultCode.BadPayload,"This source row was not selected for the actual guild/window.");
            var offer=GuildTimedShopCatalog.Shared.Offers[source];var level=GuildService.EconomyLevel(data,expected.GuildId).Level;
            if(level<offer.GuildLevel)throw Reject((ResultCode)29,"Actual guild level does not satisfy the original timed offer condition.");
            var publicKey=CountKey(expected.GuildId,window.Sequence,source);var personalKey=CountKey(id,window.Sequence,source);
            var publicBefore=state.PublicCounts.GetValueOrDefault(publicKey);var personalBefore=state.PersonalCounts.GetValueOrDefault(personalKey);
            if(publicBefore>=offer.PublicLimit || personalBefore>=offer.PersonalLimit)throw Reject(ResultCode.RequestConflict,"Actual shared or personal timed stock is exhausted.");
            rewards.Value.Validate([offer.Reward]);var money=world.Wallet.Baseline.Currencies.Single(row=>row.CurrencyId==3);
            if(money.Balance<offer.Cost.Quantity)throw Reject((ResultCode)32,"Actual diamond wallet3 is insufficient for this original95 price.");
            var before=Hash(state);var input=new GuildTimedShopGrantInput(world.ToByteArray(),account.PartnerState!,account.NextHeroInstanceId,account.NextEquipmentInstanceId,account.HeartMethods,account.SoulCore,account.Titles);
            money.Balance-=offer.Cost.Quantity;
            var grant=rewards.Value.Grant(account,world,now,[offer.Reward]);
            state.PublicCounts[publicKey]=checked(publicBefore+1);state.PersonalCounts[personalKey]=checked(personalBefore+1);
            var sequence=state.NextSequence;state.NextSequence=checked(sequence+1);state.ObservedAtMs=at;
            account.ObservedWorldInteractionAtMs=(ulong)at;account.World=world.ToByteArray();
            grant=GuildResearchPublication.Stamp(grant,new GuildService(store,clock,catalogRoot).Entry(data,id),id,world.Formation.Baseline.CombatPower);
            var response=GuildProtocol.Bind(new GuildFeatureActionResponse { Grant=grant,JsonPayload=Mutation(data,id,expected,false) },expected);var bytes=response.ToByteArray();
            var receipt=new GuildTimedShopReceipt(Version,GuildTimedShopCatalog.SourceSha256,id,234,sequence,at,expected,
                data.GuildEconomy!.NextSequence,data.GuildResearch!.NextSequence,data.GuildDungeon!.NextSequence,world.Profile.Baseline.Role.Level,level,
                window.Sequence,source,draws,publicBefore,personalBefore,before,Hash(state),raw,bytes,input,
                FormationReceiptPolicy.Hash(account.World),FormationReceiptPolicy.Hash(account.PartnerState!),account.NextHeroInstanceId,account.NextEquipmentInstanceId);
            var record=new OperationRecord { ReceiptFormat=Version,GuildTimedShopReceipt=receipt,RequestSha256=requestHash,Response=bytes,CommittedAtMs=at };
            data.Operations.Add(key,record);FormationReceiptPolicy.AddCurrent(data,key,record);return response;
        });
    }
}
