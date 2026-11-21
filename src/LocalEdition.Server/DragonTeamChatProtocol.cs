using DLHH.Protocol.Boot.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record DragonTeamChatExpectation(uint TeamId, ulong MembershipGeneration);

public static class DragonTeamChatProtocol
{
    public const int Field = 19021;
    public const string Schema = "dragon-team-chat-context-v1";

    public static DragonTeamChatExpectation Read(IMessage message)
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
            var team = envelope.ReadUInt32();
            if (envelope.ReadTag() != 24) throw Invalid();
            var generation = envelope.ReadUInt64();
            var expectation = new DragonTeamChatExpectation(team, generation);
            if (team == 0 || generation == 0 || envelope.ReadTag() != 0 || !payload.AsSpan().SequenceEqual(Payload(expectation))) throw Invalid();
            return expectation;
        }
        catch (InvalidProtocolBufferException error)
        {
            throw new CommandRejectedException(ResultCode.BadPayload, "Malformed dragon team chat context: " + error.Message);
        }
    }

    public static T Bind<T>(T message, DragonTeamChatExpectation expectation) where T : IMessage<T>, new()
    {
        if (expectation.TeamId == 0 || expectation.MembershipGeneration == 0) throw Invalid();
        using var stream = new MemoryStream();
        using (var output = new CodedOutputStream(stream, leaveOpen: true))
        {
            output.WriteRawMessage(message);
            output.WriteTag(Field, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(Payload(expectation)));
            output.Flush();
        }
        var result = new T();
        result.MergeFrom(stream.ToArray());
        return result;
    }

    private static byte[] Payload(DragonTeamChatExpectation expectation)
    {
        using var stream = new MemoryStream();
        using var output = new CodedOutputStream(stream, leaveOpen: true);
        output.WriteTag(1, WireFormat.WireType.LengthDelimited); output.WriteString(Schema);
        output.WriteTag(2, WireFormat.WireType.Varint); output.WriteUInt32(expectation.TeamId);
        output.WriteTag(3, WireFormat.WireType.Varint); output.WriteUInt64(expectation.MembershipGeneration);
        output.Flush();
        return stream.ToArray();
    }

    private static CommandRejectedException Invalid() => new(ResultCode.BadPayload,
        "Exactly one canonical dragon-team-chat-context-v1 envelope with positive team ID and membership generation is required.");
}
