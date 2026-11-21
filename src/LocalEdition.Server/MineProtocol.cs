using DLHH.Protocol.Mine.V1;
using DLHH.Protocol.Boot.V1;
using Google.Protobuf;
namespace LocalEdition.Server;

public sealed record MineRequestContext(uint WeekId,uint Band,string NormalGeneration,string HighGeneration);
public static class MineProtocol
{
 public const int ContextField=19014;
 public const string ContextVersion="mine-approved-map-context-v1";
 public static ExecuteMineCommandRequest WithContext(ExecuteMineCommandRequest request,ulong accountId,uint weekId,uint band,string normalGeneration,string highGeneration)
 {
  var original=Strip(request,out var existing);if(existing is not null)throw new InvalidDataException("Mine request already carries context.");
  Validate(accountId,weekId,band,normalGeneration,highGeneration);
  using var payload=new MemoryStream();using(var w=new CodedOutputStream(payload,true))
  {
   w.WriteTag(1,WireFormat.WireType.LengthDelimited);w.WriteString(ContextVersion);w.WriteTag(2,WireFormat.WireType.Varint);w.WriteUInt64(accountId);
   w.WriteTag(3,WireFormat.WireType.Varint);w.WriteUInt32(weekId);w.WriteTag(4,WireFormat.WireType.Varint);w.WriteUInt32(band);
   w.WriteTag(5,WireFormat.WireType.LengthDelimited);w.WriteString(normalGeneration);w.WriteTag(6,WireFormat.WireType.LengthDelimited);w.WriteString(highGeneration);w.Flush();
  }
  using var body=new MemoryStream();body.Write(original);using(var w=new CodedOutputStream(body,true)){w.WriteTag(ContextField,WireFormat.WireType.LengthDelimited);w.WriteBytes(ByteString.CopyFrom(payload.ToArray()));w.Flush();}
  return ExecuteMineCommandRequest.Parser.ParseFrom(body.ToArray());
 }
 public static MineRequestContext ReadContext(ExecuteMineCommandRequest request,ulong accountId)
 {
  _=Strip(request,out var bytes);if(bytes is null)throw Reject("Mine request requires the current map context; reload with the current client.");
  using var r=new CodedInputStream(bytes);var seen=new HashSet<uint>();uint tag,week=0,band=0;ulong owner=0;string? version=null,normal=null,high=null;
  while((tag=r.ReadTag())!=0){if(!seen.Add(tag))throw Reject("Mine context has duplicate fields.");switch(tag){case 10:version=r.ReadString();break;case 16:owner=r.ReadUInt64();break;case 24:week=r.ReadUInt32();break;case 32:band=r.ReadUInt32();break;case 42:normal=r.ReadString();break;case 50:high=r.ReadString();break;default:throw Reject("Mine context contains unknown fields or wire types.");}}
  if(seen.Count!=6||version!=ContextVersion||owner!=accountId||normal is null||high is null)throw Reject("Mine context version or bound account differs.");
  Validate(owner,week,band,normal,high);return new(week,band,normal,high);
 }
 private static void Validate(ulong owner,uint week,uint band,string normal,string high)
 {
  if(owner==0||week<20000101||band>3||normal.Length>64||high.Length>64||normal.Any(char.IsControl)||high.Any(char.IsControl))throw Reject("Mine context identity,week,band or generation is invalid.");
 }
 private static byte[] Strip(ExecuteMineCommandRequest request,out byte[]? payload)
 {
  payload=null;var raw=request.ToByteArray();using var input=new CodedInputStream(raw);using var clean=new MemoryStream();
  while(!input.IsAtEnd){var start=input.Position;var tag=input.ReadTag();var field=WireFormat.GetTagFieldNumber(tag);if(field==ContextField){if(payload is not null||WireFormat.GetTagWireType(tag)!=WireFormat.WireType.LengthDelimited)throw Reject("Mine map context must occur once with its exact wire type.");payload=input.ReadBytes().ToByteArray();}else{if(ExecuteMineCommandRequest.Descriptor.FindFieldByNumber(field) is null)throw Reject("Mine request contains an unregistered original field.");input.SkipLastField();clean.Write(raw,checked((int)start),checked((int)(input.Position-start)));}}
  return clean.ToArray();
 }
 private static CommandRejectedException Reject(string message)=>new(ResultCode.BadPayload,message);
}
