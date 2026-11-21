using DLHH.Protocol.GroupDup.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record GroupDupMatchTicket(string Id, uint StageId, long QueuedAtMs, long ExpiresAtMs);

public static class GroupDupMatchProtocol
{
    private const uint TicketTag = 194;

    public static GroupDupMatchTicket? Read(GroupDupState state)
    {
        GroupDupMatchTicket? ticket = null;
        using var input = new CodedInputStream(state.ToByteArray());
        while (input.ReadTag() is var tag && tag != 0)
        {
            if (WireFormat.GetTagFieldNumber(tag) != 24) { input.SkipLastField(); continue; }
            if (tag != TicketTag || ticket is not null)
                throw new InvalidDataException("GroupDup state requires a single length-delimited match ticket.");
            using var nested = new CodedInputStream(input.ReadBytes().ToByteArray());
            if (nested.ReadTag() != 10) throw Invalid();
            var id = nested.ReadString();
            if (nested.ReadTag() != 16) throw Invalid();
            var stage = nested.ReadUInt32();
            if (nested.ReadTag() != 24) throw Invalid();
            var queued = nested.ReadInt64();
            if (nested.ReadTag() != 32) throw Invalid();
            var expires = nested.ReadInt64();
            if (nested.ReadTag() != 0 || !GroupDupService.IsMatchTicketId(id) || stage == 0 || queued <= 0 || expires <= queued)
                throw Invalid();
            ticket = new(id, stage, queued, expires);
        }
        if (ticket is not null && state.Room is not null)
            throw new InvalidDataException("GroupDup state cannot contain both a match ticket and a room.");
        return ticket;
    }

    internal static GroupDupState Bind(GroupDupState state, GroupDupMatchTicket ticket)
    {
        using var body = new MemoryStream();
        using (var output = new CodedOutputStream(body, leaveOpen: true))
        {
            output.WriteTag(1, WireFormat.WireType.LengthDelimited); output.WriteString(ticket.Id);
            output.WriteTag(2, WireFormat.WireType.Varint); output.WriteUInt32(ticket.StageId);
            output.WriteTag(3, WireFormat.WireType.Varint); output.WriteInt64(ticket.QueuedAtMs);
            output.WriteTag(4, WireFormat.WireType.Varint); output.WriteInt64(ticket.ExpiresAtMs);
        }
        using var stream = new MemoryStream();
        using (var output = new CodedOutputStream(stream, leaveOpen: true))
        {
            output.WriteRawMessage(state);
            output.WriteTag(24, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(body.ToArray()));
        }
        return GroupDupState.Parser.ParseFrom(stream.ToArray());
    }

    private static InvalidDataException Invalid() => new("GroupDup match ticket wire fields are invalid.");
}
