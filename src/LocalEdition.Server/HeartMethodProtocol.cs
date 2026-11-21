using DLHH.Protocol.Growth.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

// Explicit technical contract: a marked223/224 response carries the current complete
// profile/inventory/wallet/owned-hero/formation snapshot. It changes no economic rule.
public static class HeartMethodProtocol
{
    public const string Version = "heart-method-full-roster-v1";
    public const int Field = 19001;
    public const long MaximumResponseMessageBytes = int.MaxValue - 13L; // Original one-array frame:12-byte header plus one result byte.
    public static GetGrowthStateResponse Stamp(GetGrowthStateResponse response, EnterWorldResponse world) =>
        GetGrowthStateResponse.Parser.ParseFrom(StampBytes(response, world, 223));
    public static void Stamp(ExecuteGrowthActionResponse response, EnterWorldResponse world)
    {
        var extension = Extension(world, 224); RequireFrameSize((long)response.CalculateSize() + extension.Length); response.MergeFrom(extension);
    }
    public static ExecuteGrowthActionResponse Replace(ExecuteGrowthActionResponse response, EnterWorldResponse world) =>
        ExecuteGrowthActionResponse.Parser.ParseFrom(StampBytes(response, world, 224));
    private static byte[] Extension(EnterWorldResponse world, uint command)
    {
        using var payload = new MemoryStream();
        using (var output = new CodedOutputStream(payload, true))
        {
            output.WriteTag(1, WireFormat.WireType.LengthDelimited); output.WriteString(Version);
            output.WriteTag(2, WireFormat.WireType.Varint); output.WriteUInt32(command);
            output.WriteTag(3, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(SnapshotOnly(world).ToByteArray())); output.Flush();
        }
        using var stream = new MemoryStream();
        using (var output = new CodedOutputStream(stream, true))
        { output.WriteTag(Field, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(payload.ToArray())); output.Flush(); }
        return stream.ToArray();
    }
    private static byte[] StampBytes(IMessage response, EnterWorldResponse world, uint command)
    {
        var raw = response.ToByteArray(); using var stream = new MemoryStream(); using var input = new CodedInputStream(raw); var count = 0;
        while (!input.IsAtEnd)
        {
            var start = input.Position; var tag = input.ReadTag(); input.SkipLastField();
            if (WireFormat.GetTagFieldNumber(tag) == Field) { if (++count > 1) throw new InvalidDataException("Duplicate heart-method full-roster marker."); continue; }
            stream.Write(raw, checked((int)start), checked((int)(input.Position - start)));
        }
        stream.Write(Extension(world, command)); RequireFrameSize(stream.Length); return stream.ToArray();
    }
    public static EnterWorldResponse Read(IMessage response, uint command)
    {
        using var input = new CodedInputStream(response.ToByteArray()); byte[]? payload = null; uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if (WireFormat.GetTagFieldNumber(tag) != Field) { input.SkipLastField(); continue; }
            if (payload is not null || WireFormat.GetTagWireType(tag) != WireFormat.WireType.LengthDelimited)
                throw new InvalidDataException("Heart-method full-roster marker is duplicate or has the wrong wire type.");
            payload = input.ReadBytes().ToByteArray();
        }
        if (payload is null) throw new InvalidDataException("Heart-method response lacks its explicit authoritative complete-roster marker.");
        using var reader = new CodedInputStream(payload); string? version = null; uint? actualCommand = null; byte[]? world = null;
        while ((tag = reader.ReadTag()) != 0)
        {
            if (tag == 10 && version is null) version = reader.ReadString();
            else if (tag == 16 && actualCommand is null) actualCommand = reader.ReadUInt32();
            else if (tag == 26 && world is null) world = reader.ReadBytes().ToByteArray();
            else throw new InvalidDataException("Heart-method full-roster marker has an unknown, duplicate or invalid field.");
        }
        if (version != Version || actualCommand != command || world is null || command is not (223 or 224))
            throw new InvalidDataException("Heart-method full-roster version or command authority is invalid.");
        var parsed = EnterWorldResponse.Parser.ParseFrom(world);
        if (!parsed.Equals(SnapshotOnly(parsed))) throw new InvalidDataException("Heart-method full-roster marker includes an unauthorized world domain.");
        return parsed;
    }
    public static void RequireFrameSize(long bytes)
    { if (bytes < 0 || bytes > MaximumResponseMessageBytes) throw new InvalidDataException("Heart-method response exceeds the original signed32 frame allocation including12-byte header and result byte."); }
    internal static EnterWorldResponse SnapshotOnly(EnterWorldResponse world)
    {
        var snapshot = new EnterWorldResponse { Profile = world.Profile.Clone(), Inventory = world.Inventory.Clone(), Wallet = world.Wallet.Clone(), Formation = world.Formation.Clone() };
        snapshot.Heroes.Add(world.Heroes.Select(block => block.Clone())); return snapshot;
    }
}
