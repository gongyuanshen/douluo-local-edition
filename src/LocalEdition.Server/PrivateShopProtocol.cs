using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.PrivateShop.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

// The original generated types retain unknown fields. These approved field numbers are
// real protobuf extensions of the original wire messages, not session-side guesses.
public static class PrivateShopProtocol
{
    public static ulong ShelfRevision(TianqiShopState state) => Revision(state, 24, false);
    public static ulong ExpectedRevision(PurchaseTianqiShopItemRequest request) => Revision(request, 5, true);
    public static TianqiShopState WithRevision(TianqiShopState state, ulong revision) =>
        TianqiShopState.Parser.ParseFrom(Append(state, 24, revision));
    public static PurchaseTianqiShopItemRequest WithExpectedRevision(PurchaseTianqiShopItemRequest request, ulong revision) =>
        PurchaseTianqiShopItemRequest.Parser.ParseFrom(Append(request, 5, revision));

    private static byte[] Append(IMessage message, int field, ulong value)
    {
        if (value is 0 or > long.MaxValue) throw new ArgumentOutOfRangeException(nameof(value), "Private shelf revision must fit the original native signed64 DTO without truncation.");
        using var stream = new MemoryStream();
        var bytes = message.ToByteArray(); stream.Write(bytes);
        using (var output = new CodedOutputStream(stream, true))
        { output.WriteTag(field, WireFormat.WireType.Varint); output.WriteUInt64(value); output.Flush(); }
        return stream.ToArray();
    }

    private static ulong Revision(IMessage message, int field, bool request)
    {
        using var input = new CodedInputStream(message.ToByteArray());
        ulong value = 0; var count = 0;
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if (WireFormat.GetTagFieldNumber(tag) != field) { input.SkipLastField(); continue; }
            if (WireFormat.GetTagWireType(tag) != WireFormat.WireType.Varint || ++count != 1)
                throw Error("Private shelf revision must be one uint64 varint field.");
            value = input.ReadUInt64();
        }
        if (count != 1 || value is 0 or > long.MaxValue) throw Error("Missing or out-of-range private shelf revision; reload the shop with the current client.");
        return value;
        Exception Error(string detail) => request ? new CommandRejectedException(ResultCode.BadPayload, detail) : new InvalidDataException(detail);
    }
}
