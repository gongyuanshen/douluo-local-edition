using DLHH.Protocol.DivineWing.V1;
using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace LocalEdition.Server;

// Wire-compatible protobuf framing for Huanghun 6.0 CMD 288 ConvertDivineWingGemRequest/Response
// without modifying the pinned 4.2 Douluo.Reborn.Protocol.dll assembly.
public sealed class ConvertDivineWingGemWireRequest : IEquatable<ConvertDivineWingGemWireRequest>
{
    public ByteString OperationId { get; set; } = ByteString.Empty;
    public uint SourceGemDefinitionId { get; set; }
    public uint TargetGemDefinitionId { get; set; }

    public byte[] ToByteArray()
    {
        var size = CalculateSize();
        var bytes = new byte[size];
        using var output = new CodedOutputStream(bytes);
        if (OperationId.Length != 0)
        {
            output.WriteRawTag(10); // field 1, length-delimited
            output.WriteBytes(OperationId);
        }
        if (SourceGemDefinitionId != 0)
        {
            output.WriteRawTag(16); // field 2, varint
            output.WriteUInt32(SourceGemDefinitionId);
        }
        if (TargetGemDefinitionId != 0)
        {
            output.WriteRawTag(24); // field 3, varint
            output.WriteUInt32(TargetGemDefinitionId);
        }
        output.CheckNoSpaceLeft();
        return bytes;
    }

    public int CalculateSize()
    {
        var size = 0;
        if (OperationId.Length != 0) size += 1 + CodedOutputStream.ComputeBytesSize(OperationId);
        if (SourceGemDefinitionId != 0) size += 1 + CodedOutputStream.ComputeUInt32Size(SourceGemDefinitionId);
        if (TargetGemDefinitionId != 0) size += 1 + CodedOutputStream.ComputeUInt32Size(TargetGemDefinitionId);
        return size;
    }

    public static ConvertDivineWingGemWireRequest ParseFrom(ReadOnlySpan<byte> data)
    {
        var request = new ConvertDivineWingGemWireRequest();
        using var input = new CodedInputStream(data.ToArray());
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            switch (tag)
            {
                case 10:
                    request.OperationId = input.ReadBytes();
                    break;
                case 16:
                    request.SourceGemDefinitionId = input.ReadUInt32();
                    break;
                case 24:
                    request.TargetGemDefinitionId = input.ReadUInt32();
                    break;
                default:
                    throw new InvalidDataException($"Unexpected field tag {tag} in ConvertDivineWingGemRequest.");
            }
        }
        return request;
    }

    public bool Equals(ConvertDivineWingGemWireRequest? other) =>
        other is not null && OperationId == other.OperationId &&
        SourceGemDefinitionId == other.SourceGemDefinitionId &&
        TargetGemDefinitionId == other.TargetGemDefinitionId;

    public override bool Equals(object? obj) => Equals(obj as ConvertDivineWingGemWireRequest);
    public override int GetHashCode() => HashCode.Combine(OperationId, SourceGemDefinitionId, TargetGemDefinitionId);
}

public sealed class ConvertDivineWingGemWireResponse : IMessage<ConvertDivineWingGemWireResponse>
{
    public DivineWingMutation? Mutation { get; set; }

    public MessageDescriptor Descriptor => throw new NotSupportedException("ConvertDivineWingGemWireResponse uses direct wire serialization.");

    public int CalculateSize() =>
        Mutation is null ? 0 : 1 + CodedOutputStream.ComputeMessageSize(Mutation);

    public void WriteTo(CodedOutputStream output)
    {
        if (Mutation is not null)
        {
            output.WriteRawTag(10); // field 1, length-delimited
            output.WriteMessage(Mutation);
        }
    }

    public void MergeFrom(CodedInputStream input)
    {
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if (tag == 10)
            {
                Mutation ??= new DivineWingMutation();
                input.ReadMessage(Mutation);
            }
            else
            {
                input.SkipLastField();
            }
        }
    }

    public void MergeFrom(ConvertDivineWingGemWireResponse message)
    {
        if (message.Mutation is not null)
        {
            Mutation ??= new DivineWingMutation();
            Mutation.MergeFrom(message.Mutation);
        }
    }

    public ConvertDivineWingGemWireResponse Clone() => new() { Mutation = Mutation?.Clone() };

    public bool Equals(ConvertDivineWingGemWireResponse? other) =>
        other is not null && Equals(Mutation, other.Mutation);

    public override bool Equals(object? obj) => Equals(obj as ConvertDivineWingGemWireResponse);
    public override int GetHashCode() => Mutation?.GetHashCode() ?? 0;

    public static ConvertDivineWingGemWireResponse ParseFrom(ReadOnlySpan<byte> data)
    {
        var response = new ConvertDivineWingGemWireResponse();
        using var input = new CodedInputStream(data.ToArray());
        response.MergeFrom(input);
        return response;
    }
}
