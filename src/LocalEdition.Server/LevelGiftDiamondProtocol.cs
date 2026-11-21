using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record LevelGiftDiamondProjection(bool Enabled, ValueSaleOffer Offer);

public static class LevelGiftDiamondProtocol
{
    public const string Version = "LG-diamond-lifetime-v1";
    public const string RuleId = "level-gift-diamond-v1";
    public const int DetailField = 19042;
    public static ExecuteActivityActionRequest Request(ByteString id, uint tier) => new()
    {
        OpId = id, ActivityId = LevelGiftService.ActivityId, WindowId = 1, ActionKind = ActivityActionKind.PurchaseOffer,
        ActionId = tier, Quantity = 1, RuleId = RuleId
    };
    public static void ValidateWire(ExecuteActivityActionRequest request, ReadOnlySpan<byte> wire)
    {
        if (request.ActivityId == LevelGiftService.ActivityId && request.ActionKind == ActivityActionKind.PurchaseOffer && request.RuleId == RuleId &&
            !wire.SequenceEqual(Request(request.OpId, request.ActionId).ToByteArray()))
            throw new CommandRejectedException(ResultCode.BadPayload, "等级特惠必须使用完整规范请求。");
    }
    internal static LevelGiftTier Bind(LevelGiftTier tier, LevelGiftDiamondProjection projection)
    {
        using var inner = new MemoryStream();
        using (var output = new CodedOutputStream(inner, leaveOpen: true))
        {
            output.WriteTag(1, WireFormat.WireType.LengthDelimited); output.WriteString(Version);
            output.WriteTag(2, WireFormat.WireType.LengthDelimited); output.WriteString(RuleId);
            output.WriteTag(3, WireFormat.WireType.Varint); output.WriteBool(projection.Enabled);
            output.WriteTag(4, WireFormat.WireType.LengthDelimited); output.WriteMessage(projection.Offer);
        }
        using var raw = new MemoryStream();
        using (var output = new CodedOutputStream(raw, leaveOpen: true))
        {
            output.WriteRawMessage(tier); output.WriteTag(DetailField, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(inner.ToArray()));
        }
        return LevelGiftTier.Parser.ParseFrom(raw.ToArray());
    }
    public static LevelGiftDiamondProjection? Read(LevelGiftTier tier)
    {
        using var input = new CodedInputStream(tier.ToByteArray()); LevelGiftDiamondProjection? projection = null;
        while (input.ReadTag() is var tag && tag != 0)
        {
            if (WireFormat.GetTagFieldNumber(tag) != DetailField) { input.SkipLastField(); continue; }
            if (projection is not null || WireFormat.GetTagWireType(tag) != WireFormat.WireType.LengthDelimited)
                throw new InvalidDataException("Level gift diamond binding is duplicated or malformed.");
            using var detail = new CodedInputStream(input.ReadBytes().ToByteArray());
            if (detail.ReadTag() != 10 || detail.ReadString() != Version || detail.ReadTag() != 18 || detail.ReadString() != RuleId || detail.ReadTag() != 24)
                throw new InvalidDataException("Level gift diamond binding lacks its exact version and rule.");
            var enabled = detail.ReadBool();
            if (detail.ReadTag() != 34) throw new InvalidDataException("Level gift diamond binding lacks its offer.");
            var offer = ValueSaleOffer.Parser.ParseFrom(detail.ReadBytes());
            if (detail.ReadTag() != 0 || offer.OfferId != 1 || offer.PersonalLimit != 1 || offer.PurchasedCount > 1 ||
                offer.Price is not { RewardType: 95, DefinitionId: 3, Quantity: 300 } || offer.Rewards.Count is < 3 or > 4 ||
                !enabled && offer.Purchasable)
                throw new InvalidDataException("Level gift diamond offer violates its fixed price or independent limit.");
            projection = new(enabled, offer);
        }
        return projection;
    }
}
