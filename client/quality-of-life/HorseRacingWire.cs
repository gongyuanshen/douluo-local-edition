#nullable enable
using System;
using System.IO;
using DLHH.Protocol.HorseRacing.V1;
using Google.Protobuf;

namespace LocalEdition.PlayerActions
{
    // 29 赛马：跨期 expected_round_id（Field 50140）与实时推送（Push CMD 288，避让本地 278/279）。
    public sealed class HorseRacingChangedPushData
    {
        public ulong ActivityId { get; set; }
        public uint WindowId { get; set; }
        public string RoundId { get; set; } = "";
        public HorseRacingActionKind ActionKind { get; set; }
        public string StateJson { get; set; } = "";
        public string PayloadJson { get; set; } = "";
    }

    public static class HorseRacingWire
    {
        public const ushort ChangedPushCommand = 288;
        public const int ExpectedRoundIdField = 50140;
        public const int QuickAddDelta = 500;
        public const ulong ActivityId = 8000000000000017UL;

        public static void AttachExpectedRoundId(ExecuteHorseRacingActionRequest request, string? expectedRoundId)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrEmpty(expectedRoundId)) return;
            if (ExecuteHorseRacingActionRequest.Descriptor.FindFieldByNumber(ExpectedRoundIdField) != null)
                throw new InvalidDataException("赛马预期期次字段号冲突。");
            var existing = request.ToByteArray();
            if (!TryReadExpectedRoundId(existing, out var prior) || !string.IsNullOrEmpty(prior))
                throw new InvalidDataException("赛马操作请求已携带预期期次或未知字段。");
            using var stream = new MemoryStream();
            using var output = new CodedOutputStream(stream, true);
            output.WriteTag(ExpectedRoundIdField, WireFormat.WireType.LengthDelimited);
            output.WriteString(expectedRoundId);
            output.Flush();
            request.MergeFrom(stream.ToArray());
        }

        public static bool TryReadExpectedRoundId(byte[] wire, out string expectedRoundId)
        {
            expectedRoundId = "";
            if (wire == null) return false;
            try
            {
                using var input = new CodedInputStream(wire);
                var seen = false;
                uint tag;
                while ((tag = input.ReadTag()) != 0)
                {
                    var field = WireFormat.GetTagFieldNumber(tag);
                    if (field is >= 1 and <= 8)
                    {
                        input.SkipLastField();
                        continue;
                    }
                    if (field != ExpectedRoundIdField || seen || WireFormat.GetTagWireType(tag) != WireFormat.WireType.LengthDelimited)
                        return false;
                    expectedRoundId = input.ReadString();
                    seen = true;
                }
                return true;
            }
            catch (InvalidProtocolBufferException)
            {
                expectedRoundId = "";
                return false;
            }
        }

        public static byte[] EncodeChangedPush(HorseRacingChangedPushData push)
        {
            if (push == null) throw new ArgumentNullException(nameof(push));
            using var stream = new MemoryStream();
            using var output = new CodedOutputStream(stream, true);
            if (push.ActivityId != 0UL)
            {
                output.WriteRawTag(9);
                output.WriteFixed64(push.ActivityId);
            }
            if (push.WindowId != 0U)
            {
                output.WriteRawTag(16);
                output.WriteUInt32(push.WindowId);
            }
            if (!string.IsNullOrEmpty(push.RoundId))
            {
                output.WriteRawTag(26);
                output.WriteString(push.RoundId);
            }
            if (push.ActionKind != HorseRacingActionKind.Unspecified)
            {
                output.WriteRawTag(32);
                output.WriteEnum((int)push.ActionKind);
            }
            if (!string.IsNullOrEmpty(push.StateJson))
            {
                output.WriteRawTag(42);
                output.WriteString(push.StateJson);
            }
            if (!string.IsNullOrEmpty(push.PayloadJson))
            {
                output.WriteRawTag(50);
                output.WriteString(push.PayloadJson);
            }
            output.Flush();
            return stream.ToArray();
        }

        public static HorseRacingChangedPushData DecodeChangedPush(byte[] payload)
        {
            var result = new HorseRacingChangedPushData();
            if (payload == null || payload.Length == 0) return result;
            using var input = new CodedInputStream(payload);
            uint tag;
            while ((tag = input.ReadTag()) != 0)
            {
                switch (tag)
                {
                    case 9U:
                        result.ActivityId = input.ReadFixed64();
                        break;
                    case 16U:
                        result.WindowId = input.ReadUInt32();
                        break;
                    case 26U:
                        result.RoundId = input.ReadString();
                        break;
                    case 32U:
                        result.ActionKind = (HorseRacingActionKind)input.ReadEnum();
                        break;
                    case 42U:
                        result.StateJson = input.ReadString();
                        break;
                    case 50U:
                        result.PayloadJson = input.ReadString();
                        break;
                    default:
                        input.SkipLastField();
                        break;
                }
            }
            return result;
        }

        public static long ReadRevision(string? stateJson)
        {
            if (string.IsNullOrEmpty(stateJson)) return 0L;
            const string needle = "\"revision\":";
            var index = stateJson.IndexOf(needle, StringComparison.Ordinal);
            if (index < 0) return 0L;
            var pos = index + needle.Length;
            while (pos < stateJson.Length && stateJson[pos] == ' ') pos++;
            long value = 0L;
            var digits = 0;
            while (pos < stateJson.Length)
            {
                var ch = stateJson[pos];
                if (ch < '0' || ch > '9') break;
                value = checked(value * 10L + (ch - '0'));
                digits++;
                pos++;
            }
            return digits > 0 ? value : 0L;
        }

        public static bool ShouldApplyStateUpdate(string? currentRoundId, long currentRevision, string? incomingRoundId, long incomingRevision)
        {
            if (string.IsNullOrEmpty(incomingRoundId)) return false;
            if (string.IsNullOrEmpty(currentRoundId)) return true;
            var roundOrder = string.CompareOrdinal(incomingRoundId, currentRoundId);
            if (roundOrder < 0) return false;
            if (roundOrder > 0) return true;
            return incomingRevision > currentRevision;
        }

        public static int ComputeQuickAdd(int current, int delta, int minimumBet, int maximumBet)
        {
            var next = current + delta;
            if (next >= minimumBet && next <= maximumBet) return next;
            if (next > maximumBet) return maximumBet;
            return current;
        }
    }
}
