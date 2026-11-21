using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record LevelGiftExchangeProjection(ulong OpenedAtMs, ulong EndsAtMs, ValueSaleOffer[] Offers);

public static class LevelGiftExchangeProtocol
{
    private const int ExchangeField = 19028;
    internal const string RuleId = "level-gift-exchange-v1";

    internal static ExecuteActivityActionRequest Request(ByteString id, uint tier, uint choice) => new()
    {
        OpId = id, ActivityId = LevelGiftService.ActivityId, WindowId = LevelGiftService.WindowId, ActionKind = ActivityActionKind.PurchaseOffer,
        ActionId = tier, Choice = choice, Quantity = 1, RuleId = RuleId
    };

    internal static void ValidateWire(ExecuteActivityActionRequest request, ReadOnlySpan<byte> wire)
    {
        if (request.ActivityId == LevelGiftService.ActivityId && request.ActionKind == ActivityActionKind.PurchaseOffer && request.RuleId != LevelGiftDiamondProtocol.RuleId &&
            !wire.SequenceEqual(Request(request.OpId, request.ActionId, request.Choice).ToByteArray()))
            throw new CommandRejectedException(ResultCode.BadPayload, "等级礼包兑换需要原始档位、兑换行与规范请求。");
    }

    internal static LevelGiftTier Bind(LevelGiftTier tier, LevelGiftExchangeProjection projection)
    {
        using var field = new MemoryStream();
        using (var output = new CodedOutputStream(field, leaveOpen: true))
        {
            output.WriteTag(1, WireFormat.WireType.LengthDelimited);
            output.WriteString(LevelGiftExchangeMigration.Version);
            if (projection.OpenedAtMs != 0)
            {
                output.WriteTag(2, WireFormat.WireType.Varint); output.WriteUInt64(projection.OpenedAtMs);
                output.WriteTag(3, WireFormat.WireType.Varint); output.WriteUInt64(projection.EndsAtMs);
            }
            foreach (var offer in projection.Offers)
            {
                output.WriteTag(4, WireFormat.WireType.LengthDelimited);
                output.WriteMessage(offer);
            }
        }
        using var raw = new MemoryStream();
        using (var output = new CodedOutputStream(raw, leaveOpen: true))
        {
            output.WriteRawMessage(tier);
            output.WriteTag(ExchangeField, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(field.ToArray()));
        }
        return LevelGiftTier.Parser.ParseFrom(raw.ToArray());
    }

    public static LevelGiftExchangeProjection? Read(LevelGiftTier tier)
    {
        using var outer = new CodedInputStream(tier.ToByteArray());
        LevelGiftExchangeProjection? result = null;
        while (outer.ReadTag() is var tag && tag != 0)
        {
            if (WireFormat.GetTagFieldNumber(tag) != ExchangeField) { outer.SkipLastField(); continue; }
            if (result is not null || WireFormat.GetTagWireType(tag) != WireFormat.WireType.LengthDelimited)
                throw new InvalidDataException("Repeated or malformed level-gift exchange extension.");
            result = ReadDetail(outer.ReadBytes());
        }
        return result;
    }

    private static LevelGiftExchangeProjection ReadDetail(ByteString raw)
    {
        using var input = new CodedInputStream(raw.ToByteArray());
        var version = "";
        ulong opened = 0, ends = 0;
        var offers = new List<ValueSaleOffer>();
        while (input.ReadTag() is var tag && tag != 0)
        {
            switch (tag)
            {
                case 10 when version.Length == 0: version = input.ReadString(); break;
                case 16 when opened == 0: opened = input.ReadUInt64(); break;
                case 24 when ends == 0: ends = input.ReadUInt64(); break;
                case 34: offers.Add(ValueSaleOffer.Parser.ParseFrom(input.ReadBytes())); break;
                default: throw new InvalidDataException("Level-gift exchange extension has unexpected fields.");
            }
        }
        if (version != LevelGiftExchangeMigration.Version || (opened == 0 ? ends != 0 : ends != opened + (ulong)LevelGiftExchangeCatalog.WindowMs) ||
            !offers.Select(offer => offer.OfferId).SequenceEqual(new uint[] { 1, 2, 3 }))
            throw new InvalidDataException("Level-gift exchange extension does not have its exact rule, window and three source rows.");
        return new(opened, ends, offers.ToArray());
    }
}
