using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Community.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record VoucherIssueRequest(Guid BatchId, uint[] ZoneIds, ulong Amount);
public sealed record VoucherIssueZone(uint ZoneId, ulong[] Recipients);
public sealed record VoucherIssueReceipt(Guid BatchId, ulong Amount, long PublishedAtMs, VoucherIssueZone[] Zones);

public sealed class VoucherIssueService(ZoneRegistry registry)
{
    private const string Feature = "voucher-issue";
    private const string Version = "local-voucher-issue-v1";
    private const string Segment = "cross." + Feature;

    public VoucherIssueReceipt[] Receipts()
    {
        var records = registry.CrossStore.ReadProjection(data => ReceiptRecords(data).Select(DetachBatch).ToArray());
        return records.Select(ReadBatch).OrderByDescending(receipt => receipt.PublishedAtMs).ThenBy(receipt => receipt.BatchId).ToArray();
    }

    public VoucherIssueReceipt Publish(VoucherIssueRequest request)
    {
        if (request.BatchId == Guid.Empty || request.Amount is 0 or > VoucherRedemptionService.BalanceLimit ||
            request.ZoneIds is not { Length: > 0 } || request.ZoneIds.Distinct().Count() != request.ZoneIds.Length)
            throw new ArgumentException("请填写非空批次编号、无重复的区服，以及原生钱包范围内的正整数代金券数量。");
        var targets = request.ZoneIds.Order().Select(registry.RequireZone).Select(zone => (zone.Entry.ZoneId, zone.Store)).ToArray();
        var cross = registry.CrossStore;
        var batchKey = BatchKey(request.BatchId);
        lock (cross.SyncGate)
        {
            var prior = cross.ReadProjection(data => data.Operations.TryGetValue(batchKey, out var operation) ? DetachBatch(operation) : null);
            if (prior is not null)
            {
                var receipt = ReadBatch(prior);
                if (receipt.Amount != request.Amount || !receipt.Zones.Select(zone => zone.ZoneId).SequenceEqual(targets.Select(zone => zone.ZoneId)))
                    throw new CommandRejectedException(ResultCode.RequestConflict, "此发券批次编号已绑定不同金额或区服。");
                return receipt;
            }
            return cross.CommitWithZones(targets, (shared, homes) =>
            {
                var at = registry.Clock.GetUtcNow().ToUnixTimeMilliseconds();
                if (at < shared.ActivatedAtMs || homes.Values.Any(home => home.Operations.Values.Any(op => op.CommittedAtMs > at)))
                    throw new InvalidDataException("Voucher publish clock predates the selected save history.");
                var receipt = new VoucherIssueReceipt(request.BatchId, request.Amount, at, targets.Select(target =>
                    new VoucherIssueZone(target.ZoneId, homes[target.ZoneId].Accounts.Where(account => account.World is not null)
                        .Select(account => account.AccountId).Order().ToArray())).ToArray());
                var operation = cross.RecordOperation(shared, batchKey, Feature, Version, at, JsonSerializer.SerializeToUtf8Bytes(receipt));
                foreach (var zone in receipt.Zones)
                foreach (var owner in zone.Recipients)
                {
                    if (!CrossRoleKey.TryDecode(owner, out var zoneId, out _, out _) || zoneId != zone.ZoneId)
                        throw new InvalidDataException("Voucher issue encountered a role outside the locked owning zone.");
                    var home = homes[zone.ZoneId];
                    var account = WorldService.RequireAccount(home, owner);
                    var before = JsonSerializer.SerializeToUtf8Bytes(account);
                    var id = BatchId(receipt.BatchId);
                    var key = CrossFoundationService.MirrorOperationKey(owner, Feature, id);
                    var reward = ClaimCenterService.VoucherReward(owner, key, at, receipt.Amount);
                    ClaimCenterService.AppendVoucher(account, reward, key);
                    CrossFoundationService.RecordHomeMirror(home, zone.ZoneId, owner, Feature, id, batchKey,
                        operation.PayloadSha256, at, before, JsonSerializer.SerializeToUtf8Bytes(account), reward.ToByteArray());
                }
                return receipt;
            });
        }
    }

    internal static bool IsIssue(OperationRecord record) => record.CrossMirrorReceipt?.Feature == Feature;
    internal static bool IsIssueKey(string key) => key.Split('/') is [_, Segment, _];

    internal static (CrossHomeMirrorReceipt Issue, CommunityClaimReward Reward) ReadIssue(string key, OperationRecord record)
    {
        CrossFoundationService.ValidateCrossMirrorOperation(record, key, 0);
        var issue = record.CrossMirrorReceipt!;
        var reward = CommunityClaimReward.Parser.ParseFrom(record.Response);
        var amount = VoucherClaimWire.Amount(reward);
        if (!IsIssueKey(key) || !CrossRoleKey.TryDecode(issue.RoleAccountId, out var zone, out _, out _) || issue.HomeZoneId != zone ||
            record.CommittedAtMs <= 0 || amount == 0 ||
            !record.Response.AsSpan().SequenceEqual(ClaimCenterService.VoucherReward(issue.RoleAccountId, key, record.CommittedAtMs, amount).ToByteArray()))
            throw new InvalidDataException("Voucher delivery lost its role or canonical reward.");
        return (issue, reward);
    }

    internal static void ValidateCrossBatches(CrossSaveData cross, IReadOnlyDictionary<uint, SaveData> homes)
    {
        var expected = new HashSet<(uint Zone, string Key)>();
        foreach (var receipt in ReadReceipts(cross))
        {
            var shared = cross.Operations[BatchKey(receipt.BatchId)];
            foreach (var zone in receipt.Zones)
            {
                if (!homes.TryGetValue(zone.ZoneId, out var home))
                    throw new InvalidDataException("Voucher issue receipt selects a missing home zone.");
                foreach (var owner in zone.Recipients)
                {
                    var key = CrossFoundationService.MirrorOperationKey(owner, Feature, BatchId(receipt.BatchId));
                    if (!expected.Add((zone.ZoneId, key)) || !home.Operations.TryGetValue(key, out var op) || !IsIssue(op))
                        throw new InvalidDataException("Voucher batch is missing one of its frozen recipients.");
                    var (issue, reward) = ReadIssue(key, op);
                    if (issue.CrossOperationKey != shared.Key || issue.CrossOperationSha256 != shared.PayloadSha256 ||
                        issue.CommittedAtMs != receipt.PublishedAtMs || VoucherClaimWire.Amount(reward) != receipt.Amount)
                        throw new InvalidDataException("Voucher delivery differs from the signed batch.");
                }
            }
        }
        if (homes.Any(zone => zone.Value.Operations.Any(pair => IsIssue(pair.Value) && !expected.Contains((zone.Key, pair.Key)))))
            throw new InvalidDataException("Voucher delivery was not part of a frozen batch.");
    }

    private static IEnumerable<CrossOperationRecord> ReceiptRecords(CrossSaveData data) =>
        data.Operations.Values.Where(op => op.Feature == Feature || op.Key.StartsWith(Feature + "/", StringComparison.Ordinal));

    private static IEnumerable<VoucherIssueReceipt> ReadReceipts(CrossSaveData data) => ReceiptRecords(data).Select(ReadBatch);

    // The receipt parser needs only these immutable fields and a detached payload.
    private static CrossOperationRecord DetachBatch(CrossOperationRecord operation) =>
        operation with { Payload = operation.Payload.ToArray(), TourneyAudit = null };

    private static VoucherIssueReceipt ReadBatch(CrossOperationRecord record)
    {
        var receipt = JsonSerializer.Deserialize<VoucherIssueReceipt>(record.Payload);
        if (receipt is null || record.Feature != Feature || record.RuleVersion != Version || receipt.BatchId == Guid.Empty ||
            record.Key != BatchKey(receipt.BatchId) || receipt.Amount is 0 or > VoucherRedemptionService.BalanceLimit ||
            receipt.PublishedAtMs != record.CommittedAtMs || receipt.Zones is not { Length: > 0 } ||
            !receipt.Zones.Select(zone => zone.ZoneId).SequenceEqual(receipt.Zones.Select(zone => zone.ZoneId).Distinct().Order()) ||
            receipt.Zones.Any(zone => zone.ZoneId == 0 || zone.Recipients is null ||
                !zone.Recipients.SequenceEqual(zone.Recipients.Distinct().Order())) ||
            !record.Payload.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(receipt)))
            throw new InvalidDataException("Voucher issue batch receipt has noncanonical request or recipient facts.");
        return receipt;
    }

    private static string BatchId(Guid id) => id.ToString("N").ToUpperInvariant();
    private static string BatchKey(Guid id) => Feature + "/" + BatchId(id);
}
