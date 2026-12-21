using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using DLHH.Protocol.Activity.V1;
using Google.Protobuf;

namespace LocalEdition.PlayerActions
{
    internal static class ScopedPurchaseLimitsCore
    {
        internal const int ValueSaleServerLimitField = 50130;
        internal const int ValueSaleServerRemainingField = 50131;
        internal const int PurchaseResponseServerRemainingField = 50132;
        internal const ulong MaxSinglePurchase = 10_000uL;

        private static readonly TimeSpan BusinessOffset = TimeSpan.FromHours(8);

        internal static bool IsValidPeriod(string period) =>
            period == "daily" || period == "weekly" || period == "monthly" || period == "permanent";

        internal static uint PeriodKey(string resetPeriod, long serverUnixSeconds)
        {
            if (resetPeriod == "permanent") return 1u;
            DateTime date = DateTimeOffset.FromUnixTimeSeconds(serverUnixSeconds).ToOffset(BusinessOffset).Date;
            if (resetPeriod == "weekly")
            {
                date = date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
            }
            else if (resetPeriod == "monthly")
            {
                date = new DateTime(date.Year, date.Month, 1);
            }
            else if (resetPeriod != "daily")
            {
                throw new InvalidDataException("Unknown scoped purchase reset period: " + resetPeriod);
            }
            return checked((uint)(date.Year * 10000 + date.Month * 100 + date.Day));
        }

        internal static string PeriodLabel(string resetPeriod) => resetPeriod switch
        {
            "daily" => "每日",
            "weekly" => "每周",
            "monthly" => "每月",
            "permanent" => "永久",
            _ => "个人"
        };

        internal static ulong Remaining(uint limit, ulong purchased)
        {
            if (limit == 0u) return ulong.MaxValue;
            return purchased < limit ? (limit - purchased) : 0uL;
        }

        internal static ulong EffectiveRemaining(
            uint personalLimit, ulong personalPurchased,
            uint serverLimit, ulong serverPurchased,
            uint globalLimit, ulong globalPurchased)
        {
            ulong rem = Remaining(personalLimit, personalPurchased);
            ulong srv = Remaining(serverLimit, serverPurchased);
            ulong glb = Remaining(globalLimit, globalPurchased);
            if (srv < rem) rem = srv;
            if (glb < rem) rem = glb;
            return rem;
        }

        internal static bool HasQuota(
            uint personalLimit, ulong personalPurchased,
            uint serverLimit, ulong serverPurchased,
            uint globalLimit, ulong globalPurchased)
        {
            return EffectiveRemaining(personalLimit, personalPurchased, serverLimit, serverPurchased, globalLimit, globalPurchased) > 0uL;
        }

        internal static ulong MaximumAffordable(
            ulong unitPrice, ulong balance,
            uint personalLimit, ulong personalPurchased,
            uint serverLimit, ulong serverPurchased,
            uint globalLimit, ulong globalPurchased)
        {
            if (unitPrice == 0uL) return 0uL;
            ulong quota = EffectiveRemaining(personalLimit, personalPurchased, serverLimit, serverPurchased, globalLimit, globalPurchased);
            if (quota == 0uL) return 0uL;
            ulong afford = balance / unitPrice;
            return Math.Min(quota, afford);
        }

        internal static string UnavailableReason(
            uint personalLimit, ulong personalPurchased,
            uint serverLimit, ulong serverPurchased,
            uint globalLimit, ulong globalPurchased)
        {
            if (serverLimit != 0u && serverPurchased >= serverLimit) return "本服兑换次数已用完";
            if (globalLimit != 0u && globalPurchased >= globalLimit) return "全服兑换次数已用完";
            if (personalLimit != 0u && personalPurchased >= personalLimit) return "个人兑换次数已用完";
            return "购买所需资源不足";
        }

        internal static string FormatSummary(
            string resetPeriod,
            uint personalLimit, ulong personalPurchased,
            uint serverLimit, ulong serverPurchased,
            uint globalLimit, ulong globalPurchased)
        {
            string prefix = string.IsNullOrEmpty(resetPeriod) ? string.Empty : PeriodLabel(resetPeriod);
            string personalPrefix = string.IsNullOrEmpty(prefix) ? "个人限购 " : (prefix + "限购 ");
            string serverPrefix = string.IsNullOrEmpty(prefix) ? "本服限购 " : ("本服" + prefix + "限购 ");
            string globalPrefix = string.IsNullOrEmpty(prefix) ? "全服限购 " : ("全服" + prefix + "限购 ");

            var parts = new List<string>(3);
            if (personalLimit != 0u)
                parts.Add(personalPrefix + Remaining(personalLimit, personalPurchased).ToString(CultureInfo.InvariantCulture) + "/" + personalLimit.ToString(CultureInfo.InvariantCulture));
            if (serverLimit != 0u)
                parts.Add(serverPrefix + Remaining(serverLimit, serverPurchased).ToString(CultureInfo.InvariantCulture) + "/" + serverLimit.ToString(CultureInfo.InvariantCulture));
            if (globalLimit != 0u)
                parts.Add(globalPrefix + Remaining(globalLimit, globalPurchased).ToString(CultureInfo.InvariantCulture) + "/" + globalLimit.ToString(CultureInfo.InvariantCulture));
            return string.Join("    ", parts);
        }

        internal static string FormatPurchaseSummary(
            string resetPeriod,
            uint personalLimit, ulong personalPurchased,
            uint serverLimit, ulong serverPurchased,
            uint globalLimit, ulong globalPurchased)
        {
            string prefix = string.IsNullOrEmpty(resetPeriod) ? string.Empty : PeriodLabel(resetPeriod);
            if (personalLimit != 0u)
                return (string.IsNullOrEmpty(prefix) ? "个人限购 " : (prefix + "限购 ")) +
                       Remaining(personalLimit, personalPurchased).ToString(CultureInfo.InvariantCulture) + "/" + personalLimit.ToString(CultureInfo.InvariantCulture);
            if (serverLimit != 0u)
                return (string.IsNullOrEmpty(prefix) ? "本服限购 " : ("本服" + prefix + "限购 ")) +
                       Remaining(serverLimit, serverPurchased).ToString(CultureInfo.InvariantCulture) + "/" + serverLimit.ToString(CultureInfo.InvariantCulture);
            if (globalLimit != 0u)
                return (string.IsNullOrEmpty(prefix) ? "全服限购 " : ("全服" + prefix + "限购 ")) +
                       Remaining(globalLimit, globalPurchased).ToString(CultureInfo.InvariantCulture) + "/" + globalLimit.ToString(CultureInfo.InvariantCulture);
            return string.Empty;
        }
    }

    internal static class ScopedPurchaseLimitsWire
    {
        internal static void WriteServerLimit(ValueSaleOffer offer, uint serverLimit, ulong serverRemaining)
        {
            if (offer == null) throw new ArgumentNullException(nameof(offer));
            if (serverLimit == 0u) return;
            var raw = EncodeVarintFields((ScopedPurchaseLimitsCore.ValueSaleServerLimitField, serverLimit),
                                         (ScopedPurchaseLimitsCore.ValueSaleServerRemainingField, serverRemaining));
            var parsed = ValueSaleOffer.Parser.ParseFrom(raw);
            offer.MergeFrom(parsed);
        }

        internal static void WriteResponseServerRemaining(PurchaseValueSaleOfferResponse response, ulong serverRemaining)
        {
            if (response == null) throw new ArgumentNullException(nameof(response));
            var raw = EncodeVarintFields((ScopedPurchaseLimitsCore.PurchaseResponseServerRemainingField, serverRemaining));
            var parsed = PurchaseValueSaleOfferResponse.Parser.ParseFrom(raw);
            response.MergeFrom(parsed);
        }

        internal static (uint ServerLimit, ulong ServerRemaining) ReadServerLimit(ValueSaleOffer offer)
        {
            if (offer == null) return (0u, 0uL);
            byte[] wire = offer.ToByteArray();
            return ReadOfferExtensionFields(wire);
        }

        internal static (uint ServerLimit, ulong ServerRemaining) ReadOfferExtensionFields(byte[] wire)
        {
            if (wire == null || wire.Length == 0) return (0u, 0uL);
            bool seenLimit = false;
            bool seenRemaining = false;
            uint serverLimit = 0u;
            ulong serverRemaining = 0uL;

            var input = new CodedInputStream(wire);
            uint tag;
            while ((tag = input.ReadTag()) != 0u)
            {
                int fieldNumber = WireFormat.GetTagFieldNumber(tag);
                WireFormat.WireType wireType = WireFormat.GetTagWireType(tag);
                if (fieldNumber == ScopedPurchaseLimitsCore.ValueSaleServerLimitField)
                {
                    if (wireType != WireFormat.WireType.Varint || seenLimit)
                        throw new InvalidDataException("Invalid or duplicate ValueSaleOffer field 50130.");
                    serverLimit = input.ReadUInt32();
                    seenLimit = true;
                }
                else if (fieldNumber == ScopedPurchaseLimitsCore.ValueSaleServerRemainingField)
                {
                    if (wireType != WireFormat.WireType.Varint || seenRemaining)
                        throw new InvalidDataException("Invalid or duplicate ValueSaleOffer field 50131.");
                    serverRemaining = input.ReadUInt64();
                    seenRemaining = true;
                }
                else
                {
                    input.SkipLastField();
                }
            }
            return (serverLimit, serverRemaining);
        }

        internal static bool TryReadResponseServerRemaining(PurchaseValueSaleOfferResponse response, out ulong serverRemaining)
        {
            serverRemaining = 0uL;
            if (response == null) return false;
            return TryReadResponseServerRemaining(response.ToByteArray(), out serverRemaining);
        }

        internal static bool TryReadResponseServerRemaining(byte[] wire, out ulong serverRemaining)
        {
            serverRemaining = 0uL;
            if (wire == null || wire.Length == 0) return false;
            bool seen = false;
            var input = new CodedInputStream(wire);
            uint tag;
            while ((tag = input.ReadTag()) != 0u)
            {
                int fieldNumber = WireFormat.GetTagFieldNumber(tag);
                WireFormat.WireType wireType = WireFormat.GetTagWireType(tag);
                if (fieldNumber == ScopedPurchaseLimitsCore.PurchaseResponseServerRemainingField)
                {
                    if (wireType != WireFormat.WireType.Varint || seen)
                        throw new InvalidDataException("Invalid or duplicate PurchaseValueSaleOfferResponse field 50132.");
                    serverRemaining = input.ReadUInt64();
                    seen = true;
                }
                else
                {
                    input.SkipLastField();
                }
            }
            return seen;
        }

        private static byte[] EncodeVarintFields(params (int FieldNumber, ulong Value)[] fields)
        {
            using var ms = new MemoryStream(32);
            using (var output = new CodedOutputStream(ms, leaveOpen: true))
            {
                foreach (var (fieldNumber, value) in fields)
                {
                    output.WriteTag(fieldNumber, WireFormat.WireType.Varint);
                    output.WriteUInt64(value);
                }
                output.Flush();
            }
            return ms.ToArray();
        }
    }
}
