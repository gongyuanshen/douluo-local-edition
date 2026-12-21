#nullable enable
using System;
using System.IO;
using Google.Protobuf;

namespace LocalEdition.PlayerActions
{
    // N41 天马赛场（代金券独立赛马）：CMD 258/259 特性键 tianma-racing-v1 与独立实时推送 Push CMD 290（严格避让 278/279/288/289）。
    public sealed class TianMaRacingChangedPushData
    {
        public uint WindowId { get; set; }
        public string RoundId { get; set; } = "";
        public string Action { get; set; } = "";
        public string StateJson { get; set; } = "";
        public string PayloadJson { get; set; } = "";
    }

    public static class TianMaRacingWire
    {
        public const string Feature = "tianma-racing-v1";
        public const ushort ChangedPushCommand = 290;
        public const uint MinimumBet = 10;
        public const uint MaximumBet = 50;
        public const uint BetStep = 10;
        public const int DailyHourUtc8 = 21;
        public const uint ForbiddenBanxiaVoucherItemId = 50042;
        public const int WanFaSentinelUiId = 10828;

        public static readonly uint[] VoucherReturnBasisPoints = CreateVoucherRates();
        public static readonly uint[] DiamondReturnMultipliers = CreateDiamondMultipliers();

        private static uint[] CreateVoucherRates()
        {
            var rates = new uint[4];
            rates[0] = 12000u;
            rates[1] = 10000u;
            rates[2] = 8000u;
            rates[3] = 6000u;
            return rates;
        }

        private static uint[] CreateDiamondMultipliers()
        {
            var muls = new uint[4];
            muls[0] = 1u;
            muls[1] = 2u;
            muls[2] = 3u;
            muls[3] = 4u;
            return muls;
        }

        public static ulong ComputeVoucherReturn(uint betAmount, int rank)
        {
            if (rank < 1 || rank > 4)
                throw new ArgumentOutOfRangeException(nameof(rank), "天马赛场名次范围为 1 至 4。");
            return checked((ulong)betAmount * VoucherReturnBasisPoints[rank - 1] / 10000UL);
        }

        public static ulong ComputeDiamondReturn(uint betAmount, int rank)
        {
            if (rank < 1 || rank > 4)
                throw new ArgumentOutOfRangeException(nameof(rank), "天马赛场名次范围为 1 至 4。");
            return checked((ulong)betAmount * DiamondReturnMultipliers[rank - 1]);
        }

        public static int ComputeStepAmount(int current, int delta, int minimumBet, int maximumBet)
        {
            var step = (int)BetStep;
            var min = Math.Max(step, minimumBet);
            var max = Math.Max(min, maximumBet);
            var candidate = current + delta;
            if (candidate < min) candidate = min;
            if (candidate > max) candidate = max;
            candidate = (candidate / step) * step;
            if (candidate < min) candidate = min;
            if (candidate > max) candidate = max;
            return candidate;
        }

        public static byte[] EncodeChangedPush(TianMaRacingChangedPushData push)
        {
            if (push == null) throw new ArgumentNullException(nameof(push));
            using var stream = new MemoryStream();
            using var output = new CodedOutputStream(stream, true);
            if (push.WindowId != 0U)
            {
                output.WriteRawTag(8);
                output.WriteUInt32(push.WindowId);
            }
            if (!string.IsNullOrEmpty(push.RoundId))
            {
                output.WriteRawTag(18);
                output.WriteString(push.RoundId);
            }
            if (!string.IsNullOrEmpty(push.Action))
            {
                output.WriteRawTag(26);
                output.WriteString(push.Action);
            }
            if (!string.IsNullOrEmpty(push.StateJson))
            {
                output.WriteRawTag(34);
                output.WriteString(push.StateJson);
            }
            if (!string.IsNullOrEmpty(push.PayloadJson))
            {
                output.WriteRawTag(42);
                output.WriteString(push.PayloadJson);
            }
            output.Flush();
            return stream.ToArray();
        }

        public static TianMaRacingChangedPushData DecodeChangedPush(byte[] payload)
        {
            var result = new TianMaRacingChangedPushData();
            if (payload == null || payload.Length == 0) return result;
            using var input = new CodedInputStream(payload);
            uint tag;
            while ((tag = input.ReadTag()) != 0)
            {
                switch (tag)
                {
                    case 8U:
                        result.WindowId = input.ReadUInt32();
                        break;
                    case 18U:
                        result.RoundId = input.ReadString();
                        break;
                    case 26U:
                        result.Action = input.ReadString();
                        break;
                    case 34U:
                        result.StateJson = input.ReadString();
                        break;
                    case 42U:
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

        public static bool ShouldApplyPulledState(string? currentRoundId, long currentRevision, string? incomingRoundId, long incomingRevision)
        {
            if (string.IsNullOrEmpty(incomingRoundId)) return false;
            if (string.IsNullOrEmpty(currentRoundId)) return true;
            var roundOrder = string.CompareOrdinal(incomingRoundId, currentRoundId);
            if (roundOrder < 0) return false;
            if (roundOrder > 0) return true;
            return incomingRevision >= currentRevision;
        }
    }
}
