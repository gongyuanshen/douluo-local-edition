using DLHH.Protocol.Hero.V1;
using DLHH.Protocol.Growth.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public static class PartnerRecoveryProtocol
{
    public const int Field=19009;
    public const string Version="partner-recovery-full-publication-v1";
    public static PreviewHeroRecoveryRequest EligibilityRequest(HeroRecoveryMode mode)
    {
        if(mode is not(HeroRecoveryMode.Decompose or HeroRecoveryMode.Rebirth))throw new InvalidDataException("Recovery roster mode is invalid.");
        using var stream=new MemoryStream();stream.Write(new PreviewHeroRecoveryRequest{Mode=mode}.ToByteArray());using(var writer=new CodedOutputStream(stream,true)){writer.WriteTag(Field,WireFormat.WireType.LengthDelimited);writer.WriteString("list-eligibility-v1");writer.Flush();}return PreviewHeroRecoveryRequest.Parser.ParseFrom(stream.ToArray());
    }
    public static bool IsEligibilityRequest(PreviewHeroRecoveryRequest request)=>request.Mode is HeroRecoveryMode.Decompose or HeroRecoveryMode.Rebirth&&request.Equals(EligibilityRequest(request.Mode));
    public static byte[] Stamp(IMessage body,uint command,WorldPublicationStamp stamp,EnterWorldResponse world,
        GetPartnerDevelopmentStateResponse partners,GrowthState growth,string view,string growthMode,DateTimeOffset capturedAt)
    {
        if(command==184&&body is not PreviewHeroRecoveryResponse||command==185&&body is not ConfirmHeroRecoveryResponse||command is not(184 or 185))throw new InvalidDataException("Recovery publication command/body differ.");
        if(body.Descriptor.FindFieldByNumber(Field) is not null||stamp.AccountId==0||world.Profile.Baseline.Role.PlayerId!=stamp.AccountId)throw new InvalidDataException("Recovery publication field or account conflicts.");
        var snapshot=HeartMethodProtocol.SnapshotOnly(world);snapshot.Ready=world.Ready.Clone();ResourceRecovery.Validate(snapshot);
        var raw=body.ToByteArray();using(var reader=new CodedInputStream(raw)){uint tag;while((tag=reader.ReadTag())!=0){if(WireFormat.GetTagFieldNumber(tag)==Field)throw new InvalidDataException("Recovery publication was already stamped.");reader.SkipLastField();}}
        using var payload=new MemoryStream();using(var writer=new CodedOutputStream(payload,true))
        {
            void Text(int id,string value){writer.WriteTag(id,WireFormat.WireType.LengthDelimited);writer.WriteString(value);}
            void Number(int id,ulong value){writer.WriteTag(id,WireFormat.WireType.Varint);writer.WriteUInt64(value);}
            void Message(int id,IMessage value){writer.WriteTag(id,WireFormat.WireType.LengthDelimited);writer.WriteBytes(ByteString.CopyFrom(value.ToByteArray()));}
            Text(1,Version);Number(2,command);Number(3,stamp.AccountId);Text(4,PartnerRecoveryCatalog.Sha256);
            Text(5,stamp.ActivationId);Number(6,stamp.CommitSequence);Text(7,FormationReceiptPolicy.Hash(raw));
            Message(8,snapshot);Message(9,partners);Message(10,growth);Text(11,view);Text(12,growthMode);Number(13,checked((ulong)capturedAt.ToUnixTimeMilliseconds()));writer.Flush();
        }
        using var stream=new MemoryStream();stream.Write(raw);using(var writer=new CodedOutputStream(stream,true)){writer.WriteTag(Field,WireFormat.WireType.LengthDelimited);writer.WriteBytes(ByteString.CopyFrom(payload.ToArray()));writer.Flush();}
        HeartMethodProtocol.RequireFrameSize(stream.Length);return stream.ToArray();
    }
}
