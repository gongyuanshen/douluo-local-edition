using DLHH.Protocol.Boot.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public static class GuildProtocol
{
    public const int Field = 19015;
    public const string Schema = "guild-membership-context-v1";

    public static GuildExpectation Read(IMessage message)
    {
        try
        {
            using var input = new CodedInputStream(message.ToByteArray());
            byte[]? payload = null;
            while (input.ReadTag() is var tag && tag != 0)
            {
                if (WireFormat.GetTagFieldNumber(tag) != Field) { input.SkipLastField(); continue; }
                if (tag != WireFormat.MakeTag(Field, WireFormat.WireType.LengthDelimited) || payload is not null)
                    throw Invalid();
                payload = input.ReadBytes().ToByteArray();
            }
            if (payload is null) throw Invalid();
            using var envelope = new CodedInputStream(payload);
            if (envelope.ReadTag() != 10 || envelope.ReadString() != Schema || envelope.ReadTag() != 16) throw Invalid();
            var guild = envelope.ReadUInt64();
            if (envelope.ReadTag() != 24) throw Invalid();
            var generation = envelope.ReadUInt64();
            if (generation == 0 || envelope.ReadTag() != 0 || !payload.AsSpan().SequenceEqual(Payload(new(guild, generation)))) throw Invalid();
            return new(guild, generation);
        }
        catch (InvalidProtocolBufferException error) { throw new CommandRejectedException(ResultCode.BadPayload, "Malformed guild membership context: " + error.Message); }
    }

    public static T Bind<T>(T message, GuildExpectation expectation) where T : IMessage<T>, new()
    {
        if (expectation.MembershipGeneration == 0) throw Invalid();
        using var stream = new MemoryStream();
        using (var output = new CodedOutputStream(stream, leaveOpen: true))
        {
            output.WriteRawMessage(message); output.WriteTag(Field, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(Payload(expectation))); output.Flush();
        }
        var result = new T(); result.MergeFrom(stream.ToArray()); return result;
    }

    public static void Require(SaveData data, ulong accountId, GuildExpectation expectation)
    {
        var current = GuildService.CurrentMembership(data, accountId);
        if (current.GuildId != expectation.GuildId || current.Generation != expectation.MembershipGeneration)
            throw new CommandRejectedException((ResultCode)44, "Guild membership changed after this request was prepared; read the actual current entry.");
    }

    private static byte[] Payload(GuildExpectation expectation)
    {
        using var stream = new MemoryStream();
        using var output = new CodedOutputStream(stream, leaveOpen: true);
        output.WriteTag(1, WireFormat.WireType.LengthDelimited); output.WriteString(Schema);
        output.WriteTag(2, WireFormat.WireType.Varint); output.WriteUInt64(expectation.GuildId);
        output.WriteTag(3, WireFormat.WireType.Varint); output.WriteUInt64(expectation.MembershipGeneration);
        output.Flush(); return stream.ToArray();
    }
    private static CommandRejectedException Invalid() => new(ResultCode.BadPayload, "Exactly one canonical guild-membership-context-v1 envelope with explicit guild ID and positive member generation is required.");
}
