using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.Resource.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record ForbiddenSecretProjection(ulong AccountId, ForbiddenSecretShelf Shelf, ulong QuotedDiamondPrice);

public static partial class ForbiddenProtocol
{
    public const int SecretField = 19002; // ForbiddenLandState only; wallet19002 belongs to three different outer response types.
    private const string SecretVersion = "forbidden-secret-shelf-v1";
    private static readonly bool SecretDescriptorChecked = CheckSecretDescriptor();
    private static bool CheckSecretDescriptor()
    {
        if (ForbiddenLandState.Descriptor.FindFieldByNumber(SecretField) is not null)
            throw new InvalidDataException("Forbidden resolved-secret projection collides with an original state field.");
        return true;
    }
    public static ForbiddenSecretProjection? SecretProjection(ForbiddenLandState state)
    {
        _ = SecretDescriptorChecked;
        var (_, payload, count) = Separate(state.ToByteArray(), false, SecretField);
        var binding = StateBinding(state);
        if (count == 0)
        {
            if (binding.ShelfId != 0 || state.ActiveSecretId != 0)
                throw new InvalidDataException("An actual source secret shelf lacks its frozen real-reward projection.");
            return null;
        }
        var result = DecodeSecret(payload!);
        if (result.AccountId != binding.AccountId || result.Shelf.ShelfId != binding.ShelfId || result.Shelf.RunId != binding.RunId ||
            state.ActiveSecretId != (result.Shelf.Purchased ? 0 : result.Shelf.DefinitionId))
            throw new InvalidDataException("Resolved secret projection differs from the actual account/run/shelf or active/purchased state.");
        return result;
    }
    public static ForbiddenLandState WithSecret(ForbiddenLandState state, ulong accountId, ForbiddenSecretShelf? shelf, ulong price)
    {
        _ = SecretDescriptorChecked;
        var (plain, previous, count) = Separate(state.ToByteArray(), false, SecretField);
        if (count == 1) _ = DecodeSecret(previous!);
        if (shelf is null)
        {
            if (price != 0) throw new InvalidDataException("An absent secret shelf cannot quote a price.");
            return ForbiddenLandState.Parser.ParseFrom(plain);
        }
        using var body = new MemoryStream();
        using (var output = new CodedOutputStream(body, true))
        {
            WriteString(output, 1, SecretVersion); WriteString(output, 2, ForbiddenCatalog.ManifestSha256); WriteNumber(output, 3, accountId);
            WriteNumber(output, 4, shelf.ShelfId); WriteNumber(output, 5, shelf.RunId); WriteNumber(output, 6, shelf.FloorId);
            WriteNumber(output, 7, shelf.DefinitionId); WriteNumber(output, 8, shelf.SourceLuaKey);
            output.WriteTag(9, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(shelf.Reward.ToByteArray()));
            WriteString(output, 10, shelf.PoolKey); WriteString(output, 11, shelf.PoolSha256);
            WriteNumber(output, 12, checked((ulong)shelf.RowDraw.UpperBound)); WriteNumber(output, 13, checked((ulong)shelf.RowDraw.Value));
            WriteNumber(output, 14, shelf.GroupDraw is null ? 0 : checked((ulong)shelf.GroupDraw.UpperBound));
            WriteNumber(output, 15, shelf.GroupDraw is null ? 0 : checked((ulong)shelf.GroupDraw.Value));
            WriteNumber(output, 16, price); WriteNumber(output, 17, shelf.Purchased ? 1u : 0u);
            WriteNumber(output, 18, shelf.SourceRewardType); WriteNumber(output, 19, shelf.SourceRewardId); WriteNumber(output, 20, shelf.SourceParameter);
            WriteNumber(output, 21, shelf.FrozenPlayerLevel); output.Flush();
        }
        _ = DecodeSecret(body.ToArray());
        using var stream = new MemoryStream(); stream.Write(plain);
        using (var output = new CodedOutputStream(stream, true))
        { output.WriteTag(SecretField, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(body.ToArray())); output.Flush(); }
        return ForbiddenLandState.Parser.ParseFrom(stream.ToArray());
    }
    private static ForbiddenSecretProjection DecodeSecret(byte[] bytes)
    {
        using var input = new CodedInputStream(bytes); ulong seen = 0; var values = new ulong[22];
        string? version = null, source = null, key = null, sha = null; ResourceRewardSummary? reward = null; uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            var field = WireFormat.GetTagFieldNumber(tag);
            var type = field is 1 or 2 or 9 or 10 or 11 ? WireFormat.WireType.LengthDelimited : WireFormat.WireType.Varint;
            if (field is < 1 or > 21 || (seen & (1UL << field)) != 0 || WireFormat.GetTagWireType(tag) != type)
                throw new InvalidDataException("Resolved secret projection has an unknown, repeated or wrong-wire-type field.");
            seen |= 1UL << field;
            switch (field)
            {
                case 1: version = input.ReadString(); break; case 2: source = input.ReadString(); break;
                case 9: reward = ResourceRewardSummary.Parser.ParseFrom(input.ReadBytes()); break;
                case 10: key = input.ReadString(); break; case 11: sha = input.ReadString(); break;
                default: values[field] = input.ReadUInt64(); break;
            }
        }
        if (seen != (1UL << 22) - 2 || version != SecretVersion || source != ForbiddenCatalog.ManifestSha256 ||
            values[3] is 0 or > long.MaxValue || values[4] is 0 or > long.MaxValue || values[5] is 0 or > long.MaxValue ||
            values[6] is 0 or > uint.MaxValue || values[7] is 0 or > uint.MaxValue || values[8] is 0 or > uint.MaxValue || values[16] is 0 or > long.MaxValue ||
            values[12] is 0 or > int.MaxValue || values[13] >= values[12] || values[14] > int.MaxValue || values[15] > int.MaxValue || values[17] > 1 ||
            values[18] > uint.MaxValue || values[19] > uint.MaxValue || values[20] > uint.MaxValue || values[21] is 0 or > uint.MaxValue ||
            string.IsNullOrEmpty(key) || sha is null || sha.Length != 64 || sha.Any(ch => !char.IsAsciiHexDigitUpper(ch)) || reward is null || reward.Quantity == 0)
            throw new InvalidDataException("Resolved secret projection is incomplete or lost exact source/account/shelf/reward/range identity.");
        var selector = ForbiddenCatalog.SecretSelectorDefinitionIds.Contains((uint)values[7]);
        if (selector ? values[14] == 0 || values[15] >= values[14] : values[14] != 0 || values[15] != 0)
            throw new InvalidDataException("Resolved secret projection omitted the actual second group draw or invented one for a literal source row.");
        var shelf = new ForbiddenSecretShelf(values[4], values[5], (uint)values[6], (uint)values[7], (uint)values[21], (uint)values[8],
            (uint)values[18], (uint)values[19], (uint)values[20], reward, key, sha,
            new("secret-row", (uint)values[6], (int)values[12], (int)values[13]),
            selector ? new("secret-group:" + key, (uint)values[7], (int)values[14], (int)values[15]) : null, values[17] == 1);
        return new(values[3], shelf, values[16]);
    }
}
