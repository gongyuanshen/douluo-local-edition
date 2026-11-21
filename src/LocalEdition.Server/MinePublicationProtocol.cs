using Google.Protobuf;
using DLHH.Protocol.Mine.V1;
using DLHH.Protocol.World.V1;
namespace LocalEdition.Server;
public sealed record MinePublishedContext(MineRequestContext Context,MineMapKind ActiveMap,bool Completed,bool HighAbandoned,bool HighExitClaimed,uint HighestCompletedFloor,WorldPublicationStamp Publication,long CapturedAtMs,string HighParentGeneration);
public static class MinePublicationProtocol
{
 public const int Field=19014;
 public const string Version="mine-current-publication-v1";
 public const string WorldSyncVersion="mine-world-sync-capture-v1";
 public const string DormantVersion="mine-not-activated-publication-v1";
 // Transient sync envelope only. The persisted Ready and legacy Mine baseline
 // remain in their historical format; active Mine keeps its original16 fields.
 internal static void StampWorldSync(EnterWorldResponse world,bool mineEnabled,WorldPublicationStamp stamp,DateTimeOffset now)
 {
  if(world.Ready.ServerTimeMs!=(ulong)now.ToUnixTimeMilliseconds()||world.Profile.Baseline.Role.PlayerId!=stamp.AccountId)
   throw new InvalidDataException("World sync marker must match the actual captured role and time.");
  world.Ready=WorldReadyBarrier.Parser.ParseFrom(StampCapture(world.Ready,WorldSyncVersion,stamp,now));
  if(mineEnabled)
  {
   var active=Read(world.Mine.Baseline,stamp.AccountId);
   if(active.Publication!=stamp||active.CapturedAtMs!=now.ToUnixTimeMilliseconds())throw new InvalidDataException("Active Mine differs from its world sync capture.");
  }
  else
  {
   MineStorage.ValidateOld(world.Mine.Baseline);
   world.Mine.Baseline=MineBaseline.Parser.ParseFrom(StampCapture(world.Mine.Baseline,DormantVersion,stamp,now));
  }
 }
 private static byte[] StampCapture(IMessage message,string version,WorldPublicationStamp stamp,DateTimeOffset now)
 {
  if(stamp.AccountId==0||!WorldPublicationPolicy.IsActivationId(stamp.ActivationId)||now.ToUnixTimeMilliseconds()<=0)
   throw new InvalidDataException("World sync requires the existing store-owned capture identity.");
  var original=message.ToByteArray();
  using(var input=new CodedInputStream(original))while(!input.IsAtEnd){var tag=input.ReadTag();if(WireFormat.GetTagFieldNumber(tag)==Field)throw new InvalidDataException("World sync marker already exists.");input.SkipLastField();}
  using var payload=new MemoryStream();using(var output=new CodedOutputStream(payload,true))
  {
   void Text(int field,string value){output.WriteTag(field,WireFormat.WireType.LengthDelimited);output.WriteString(value);}
   void Number(int field,ulong value){output.WriteTag(field,WireFormat.WireType.Varint);output.WriteUInt64(value);}
   Text(1,version);Text(2,MineStorage.SourceSha256);Number(3,stamp.AccountId);Text(4,stamp.ActivationId);Number(5,stamp.CommitSequence);Number(6,checked((ulong)now.ToUnixTimeMilliseconds()));output.Flush();
  }
  using var result=new MemoryStream();result.Write(original);using(var output=new CodedOutputStream(result,true)){output.WriteTag(Field,WireFormat.WireType.LengthDelimited);output.WriteBytes(ByteString.CopyFrom(payload.ToArray()));output.Flush();}return result.ToArray();
 }
 // Server interface for the finite native coordinator. This is the existing store-owned clock, never a separate Mine clock.
 public static byte[] Stamp(IMessage message,MineAccountState state,WorldPublicationStamp stamp,DateTimeOffset now)
 {
  if(stamp.AccountId==0||!WorldPublicationPolicy.IsActivationId(stamp.ActivationId)||now.ToUnixTimeMilliseconds()<=0||state.WeekId!=MineStorage.Calendar(now).Week)throw new InvalidDataException("Mine publication requires actual shared account capture in the settled business week.");
  using(var input=new CodedInputStream(message.ToByteArray()))while(!input.IsAtEnd){var tag=input.ReadTag();if(WireFormat.GetTagFieldNumber(tag)==Field)throw new InvalidDataException("Mine publication cannot overwrite existing context.");input.SkipLastField();}
  using var payload=new MemoryStream();using(var output=new CodedOutputStream(payload,true))
  {
   void Text(int field,string value){output.WriteTag(field,WireFormat.WireType.LengthDelimited);output.WriteString(value);}
   void Number(int field,ulong value){output.WriteTag(field,WireFormat.WireType.Varint);output.WriteUInt64(value);}
   Text(1,Version);Text(2,MineStorage.SourceSha256);Number(3,stamp.AccountId);Number(4,state.WeekId);Number(5,state.Band);
   Text(6,state.Normal?.Identity.GenerationId??"");Text(7,state.High?.Identity.GenerationId??"");Number(8,state.ActiveMap==MineMapKind.Normal?1UL:2UL);
   Number(9,state.Completed?1UL:0UL);Number(10,state.HighAbandoned?1UL:0UL);Number(11,state.HighExitClaimed?1UL:0UL);Number(12,state.HighestCompletedFloor);
   Text(13,stamp.ActivationId);Number(14,stamp.CommitSequence);Number(15,checked((ulong)now.ToUnixTimeMilliseconds()));Text(16,state.HighParentGeneration);output.Flush();
  }
  using var result=new MemoryStream();result.Write(message.ToByteArray());using(var output=new CodedOutputStream(result,true)){output.WriteTag(Field,WireFormat.WireType.LengthDelimited);output.WriteBytes(ByteString.CopyFrom(payload.ToArray()));output.Flush();}return result.ToArray();
 }
 public static MinePublishedContext Read(IMessage message,ulong accountId)
 {
  byte[]? raw=null;using(var input=new CodedInputStream(message.ToByteArray()))while(!input.IsAtEnd){var tag=input.ReadTag();if(WireFormat.GetTagFieldNumber(tag)==Field){if(raw is not null||WireFormat.GetTagWireType(tag)!=WireFormat.WireType.LengthDelimited)throw new InvalidDataException("Mine publication context has duplicate or wrong wire fields.");raw=input.ReadBytes().ToByteArray();}else input.SkipLastField();}
  if(raw is null)throw new InvalidDataException("Mine actual publication context is missing.");
  var text=new Dictionary<int,string>();var number=new Dictionary<int,ulong>();var seen=new HashSet<int>();using(var input=new CodedInputStream(raw))while(!input.IsAtEnd)
  {
   var tag=input.ReadTag();var field=WireFormat.GetTagFieldNumber(tag);if(!seen.Add(field))throw new InvalidDataException("Mine publication has a duplicate field.");
   if(field is 1 or 2 or 6 or 7 or 13 or 16){if(WireFormat.GetTagWireType(tag)!=WireFormat.WireType.LengthDelimited)throw new InvalidDataException("Mine publication text wire differs.");text.Add(field,input.ReadString());}
   else if(field is 3 or 4 or 5 or 8 or 9 or 10 or 11 or 12 or 14 or 15){if(WireFormat.GetTagWireType(tag)!=WireFormat.WireType.Varint)throw new InvalidDataException("Mine publication number wire differs.");number.Add(field,input.ReadUInt64());}
   else throw new InvalidDataException("Mine publication contains an unregistered field.");
  }
  if(!seen.Order().SequenceEqual(Enumerable.Range(1,16))||text[1]!=Version||text[2]!=MineStorage.SourceSha256||number[3]!=accountId||accountId==0||number[4]>uint.MaxValue||number[5]>3||number[8]is<1 or>2||number[9]>1||number[10]>1||number[11]>1||number[12]>100||!WorldPublicationPolicy.IsActivationId(text[13])||number[15]is 0 or>long.MaxValue|| (text[7]==""?text[16]!="":text[16]!=text[6]))throw new InvalidDataException("Mine publication source,owner,map state or actual capture identity differs.");
  _=MineRankingPolicy.WeekStart(checked((uint)number[4]));
  return new(new((uint)number[4],(uint)number[5],text[6],text[7]),number[8]==1?MineMapKind.Normal:MineMapKind.High,number[9]!=0,number[10]!=0,number[11]!=0,(uint)number[12],new(text[13],number[14],accountId),(long)number[15],text[16]);
 }
}
