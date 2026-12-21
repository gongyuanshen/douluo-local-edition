using System;
using System.Globalization;
using System.IO;
using DLHH.Protocol.Activity.V1;
using Google.Protobuf;

namespace LocalEdition.PlayerActions
{
    internal static class SourceMinePrivilegeCore
    {
        internal const int OreMiningLongStageSecondsField = 50133;
        internal const int PrivilegeTierActivationCostField = 50134;

        private const string DefaultLocalSourceMineHelp =
            "小型矿脉每4秒一次事件，共5次；大型矿脉从开始后的下一个中午12点起每日一次，共5次。选中即扣真实钻石，再点击开始。大小型合计仅一个待开始或开采项目。仅小型首组首阶每日一次，其他项目每期一次。随时收手按最近事件倍率结算；到期本金或收益进入永久领奖中心。待购折扣商品须购买或明确放弃。";

        internal static string FormatLongMiningRule(uint longStageSeconds, uint longEventHour)
        {
            if (longStageSeconds > 0u)
            {
                double minutes = (double)longStageSeconds / 60.0;
                double totalHours = (double)longStageSeconds * 5.0 / 3600.0;
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "大型矿脉每{0:0.##}分钟遇到一次事件，共{1:0.##}小时",
                    minutes,
                    totalHours);
            }
            uint hour = longEventHour == 0u ? 12u : longEventHour;
            if (hour == 12u)
            {
                return "大型矿脉从开始后的下一个中午12点起每日一次，共5次";
            }
            return string.Format(CultureInfo.InvariantCulture, "大型矿脉每日{0}点遇到一次事件，共5天", hour);
        }

        internal static string FormatSourceMineHelp(uint shortStageSeconds, uint longStageSeconds, uint longEventHour)
        {
            uint shortSec = shortStageSeconds == 0u ? 4u : shortStageSeconds;
            uint hour = longEventHour == 0u ? 12u : longEventHour;
            if (longStageSeconds == 0u && shortSec == 4u && hour == 12u)
            {
                return DefaultLocalSourceMineHelp;
            }
            string longRule = FormatLongMiningRule(longStageSeconds, hour);
            return string.Format(
                CultureInfo.InvariantCulture,
                "小型矿脉每{0}秒一次事件，共5次；{1}。选中即扣真实钻石，再点击开始。大小型合计仅一个待开始或开采项目。仅小型首组首阶每日一次，其他项目每期一次。随时收手按最近事件倍率结算；到期本金或收益进入永久领奖中心。待购折扣商品须购买或明确放弃。",
                shortSec,
                longRule);
        }

        internal static long[] ComputeLargeEventTimesMs(long startedMs, uint longStageSeconds)
        {
            if (startedMs <= 0L)
                throw new ArgumentOutOfRangeException(nameof(startedMs), startedMs, "Source-mine start timestamp must be positive.");

            if (longStageSeconds > 0u)
            {
                long stepMs = checked((long)longStageSeconds * 1000L);
                var dynamicTimes = new long[5];
                for (int i = 0; i < 5; i++)
                {
                    dynamicTimes[i] = checked(startedMs + stepMs * (i + 1));
                }
                return dynamicTimes;
            }

            TimeSpan utc8 = TimeSpan.FromHours(8);
            DateTimeOffset local = DateTimeOffset.FromUnixTimeMilliseconds(startedMs).ToOffset(utc8);
            DateTimeOffset noon = new DateTimeOffset(local.Year, local.Month, local.Day, 12, 0, 0, utc8);
            if (noon <= local) noon = noon.AddDays(1);
            var dailyTimes = new long[5];
            for (int i = 0; i < 5; i++)
            {
                dailyTimes[i] = noon.AddDays(i).ToUnixTimeMilliseconds();
            }
            return dailyTimes;
        }

        internal static bool CanStartPrivilegeCycle(PrivilegeInvestmentTier tier, bool allowCycleReset)
        {
            if (tier == null) return false;
            if (tier.ActivatedAtMs == 0uL) return true;
            if (!allowCycleReset || tier.Days.Count == 0) return false;
            for (int i = 0; i < tier.Days.Count; i++)
            {
                if (!tier.Days[i].Claimed) return false;
            }
            return true;
        }
    }

    internal static class SourceMinePrivilegeWire
    {
        internal static void WriteLongStageSeconds(OreMiningDetail detail, uint longStageSeconds)
        {
            if (detail == null) throw new ArgumentNullException(nameof(detail));
            if (longStageSeconds == 0u) return;
            using var ms = new MemoryStream(16);
            using (var output = new CodedOutputStream(ms, leaveOpen: true))
            {
                output.WriteTag(SourceMinePrivilegeCore.OreMiningLongStageSecondsField, WireFormat.WireType.Varint);
                output.WriteUInt32(longStageSeconds);
                output.Flush();
            }
            var parsed = OreMiningDetail.Parser.ParseFrom(ms.ToArray());
            detail.MergeFrom(parsed);
        }

        internal static uint ReadLongStageSeconds(OreMiningDetail detail)
        {
            if (detail == null) return 0u;
            return ReadLongStageSeconds(detail.ToByteArray());
        }

        internal static uint ReadLongStageSeconds(byte[] wire)
        {
            if (wire == null || wire.Length == 0) return 0u;
            bool seen = false;
            uint value = 0u;
            var input = new CodedInputStream(wire);
            uint tag;
            while ((tag = input.ReadTag()) != 0u)
            {
                int fieldNumber = WireFormat.GetTagFieldNumber(tag);
                WireFormat.WireType wireType = WireFormat.GetTagWireType(tag);
                if (fieldNumber == SourceMinePrivilegeCore.OreMiningLongStageSecondsField)
                {
                    if (wireType != WireFormat.WireType.Varint || seen)
                        throw new InvalidDataException("Invalid or duplicate OreMiningDetail field 50133.");
                    value = input.ReadUInt32();
                    seen = true;
                }
                else
                {
                    input.SkipLastField();
                }
            }
            return value;
        }

        internal static void WriteTierActivationCost(PrivilegeInvestmentTier tier, RechargeEventReward cost)
        {
            if (tier == null) throw new ArgumentNullException(nameof(tier));
            if (cost == null) return;
            ByteString payload = cost.ToByteString();
            using var ms = new MemoryStream(payload.Length + 16);
            using (var output = new CodedOutputStream(ms, leaveOpen: true))
            {
                output.WriteTag(SourceMinePrivilegeCore.PrivilegeTierActivationCostField, WireFormat.WireType.LengthDelimited);
                output.WriteBytes(payload);
                output.Flush();
            }
            var parsed = PrivilegeInvestmentTier.Parser.ParseFrom(ms.ToArray());
            tier.MergeFrom(parsed);
        }

        internal static bool TryReadTierActivationCost(PrivilegeInvestmentTier tier, out RechargeEventReward cost)
        {
            cost = null!;
            if (tier == null) return false;
            return TryReadTierActivationCost(tier.ToByteArray(), out cost);
        }

        internal static bool TryReadTierActivationCost(byte[] wire, out RechargeEventReward cost)
        {
            cost = null!;
            if (wire == null || wire.Length == 0) return false;
            bool seen = false;
            var input = new CodedInputStream(wire);
            uint tag;
            while ((tag = input.ReadTag()) != 0u)
            {
                int fieldNumber = WireFormat.GetTagFieldNumber(tag);
                WireFormat.WireType wireType = WireFormat.GetTagWireType(tag);
                if (fieldNumber == SourceMinePrivilegeCore.PrivilegeTierActivationCostField)
                {
                    if (wireType != WireFormat.WireType.LengthDelimited || seen)
                        throw new InvalidDataException("Invalid or duplicate PrivilegeInvestmentTier field 50134.");
                    ByteString bytes = input.ReadBytes();
                    cost = RechargeEventReward.Parser.ParseFrom(bytes);
                    seen = true;
                }
                else
                {
                    input.SkipLastField();
                }
            }
            return seen && cost != null;
        }

        internal static RechargeEventReward EffectiveTierActivationCost(PrivilegeInvestmentDetail detail, PrivilegeInvestmentTier tier)
        {
            if (tier != null && TryReadTierActivationCost(tier, out var tierCost) && tierCost != null && tierCost.Quantity > 0uL)
            {
                return tierCost;
            }
            return detail?.ActivationCost ?? throw new InvalidOperationException("缺少投资激活消耗配置");
        }
    }
}
