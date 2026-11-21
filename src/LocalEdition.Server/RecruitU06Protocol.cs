using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.ShenYu.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.Task.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record RecruitU06Binding(string SourceSha256,ulong AccountId,ulong RotationEndsAtMs,uint Faction);
public sealed record RecruitU06Publication(uint Command,WorldPublicationStamp Stamp,EnterWorldResponse World,TaskView Tasks,IMessage Body);
public static class RecruitU06Protocol
{
    public const int Field=19010;
    public const string PeriodVersion="recruit-u06-period-v1";
    public const string PublicationVersion="recruit-u06-publication-v1";
    static RecruitU06Protocol()
    {
        foreach(var descriptor in new[]{PrayShenYuRequest.Descriptor,RedeemShenYuRequest.Descriptor,GetShenYuStateResponse.Descriptor,PrayShenYuResponse.Descriptor,RedeemShenYuResponse.Descriptor,RecruitShopResponse.Descriptor})
            if(descriptor.FindFieldByNumber(Field)is not null)throw new InvalidDataException("U06 extension collides with original descriptor "+descriptor.FullName);
    }
    public static T Bind<T>(T request,RecruitU06Binding binding)where T:class,IMessage<T>
    {
        if(request is not(PrayShenYuRequest or RedeemShenYuRequest))throw new InvalidDataException("Only250/251 accept a U06 period binding.");
        ValidateBinding(binding);var(clean,old)=Separate(request,false);if(old is not null)throw new InvalidDataException("U06 request is already bound.");
        using var body=new MemoryStream();using(var output=new CodedOutputStream(body,true)){Text(output,1,PeriodVersion);Text(output,2,binding.SourceSha256);Number(output,3,binding.AccountId);Number(output,4,binding.RotationEndsAtMs);Number(output,5,binding.Faction);output.Flush();}
        return(T)request.Descriptor.Parser.ParseFrom(Append(clean,body.ToArray()));
    }
    public static (IMessage Plain,RecruitU06Binding Binding) ReadBinding(IMessage request)
    {
        if(request is not(PrayShenYuRequest or RedeemShenYuRequest))throw new CommandRejectedException(ResultCode.BadPayload,"Only250/251 accept a period binding.");
        try
        {
            var(clean,payload)=Separate(request,false);if(payload is null)throw new InvalidDataException("U06 request lacks its explicit period binding.");
            var parsed=Fields(payload,[1,2],[3,4,5],[]);var binding=new RecruitU06Binding(parsed.Text[2],parsed.Number[3],parsed.Number[4],checked((uint)parsed.Number[5]));
            if(parsed.Text[1]!=PeriodVersion)throw new InvalidDataException("U06 period binding version differs.");ValidateBinding(binding);
            return(request.Descriptor.Parser.ParseFrom(clean),binding);
        }
        catch(Exception error)when(error is InvalidDataException or InvalidProtocolBufferException or OverflowException)
        {throw new CommandRejectedException(ResultCode.BadPayload,"Invalid exact U06 period binding: "+error.Message);}
    }
    public static byte[] Stamp(IMessage response,uint command,EnterWorldResponse world,TaskView tasks,WorldPublicationStamp stamp)
    {
        RequireBody(response,command);if(stamp.AccountId==0||world.Profile.Baseline.Role.PlayerId!=stamp.AccountId)throw new InvalidDataException("U06 publication owner differs.");
        var(clean,old)=Separate(response,false);if(old is not null)throw new InvalidDataException("U06 response was already published.");var snapshot=Snapshot(world);ResourceRecovery.Validate(snapshot);
        using var body=new MemoryStream();using(var output=new CodedOutputStream(body,true))
        {
            Text(output,1,PublicationVersion);Number(output,2,command);Number(output,3,stamp.AccountId);Text(output,4,RecruitU06Catalog.SourceSha256);Text(output,5,stamp.ActivationId);Number(output,6,stamp.CommitSequence);Text(output,7,FormationReceiptPolicy.Hash(clean));
            Bytes(output,8,snapshot.ToByteArray());Bytes(output,9,tasks.ToByteArray());output.Flush();
        }
        var raw=Append(clean,body.ToArray());HeartMethodProtocol.RequireFrameSize(raw.Length);return raw;
    }
    public static RecruitU06Publication Read(IMessage response,uint command,ulong accountId)
    {
        RequireBody(response,command);var(clean,payload)=Separate(response,false);if(payload is null)throw new InvalidDataException("U06 response lost its complete shared publication.");
        var fields=Fields(payload,[1,4,5,7],[2,3,6],[8,9]);
        if(fields.Text[1]!=PublicationVersion||fields.Text[4]!=RecruitU06Catalog.SourceSha256||fields.Text[7]!=FormationReceiptPolicy.Hash(clean)||fields.Number[2]!=command||fields.Number[3]!=accountId||accountId==0||!WorldPublicationPolicy.IsActivationId(fields.Text[5]))throw new InvalidDataException("U06 publication source, owner, command, activation or original body differs.");
        var world=EnterWorldResponse.Parser.ParseFrom(fields.Binary[8]);
        if(world.Profile?.Baseline?.Role?.PlayerId!=accountId||world.Inventory?.Baseline is null||world.Wallet?.Baseline is null||world.Formation?.Baseline is null||world.Shop?.Baseline is null||world.Ready is null||world.Heroes.Count==0||world.Heroes.Any(x=>x.BaselineChunk is null)||!world.Equals(Snapshot(world)))throw new InvalidDataException("U06 publication has partial or foreign world blocks.");
        ResourceRecovery.Validate(world);var tasks=TaskView.Parser.ParseFrom(fields.Binary[9]);
        if(tasks.DailyBusinessDay.Length!=10)throw new InvalidDataException("U06 TaskView lacks its frozen actual day.");
        return new(command,new(fields.Text[5],fields.Number[6],accountId),world,tasks,response.Descriptor.Parser.ParseFrom(clean));
    }
    private static EnterWorldResponse Snapshot(EnterWorldResponse world)
    {var result=new EnterWorldResponse{Profile=world.Profile.Clone(),Inventory=world.Inventory.Clone(),Wallet=world.Wallet.Clone(),Formation=world.Formation.Clone(),Shop=world.Shop.Clone(),Ready=world.Ready.Clone()};result.Heroes.Add(world.Heroes.Select(x=>x.Clone()));return result;}
    private static void ValidateBinding(RecruitU06Binding binding)
    {if(binding.SourceSha256!=RecruitU06Catalog.SourceSha256||binding.AccountId==0||binding.RotationEndsAtMs<=(ulong)RecruitU06Catalog.AnchorMs||binding.RotationEndsAtMs>long.MaxValue||!RecruitU06Catalog.Factions.Contains(binding.Faction))throw new InvalidDataException("U06 period binding source, account, end or faction differs.");}
    private static (byte[] Plain,byte[]? Payload) Separate(IMessage message,bool unused)
    {
        var raw=message.ToByteArray();using var input=new CodedInputStream(raw);using var clean=new MemoryStream();byte[]? payload=null;
        while(!input.IsAtEnd){var start=input.Position;var tag=input.ReadTag();if(tag==0)throw new InvalidDataException("U06 message has zero tag.");var field=WireFormat.GetTagFieldNumber(tag);if(field==Field){if(payload is not null||WireFormat.GetTagWireType(tag)!=WireFormat.WireType.LengthDelimited)throw new InvalidDataException("U06 marker is duplicate or wrong wire type.");payload=input.ReadBytes().ToByteArray();}else{if(message.Descriptor.FindFieldByNumber(field)is null)throw new InvalidDataException("U06 message contains an unregistered field.");input.SkipLastField();clean.Write(raw,(int)start,checked((int)(input.Position-start)));}}
        return(clean.ToArray(),payload);
    }
    private sealed record FieldValues(Dictionary<int,string> Text,Dictionary<int,ulong> Number,Dictionary<int,byte[]> Binary);
    private static FieldValues Fields(byte[] raw,int[] texts,int[] numbers,int[] binaries)
    {
        var text=new Dictionary<int,string>();var number=new Dictionary<int,ulong>();var binary=new Dictionary<int,byte[]>();var seen=new HashSet<int>();using var input=new CodedInputStream(raw);
        while(!input.IsAtEnd){var tag=input.ReadTag();var field=WireFormat.GetTagFieldNumber(tag);if(tag==0||!seen.Add(field))throw new InvalidDataException("U06 metadata has zero or duplicate fields.");var wire=WireFormat.GetTagWireType(tag);
            if(texts.Contains(field)&&wire==WireFormat.WireType.LengthDelimited)text.Add(field,input.ReadString());else if(numbers.Contains(field)&&wire==WireFormat.WireType.Varint)number.Add(field,input.ReadUInt64());else if(binaries.Contains(field)&&wire==WireFormat.WireType.LengthDelimited)binary.Add(field,input.ReadBytes().ToByteArray());else throw new InvalidDataException("U06 metadata contains an unregistered field or wire type.");}
        if(!seen.Order().SequenceEqual(texts.Concat(numbers).Concat(binaries).Order()))throw new InvalidDataException("U06 metadata is incomplete.");return new(text,number,binary);
    }
    private static void RequireBody(IMessage body,uint command)
    {if(!(command==70&&body is RecruitShopResponse||command==249&&body is GetShenYuStateResponse||command==250&&body is PrayShenYuResponse||command==251&&body is RedeemShenYuResponse))throw new InvalidDataException("U06 response type and command differ.");}
    private static byte[] Append(byte[] plain,byte[] payload){using var stream=new MemoryStream();stream.Write(plain);using(var output=new CodedOutputStream(stream,true)){Bytes(output,Field,payload);output.Flush();}return stream.ToArray();}
    private static void Text(CodedOutputStream output,int field,string value){output.WriteTag(field,WireFormat.WireType.LengthDelimited);output.WriteString(value);}
    private static void Number(CodedOutputStream output,int field,ulong value){output.WriteTag(field,WireFormat.WireType.Varint);output.WriteUInt64(value);}
    private static void Bytes(CodedOutputStream output,int field,byte[] value){output.WriteTag(field,WireFormat.WireType.LengthDelimited);output.WriteBytes(ByteString.CopyFrom(value));}
}
