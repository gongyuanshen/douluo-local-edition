using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.ForbiddenLand.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

// Business quote/job identity only. This is not a second publication owner,
// transport generation, payment ledger or authority/signature mechanism.
public sealed record ForbiddenBusinessBinding(string SourceSha256, ulong AccountId, ulong RunId,
    ulong BundleId, ulong ShelfId, ulong JobId, ulong TreasureId, ulong TargetAccountId,
    uint LandId, ulong QuotedDiamondCost, uint Phase);

public static partial class ForbiddenProtocol
{
    public const int BusinessField = 19001;
    private const string BindingVersion = "forbidden-business-v1";
    static ForbiddenProtocol()
    {
        foreach (var descriptor in new[] { ForbiddenLandState.Descriptor, ForbiddenLandExtremeState.Descriptor, ForbiddenLandPatrolLandState.Descriptor, ForbiddenLandPatrolPlanEntry.Descriptor, ForbiddenLandPendingBox.Descriptor,
                     ExecuteForbiddenLandActionRequest.Descriptor, StartForbiddenLandBattleRequest.Descriptor })
            if (descriptor.FindFieldByNumber(BusinessField) is not null)
                throw new InvalidDataException("Forbidden business extension collides with an original descriptor: " + descriptor.FullName);
    }
    public static ForbiddenBusinessBinding StateBinding(ForbiddenLandState state) => Read(state, false);
    public static ForbiddenBusinessBinding BoxBinding(ForbiddenLandState state) => Read(state.PendingBox ?? throw new InvalidDataException("No actual pending forbidden box."), false);
    public static ForbiddenBusinessBinding ExpectedBinding(IMessage request) => Read(request, true);
    public static ForbiddenBusinessBinding PatrolBinding(ForbiddenLandPatrolLandState state) => Read(state, false);
    public static ForbiddenBusinessBinding ExtremeBinding(ForbiddenLandExtremeState state) => Read(state, false);
    public static ForbiddenLandExtremeState WithBinding(ForbiddenLandExtremeState state, ForbiddenBusinessBinding binding) => ForbiddenLandExtremeState.Parser.ParseFrom(Append(state, binding));
    public static ForbiddenLandPatrolLandState WithBinding(ForbiddenLandPatrolLandState state, ForbiddenBusinessBinding binding) => ForbiddenLandPatrolLandState.Parser.ParseFrom(Append(state, binding));
    public static ForbiddenLandPatrolPlanEntry WithBinding(ForbiddenLandPatrolPlanEntry entry, ForbiddenBusinessBinding binding) => ForbiddenLandPatrolPlanEntry.Parser.ParseFrom(Append(entry, binding));
    public static ForbiddenLandState WithBinding(ForbiddenLandState state, ForbiddenBusinessBinding binding) =>
        ForbiddenLandState.Parser.ParseFrom(Append(state, binding));
    public static ForbiddenLandPendingBox WithBinding(ForbiddenLandPendingBox state, ForbiddenBusinessBinding binding) =>
        ForbiddenLandPendingBox.Parser.ParseFrom(Append(state, binding));
    public static ExecuteForbiddenLandActionRequest WithBinding(ExecuteForbiddenLandActionRequest request, ForbiddenBusinessBinding binding) =>
        ExecuteForbiddenLandActionRequest.Parser.ParseFrom(Append(request, binding));
    public static StartForbiddenLandBattleRequest WithBinding(StartForbiddenLandBattleRequest request, ForbiddenBusinessBinding binding) =>
        StartForbiddenLandBattleRequest.Parser.ParseFrom(Append(request, binding));
    public static ForbiddenBusinessBinding BattleBinding(ForbiddenLandState state)
    {
        var actual = StateBinding(state);
        return new(actual.SourceSha256, actual.AccountId, actual.RunId, 0, 0, 0, 0, 0, 0, 0, 0);
    }

    private static byte[] Append(IMessage message, ForbiddenBusinessBinding binding)
    {
        if (binding.SourceSha256 != ForbiddenCatalog.ManifestSha256 || binding.AccountId == 0)
            throw new InvalidDataException("A server-issued forbidden business identity requires its exact account/source.");
        using var body = new MemoryStream();
        using (var output = new CodedOutputStream(body, true))
        {
            WriteString(output, 1, BindingVersion); WriteString(output, 2, binding.SourceSha256);
            WriteNumber(output, 3, binding.AccountId); WriteNumber(output, 4, binding.RunId); WriteNumber(output, 5, binding.BundleId);
            WriteNumber(output, 6, binding.ShelfId); WriteNumber(output, 7, binding.JobId); WriteNumber(output, 8, binding.TreasureId);
            WriteNumber(output, 9, binding.TargetAccountId); WriteNumber(output, 10, binding.LandId);
            WriteNumber(output, 11, binding.QuotedDiamondCost); WriteNumber(output, 12, binding.Phase); output.Flush();
        }
        var (plain, old, count) = Separate(message.ToByteArray(), false);
        if (count == 1) _ = Decode(old!, false); // Never clean malformed/duplicate old metadata into a valid message.
        using var stream = new MemoryStream(); stream.Write(plain);
        using (var output = new CodedOutputStream(stream, true))
        { output.WriteTag(BusinessField, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(body.ToArray())); output.Flush(); }
        return stream.ToArray();
    }
    private static ForbiddenBusinessBinding Read(IMessage message, bool request)
    {
        var (_, bytes, count) = Separate(message.ToByteArray(), request);
        if (count != 1) throw Error(request, "A forbidden request/state lost its actual business identity; reload with the current client.");
        return Decode(bytes!, request);
    }
    private static (byte[] Plain, byte[]? Binding, int Count) Separate(byte[] bytes, bool request, int extensionField = BusinessField)
    {
        using var input = new CodedInputStream(bytes); using var plain = new MemoryStream();
        byte[]? value = null; var count = 0;
        while (!input.IsAtEnd)
        {
            var start = checked((int)input.Position); var tag = input.ReadTag();
            if (tag == 0) throw Error(request, "Forbidden message contains a zero field tag.");
            if (WireFormat.GetTagFieldNumber(tag) == extensionField)
            {
                if (WireFormat.GetTagWireType(tag) != WireFormat.WireType.LengthDelimited || ++count != 1)
                    throw Error(request, "Forbidden business identity must be one length-delimited field.");
                value = input.ReadBytes().ToByteArray();
            }
            else { input.SkipLastField(); plain.Write(bytes, start, checked((int)input.Position) - start); }
        }
        return (plain.ToArray(), value, count);
    }
    private static ForbiddenBusinessBinding Decode(byte[] bytes, bool request)
    {
        using var input = new CodedInputStream(bytes);
        var fields = new ulong[13]; uint seen = 0; string? version = null, source = null;
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            var field = WireFormat.GetTagFieldNumber(tag);
            if (field is < 1 or > 12 || (seen & (1u << field)) != 0)
                throw Error(request, "Forbidden identity has an unknown or repeated field.");
            seen |= 1u << field;
            var expected = field <= 2 ? WireFormat.WireType.LengthDelimited : WireFormat.WireType.Varint;
            if (WireFormat.GetTagWireType(tag) != expected) throw Error(request, "Forbidden identity field has the wrong exact protobuf wire type.");
            if (field == 1) version = input.ReadString();
            else if (field == 2) source = input.ReadString();
            else fields[field] = input.ReadUInt64();
        }
        if (seen != 8190 || version != BindingVersion || source != ForbiddenCatalog.ManifestSha256 || fields[3] == 0 || fields[10] > uint.MaxValue || fields[12] > uint.MaxValue ||
            fields.Skip(3).Any(value => value > long.MaxValue))
            throw Error(request, "Forbidden identity is incomplete or has another source/account/version/range.");
        return new(source, fields[3], fields[4], fields[5], fields[6], fields[7], fields[8], fields[9], (uint)fields[10], fields[11], (uint)fields[12]);
    }
    private static Exception Error(bool request, string detail) => request
        ? new CommandRejectedException(ResultCode.BadPayload, detail) : new InvalidDataException(detail);
    private static void WriteString(CodedOutputStream output, int field, string value)
    { output.WriteTag(field, WireFormat.WireType.LengthDelimited); output.WriteString(value); }
    private static void WriteNumber(CodedOutputStream output, int field, ulong value)
    { if (value > long.MaxValue) throw new ArgumentOutOfRangeException(nameof(value)); output.WriteTag(field, WireFormat.WireType.Varint); output.WriteUInt64(value); }
}
