using System.Security.Cryptography;
using System.Text;
using DLHH.Protocol.Community.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ClaimCenterService
{
    public const string FieldFightVersion = "FF-claim-v1";

    private sealed record ClaimSource(ulong Owner, CommunityClaimReward Reward, ResourceRewardSummary[] Rewards,
        byte[] BeforeAccount, int BeforeReceiptCount, string BeforeReceiptSha256, bool FieldFight);

    internal static ByteString FieldFightEntryId(ulong owner, string sourceOperationKey) => ByteString.CopyFrom(
        SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{FieldFightVersion}/{owner}/{sourceOperationKey}"))).AsSpan(0, 16));

    internal static bool IsFieldFightNamespace(string ns) =>
        ns is FieldFightService.EventNamespace or FieldFightService.CrossEventNamespace;

    internal static void AppendFieldFight(AccountRecord account, CommunityClaimReward reward, string sourceOperationKey)
    {
        if (sourceOperationKey.Split('/') is not [var owner, var ns, var op] || !IsFieldFightNamespace(ns) ||
            owner != account.AccountId.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
            op.Length != 32 || !op.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Field claim source has no exact owner/event identity.");
        var id = FieldFightEntryId(account.AccountId, sourceOperationKey);
        if (reward.EntryId != id) throw new InvalidDataException("Field claim entry ID differs from its actual source identity.");
        ValidateReward(reward);
        if (account.ClaimCenter is { } prior && prior.Entries.Any(row => row.SourceOperationKey == sourceOperationKey || Reward(row).EntryId == id))
            throw new InvalidDataException("Field claim debt repeats an existing source or entry ID.");
        account.ClaimCenter ??= new([]);
        account.ClaimCenter.Entries.Add(new(sourceOperationKey, reward.ToByteArray(), false));
    }

    private static bool IsFieldFightKey(string key) => key.Split('/') is [_, var ns, _] && IsFieldFightNamespace(ns);
    private static string ReceiptVersion(ClaimCenterEntry[] selected) => selected.Any(row => VoucherIssueService.IsIssueKey(row.SourceOperationKey))
        ? VoucherClaimVersion : selected.Any(row => IsFieldFightKey(row.SourceOperationKey)) ? FieldFightVersion : Version;

    private static Func<OperationRecord, bool>? _extraCrossFieldClaimPredicate;
    private static Func<string, OperationRecord, FieldFightClaimSource>? _extraCrossFieldClaimResolver;

    public static void RegisterCrossFieldFightClaimSource(
        Func<OperationRecord, bool> predicate,
        Func<string, OperationRecord, FieldFightClaimSource> resolver)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(resolver);
        _extraCrossFieldClaimPredicate = predicate;
        _extraCrossFieldClaimResolver = resolver;
    }

    private static bool IsClaimSource(OperationRecord record) =>
        VoucherIssueService.IsIssue(record) || record.SourceMineEvent?.Kind == "expire" ||
        FieldFightService.IsClaimSource(record) ||
        CrossFoundationService.IsFieldFightClaimMirror(record) ||
        CrossFieldFightService.IsCrossClaimSource(record) ||
        (_extraCrossFieldClaimPredicate?.Invoke(record) ?? false);

    private static ClaimSource ResolveClaimSource(string key, OperationRecord record)
    {
        if (VoucherIssueService.IsIssue(record))
        {
            var (issue, reward) = VoucherIssueService.ReadIssue(key, record);
            return new(issue.RoleAccountId, reward, [], issue.BeforeAccount, issue.BeforeReceiptCount, issue.BeforeReceiptSha256, false);
        }
        if (IsFieldFightKey(key))
        {
            if (CrossFoundationService.IsFieldFightClaimMirror(record))
            {
                CrossFoundationService.ValidateCrossMirrorOperation(record, key, 0);
                var m = record.CrossMirrorReceipt!;
                var ff = m.FieldFightClaim!;
                var reward = CommunityClaimReward.Parser.ParseFrom(ff.RewardWire);
                if (reward.EntryId != FieldFightEntryId(m.RoleAccountId, key) || reward.Diamonds != ff.Diamonds)
                    throw new InvalidDataException("Cross field-fight mirror claim reward disagrees with source key or diamonds.");
                ResourceRewardSummary[] rewards =
                [
                    new() { RewardType = 52, DefinitionId = 0, Quantity = ff.SoulCoins },
                    new() { RewardType = 95, DefinitionId = 0, Quantity = ff.Diamonds }
                ];
                return new(m.RoleAccountId, reward, rewards, m.BeforeAccount, m.BeforeReceiptCount, m.BeforeReceiptSha256, true);
            }
            if (_extraCrossFieldClaimPredicate?.Invoke(record) == true && _extraCrossFieldClaimResolver is { } custom)
            {
                var crossField = custom(key, record);
                return new(crossField.Owner, crossField.Reward, crossField.Rewards, crossField.BeforeAccount, crossField.BeforeReceiptCount, crossField.BeforeReceiptSha256, true);
            }
            var field = CrossFieldFightService.IsCrossClaimSource(record)
                ? CrossFieldFightService.ClaimRewardSource(key, record)
                : FieldFightService.ClaimRewardSource(key, record);
            return new(field.Owner, field.Reward, field.Rewards, field.BeforeAccount, field.BeforeReceiptCount, field.BeforeReceiptSha256, true);
        }
        var mine = SourceMineService.ClaimRewardSource(key, record);
        var fact = record.SourceMineEvent!;
        return new(mine.Owner, mine.Reward, [new() { RewardType = 95, DefinitionId = 0, Quantity = mine.Reward.Diamonds }],
            fact.BeforeAccount, fact.BeforeReceiptCount, fact.BeforeReceiptSha256, false);
    }

    private static ResourceRewardSummary[] ClaimResources(SaveData data, ClaimCenterEntry[] selected)
    {
        var sums = new Dictionary<uint, ulong>();
        foreach (var entry in selected)
        {
            if (!data.Operations.TryGetValue(entry.SourceOperationKey, out var record))
                throw new InvalidDataException("Claim resource source operation was removed.");
            var source = ResolveClaimSource(entry.SourceOperationKey, record);
            if (!source.Reward.ToByteArray().AsSpan().SequenceEqual(entry.Reward))
                throw new InvalidDataException("Claim resource source reward changed.");
            foreach (var reward in source.Rewards)
            {
                if (reward.RewardType is not (52 or 95) || reward.DefinitionId != 0 || reward.Quantity == 0)
                    throw new InvalidDataException("Claim resource source has no published soul-coin/diamond mapping.");
                sums[reward.RewardType] = checked(sums.GetValueOrDefault(reward.RewardType) + reward.Quantity);
            }
        }
        return sums.OrderBy(pair => pair.Key).Select(pair => new ResourceRewardSummary
            { RewardType = pair.Key, DefinitionId = 0, Quantity = pair.Value }).ToArray();
    }

    private ExecuteRedPacketActionResponse ApplyFieldFight(SaveData data, AccountRecord account, EnterWorldResponse world,
        ClaimCenterEntry[] selected, DateTimeOffset now)
    {
        var rows = ClaimResources(data, selected);
        var diamonds = selected.Aggregate(0UL, (sum, row) => checked(sum + Reward(row).Diamonds));
        if (rows.Length != 2 || rows[0].RewardType != 52 || rows[1].RewardType != 95 || rows[1].Quantity != diamonds)
            throw new InvalidDataException("Field/mixed claim source does not produce its exact two real currencies.");
        rewards.Value.Validate(rows);
        var grant = rewards.Value.Grant(account, world, now, rows);
        MarkClaimed(account, selected);
        return new ExecuteRedPacketActionResponse { Grant = grant, ClaimedAmount = diamonds };
    }

    private static void ValidateGrantShape(string version, ExecuteRedPacketActionResponse response, ulong diamonds)
    {
        var rows = response.Grant.Rewards;
        var valid = version == Version
            ? rows.Count == 1 && rows[0] is { RewardType: 95, DefinitionId: 0 } && rows[0].Quantity == diamonds
            : rows.Count == 2 && rows[0] is { RewardType: 52, DefinitionId: 0 } && rows[0].Quantity > 0 &&
                rows[1] is { RewardType: 95, DefinitionId: 0 } && rows[1].Quantity == diamonds;
        if (!valid) throw new InvalidDataException("Claim receipt has an invalid versioned currency Grant.");
    }

    private static void ValidateClaimResourceSources(SaveData data, ClaimCenterEntry[] selected, ExecuteRedPacketActionResponse response)
    {
        var expected = ClaimResources(data, selected);
        var actual = response.Grant?.Rewards;
        if (expected.Length != (actual?.Count ?? 0) ||
            (actual is not null && !expected.Zip(actual).All(pair => pair.First.ToByteArray().AsSpan().SequenceEqual(pair.Second.ToByteArray()))))
            throw new InvalidDataException("Claim Grant currencies differ from their original signed source events.");
    }
}
