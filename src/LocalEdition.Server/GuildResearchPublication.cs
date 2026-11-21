using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Resource.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record GuildResearchGrantPublication(ulong OwnerId, GuildExpectation Expected, GuildEntrySnapshot Entry, ulong FormationPower);

public static class GuildResearchPublication
{
    public const int Field=19017;
    public const string Schema="guild-research-publication-v1";

    public static ResourceGrantCommit Stamp(ResourceGrantCommit grant,GuildEntrySnapshot entry,ulong owner,ulong formationPower)
    {
        var publication=new GuildResearchGrantPublication(owner,GuildProtocol.Read(entry),entry,formationPower);
        Validate(publication);
        var (clean,_)=Separate(grant);
        using var stream=new MemoryStream();stream.Write(clean);
        using(var output=new CodedOutputStream(stream,true))
        {output.WriteTag(Field,WireFormat.WireType.LengthDelimited);output.WriteBytes(ByteString.CopyFrom(Payload(publication)));output.Flush();}
        return ResourceGrantCommit.Parser.ParseFrom(stream.ToArray());
    }

    public static GuildResearchGrantPublication? Read(ResourceGrantCommit grant)
    {
        var (_,payload)=Separate(grant);if(payload is null)return null;
        using var input=new CodedInputStream(payload);
        if(input.ReadTag()!=10||input.ReadString()!=Schema||input.ReadTag()!=18||input.ReadString()!=GuildResearchCatalog.SourceSha256||input.ReadTag()!=24)throw Invalid();
        var owner=input.ReadUInt64();if(input.ReadTag()!=32)throw Invalid();var guild=input.ReadUInt64();
        if(input.ReadTag()!=40)throw Invalid();var generation=input.ReadUInt64();
        if(input.ReadTag()!=50)throw Invalid();var entry=GuildEntrySnapshot.Parser.ParseFrom(input.ReadBytes());
        if(input.ReadTag()!=56)throw Invalid();var power=input.ReadUInt64();if(input.ReadTag()!=0)throw Invalid();
        var result=new GuildResearchGrantPublication(owner,new(guild,generation),entry,power);Validate(result);
        if(!payload.AsSpan().SequenceEqual(Payload(result)))throw Invalid();
        return result;
    }

    private static void Validate(GuildResearchGrantPublication value)
    {
        if(value.OwnerId==0||value.FormationPower==0||(value.Expected.GuildId==0?value.Entry.Guild is not null:value.Entry.Guild?.GuildId!=value.Expected.GuildId)||
            value.Entry.Membership?.GuildId!=value.Expected.GuildId||GuildProtocol.Read(value.Entry)!=value.Expected)throw Invalid();
        var context=GuildResearchEffects.Read(value.Entry,value.OwnerId);
        if(context is null||context.GuildId!=value.Expected.GuildId||context.MembershipGeneration!=value.Expected.MembershipGeneration)throw Invalid();
    }

    private static (byte[] Clean,byte[]? Payload) Separate(ResourceGrantCommit grant)
    {
        var raw=grant.ToByteArray();using var input=new CodedInputStream(raw);using var clean=new MemoryStream();byte[]? payload=null;
        while(!input.IsAtEnd)
        {
            var start=input.Position;var tag=input.ReadTag();
            if(WireFormat.GetTagFieldNumber(tag)==Field)
            {if(payload is not null||tag!=WireFormat.MakeTag(Field,WireFormat.WireType.LengthDelimited))throw Invalid();payload=input.ReadBytes().ToByteArray();}
            else {input.SkipLastField();clean.Write(raw,checked((int)start),checked((int)(input.Position-start)));}
        }
        return(clean.ToArray(),payload);
    }

    private static byte[] Payload(GuildResearchGrantPublication value)
    {
        using var stream=new MemoryStream();using var output=new CodedOutputStream(stream,true);
        output.WriteTag(1,WireFormat.WireType.LengthDelimited);output.WriteString(Schema);
        output.WriteTag(2,WireFormat.WireType.LengthDelimited);output.WriteString(GuildResearchCatalog.SourceSha256);
        output.WriteTag(3,WireFormat.WireType.Varint);output.WriteUInt64(value.OwnerId);
        output.WriteTag(4,WireFormat.WireType.Varint);output.WriteUInt64(value.Expected.GuildId);
        output.WriteTag(5,WireFormat.WireType.Varint);output.WriteUInt64(value.Expected.MembershipGeneration);
        output.WriteTag(6,WireFormat.WireType.LengthDelimited);output.WriteBytes(value.Entry.ToByteString());
        output.WriteTag(7,WireFormat.WireType.Varint);output.WriteUInt64(value.FormationPower);output.Flush();return stream.ToArray();
    }
    private static InvalidDataException Invalid()=>new("Research234 requires canonical19017 source/owner/membership/entry19016/positive formation power publication.");
}
