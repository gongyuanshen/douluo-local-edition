using DLHH.Protocol.Growth.V1;
using DLHH.Protocol.Shop.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

// Finite201/score68 transport. The nested existing Growth schema carries the actual five-block world and its publication capture.
public static class SoulCoreShopProtocol
{
    public const int Field=19005;
    public const string Version="soul-core-score-shop-v1";
    public static byte[] Stamp(IMessage response,uint command,GetGrowthStateResponse growth,ulong accountId,string? sourceSha256=null)=>StampFormat(response,command,growth,accountId,false,sourceSha256);
    public static byte[] StampReceipt(IMessage response,uint command,GetGrowthStateResponse growth,ulong accountId,string? sourceSha256=null)=>StampFormat(response,command,growth,accountId,true,sourceSha256);
    private static byte[] StampFormat(IMessage response,uint command,GetGrowthStateResponse growth,ulong accountId,bool receipt,string? sourceSha256=null)
    {
        var effectiveSourceSha256=sourceSha256??SoulCoreCatalog.SourceSha256;
        if(!SoulCoreCatalog.IsAcceptedSourceSha256(effectiveSourceSha256))throw new InvalidDataException("Core score-shop source SHA256 is not accepted.");
        if(command is not(68 or 201)||command==68&&response is not ShopMutation||command==201&&response is not GetShopConfigResponse)throw new InvalidDataException("Core score-shop response type/command differs.");
        var clean=Without(response,out var existing);if(existing is not null)throw new InvalidDataException("Core score-shop transport was already stamped.");
        _=receipt?GrowthDomainProtocol.ReadReceipt(growth,223,accountId):GrowthDomainProtocol.Read(growth,223,accountId);
        using var payload=new MemoryStream();using(var output=new CodedOutputStream(payload,true))
        {
            output.WriteTag(1,WireFormat.WireType.LengthDelimited);output.WriteString(Version);output.WriteTag(2,WireFormat.WireType.Varint);output.WriteUInt32(command);output.WriteTag(3,WireFormat.WireType.Varint);output.WriteUInt64(accountId);output.WriteTag(4,WireFormat.WireType.LengthDelimited);output.WriteString(effectiveSourceSha256);output.WriteTag(5,WireFormat.WireType.LengthDelimited);output.WriteBytes(growth.ToByteString());output.WriteTag(6,WireFormat.WireType.LengthDelimited);output.WriteString(FormationReceiptPolicy.Hash(clean));output.Flush();
        }
        using var body=new MemoryStream();body.Write(clean);using(var output=new CodedOutputStream(body,true)){output.WriteTag(Field,WireFormat.WireType.LengthDelimited);output.WriteBytes(ByteString.CopyFrom(payload.ToArray()));output.Flush();}HeartMethodProtocol.RequireFrameSize(body.Length);return body.ToArray();
    }
    public static GetGrowthStateResponse Read(IMessage response,uint command,ulong accountId)=>ReadFormat(response,command,accountId,false);
    public static GetGrowthStateResponse ReadReceipt(IMessage response,uint command,ulong accountId)=>ReadFormat(response,command,accountId,true);
    private static GetGrowthStateResponse ReadFormat(IMessage response,uint command,ulong accountId,bool receipt)
    {
        if(command is not(68 or 201)||command==68&&response is not ShopMutation||command==201&&response is not GetShopConfigResponse)throw new InvalidDataException("Core score-shop response type/command differs.");
        var clean=Without(response,out var payload);if(payload is null)throw new InvalidDataException("Core score-shop complete source marker is absent.");
        using var input=new CodedInputStream(payload);var seen=new HashSet<uint>();string? version=null,source=null,hash=null;uint actual=0;ulong owner=0;GetGrowthStateResponse? growth=null;uint tag;
        while((tag=input.ReadTag())!=0){if(!seen.Add(tag))throw new InvalidDataException("Core score-shop marker has a duplicate field.");switch(tag){case 10:version=input.ReadString();break;case 16:actual=input.ReadUInt32();break;case 24:owner=input.ReadUInt64();break;case 34:source=input.ReadString();break;case 42:growth=GetGrowthStateResponse.Parser.ParseFrom(input.ReadBytes());break;case 50:hash=input.ReadString();break;default:throw new InvalidDataException("Core score-shop marker has an unknown field or wire type.");}}
        if(seen.Count!=6||version!=Version||!SoulCoreCatalog.IsAcceptedSourceSha256(source)||actual!=command||command is not(68 or 201)||owner!=accountId||hash!=FormationReceiptPolicy.Hash(clean)||growth is null)throw new InvalidDataException("Core score-shop source, owner, command or original response binding differs.");_=receipt?GrowthDomainProtocol.ReadReceipt(growth,223,accountId):GrowthDomainProtocol.Read(growth,223,accountId);return growth;
    }
    internal static ShopMutation ForReconcile(ShopMutation mutation,ulong accountId){_=ReadReceipt(mutation,68,accountId);return ShopMutation.Parser.ParseFrom(Without(mutation,out _));}
    private static byte[] Without(IMessage response,out byte[]? payload)
    {
        var raw=response.ToByteArray();payload=null;using var input=new CodedInputStream(raw);using var clean=new MemoryStream();while(!input.IsAtEnd){var start=input.Position;var tag=input.ReadTag();var field=WireFormat.GetTagFieldNumber(tag);if(field==Field){if(payload is not null||WireFormat.GetTagWireType(tag)!=WireFormat.WireType.LengthDelimited)throw new InvalidDataException("Core score-shop marker duplicate or wrong wire type.");payload=input.ReadBytes().ToByteArray();}else{if(response.Descriptor.FindFieldByNumber(field) is null)throw new InvalidDataException("Core score-shop has an unregistered original response field.");input.SkipLastField();clean.Write(raw,checked((int)start),checked((int)(input.Position-start)));}}return clean.ToArray();
    }
}
