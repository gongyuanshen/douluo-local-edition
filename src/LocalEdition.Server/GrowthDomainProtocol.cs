using DLHH.Protocol.Growth.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record GrowthDomainHeader(uint Command,ulong AccountId,EnterWorldResponse World,ulong CoreSequence,
    ulong ShopGeneration,ulong ChallengeGeneration,uint ChallengeBand,uint FormationId,long NextFreeAtMs,
    uint PurchasedRefreshes,WorldPublicationStamp Publication,ulong? CapturedAtMs);

// Finite technical schema: the already published Heart/Privileges and DomainAura plus approved Core.
// Field19001 remains the unchanged Heart-only schema;19003 is the separate Arena-shop schema.
public static class GrowthDomainProtocol
{
    public const string Version="growth-heart-core-domains-v1"; // Immutable receipt schema and existing recovery domain identity.
    public const string PublicationVersion="growth-heart-core-domains-v2";
    public const int Field=19002;
    public const string GenerationVersion="soul-core-generation-v1";
    public const int GenerationField=19002;
    public static GetGrowthStateResponse StampReceipt(GetGrowthStateResponse response,AccountRecord account,EnterWorldResponse world,WorldPublicationStamp stamp,string? sourceSha256=null)=>
        GetGrowthStateResponse.Parser.ParseFrom(StampBytes(response,account,world,stamp,223,sourceSha256:sourceSha256));
    public static ExecuteGrowthActionResponse StampReceipt(ExecuteGrowthActionResponse response,AccountRecord account,EnterWorldResponse world,WorldPublicationStamp stamp,string? sourceSha256=null)=>
        ExecuteGrowthActionResponse.Parser.ParseFrom(StampBytes(response,account,world,stamp,224,sourceSha256:sourceSha256));
    public static GetGrowthStateResponse StampPublication(GetGrowthStateResponse response,AccountRecord account,EnterWorldResponse world,WorldPublicationStamp stamp,DateTimeOffset capturedAt)=>
        GetGrowthStateResponse.Parser.ParseFrom(StampBytes(response,account,world,stamp,223,CaptureTime(capturedAt)));
    public static ExecuteGrowthActionResponse StampPublication(ExecuteGrowthActionResponse response,AccountRecord account,EnterWorldResponse world,WorldPublicationStamp stamp,DateTimeOffset capturedAt)=>
        ExecuteGrowthActionResponse.Parser.ParseFrom(StampBytes(response,account,world,stamp,224,CaptureTime(capturedAt)));
    private static ulong CaptureTime(DateTimeOffset value)=>value.ToUnixTimeMilliseconds()>0?checked((ulong)value.ToUnixTimeMilliseconds()):throw new InvalidDataException("Finite Growth publication requires an actual positive capture time.");
    private static byte[] StampBytes(IMessage response,AccountRecord account,EnterWorldResponse world,WorldPublicationStamp stamp,uint command,ulong? capturedAtMs=null,string? sourceSha256=null)
    {
        var core=account.SoulCore??throw new InvalidDataException("Finite Growth publication requires its explicitly activated Core source.");
        var effectiveSourceSha256=sourceSha256??(capturedAtMs.HasValue?SoulCoreCatalog.SourceSha256:core.SourceSha256);
        if(!SoulCoreCatalog.IsAcceptedSourceSha256(effectiveSourceSha256))throw new InvalidDataException("Finite Growth source SHA256 is not accepted.");
        if(stamp.AccountId!=account.AccountId||world.Profile.Baseline.Role.PlayerId!=account.AccountId)throw new InvalidDataException("Finite Growth publication account and frozen world differ.");
        ValidateFields(response is GetGrowthStateResponse read?read.State:((ExecuteGrowthActionResponse)response).State);
        using var payload=new MemoryStream();using(var output=new CodedOutputStream(payload,true))
        {
            void Text(int field,string value){output.WriteTag(field,WireFormat.WireType.LengthDelimited);output.WriteString(value);}
            void Number(int field,ulong value){output.WriteTag(field,WireFormat.WireType.Varint);output.WriteUInt64(value);}
            Text(1,capturedAtMs.HasValue?PublicationVersion:Version);Number(2,command);Number(3,account.AccountId);Text(4,effectiveSourceSha256);Text(5,HeartMethodCatalog.SourceSha256);Text(6,DomainAuraCatalog.SourceSha256);
            output.WriteTag(7,WireFormat.WireType.LengthDelimited);output.WriteBytes(ByteString.CopyFrom(HeartMethodProtocol.SnapshotOnly(world).ToByteArray()));
            Number(8,core.Sequence);Number(9,core.ShopGeneration);Number(10,core.ChallengeGeneration);Number(11,core.ChallengeBand);Number(12,core.FormationId);Number(13,checked((ulong)core.NextFreeAtMs));Number(14,core.PurchasedRefreshCount);Text(15,stamp.ActivationId);Number(16,stamp.CommitSequence);if(capturedAtMs is{} at)Number(17,at);output.Flush();
        }
        var clean=Without(response.ToByteArray(),Field,true);using var stream=new MemoryStream();stream.Write(clean);
        using(var output=new CodedOutputStream(stream,true)){output.WriteTag(Field,WireFormat.WireType.LengthDelimited);output.WriteBytes(ByteString.CopyFrom(payload.ToArray()));output.Flush();}
        HeartMethodProtocol.RequireFrameSize(stream.Length);return stream.ToArray();
    }
    public static GrowthDomainHeader Read(IMessage response,uint command,ulong accountId)=>ReadFormat(response,command,accountId,true);
    public static GrowthDomainHeader ReadReceipt(IMessage response,uint command,ulong accountId)=>ReadFormat(response,command,accountId,false);
    private static GrowthDomainHeader ReadFormat(IMessage response,uint command,ulong accountId,bool publication)
    {
        if(command is not(223 or 224)||accountId==0)throw new InvalidDataException("Finite Growth requires its exact command and bound account.");
        var state=response switch{GetGrowthStateResponse read when command==223=>read.State,ExecuteGrowthActionResponse execute when command==224=>execute.State,_=>throw new InvalidDataException("Finite Growth response type and command differ.")};ValidateFields(state);
        var payload=Single(response.ToByteArray(),Field);using var input=new CodedInputStream(payload);var text=new Dictionary<int,string>();var number=new Dictionary<int,ulong>();byte[]? world=null;uint tag;
        var seen=new HashSet<int>();while((tag=input.ReadTag())!=0)
        {
            var field=WireFormat.GetTagFieldNumber(tag);if(!seen.Add(field))throw new InvalidDataException("Finite Growth metadata has a duplicate field.");
            if(field is 1 or 4 or 5 or 6 or 15){if(WireFormat.GetTagWireType(tag)!=WireFormat.WireType.LengthDelimited)throw new InvalidDataException("Finite Growth text wire type differs.");text.Add(field,input.ReadString());}
            else if(field==7){if(WireFormat.GetTagWireType(tag)!=WireFormat.WireType.LengthDelimited)throw new InvalidDataException("Finite Growth world wire type differs.");world=input.ReadBytes().ToByteArray();}
            else if(field is 2 or 3 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 16 or 17){if(WireFormat.GetTagWireType(tag)!=WireFormat.WireType.Varint)throw new InvalidDataException("Finite Growth number wire type differs.");number.Add(field,input.ReadUInt64());}
            else throw new InvalidDataException("Finite Growth metadata contains an unregistered field.");
        }
        if(!seen.Order().SequenceEqual(Enumerable.Range(1,publication?17:16))||text[1]!=(publication?PublicationVersion:Version)||publication&&(number[17]==0||number[17]>(ulong)long.MaxValue)||!SoulCoreCatalog.IsAcceptedSourceSha256(text[4])||text[5]!=HeartMethodCatalog.SourceSha256||text[6]!=DomainAuraCatalog.SourceSha256||number[2]!=command||number[3]!=accountId||number[9]==0||number[10]==0||number[11]is<8 or>20||number[12]==0||number[14]>65535||text[15].Length!=32||!text[15].All(char.IsAsciiHexDigit))throw new InvalidDataException("Finite Growth complete source, account, generation or publication identity differs.");
        var snapshot=EnterWorldResponse.Parser.ParseFrom(world!);
        if(snapshot.Profile?.Baseline?.Role?.PlayerId!=accountId||snapshot.Inventory?.Baseline is null||snapshot.Wallet?.Baseline is null||snapshot.Formation?.Baseline is null||snapshot.Heroes.Count==0||snapshot.Heroes.Any(x=>x.BaselineChunk is null)||!snapshot.Equals(HeartMethodProtocol.SnapshotOnly(snapshot)))throw new InvalidDataException("Finite Growth world has another account or foreign/partial world domains.");
        if (state.Godspeed.Count != 0)
        {
            if (command != 224) throw new InvalidDataException("Divine blessing progress belongs to its CMD224 action only.");
            DivineBlessing.Match(snapshot, state.Godspeed.Select(row => row.Level).ToArray());
        }
        var quantities=snapshot.Inventory.Baseline.Items.ToDictionary(x=>x.ItemId,x=>x.Quantity);
        if(!state.SoulCoreItems.Select(x=>x.DefinitionId).Order().SequenceEqual(SoulCoreCatalog.DefinitionIdsForSource(text[4]))||state.SoulCoreItems.Any(x=>x.Quantity!=quantities.GetValueOrDefault(x.DefinitionId)))throw new InvalidDataException("Finite Growth Core quantities differ from the single actual inventory source.");
        return new(command,accountId,snapshot,number[8],number[9],number[10],checked((uint)number[11]),checked((uint)number[12]),checked((long)number[13]),checked((uint)number[14]),new(text[15],number[16],accountId),publication?number[17]:null);
    }
    public static byte[] Generation(IMessage request,uint kind,ulong generation,ulong accountId)
    {
        if(kind is not(1 or 2)||generation==0||accountId==0)throw new InvalidDataException("Core request generation requires an exact shop/challenge kind and account.");
        using var payload=new MemoryStream();using(var output=new CodedOutputStream(payload,true))
        {
            output.WriteTag(1,WireFormat.WireType.LengthDelimited);output.WriteString(GenerationVersion);
            output.WriteTag(2,WireFormat.WireType.Varint);output.WriteUInt32(kind);output.WriteTag(3,WireFormat.WireType.Varint);output.WriteUInt64(generation);
            output.WriteTag(4,WireFormat.WireType.LengthDelimited);output.WriteString(SoulCoreCatalog.SourceSha256);output.WriteTag(5,WireFormat.WireType.Varint);output.WriteUInt64(accountId);output.Flush();
        }
        var clean=Without(request.ToByteArray(),GenerationField,false);using var stream=new MemoryStream();stream.Write(clean);
        using(var output=new CodedOutputStream(stream,true)){output.WriteTag(GenerationField,WireFormat.WireType.LengthDelimited);output.WriteBytes(ByteString.CopyFrom(payload.ToArray()));output.Flush();}return stream.ToArray();
    }
    public static (byte[] Original,ulong Generation) ReadGeneration(IMessage request,uint kind,ulong accountId) =>
        ReadGeneration(request.ToByteArray(),kind,accountId);

    internal static (byte[] Original,ulong Generation) ReadGeneration(byte[] raw,uint kind,ulong accountId)
    {
        using var input=new CodedInputStream(Single(raw,GenerationField));var seen=new HashSet<uint>();string? version=null;string? source=null;uint actualKind=0;ulong generation=0,owner=0;uint tag;
        while((tag=input.ReadTag())!=0)
        {
            if(!seen.Add(tag))throw new InvalidDataException("Core request generation has a duplicate field.");
            switch(tag){case 10:version=input.ReadString();break;case 16:actualKind=input.ReadUInt32();break;case 24:generation=input.ReadUInt64();break;case 34:source=input.ReadString();break;case 40:owner=input.ReadUInt64();break;default:throw new InvalidDataException("Core request generation has an unknown field or wire type.");}
        }
        if(seen.Count!=5||version!=GenerationVersion||!SoulCoreCatalog.IsAcceptedSourceSha256(source)||actualKind!=kind||kind is not(1 or 2)||generation==0||owner!=accountId||accountId==0)throw new InvalidDataException("Core request generation source, kind, value or bound account differs.");
        return(Without(raw,GenerationField,false),generation);
    }
    public static void ValidateFields(GrowthState state)
    {
        if(state is null)throw new InvalidDataException("Finite Growth state is absent.");
        var allowed=new GrowthState{SoulCoreBattleBaseId=state.SoulCoreBattleBaseId,SoulCoreFightFigureCount=state.SoulCoreFightFigureCount,Altar=state.Altar,Shop=state.Shop,Challenge=state.Challenge,DomainAura=state.DomainAura};
        allowed.SoulCoreItems.Add(state.SoulCoreItems);allowed.SoulCoreCharts.Add(state.SoulCoreCharts);allowed.SoulCoreAchievementIds.Add(state.SoulCoreAchievementIds);allowed.HeartMethods.Add(state.HeartMethods);allowed.Privileges.Add(state.Privileges);
        if (state.Godspeed.Count != 0)
        {
            DivineBlessing.ValidateRows(state);
            allowed.Godspeed.Add(state.Godspeed);
        }
        if(!allowed.Equals(state)||state.Altar is null||state.Shop is null||state.Challenge is null||state.DomainAura is null)throw new InvalidDataException("Finite Growth omits a published domain or includes unsupported Xingming/unknown fields.");
    }
    private static byte[] Single(byte[] raw,int field)
    {
        using var input=new CodedInputStream(raw);byte[]? value=null;uint tag;while((tag=input.ReadTag())!=0)
        {if(WireFormat.GetTagFieldNumber(tag)==HeartMethodProtocol.Field)throw new InvalidDataException("Finite Growth cannot carry or downgrade to the old Heart-only marker.");if(WireFormat.GetTagFieldNumber(tag)!=field){input.SkipLastField();continue;}if(value is not null||WireFormat.GetTagWireType(tag)!=WireFormat.WireType.LengthDelimited)throw new InvalidDataException("Finite Growth marker is duplicate or has another wire type.");value=input.ReadBytes().ToByteArray();}
        return value??throw new InvalidDataException("Required finite Growth/generation marker is absent.");
    }
    private static byte[] Without(byte[] raw,int field,bool rejectHeart)
    {
        using var input=new CodedInputStream(raw);using var output=new MemoryStream();var count=0;while(!input.IsAtEnd)
        {var start=input.Position;var tag=input.ReadTag();input.SkipLastField();var id=WireFormat.GetTagFieldNumber(tag);if(rejectHeart&&id==HeartMethodProtocol.Field)throw new InvalidDataException("New finite Growth cannot silently relabel an old Heart-only response.");if(id==field){if(++count>1)throw new InvalidDataException("Duplicate finite Growth/generation field.");continue;}output.Write(raw,checked((int)start),checked((int)(input.Position-start)));}return output.ToArray();
    }
}
