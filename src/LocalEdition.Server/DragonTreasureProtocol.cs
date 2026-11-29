using System.Text;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.DragonTreasure.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record ParsedDragonTreasureRequest(
    ByteString OpId,
    DragonTreasureAction Action,
    string WindowId,
    byte[] CanonicalWire);

public sealed record ParsedDragonTreasureRankListRequest(
    DragonTreasureRankScope Scope,
    byte[] CanonicalWire);

public sealed record ParsedDragonTreasureRankClaimRequest(
    ByteString OpId,
    string WindowId,
    byte[] CanonicalWire);

// Additive finite protobuf extension on ExecuteDragonTreasureRequest (195):
// #1 op_id (bytes, tag 0x0A), #2 action (enum varint, tag 0x10), #3 window_id (string, tag 0x1A).
// Preserves generated Douluo.Reborn.Protocol.dll unchanged.
public static class DragonTreasureProtocol
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static void ValidateStateRequest(ReadOnlySpan<byte> raw)
    {
        if (!raw.IsEmpty)
            throw new CommandRejectedException(ResultCode.BadPayload, "Dragon-treasure 194 state request accepts zero fields.");
    }

    public static byte[] EncodeRequest(ByteString opId, DragonTreasureAction action, string windowId)
    {
        var bytes = EncodeCore(opId, action, windowId);
        var parsed = ReadRequest(bytes);
        if (!parsed.OpId.Equals(opId) || parsed.Action != action || parsed.WindowId != windowId)
            throw new InvalidDataException("Dragon-treasure additive wire round-trip failed.");
        return bytes;
    }

    public static ParsedDragonTreasureRequest ReadRequest(byte[] raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        if (raw.Length == 0)
            throw RejectWire("Dragon-treasure 195 request cannot be empty.");

        ByteString? opId = null;
        uint? actionValue = null;
        string? windowId = null;
        var seen = new HashSet<int>();

        try
        {
            using var input = new CodedInputStream(raw);
            uint tag;
            while ((tag = input.ReadTag()) != 0)
            {
                var field = WireFormat.GetTagFieldNumber(tag);
                if (!seen.Add(field))
                    throw RejectWire($"Dragon-treasure 195 request contains duplicate field #{field}.");

                switch (tag)
                {
                    case DragonTreasureWireSchema.OpIdTag:
                        opId = input.ReadBytes();
                        break;
                    case DragonTreasureWireSchema.ActionTag:
                        actionValue = input.ReadUInt32();
                        break;
                    case DragonTreasureWireSchema.WindowIdTag:
                    {
                        var strBytes = input.ReadBytes();
                        windowId = StrictUtf8.GetString(strBytes.Span);
                        break;
                    }
                    default:
                        throw RejectWire($"Dragon-treasure 195 request contains unknown field or wrong wire type (tag 0x{tag:X2}).");
                }
            }
        }
        catch (CommandRejectedException)
        {
            throw;
        }
        catch (Exception error) when (error is InvalidProtocolBufferException or DecoderFallbackException or ArgumentException)
        {
            throw RejectWire("Dragon-treasure 195 request contains malformed protobuf or UTF-8: " + error.Message);
        }

        if (seen.Count != 3 || opId is not { Length: 16 } || actionValue is not (>= 1 and <= 4) ||
            string.IsNullOrWhiteSpace(windowId) || windowId.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw RejectWire("Dragon-treasure 195 request requires 16-byte op_id (#1), valid action 1..4 (#2), and non-empty window_id (#3).");

        var action = (DragonTreasureAction)actionValue.Value;
        var canonical = EncodeCore(opId, action, windowId);
        if (!raw.AsSpan().SequenceEqual(canonical))
            throw RejectWire("Dragon-treasure 195 request must use canonical protobuf field order and minimal varint encoding.");

        return new ParsedDragonTreasureRequest(opId, action, windowId, canonical);
    }

    private static byte[] EncodeCore(ByteString opId, DragonTreasureAction action, string windowId)
    {
        if (opId is not { Length: 16 })
            throw RejectWire("Dragon-treasure op_id must contain exactly 16 bytes.");
        if ((uint)action is < 1 or > 4)
            throw RejectWire("Dragon-treasure action must be View(1), DrawOne(2), DrawTen(3), or ClaimChest(4).");
        if (string.IsNullOrWhiteSpace(windowId) || windowId.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw RejectWire("Dragon-treasure window_id must be a non-empty token without whitespace or control characters.");

        var baseRequest = new ExecuteDragonTreasureRequest { OpId = opId, Action = action };
        using var stream = new MemoryStream();
        baseRequest.WriteTo(stream);
        using (var output = new CodedOutputStream(stream, leaveOpen: true))
        {
            output.WriteTag(DragonTreasureWireSchema.WindowIdField, WireFormat.WireType.LengthDelimited);
            output.WriteString(windowId);
            output.Flush();
        }
        return stream.ToArray();
    }

    public static ParsedDragonTreasureRankListRequest ReadListRankRequest(byte[] raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        if (raw.Length == 0)
            throw RejectWire("Dragon-treasure 196 rank request requires explicit scope (#1).");

        uint? scopeValue = null;
        var seen = new HashSet<int>();
        try
        {
            using var input = new CodedInputStream(raw);
            uint tag;
            while ((tag = input.ReadTag()) != 0)
            {
                var field = WireFormat.GetTagFieldNumber(tag);
                if (!seen.Add(field))
                    throw RejectWire($"Dragon-treasure 196 request contains duplicate field #{field}.");
                if (tag != DragonTreasureWireSchema.ScopeTag)
                    throw RejectWire($"Dragon-treasure 196 request contains unknown field or wrong wire type (tag 0x{tag:X2}).");
                scopeValue = input.ReadUInt32();
            }
        }
        catch (CommandRejectedException) { throw; }
        catch (Exception error) when (error is InvalidProtocolBufferException or ArgumentException)
        {
            throw RejectWire("Dragon-treasure 196 request contains malformed protobuf: " + error.Message);
        }

        if (seen.Count != 1 || scopeValue is not (1 or 2))
            throw RejectWire("Dragon-treasure 196 request requires scope Normal(1) or High(2).");

        var scope = (DragonTreasureRankScope)scopeValue.Value;
        var canonical = new ListDragonTreasureRankRequest { Scope = scope }.ToByteArray();
        if (!raw.AsSpan().SequenceEqual(canonical))
            throw RejectWire("Dragon-treasure 196 request must use canonical minimal varint encoding.");

        return new ParsedDragonTreasureRankListRequest(scope, canonical);
    }

    public static byte[] EncodeClaimRankRequest(ByteString opId, string windowId)
    {
        var bytes = EncodeClaimCore(opId, windowId);
        var parsed = ReadClaimRankRequest(bytes);
        if (!parsed.OpId.Equals(opId) || parsed.WindowId != windowId)
            throw new InvalidDataException("Dragon-treasure 197 additive wire round-trip failed.");
        return bytes;
    }

    public static ParsedDragonTreasureRankClaimRequest ReadClaimRankRequest(byte[] raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        if (raw.Length == 0)
            throw RejectWire("Dragon-treasure 197 rank claim request cannot be empty.");

        ByteString? opId = null;
        string? windowId = null;
        var seen = new HashSet<int>();
        try
        {
            using var input = new CodedInputStream(raw);
            uint tag;
            while ((tag = input.ReadTag()) != 0)
            {
                var field = WireFormat.GetTagFieldNumber(tag);
                if (!seen.Add(field))
                    throw RejectWire($"Dragon-treasure 197 request contains duplicate field #{field}.");
                switch (tag)
                {
                    case DragonTreasureWireSchema.OpIdTag:
                        opId = input.ReadBytes();
                        break;
                    case DragonTreasureWireSchema.ClaimWindowIdTag:
                    {
                        var strBytes = input.ReadBytes();
                        windowId = StrictUtf8.GetString(strBytes.Span);
                        break;
                    }
                    default:
                        throw RejectWire($"Dragon-treasure 197 request contains unknown field or wrong wire type (tag 0x{tag:X2}).");
                }
            }
        }
        catch (CommandRejectedException) { throw; }
        catch (Exception error) when (error is InvalidProtocolBufferException or DecoderFallbackException or ArgumentException)
        {
            throw RejectWire("Dragon-treasure 197 request contains malformed protobuf or UTF-8: " + error.Message);
        }

        if (seen.Count != 2 || opId is not { Length: 16 } ||
            string.IsNullOrWhiteSpace(windowId) || windowId.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw RejectWire("Dragon-treasure 197 request requires 16-byte op_id (#1) and non-empty window_id (#2).");

        var canonical = EncodeClaimCore(opId, windowId);
        if (!raw.AsSpan().SequenceEqual(canonical))
            throw RejectWire("Dragon-treasure 197 request must use canonical protobuf field order and minimal encoding.");

        return new ParsedDragonTreasureRankClaimRequest(opId, windowId, canonical);
    }

    private static byte[] EncodeClaimCore(ByteString opId, string windowId)
    {
        if (opId is not { Length: 16 })
            throw RejectWire("Dragon-treasure 197 op_id must contain exactly 16 bytes.");
        if (string.IsNullOrWhiteSpace(windowId) || windowId.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw RejectWire("Dragon-treasure 197 window_id must be a non-empty token without whitespace or control characters.");

        var baseRequest = new ClaimDragonTreasureRankRequest { OpId = opId };
        using var stream = new MemoryStream();
        baseRequest.WriteTo(stream);
        using (var output = new CodedOutputStream(stream, leaveOpen: true))
        {
            output.WriteTag(DragonTreasureWireSchema.ClaimWindowIdField, WireFormat.WireType.LengthDelimited);
            output.WriteString(windowId);
            output.Flush();
        }
        return stream.ToArray();
    }

    private static CommandRejectedException RejectWire(string message) =>
        new(ResultCode.BadPayload, message);
}
