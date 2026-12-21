#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using DLHH.Protocol.Dungeon.V1;
using Google.Protobuf;

namespace LocalEdition.PlayerActions
{
    // 对齐黄昏 5.0 DungeonStageRewardPreview.sea_trial_objective_rewards = 16（repeated DungeonRewardSummary）。
    // 4.2 生成协议将其保留为未知字段，服务端与客户端均经本类严格校验读写。
    public static class SeaTrialObjectiveRewardWire
    {
        public const int Field = 16;

        public static void Publish(DungeonStageRewardPreview preview, IReadOnlyList<DungeonRewardSummary> rewards)
        {
            if (preview == null || preview.StageId == 0)
                throw new InvalidDataException("海神试炼目标奖励预览缺少有效关卡编号。");
            if (rewards == null || rewards.Count != 3)
                throw new InvalidDataException("海神试炼目标奖励预览必须恰好包含三项奖励。");
            if (DungeonStageRewardPreview.Descriptor.FindFieldByNumber(Field) != null || Read(preview).Count != 0)
                throw new InvalidDataException("海神试炼目标奖励扩展字段已被占用或重复写入。");

            using var stream = new MemoryStream();
            using (var output = new CodedOutputStream(stream, true))
            {
                for (var i = 0; i < rewards.Count; i++)
                {
                    var reward = rewards[i];
                    if (reward == null || reward.RewardType == 0 || reward.Quantity == 0)
                        throw new InvalidDataException("海神试炼目标奖励预览包含无效奖励项。");
                    output.WriteTag(Field, WireFormat.WireType.LengthDelimited);
                    output.WriteMessage(reward);
                }
                output.Flush();
            }
            preview.MergeFrom(stream.ToArray());
        }

        public static IReadOnlyList<DungeonRewardSummary> Read(DungeonStageRewardPreview? preview)
        {
            if (preview == null) return Array.Empty<DungeonRewardSummary>();
            var list = new List<DungeonRewardSummary>();
            using (var input = new CodedInputStream(preview.ToByteArray()))
            {
                uint tag;
                while ((tag = input.ReadTag()) != 0)
                {
                    if (WireFormat.GetTagFieldNumber(tag) != Field)
                    {
                        input.SkipLastField();
                        continue;
                    }
                    if (WireFormat.GetTagWireType(tag) != WireFormat.WireType.LengthDelimited)
                        throw new InvalidDataException("海神试炼目标奖励扩展字段线型无效。");
                    var item = DungeonRewardSummary.Parser.ParseFrom(input.ReadBytes());
                    if (item.RewardType == 0 || item.Quantity == 0)
                        throw new InvalidDataException("海神试炼目标奖励扩展包含无效奖励项。");
                    list.Add(item);
                }
            }
            if (list.Count != 0 && list.Count != 3)
                throw new InvalidDataException("海神试炼动态目标奖励必须为三项有效奖励。");
            return list;
        }
    }
}
