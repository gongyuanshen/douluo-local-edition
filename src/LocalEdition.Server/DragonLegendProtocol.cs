using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.DragonLegend.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record DragonLegendExpectation(uint TeamId, ulong MembershipGeneration, string QueueId = "");

public static class DragonLegendProtocol
{
    public static DragonLegendExpectation Read(ExecuteDragonLegendRequest message)
    {
        uint team = 0;
        ulong generation = 0;
        var queue = "";
        var fields = 0;
        try
        {
            using var input = new CodedInputStream(message.ToByteArray());
            while (input.ReadTag() is var tag && tag != 0)
            {
                var field = WireFormat.GetTagFieldNumber(tag);
                if (field <= 6) { input.SkipLastField(); continue; }
                var bit = tag switch { 56 => 1, 64 => 2, 74 => 4, _ => throw Invalid() };
                if ((fields & bit) != 0) throw Invalid();
                fields |= bit;
                switch (tag)
                {
                    case 56: team = input.ReadUInt32(); if (team == 0) throw Invalid(); break;
                    case 64: generation = input.ReadUInt64(); if (generation == 0) throw Invalid(); break;
                    case 74: queue = input.ReadString(); if (queue.Length is 0 or > 64) throw Invalid(); break;
                }
            }
            if (fields is not (0 or 3 or 7)) throw Invalid();
            var expectation = new DragonLegendExpectation(team, generation, queue);
            var standard = new ExecuteDragonLegendRequest
            {
                OperationId = message.OperationId, Action = message.Action, TargetId = message.TargetId,
                TargetUuid = message.TargetUuid, Count = message.Count, Selection = message.Selection
            };
            if (!message.ToByteArray().AsSpan().SequenceEqual(Bind(standard, expectation).ToByteArray())) throw Invalid();
            return expectation;
        }
        catch (InvalidProtocolBufferException error)
        {
            throw new CommandRejectedException(ResultCode.BadPayload, "Malformed Dragon Legend scope: " + error.Message);
        }
    }

    public static ExecuteDragonLegendRequest Bind(ExecuteDragonLegendRequest message, DragonLegendExpectation expectation)
    {
        if (expectation == new DragonLegendExpectation(0, 0)) return message;
        if (expectation.TeamId == 0 || expectation.MembershipGeneration == 0 || expectation.QueueId.Length > 64)
            throw Invalid();
        using var stream = new MemoryStream();
        using (var output = new CodedOutputStream(stream, leaveOpen: true))
        {
            output.WriteRawMessage(message);
            output.WriteTag(7, WireFormat.WireType.Varint); output.WriteUInt32(expectation.TeamId);
            output.WriteTag(8, WireFormat.WireType.Varint); output.WriteUInt64(expectation.MembershipGeneration);
            if (expectation.QueueId.Length != 0)
            {
                output.WriteTag(9, WireFormat.WireType.LengthDelimited); output.WriteString(expectation.QueueId);
            }
            output.Flush();
        }
        return ExecuteDragonLegendRequest.Parser.ParseFrom(stream.ToArray());
    }

    private static CommandRejectedException Invalid() =>
        new(ResultCode.BadPayload, "Dragon Legend request requires a canonical team, membership generation and optional queue ID.");
}
