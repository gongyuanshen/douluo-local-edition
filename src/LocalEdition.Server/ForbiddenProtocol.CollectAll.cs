using DLHH.Protocol.ForbiddenLand.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public static partial class ForbiddenProtocol
{
    public const int CollectAllField = 19007;
    public static ExecuteForbiddenLandActionRequest WithCollectAll(ExecuteForbiddenLandActionRequest request, IReadOnlyList<ForbiddenBusinessBinding> bindings)
    {
        if (ExecuteForbiddenLandActionRequest.Descriptor.FindFieldByNumber(CollectAllField) is not null)
            throw new InvalidDataException("CollectAll source identity collides with the original descriptor.");
        if (bindings.Count is < 1 or > 6 || bindings.Any(row => row.AccountId != bindings[0].AccountId) ||
            !bindings.Select(row => row.LandId).SequenceEqual(bindings.Select(row => row.LandId).Distinct().Order()))
            throw new InvalidDataException("CollectAll requires the actual complete ascending unique job identities.");
        var (plain, old, count) = Separate(request.ToByteArray(), false, CollectAllField);
        if (count != 0) _ = DecodeCollectAll(old!, false);
        using var body = new MemoryStream(); using (var output = new CodedOutputStream(body, true))
        {
            WriteString(output, 1, "forbidden-patrol-collect-all-v1"); WriteString(output, 2, ForbiddenCatalog.ManifestSha256);
            WriteNumber(output, 3, bindings[0].AccountId); WriteNumber(output, 4, 1); // Explicit ordinary-only, never an implicit6001 choice.
            foreach (var binding in bindings)
            {
                var (_, payload, _) = Separate(WithBinding(new ForbiddenLandPatrolPlanEntry(), binding).ToByteArray(), false);
                output.WriteTag(5, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(payload!));
            }
            output.Flush();
        }
        using var stream = new MemoryStream(); stream.Write(plain); using (var output = new CodedOutputStream(stream, true))
        { output.WriteTag(CollectAllField, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(body.ToArray())); output.Flush(); }
        var result = ExecuteForbiddenLandActionRequest.Parser.ParseFrom(stream.ToArray()); _ = CollectAllBindings(result); return result;
    }
    public static IReadOnlyList<ForbiddenBusinessBinding> CollectAllBindings(ExecuteForbiddenLandActionRequest request)
    {
        var (_, _, singles) = Separate(request.ToByteArray(), true, BusinessField);
        var (_, bytes, count) = Separate(request.ToByteArray(), true, CollectAllField);
        if (singles != 0 || count != 1) throw Error(true, "CollectAll requires its single explicit ordinary-only complete job-vector, without an unrelated single-job identity.");
        return DecodeCollectAll(bytes!, true);
    }
    internal static void RejectCollectAllCarrier(ExecuteForbiddenLandActionRequest request)
    {
        if (Separate(request.ToByteArray(), true, CollectAllField).Count != 0)
            throw Error(true, "A non-CollectAll action cannot carry a batch collection identity.");
    }
    private static IReadOnlyList<ForbiddenBusinessBinding> DecodeCollectAll(byte[] bytes, bool request)
    {
        using var input = new CodedInputStream(bytes); uint seen = 0, tag; ulong account = 0, normalOnly = 0;
        string? version = null, source = null; var bindings = new List<ForbiddenBusinessBinding>();
        while ((tag = input.ReadTag()) != 0)
        {
            var field = WireFormat.GetTagFieldNumber(tag); var wire = field is 3 or 4 ? WireFormat.WireType.Varint : WireFormat.WireType.LengthDelimited;
            if (field is < 1 or > 5 || field != 5 && (seen & (1u << field)) != 0 || WireFormat.GetTagWireType(tag) != wire)
                throw Error(request, "CollectAll vector contains an unknown, duplicate or wrong-wire-type source field.");
            seen |= 1u << field;
            switch (field)
            {
                case 1: version = input.ReadString(); break; case 2: source = input.ReadString(); break;
                case 3: account = input.ReadUInt64(); break; case 4: normalOnly = input.ReadUInt64(); break;
                case 5: bindings.Add(Decode(input.ReadBytes().ToByteArray(), request)); break;
            }
        }
        if (seen != 62 || version != "forbidden-patrol-collect-all-v1" || source != ForbiddenCatalog.ManifestSha256 || account is 0 or > long.MaxValue || normalOnly != 1 ||
            bindings.Count is < 1 or > 6 || bindings.Any(row => row.AccountId != account || row.LandId is < 1 or > 6 || row.JobId == 0 || row.Phase is not (2 or 3)) ||
            !bindings.Select(row => row.LandId).SequenceEqual(bindings.Select(row => row.LandId).Distinct().Order()))
            throw Error(request, "CollectAll must explicitly choose ordinary-only for every actual Ready/Cancelled quoted job in unique ascending source order.");
        return bindings;
    }
}
