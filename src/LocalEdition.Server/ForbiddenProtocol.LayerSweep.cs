using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.Resource.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record ForbiddenLayerSweepProjection(ulong AccountId, ulong RunId, uint FirstFloor, uint TargetFloor,
    uint AutomaticBoxOpenCount, uint CompletedRooms, uint PaidOpens, string StopReason, uint LastStep,
    ulong SpentDiamonds, ForbiddenLayerSweepBoxProjection[] PaidBoxes);
public sealed record ForbiddenLayerSweepBoxProjection(ulong RunId, uint BoxId, uint FirstPaidTier, uint LastPaidTier, ulong SpentDiamonds, ResourceRewardSummary[] Rewards);
public static partial class ForbiddenProtocol
{
    public const int LayerSweepField = 19008;
    public static ExecuteForbiddenLandActionResponse WithLayerSweep(ExecuteForbiddenLandActionResponse response, ForbiddenLayerSweepProjection value)
    {
        if (ExecuteForbiddenLandActionResponse.Descriptor.FindFieldByNumber(LayerSweepField) is not null) throw new InvalidDataException("Layer sweep identity collides with the actual original descriptor.");
        var (plain, _, count) = Separate(response.ToByteArray(), false, LayerSweepField);
        if (count != 0) throw new InvalidDataException("A composed sweep response already has a delivery summary.");
        using var body = new MemoryStream(); using (var output = new CodedOutputStream(body, true))
        {
            WriteString(output, 1, "forbidden-layer-sweep-v2"); WriteString(output, 2, ForbiddenCatalog.ManifestSha256); WriteNumber(output, 3, value.AccountId);
            WriteNumber(output, 4, value.RunId); WriteNumber(output, 5, value.FirstFloor); WriteNumber(output, 6, value.TargetFloor); WriteNumber(output, 7, value.AutomaticBoxOpenCount);
            WriteNumber(output, 8, value.CompletedRooms); WriteNumber(output, 9, value.PaidOpens); WriteString(output, 10, value.StopReason); WriteNumber(output, 11, value.LastStep);
            WriteNumber(output, 12, value.SpentDiamonds);
            foreach (var row in value.PaidBoxes)
            {
                using var boxBytes = new MemoryStream(); using (var box = new CodedOutputStream(boxBytes, true))
                { WriteNumber(box, 1, row.RunId); WriteNumber(box, 2, row.BoxId); WriteNumber(box, 3, row.FirstPaidTier); WriteNumber(box, 4, row.LastPaidTier); WriteNumber(box, 5, row.SpentDiamonds);
                    foreach (var reward in row.Rewards) { box.WriteTag(6, WireFormat.WireType.LengthDelimited); box.WriteMessage(reward); } box.Flush(); }
                output.WriteTag(13, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(boxBytes.ToArray()));
            }
            output.Flush();
        }
        using var stream = new MemoryStream(); stream.Write(plain); using (var output = new CodedOutputStream(stream, true))
        { output.WriteTag(LayerSweepField, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(body.ToArray())); output.Flush(); }
        var result = ExecuteForbiddenLandActionResponse.Parser.ParseFrom(stream.ToArray()); _ = LayerSweepProjection(result); return result;
    }
    public static ForbiddenLayerSweepProjection LayerSweepProjection(ExecuteForbiddenLandActionResponse response)
    {
        var (_, bytes, count) = Separate(response.ToByteArray(), false, LayerSweepField);
        if (count != 1) throw new InvalidDataException("Actual layer sweep response lacks its unique complete accepted-plan/committed-subset summary.");
        using var input = new CodedInputStream(bytes!); uint seen = 0, tag; string? version = null, source = null, stop = null; var numbers = new ulong[13]; var boxes = new List<ForbiddenLayerSweepBoxProjection>();
        while ((tag = input.ReadTag()) != 0)
        {
            var field = WireFormat.GetTagFieldNumber(tag); var type = field is 1 or 2 or 10 or 13 ? WireFormat.WireType.LengthDelimited : WireFormat.WireType.Varint;
            if (field is < 1 or > 13 || field != 13 && (seen & 1u << field) != 0 || WireFormat.GetTagWireType(tag) != type)
                throw new InvalidDataException("Layer sweep summary has an unknown/duplicate/wrong-wire field.");
            if (field == 13)
            {
                using var box = new CodedInputStream(input.ReadBytes().ToByteArray()); var values = new ulong[6]; uint boxSeen = 0, boxTag; var rewards = new List<ResourceRewardSummary>();
                while ((boxTag = box.ReadTag()) != 0)
                { var n = WireFormat.GetTagFieldNumber(boxTag); if (n is < 1 or > 6 || n != 6 && (boxSeen & 1u << n) != 0 || WireFormat.GetTagWireType(boxTag) != (n == 6 ? WireFormat.WireType.LengthDelimited : WireFormat.WireType.Varint)) throw new InvalidDataException("Sweep paid box has duplicate/unknown/wrong-wire fields.");
                    if (n == 6) { rewards.Add(ResourceRewardSummary.Parser.ParseFrom(box.ReadBytes())); continue; } boxSeen |= 1u << n; values[n] = box.ReadUInt64(); }
                ulong[] prices = [30, 50, 70, 100, 150];
                if (boxSeen != 62 || rewards.Count == 0 || rewards.Any(row => row.Quantity == 0) || values[1] == 0 || values[2] is < 1 or > 202 || values[3] is < 1 or > 5 || values[4] < values[3] || values[4] > 5 ||
                    values[5] != prices.Skip((int)values[3] - 1).Take((int)(values[4] - values[3] + 1)).Aggregate(0UL, (a, b) => a + b)) throw new InvalidDataException("Sweep paid-box tiers/actual source price mismatch.");
                boxes.Add(new(values[1], (uint)values[2], (uint)values[3], (uint)values[4], values[5], rewards.ToArray())); continue;
            }
            seen |= 1u << field;
            if (field == 1) version = input.ReadString(); else if (field == 2) source = input.ReadString(); else if (field == 10) stop = input.ReadString(); else numbers[field] = input.ReadUInt64();
        }
        if (seen != 8190 || version != "forbidden-layer-sweep-v2" || source != ForbiddenCatalog.ManifestSha256 || numbers[3] is 0 or > long.MaxValue || numbers[4] == 0 ||
            numbers[5] is < 1 or > 202 || numbers[6] < numbers[5] || numbers[6] > 202 || numbers[7] > 5 || numbers[8] > numbers[6] - numbers[5] + 1 || numbers[9] > uint.MaxValue || numbers[11] > uint.MaxValue ||
            stop is not ("completed" or "old-box-pending" or "box-diamonds-not-enough" or "interrupted") || stop != "interrupted" && numbers[8] != numbers[6] - numbers[5] + 1 ||
            boxes.Select(row => (row.RunId, row.BoxId)).Distinct().Count() != boxes.Count || boxes.Aggregate(0UL, (sum, row) => sum + row.LastPaidTier - row.FirstPaidTier + 1) != numbers[9] || boxes.Aggregate(0UL, (sum, row) => sum + row.SpentDiamonds) != numbers[12])
            throw new InvalidDataException("Layer sweep summary differs from its real source/account/run/target or claims uncommitted rooms.");
        if (!boxes.SelectMany(row => row.Rewards).Select(row => Convert.ToHexString(row.ToByteArray())).Order(StringComparer.Ordinal).SequenceEqual(
            response.SweepResults.SelectMany(row => row.BoxRewards).Select(row => Convert.ToHexString(row.ToByteArray())).Order(StringComparer.Ordinal)))
            throw new InvalidDataException("Layer sweep per-box rewards differ from its exact legacy reward rows.");
        return new(numbers[3], numbers[4], (uint)numbers[5], (uint)numbers[6], (uint)numbers[7], (uint)numbers[8], (uint)numbers[9], stop, (uint)numbers[11], numbers[12], boxes.ToArray());
    }
}
