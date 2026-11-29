using System.Text;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Community.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ClaimCenterService
{
    public const string VoucherClaimVersion = "local-voucher-claim-v1";
    private static readonly string VoucherRulesSha = FormationReceiptPolicy.Hash(Encoding.UTF8.GetBytes(VoucherClaimVersion));

    internal static CommunityClaimReward VoucherReward(ulong owner, string key, long at, ulong amount) =>
        VoucherReward(EntryId(owner, key), checked((ulong)at), amount);

    private static CommunityClaimReward VoucherReward(ByteString entryId, ulong at, ulong amount) =>
        VoucherClaimWire.WithAmount(new CommunityClaimReward
        {
            EntryId = entryId, Title = "系统发放代金券", Description = $"代金券 ×{amount}", CreatedAtMs = at
        }, amount);

    internal static void AppendVoucher(AccountRecord account, CommunityClaimReward reward, string key)
    {
        if (account.ClaimCenter is { } state && state.Entries.Any(row => row.SourceOperationKey == key || Reward(row).EntryId == reward.EntryId))
            throw new InvalidDataException("Voucher issue repeats an existing claim-center entry.");
        account.ClaimCenter ??= new([]);
        account.ClaimCenter.Entries.Add(new(key, reward.ToByteArray(), false));
    }

    private static string ClaimRulesSha(string format) => format switch
    {
        Version => SourceMineCatalog.SourceSha256,
        FieldFightVersion => FieldFightCatalog.SourceSha256,
        VoucherClaimVersion => VoucherRulesSha,
        _ => throw new InvalidDataException("Unknown claim-center receipt rules: " + format)
    };

    private ExecuteRedPacketActionResponse ApplyClaim(string format, SaveData data, AccountRecord account,
        EnterWorldResponse world, ClaimCenterEntry[] selected, DateTimeOffset now)
    {
        if (format == Version) return Apply(account, world, selected, now);
        if (format == FieldFightVersion) return ApplyFieldFight(data, account, world, selected, now);

        var (diamonds, vouchers) = Amounts(selected);
        if (vouchers > VoucherRedemptionService.BalanceLimit || account.VoucherBalance > VoucherRedemptionService.BalanceLimit - vouchers)
            throw Reject(ResultCode.ItemResourceAtLimit, "代金券余额达到上限，本次奖励未领取。");
        var rows = ClaimResources(data, selected);
        var result = new ExecuteRedPacketActionResponse { ClaimedAmount = diamonds };
        if (rows.Length != 0)
        {
            rewards.Value.Validate(rows);
            result.Grant = rewards.Value.Grant(account, world, now, rows);
        }
        account.VoucherBalance += vouchers;
        MarkClaimed(account, selected);
        return VoucherClaimWire.WithAmount(result, vouchers);
    }

    private static (ulong Diamonds, ulong Vouchers) Amounts(IEnumerable<ClaimCenterEntry> rows)
    {
        ulong diamonds = 0, vouchers = 0;
        foreach (var row in rows)
        {
            var reward = Reward(row);
            if (VoucherIssueService.IsIssueKey(row.SourceOperationKey))
            {
                var amount = VoucherClaimWire.Amount(reward);
                if (amount == 0 || !reward.Equals(VoucherReward(reward.EntryId, reward.CreatedAtMs, amount)))
                    throw new InvalidDataException("Claim-center voucher debt has noncanonical fields.");
                vouchers = checked(vouchers + amount);
            }
            else
            {
                ValidateReward(reward);
                diamonds = checked(diamonds + reward.Diamonds);
            }
        }
        return (diamonds, vouchers);
    }

    internal static (ulong Before, ulong Amount) VoucherMovement(OperationRecord record, string key)
    {
        ValidateOperation(record, key, 257);
        return (Before(record.ClaimCenterTransaction!.BeforeAccount).VoucherBalance,
            VoucherClaimWire.Amount(ExecuteRedPacketActionResponse.Parser.ParseFrom(record.Response)));
    }
}
