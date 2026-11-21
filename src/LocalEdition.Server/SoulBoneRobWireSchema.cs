using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.SoulBone.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

// Shared wire numbers and deterministic protobuf extension codecs for F09 (SBR-pvp-local-v1).
// Never touches MailboxChangedPush #2 (mailbox) or #3 (resync_required); uses #4 (0x22) for fragment sync.
public static class SoulBoneRobWireSchema
{
    public const string Version = "SBR-pvp-local-v1";
    public const string ContractSha256 = "D540CB6164448EF9B2B1D2B6BD31CE4432B5E59CFCC8BC9E798132747A36749D";
    public const string PvpReceiptFormat = "soul-bone-rob-pvp-receipt-v1";

    public const int VictimMailAction = 7;

    // SoulBoneRobOpponent (reserved 4; fields 1,2,3,5 assigned)
    public const int OpponentTargetPlayerIdField = 6;      // tag 0x30 (varint uint64)
    public const int OpponentPartnerDefIdsField = 7;       // tag 0x3A (packed uint32) / 0x38 (varint uint32)

    // RobSoulBoneRequest (reserved 9; fields 1,2,3,4,7,8 assigned)
    public const int RequestTargetPlayerIdField = 10;      // tag 0x50 (varint uint64)

    // RobSoulBoneResponse (reserved 1,5,11,12; fields 2,3,4,6,7,8,9,10,13,14,15 assigned)
    public const int ResponsePvpBattleResultField = 16;    // tag 0x82 0x01 (length-delimited BattleResult bytes)

    // MailboxChangedPush (#2 = mailbox, #3 = resync_required; #4 unassigned)
    public const int MailboxPushFragmentStacksField = 4;   // tag 0x22 (repeated length-delimited ItemStack)

    public static SoulBoneRobOpponent StampOpponent(SoulBoneRobOpponent opponent, ulong targetPlayerId, IReadOnlyList<uint> partnerDefinitionIds)
    {
        if (targetPlayerId == 0)
            throw new InvalidDataException("Real-player soul-bone opponent requires a nonzero target account ID.");
        var clean = StripFields(opponent.ToByteArray(), OpponentTargetPlayerIdField, OpponentPartnerDefIdsField);
        using var buffer = new MemoryStream();
        buffer.Write(clean);
        using (var output = new CodedOutputStream(buffer, leaveOpen: true))
        {
            output.WriteTag(OpponentTargetPlayerIdField, WireFormat.WireType.Varint);
            output.WriteUInt64(targetPlayerId);
            if (partnerDefinitionIds.Count > 0)
            {
                using var packed = new MemoryStream();
                using (var packedOut = new CodedOutputStream(packed, leaveOpen: true))
                {
                    foreach (var partnerId in partnerDefinitionIds)
                        packedOut.WriteUInt32(partnerId);
                    packedOut.Flush();
                }
                output.WriteTag(OpponentPartnerDefIdsField, WireFormat.WireType.LengthDelimited);
                output.WriteBytes(ByteString.CopyFrom(packed.ToArray()));
            }
            output.Flush();
        }
        return SoulBoneRobOpponent.Parser.ParseFrom(buffer.ToArray());
    }

    public static bool TryReadOpponent(SoulBoneRobOpponent opponent, out ulong targetPlayerId, out uint[] partnerDefinitionIds)
    {
        targetPlayerId = 0;
        var partners = new List<uint>();
        using var input = new CodedInputStream(opponent.ToByteArray());
        bool seenTarget = false;
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            var field = WireFormat.GetTagFieldNumber(tag);
            var wire = WireFormat.GetTagWireType(tag);
            if (field == OpponentTargetPlayerIdField)
            {
                if (seenTarget || wire != WireFormat.WireType.Varint)
                    throw new InvalidDataException("Invalid or duplicate SoulBoneRobOpponent target_player_id extension.");
                seenTarget = true;
                targetPlayerId = input.ReadUInt64();
            }
            else if (field == OpponentPartnerDefIdsField)
            {
                if (wire == WireFormat.WireType.LengthDelimited)
                {
                    var bytes = input.ReadBytes();
                    using var sub = new CodedInputStream(bytes.ToByteArray());
                    while (!sub.IsAtEnd)
                        partners.Add(sub.ReadUInt32());
                }
                else if (wire == WireFormat.WireType.Varint)
                {
                    partners.Add(input.ReadUInt32());
                }
                else
                {
                    throw new InvalidDataException("Invalid SoulBoneRobOpponent partner_definition_ids wire type.");
                }
            }
            else
            {
                input.SkipLastField();
            }
        }
        partnerDefinitionIds = partners.ToArray();
        return seenTarget && targetPlayerId != 0;
    }

    public static RobSoulBoneRequest StampRequestTargetPlayer(RobSoulBoneRequest request, ulong targetPlayerId)
    {
        if (targetPlayerId == 0)
            throw new InvalidDataException("Real-player robbery request requires a nonzero target_player_id.");
        var clean = StripFields(request.ToByteArray(), RequestTargetPlayerIdField);
        using var buffer = new MemoryStream();
        buffer.Write(clean);
        using (var output = new CodedOutputStream(buffer, leaveOpen: true))
        {
            output.WriteTag(RequestTargetPlayerIdField, WireFormat.WireType.Varint);
            output.WriteUInt64(targetPlayerId);
            output.Flush();
        }
        return RobSoulBoneRequest.Parser.ParseFrom(buffer.ToArray());
    }

    public static ulong ReadRequestTargetPlayerId(RobSoulBoneRequest request)
    {
        ulong targetPlayerId = 0;
        bool seen = false;
        using var input = new CodedInputStream(request.ToByteArray());
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            var field = WireFormat.GetTagFieldNumber(tag);
            var wire = WireFormat.GetTagWireType(tag);
            if (field == RequestTargetPlayerIdField)
            {
                if (seen || wire != WireFormat.WireType.Varint)
                    throw new CommandRejectedException(DLHH.Protocol.Boot.V1.ResultCode.BadPayload, "Soul-bone real-player target extension is malformed or duplicated.");
                seen = true;
                targetPlayerId = input.ReadUInt64();
                if (targetPlayerId == 0)
                    throw new CommandRejectedException(DLHH.Protocol.Boot.V1.ResultCode.BadPayload, "Soul-bone real-player target_player_id must be nonzero when present.");
            }
            else if (field is 1 or 2 or 3 or 4 or 7 or 8)
            {
                input.SkipLastField();
            }
            else
            {
                throw new CommandRejectedException(DLHH.Protocol.Boot.V1.ResultCode.BadPayload, "RobSoulBoneRequest contains an unrecognized wire field.");
            }
        }
        return targetPlayerId;
    }

    public static RobSoulBoneResponse StampPvpBattleResult(RobSoulBoneResponse response, byte[] battleResultBytes)
    {
        if (battleResultBytes is null || battleResultBytes.Length == 0)
            throw new InvalidDataException("PvP soul-bone robbery requires non-empty BattleResult bytes.");
        var clean = StripFields(response.ToByteArray(), ResponsePvpBattleResultField);
        using var buffer = new MemoryStream();
        buffer.Write(clean);
        using (var output = new CodedOutputStream(buffer, leaveOpen: true))
        {
            output.WriteTag(ResponsePvpBattleResultField, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(battleResultBytes));
            output.Flush();
        }
        return RobSoulBoneResponse.Parser.ParseFrom(buffer.ToArray());
    }

    public static bool TryReadPvpBattleResult(RobSoulBoneResponse response, out byte[]? battleResultBytes)
    {
        battleResultBytes = null;
        using var input = new CodedInputStream(response.ToByteArray());
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            var field = WireFormat.GetTagFieldNumber(tag);
            var wire = WireFormat.GetTagWireType(tag);
            if (field == ResponsePvpBattleResultField)
            {
                if (battleResultBytes is not null || wire != WireFormat.WireType.LengthDelimited)
                    throw new InvalidDataException("Invalid or duplicate RobSoulBoneResponse pvp_battle_result extension.");
                battleResultBytes = input.ReadBytes().ToByteArray();
            }
            else
            {
                input.SkipLastField();
            }
        }
        return battleResultBytes is not null;
    }

    public static byte[] EncodeMailboxChangedPush(MailboxChangedPush push, IReadOnlyList<ItemStack>? soulBoneFragmentStacks = null)
    {
        var baseBytes = StripFields(push.ToByteArray(), MailboxPushFragmentStacksField);
        if (soulBoneFragmentStacks is null || soulBoneFragmentStacks.Count == 0)
            return baseBytes;
        using var buffer = new MemoryStream();
        buffer.Write(baseBytes);
        using (var output = new CodedOutputStream(buffer, leaveOpen: true))
        {
            foreach (var stack in soulBoneFragmentStacks)
            {
                output.WriteTag(MailboxPushFragmentStacksField, WireFormat.WireType.LengthDelimited);
                output.WriteBytes(ByteString.CopyFrom(stack.ToByteArray()));
            }
            output.Flush();
        }
        return buffer.ToArray();
    }

    public static ItemStack[] ReadMailboxPushFragmentStacks(byte[] payload)
    {
        var list = new List<ItemStack>();
        using var input = new CodedInputStream(payload);
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            var field = WireFormat.GetTagFieldNumber(tag);
            var wire = WireFormat.GetTagWireType(tag);
            if (field == MailboxPushFragmentStacksField)
            {
                if (wire != WireFormat.WireType.LengthDelimited)
                    throw new InvalidDataException("Invalid MailboxChangedPush fragment_stacks wire type.");
                list.Add(ItemStack.Parser.ParseFrom(input.ReadBytes()));
            }
            else
            {
                input.SkipLastField();
            }
        }
        return list.ToArray();
    }

    private static byte[] StripFields(byte[] raw, params int[] strippedFields)
    {
        var set = strippedFields.ToHashSet();
        using var clean = new MemoryStream();
        using var input = new CodedInputStream(raw);
        while (!input.IsAtEnd)
        {
            var start = checked((int)input.Position);
            var tag = input.ReadTag();
            var field = WireFormat.GetTagFieldNumber(tag);
            input.SkipLastField();
            var end = checked((int)input.Position);
            if (!set.Contains(field))
                clean.Write(raw, start, end - start);
        }
        return clean.ToArray();
    }
}
