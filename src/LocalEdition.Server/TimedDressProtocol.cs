using DLHH.Protocol.Dress.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record TimedDressRequest(OperateDressRequest Request, uint? SourceCommodityId, byte[] CanonicalWire);

// Exact finite protobuf extension; generated Protocol DLL and original fields remain unchanged.
public static class TimedDressProtocol
{
    public static byte[] Select(OperateDressRequest request, uint commodity)
    {
        if (commodity == 0) throw new InvalidDataException("Selected dress commodity cannot be zero.");
        var original = ReadRequest(request.ToByteArray());
        if (original.SourceCommodityId is not null) throw new InvalidDataException("Dress commodity already selected.");
        using var stream = new MemoryStream(); stream.Write(original.CanonicalWire);
        using (var output = new CodedOutputStream(stream, true))
        {
            output.WriteTag(DressTimedWireSchema.SelectedCommodityField, WireFormat.WireType.Varint);
            output.WriteUInt32(commodity); output.Flush();
        }
        var bytes = stream.ToArray(); _ = ReadRequest(bytes); return bytes;
    }

    public static TimedDressRequest ReadRequest(byte[] raw)
    {
        using var input = new CodedInputStream(raw);
        var seen = new HashSet<int>(); uint? selected = null; uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            var field = WireFormat.GetTagFieldNumber(tag);
            if (!seen.Add(field)) throw new InvalidDataException("Dress request contains a duplicate field.");
            switch (tag)
            {
                case 10: _ = input.ReadBytes(); break;
                case 16: _ = input.ReadUInt32(); break;
                case 24: _ = input.ReadUInt32(); break;
                case 34: _ = input.ReadBytes(); break;
                case 40: selected = input.ReadUInt32(); break;
                default: throw new InvalidDataException("Dress request contains an unknown field or wrong wire type.");
            }
        }
        var request = OperateDressRequest.Parser.ParseFrom(raw);
        if (request.OperationId.Length != 16 || (uint)request.Operation is < 1 or > DressTimedWireSchema.ReadStateOperation)
            throw new InvalidDataException("Dress request requires its exact operation and sixteen-byte operation ID.");
        if (selected is not null && (selected == 0 || request.Operation != DressOperation.Activate || !request.PreviewToken.IsEmpty))
            throw new InvalidDataException("Selected commodity is valid only on an explicit activation without a preview token.");
        if ((uint)request.Operation == DressTimedWireSchema.ReadStateOperation && (request.DressId != 0 || !request.PreviewToken.IsEmpty || selected is not null))
            throw new InvalidDataException("Dress state read cannot carry a target, token or commodity.");
        return new(request, selected, request.ToByteArray());
    }
}
