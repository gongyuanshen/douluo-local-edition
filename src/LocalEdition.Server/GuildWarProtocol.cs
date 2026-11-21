using DLHH.Protocol.Boot.V1;
using Google.Protobuf;
namespace LocalEdition.Server;
public static class GuildWarProtocol
{
    public const int Field=19019;
    public const int BattleField=19020;
    private static byte[] Source(ulong owner,string eventId)
    {
        using var stream=new MemoryStream();using var output=new CodedOutputStream(stream,true);
        output.WriteTag(1,WireFormat.WireType.LengthDelimited);output.WriteString("guild-war-source-v1");
        output.WriteTag(2,WireFormat.WireType.LengthDelimited);output.WriteString(GuildWarCatalog.SourceSha256);
        output.WriteTag(3,WireFormat.WireType.LengthDelimited);output.WriteString(GuildWarCatalog.PolicySha256);
        output.WriteTag(4,WireFormat.WireType.Varint);output.WriteUInt64(owner);
        output.WriteTag(5,WireFormat.WireType.LengthDelimited);output.WriteString(eventId);output.Flush();return stream.ToArray();
    }
    private static byte[] Extract(IMessage message,int field)
    {
        byte[]? found=null;using var input=new CodedInputStream(message.ToByteArray());
        while(input.ReadTag() is var tag&&tag!=0){if(WireFormat.GetTagFieldNumber(tag)!=field){input.SkipLastField();continue;}if(tag!=WireFormat.MakeTag(field,WireFormat.WireType.LengthDelimited)||found is not null)throw new InvalidDataException("War source envelope is duplicated or malformed.");found=input.ReadBytes().ToByteArray();}
        return found??throw new InvalidDataException("War source envelope is missing.");
    }
    public static void Require(IMessage message,ulong owner,GuildExpectation expected,string eventId)
    {if(GuildProtocol.Read(message)!=expected||!Extract(message,Field).AsSpan().SequenceEqual(Source(owner,eventId)))throw new InvalidDataException("War source envelope differs from captured owner,source,event or membership.");}
    public static T Bind<T>(T message,ulong owner,GuildExpectation expected,string eventId)where T:IMessage<T>,new()=>Append(GuildProtocol.Bind(message,expected),Field,Source(owner,eventId));
    private static T Append<T>(T message,int field,byte[] payload)where T:IMessage<T>,new()
    {using var stream=new MemoryStream();using(var output=new CodedOutputStream(stream,true)){output.WriteRawMessage(message);output.WriteTag(field,WireFormat.WireType.LengthDelimited);output.WriteBytes(ByteString.CopyFrom(payload));output.Flush();}var result=new T();result.MergeFrom(stream.ToArray());return result;}
    public static T Battle<T>(T message,GuildWarBattleFact fact)where T:IMessage<T>,new()
    {
        using var stream=new MemoryStream();using(var output=new CodedOutputStream(stream,true))
        {
            output.WriteTag(1,WireFormat.WireType.LengthDelimited);output.WriteString("guild-war-battle-facts-v1");output.WriteTag(2,WireFormat.WireType.LengthDelimited);output.WriteString(GuildWarCatalog.SourceSha256);
            output.WriteTag(3,WireFormat.WireType.Varint);output.WriteUInt64(fact.DefenderGuildId);output.WriteTag(4,WireFormat.WireType.Varint);output.WriteUInt32(1);output.WriteTag(5,WireFormat.WireType.Varint);output.WriteUInt32(fact.TowerId);
            output.WriteTag(6,WireFormat.WireType.Varint);output.WriteUInt64(fact.HpBefore);output.WriteTag(7,WireFormat.WireType.Varint);output.WriteUInt64(fact.HpAfter);output.WriteTag(8,WireFormat.WireType.Varint);output.WriteUInt64(fact.DefenderId);output.Flush();
        }
        return Append(message,BattleField,stream.ToArray());
    }
    public static void RequireBattle(DLHH.Protocol.Guild.V1.GuildWarBattleCommit message,GuildWarBattleFact fact)
    {if(!Extract(message,BattleField).AsSpan().SequenceEqual(Extract(Battle(new DLHH.Protocol.Guild.V1.GuildWarBattleCommit(),fact),BattleField)))throw new InvalidDataException("War battle envelope differs from actual target,defender and defense transition.");}
}
