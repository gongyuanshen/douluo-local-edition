using DLHH.Protocol.Community.V1;
using DLHH.Protocol.Voucher.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public static class VoucherClaimWire
{
    // Local extensions: minted vouchers never use the native diamond fields.
    public const int VoucherAmountField = 1001;
    public const int VoucherStateField = 1002;

    public static GetRedPacketsRequest Enable(GetRedPacketsRequest request) => WithAmount(request, 1);
    public static ExecuteRedPacketActionRequest Enable(ExecuteRedPacketActionRequest request) => WithAmount(request, 1);

    internal static T WithAmount<T>(T message, ulong amount) where T : IMessage<T> =>
        WithValue(message, VoucherAmountField, amount);

    internal static ExecuteRedPacketActionResponse WithState(ExecuteRedPacketActionResponse response, VoucherStateResponse state)
    {
        using var bytes = new MemoryStream();
        response.WriteTo(bytes);
        using (var output = new CodedOutputStream(bytes, leaveOpen: true))
        {
            output.WriteTag(VoucherStateField, WireFormat.WireType.LengthDelimited);
            output.WriteMessage(state);
        }
        return ExecuteRedPacketActionResponse.Parser.ParseFrom(bytes.ToArray());
    }

    private static T WithValue<T>(T message, int field, ulong value) where T : IMessage<T>
    {
        using var bytes = new MemoryStream();
        message.WriteTo(bytes);
        using (var output = new CodedOutputStream(bytes, leaveOpen: true))
        {
            output.WriteTag(field, WireFormat.WireType.Varint);
            output.WriteUInt64(value);
        }
        return (T)message.Descriptor.Parser.ParseFrom(bytes.ToArray());
    }

    public static ulong Amount(IMessage message)
    {
        using var input = new CodedInputStream(message.ToByteArray());
        ulong amount = 0;
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if (tag != VoucherAmountField << 3) { input.SkipLastField(); continue; }
            if (amount != 0 || (amount = input.ReadUInt64()) is 0 or > VoucherRedemptionService.BalanceLimit)
                throw new InvalidDataException("Voucher reward has an invalid or repeated amount.");
        }
        return amount;
    }
}
