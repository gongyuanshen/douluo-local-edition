using DLHH.Protocol.Dress.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record TimedDressSync(ulong AccountId, ulong CaptureAtMs, string ActivationId, ulong PublicationSequence, DressDomainBlock Dress, ulong TimedSequence);

public static class TimedDressSyncProtocol
{
    public static bool HasSync(OperateDressResponse response) { _ = Without(response, out var payload); return payload is not null; }

    public static OperateDressResponse Stamp(OperateDressResponse response, TimedDressSync sync)
    {
        Validate(sync, sync.AccountId);
        var clean = Without(response, out var old);
        if (old is not null) throw new InvalidDataException("Dress response already has state sync.");
        using var payload = new MemoryStream();
        using (var output = new CodedOutputStream(payload, true))
        {
            void Text(int field, string value) { output.WriteTag(field, WireFormat.WireType.LengthDelimited); output.WriteString(value); }
            void Number(int field, ulong value) { output.WriteTag(field, WireFormat.WireType.Varint); output.WriteUInt64(value); }
            Text(1, DressTimedWireSchema.Version); Text(2, DressTimedWireSchema.SourceSha256); Number(3, sync.AccountId); Number(4, sync.CaptureAtMs);
            Text(5, sync.ActivationId); Number(6, sync.PublicationSequence);
            output.WriteTag(7, WireFormat.WireType.LengthDelimited); output.WriteBytes(sync.Dress.ToByteString());
            Number(8, sync.TimedSequence); output.Flush();
        }
        using var stream = new MemoryStream(); stream.Write(clean);
        using (var output = new CodedOutputStream(stream, true))
        { output.WriteTag(DressTimedWireSchema.StateSyncField, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(payload.ToArray())); output.Flush(); }
        HeartMethodProtocol.RequireFrameSize(stream.Length);
        return OperateDressResponse.Parser.ParseFrom(stream.ToArray());
    }

    public static TimedDressSync Read(OperateDressResponse response, ulong owner)
    {
        _ = Without(response, out var payload);
        if (payload is null) throw new InvalidDataException("Dress authoritative state sync missing.");
        using var input = new CodedInputStream(payload); var seen = new HashSet<int>();
        string? version = null, source = null, activation = null; ulong account = 0, at = 0, publication = 0, sequence = 0; DressDomainBlock? dress = null; uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if (!seen.Add(WireFormat.GetTagFieldNumber(tag))) throw new InvalidDataException("Dress state sync contains a duplicate field.");
            switch (tag)
            {
                case 10: version = input.ReadString(); break;
                case 18: source = input.ReadString(); break;
                case 24: account = input.ReadUInt64(); break;
                case 32: at = input.ReadUInt64(); break;
                case 42: activation = input.ReadString(); break;
                case 48: publication = input.ReadUInt64(); break;
                case 58: dress = DressDomainBlock.Parser.ParseFrom(input.ReadBytes()); break;
                case 64: sequence = input.ReadUInt64(); break;
                default: throw new InvalidDataException("Dress state sync unknown field or wire type.");
            }
        }
        if (seen.Count != 8 || version != DressTimedWireSchema.Version || source != DressTimedWireSchema.SourceSha256 || dress is null || activation is null)
            throw new InvalidDataException("Dress state sync incomplete version, source or domain.");
        var sync = new TimedDressSync(account, at, activation, publication, dress, sequence); Validate(sync, owner); return sync;
    }

    private static void Validate(TimedDressSync sync, ulong owner)
    {
        if (owner == 0 || sync.AccountId != owner || sync.CaptureAtMs == 0 || sync.CaptureAtMs > long.MaxValue ||
            sync.ActivationId.Length != 32 || !sync.ActivationId.All(char.IsAsciiHexDigit) || sync.Dress.Baseline is null)
            throw new InvalidDataException("Dress state sync owner, time, publication or baseline differs.");
        var baseline = sync.Dress.Baseline;
        if (baseline.Dresses.Select(x => x.DressId).Distinct().Count() != baseline.Dresses.Count ||
            baseline.ActiveDressId != 0 && !baseline.Dresses.Any(x => x.DressId == baseline.ActiveDressId))
            throw new InvalidDataException("Dress state sync has duplicate identities or absent active dress.");
    }

    private static byte[] Without(OperateDressResponse response, out byte[]? payload)
    {
        var raw = response.ToByteArray(); payload = null; using var input = new CodedInputStream(raw); using var clean = new MemoryStream();
        while (!input.IsAtEnd)
        {
            var start = input.Position; var tag = input.ReadTag(); var field = WireFormat.GetTagFieldNumber(tag);
            if (field == DressTimedWireSchema.StateSyncField)
            {
                if (payload is not null || WireFormat.GetTagWireType(tag) != WireFormat.WireType.LengthDelimited) throw new InvalidDataException("Dress state sync duplicate or wrong wire type.");
                payload = input.ReadBytes().ToByteArray();
            }
            else
            {
                if (OperateDressResponse.Descriptor.FindFieldByNumber(field) is null) throw new InvalidDataException("Dress response has unknown field.");
                input.SkipLastField(); clean.Write(raw, checked((int)start), checked((int)(input.Position - start)));
            }
        }
        return clean.ToArray();
    }
}
