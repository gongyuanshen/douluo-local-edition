using System.Globalization;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.GroupDup.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record GroupDupPurchaseQuote(string Day, uint Bought);

public static class GroupDupPurchaseProtocol
{
    internal static void ValidateWire(ExecuteGroupDupActionRequest request, ReadOnlySpan<byte> wire)
    {
        if (request.Action == "buy-times" && !wire.SequenceEqual(request.ToByteArray())) throw Invalid();
    }

    public static GroupDupPurchaseQuote Read(ExecuteGroupDupActionRequest request)
    {
        var fields = 0;
        var day = "";
        uint bought = 0;
        var raw = request.ToByteArray();
        using var input = new CodedInputStream(raw);
        while (input.ReadTag() is var tag && tag != 0)
        {
            if (WireFormat.GetTagFieldNumber(tag) <= 14) { input.SkipLastField(); continue; }
            switch (tag)
            {
                case 122 when (fields & 1) == 0: day = input.ReadString(); fields |= 1; break;
                case 128 when (fields & 2) == 0: bought = input.ReadUInt32(); fields |= 2; break;
                default: throw Invalid();
            }
        }
        if (fields != 3 || request.Action != "buy-times" || !IsDay(day)) throw Invalid();
        var quote = new GroupDupPurchaseQuote(day, bought);
        var standard = new ExecuteGroupDupActionRequest { Action = request.Action, OperationId = request.OperationId, Count = request.Count };
        if (!raw.AsSpan().SequenceEqual(Bind(standard, quote).ToByteArray())) throw Invalid();
        return quote;
    }

    public static ExecuteGroupDupActionRequest Bind(ExecuteGroupDupActionRequest request, GroupDupPurchaseQuote quote)
    {
        if (request.Action != "buy-times" || !IsDay(quote.Day)) throw Invalid();
        using var bytes = new MemoryStream();
        using (var output = new CodedOutputStream(bytes, leaveOpen: true))
        {
            output.WriteRawMessage(request);
            output.WriteTag(15, WireFormat.WireType.LengthDelimited); output.WriteString(quote.Day);
            output.WriteTag(16, WireFormat.WireType.Varint); output.WriteUInt32(quote.Bought);
        }
        return ExecuteGroupDupActionRequest.Parser.ParseFrom(bytes.ToArray());
    }

    internal static bool IsDay(string day) =>
        DateOnly.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) &&
        parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) == day;

    private static CommandRejectedException Invalid() =>
        new(ResultCode.BadPayload, "共战购次需要原参数和完整的业务日期、已购次数报价。");
}
