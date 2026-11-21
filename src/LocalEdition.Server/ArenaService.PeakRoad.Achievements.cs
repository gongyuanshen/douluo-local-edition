using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    private (ExecuteFeatureActionResponse Response, PeakRoadAchievement Fact) PeakClaim(SaveData data, AccountRecord owner, EnterWorldResponse world,
        PeakRoadPeriodState? state, uint threshold, DateTimeOffset now, int? sourcePrefix = null)
    {
        if (!PeakRules.Achievements.TryGetValue(threshold, out var reward))
            throw Reject(ResultCode.BadPayload, "巅峰之路成就档位不存在。");
        if (PeakClaimed(data, owner.AccountId, sourcePrefix).Contains(threshold))
            throw Reject(ResultCode.ShopPurchaseLimit, "巅峰之路该成就已经领取。");
        var highest = PeakHighest(data, owner.AccountId, state, now, sourcePrefix);
        if (highest < threshold) throw Reject(ResultCode.ActivityUnavailable, "巅峰之路历史最高赏金未达到档位。");
        var before = world.ToByteArray();
        var grant = _rewards.Grant(owner, world, now, reward);
        var reply = new ExecuteFeatureActionResponse
        {
            Grant = grant,
            ResultJson = ByteString.CopyFrom(PeakBytes(new
            {
                activity_state = state?.Players.ContainsKey(owner.AccountId) == true ? "active" : "closed",
                server_time = now.ToUnixTimeSeconds(), mode = PeakRoadFeature, action = "claim-reward", result_id = PeakId(threshold),
                claimed_rewards = reward.Select(PeakReward), projection = PeakProjection(data, owner.AccountId, world, new("score-rewards"),
                    now, state, sourcePrefix, threshold)
            }))
        };
        return (reply, new(threshold, highest, before, Hash(world.ToByteArray())));
    }

    private static uint PeakHighest(SaveData data, ulong owner, PeakRoadPeriodState? current, DateTimeOffset now, int? prefix)
    {
        var highest = PeakHighInPeriod(current, owner, now);
        foreach (var row in PeakEntries(data, prefix).Where(row => row.Command == 0))
        {
            var open = data.Operations[row.OperationKey].PeakRoadReceipt?.Opening;
            if (open is null || open.Period == current?.Opening.Period || open.ObservedAtMs > now.ToUnixTimeMilliseconds() ||
                !open.Roles.Any(role => role.Id == owner)) continue;
            var state = BuildPeak(data, open, prefix);
            highest = Math.Max(highest, PeakHighInPeriod(state, owner, now));
        }
        return highest;
    }

    private static uint PeakHighInPeriod(PeakRoadPeriodState? state, ulong owner, DateTimeOffset now) =>
        state?.Players.GetValueOrDefault(owner) is { } player ?
            Math.Max(player.HighestTotal, player.Total(PeakRoadRules.FixedAccrual(state.Opening.Period, now))) : 0;

    private static HashSet<uint> PeakClaimed(SaveData data, ulong owner, int? prefix) =>
        PeakEntries(data, prefix).Where(row => row.Command == PeakRoadCommand && row.AccountId == owner)
            .Select(row => data.Operations[row.OperationKey].PeakRoadReceipt?.Achievement).OfType<PeakRoadAchievement>()
            .Select(row => row.Threshold).ToHashSet();

    private object[] PeakAchievementRows(SaveData data, ulong owner, uint highest, int? prefix, uint claimedNow)
    {
        var claimed = PeakClaimed(data, owner, prefix);
        return PeakRules.Achievements.Select(pair => new
        {
            id = PeakId(pair.Key), condition = pair.Key,
            state = pair.Key == claimedNow || claimed.Contains(pair.Key) ? "claimed" : pair.Key <= highest ? "claimable" : "locked",
            grants = pair.Value.Select(PeakReward)
        }).Cast<object>().ToArray();
    }
}
