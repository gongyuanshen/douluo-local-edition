using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

internal sealed class VoucherVipRules
{
    internal const ulong Daily = 250, Weekly = 251;
    private static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    internal sealed record Period(ulong Activity, uint Id, DateTimeOffset Start, DateTimeOffset End, DateTimeOffset PriorStart);
    public sealed record SourceReward(uint Type, uint Id, ulong Quantity);
    public sealed record SourceRow(uint Id, uint Vip, string Gift, SourceReward[] Day, SourceReward[] Week, ulong DiamondPrice);
    public sealed record SourceTable(SourceRow[] Vip);
    internal sealed record Deal(uint TierId, uint Level, ulong Cost, ResourceRewardSummary[] Rewards);
    private readonly SourceRow[] _dayRows;
    private readonly SourceRow[] _weekRows;

    internal VoucherVipRules(Stream resource)
    {
        var source = JsonSerializer.Deserialize<SourceTable>(resource, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException("F25 VIP source table missing.");
        _weekRows = source.Vip.OrderBy(row => row.Id).ToArray();
        if (!_weekRows.Select(row => row.Id).SequenceEqual(Enumerable.Range(0, 128).Select(id => (uint)id)) ||
            _weekRows.Any(row => row.Day.Length == 0 || row.Week.Length == 0 || row.DiamondPrice == 0 ||
                                 row.Day.Concat(row.Week).Any(reward => reward.Quantity == 0)))
            throw new InvalidDataException("F25 VIP source table lost original identities or grants.");
        _dayRows = _weekRows.GroupBy(row => row.Vip).OrderBy(group => group.Key).Select(group =>
        {
            var first = group.First();
            if (group.Any(row => !row.Day.SequenceEqual(first.Day)))
                throw new InvalidDataException("F25 daily VIP rows at equal level differ; cannot apply original level de-duplication.");
            return first;
        }).ToArray();
        if (!_dayRows.Select(row => row.Vip).SequenceEqual(Enumerable.Range(0, 21).Select(id => (uint)id)))
            throw new InvalidDataException("F25 VIP levels 0–20 are incomplete.");
    }

    internal static bool Contains(ulong activity) => activity is Daily or Weekly;

    internal static Period Current(ulong activity, DateTimeOffset now)
    {
        if (!Contains(activity)) throw Reject(ResultCode.ActivityUnavailable, "未知 VIP 礼包活动。");
        var date = now.ToOffset(Beijing).Date;
        var days = activity == Weekly ? 7 : 1;
        if (activity == Weekly) date = date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
        var start = new DateTimeOffset(date, Beijing);
        var key = checked((uint)(date.Year * 10000 + date.Month * 100 + date.Day));
        return new(activity, key, start, start.AddDays(days), start.AddDays(-days));
    }

    internal Deal[] Available(ulong activity, uint previous, uint effective)
    {
        if (!Contains(activity)) throw Reject(ResultCode.ActivityUnavailable, "未知 VIP 礼包活动。");
        if (previous > 20 || effective > 20) throw new InvalidDataException("VIP level exceeds original F25 source table.");
        var daily = activity == Daily;
        if (!daily && (effective == 0 || previous > effective)) return [];
        var lower = daily ? Math.Min(previous, effective) : previous;
        return (daily ? _dayRows : _weekRows).Where(row => row.Vip >= lower && row.Vip <= effective)
            .Select(row => new Deal(checked(row.Id + 1), row.Vip, daily ? 0 : row.DiamondPrice,
                (daily ? row.Day : row.Week).Select(Reward).ToArray())).ToArray();
    }

    internal GetHomeActivityDetailResponse Project(Period period, uint previous, uint effective, ulong diamonds, IReadOnlySet<uint> claimed)
    {
        var recharge = new RechargeActivityDetail
        {
            ActivityId = period.Activity, WindowId = period.Id, Mode = RechargeActivityMode.Cumulative,
            StartsAtMs = ToWire(period.Start), EndsAtMs = ToWire(period.End), RefreshAtMs = ToWire(period.End), BusinessDay = period.Id
        };
        foreach (var deal in Available(period.Activity, previous, effective))
        {
            var used = claimed.Contains(deal.TierId);
            var row = new RechargeTierRow { TierId = deal.TierId, DailyLimit = 1, EligibleCount = 1,
                ClaimedCount = used ? 1u : 0u, Claimable = !used && diamonds >= deal.Cost };
            row.Rewards.Add(deal.Rewards.Select(reward => new ActivityConfiguredReward
                { RewardType = reward.RewardType, DefinitionId = reward.DefinitionId, Quantity = reward.Quantity }));
            recharge.Tiers.Add(Extend(row, RechargeTierRow.Parser,
                [(1003, checked((ulong)deal.Level + 1)), (1004, deal.Cost)]));
        }
        return new() { Recharge = Extend(recharge, RechargeActivityDetail.Parser, [(1003, period.Activity == Daily ? 1UL : 2UL)]) };
    }

    internal Deal Select(Period period, uint previous, uint effective, ulong diamonds, IReadOnlySet<uint> claimed, uint tier)
    {
        var deal = Available(period.Activity, previous, effective).SingleOrDefault(row => row.TierId == tier)
            ?? throw Reject(ResultCode.ActivityUnavailable, "当前 VIP 等级不符合此礼包。");
        if (claimed.Contains(tier)) throw Reject(ResultCode.ActivityUnavailable, "本期该 VIP 礼包已经领取。");
        if (diamonds < deal.Cost) throw Reject(ResultCode.ActivityResourceNotEnough, "非绑定钻石不足。");
        return deal;
    }

    private static T Extend<T>(T message, MessageParser<T> parser, (int Field, ulong Value)[] extensions) where T : IMessage<T>
    {
        using var bytes = new MemoryStream();
        message.WriteTo(bytes);
        using (var output = new CodedOutputStream(bytes, leaveOpen: true))
            foreach (var extension in extensions)
            {
                output.WriteTag(extension.Field, WireFormat.WireType.Varint);
                output.WriteUInt64(extension.Value);
            }
        return parser.ParseFrom(bytes.ToArray());
    }

    private static ResourceRewardSummary Reward(SourceReward row) => new()
        { RewardType = row.Type == 51 ? 95u : row.Type, DefinitionId = row.Id, Quantity = row.Quantity };
    private static ulong ToWire(DateTimeOffset at) => checked((ulong)at.ToUnixTimeMilliseconds());
    private static CommandRejectedException Reject(ResultCode code, string reason) => new(code, reason);
}
