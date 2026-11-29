using System.Text.Json;
using DLHH.Protocol.Community.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ClaimCenterService
{
    public static void ValidateOperation(OperationRecord record, string key, ushort command)
    {
        if (!IsReceipt(record)) return;
        try
        {
            var fact = record.ClaimCenterTransaction;
            if (record.ReceiptFormat is not (Version or FieldFightVersion or VoucherClaimVersion) || command != 257 || fact is null ||
                fact.SourceSha256 != ClaimRulesSha(record.ReceiptFormat) ||
                fact.BeforeAccount is not { Length: > 0 } || fact.Request is not { Length: > 0 } || fact.SelectedEntryIds is not { Length: > 0 } ||
                fact.SelectedEntryIds.Any(id => id is not { Length: 16 }) || fact.SourceOperationKeys is null || fact.SourceRecordHashes is null || fact.SourceOperationKeys.Length != fact.SelectedEntryIds.Length ||
                fact.SourceRecordHashes.Length != fact.SelectedEntryIds.Length || fact.SourceRecordHashes.Any(hash => !Hex(hash)) ||
                fact.SelectedEntryIds.Select(Convert.ToHexString).Distinct().Count() != fact.SelectedEntryIds.Length ||
                fact.SourceOperationKeys.Distinct().Count() != fact.SourceOperationKeys.Length || fact.BeforeReceiptCount < 0 ||
                !Hex(fact.BeforeReceiptSha256) || !Hex(fact.AfterAccountSha256) || record.RequestSha256 != FormationReceiptPolicy.Hash(fact.Request) ||
                record.ResourceRuleVersion != BanxiaResourceCatalog.Version || record.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
                throw new InvalidDataException("Claim-center receipt lost its complete real source/request/prefix context.");
            var before = Before(fact.BeforeAccount);
            var request = ExecuteRedPacketActionRequest.Parser.ParseFrom(fact.Request);
            ValidateWire(request, fact.Request);
            var selected = Select(before, request);
            if (key != Key(before.AccountId, request.OperationId) || !SelectedMatches(selected, fact) || record.ReceiptFormat != ReceiptVersion(selected))
                throw new InvalidDataException("Claim-center receipt owner/operation/complete selected entries changed.");
            var (diamonds, vouchers) = Amounts(selected);
            var result = ExecuteRedPacketActionResponse.Parser.ParseFrom(record.Response);
            var canonical = new ExecuteRedPacketActionResponse { ClaimedAmount = diamonds, Grant = result.Grant };
            if (record.ReceiptFormat == VoucherClaimVersion)
            {
                if (vouchers == 0 || vouchers > VoucherRedemptionService.BalanceLimit ||
                    before.VoucherBalance > VoucherRedemptionService.BalanceLimit - vouchers ||
                    (result.Grant is null) != (diamonds == 0))
                    throw new InvalidDataException("Claim-center voucher receipt lost its original balance or mixed reward.");
                canonical = VoucherClaimWire.WithAmount(canonical, vouchers);
            }
            else
            {
                if (result.Grant is null) throw new InvalidDataException("Claim-center receipt missing its original Grant.");
                ValidateGrantShape(record.ReceiptFormat, result, diamonds);
            }
            if (!record.Response.AsSpan().SequenceEqual(canonical.ToByteArray()))
                throw new InvalidDataException("Claim-center receipt lost its exact response identity.");
        }
        catch (Exception error) when (error is CommandRejectedException or InvalidProtocolBufferException or JsonException or ArgumentException or OverflowException)
        { throw new InvalidDataException("Claim-center signed receipt contains invalid original input.", error); }
    }

    public static void ValidateState(SaveData data)
    {
        var audit = data.FormationReceiptAudit;
        var states = new Dictionary<ulong, ClaimCenterAccountState>();
        var sources = new Dictionary<string, (ulong Owner, ClaimCenterEntry Entry, int Index, string Hash)>();
        var seen = new HashSet<string>();
        var entryIds = new HashSet<string>();
        var sourceCount = 0;
        long last = 0;
        var registry = audit?.CurrentReceipts ?? [];
        // Source and claim facts are replayed in append order; prefix checking is O(receipts * prefix bytes).
        for (var index = 0; index < registry.Length; index++)
        {
            var entry = registry[index];
            var record = data.Operations[entry.OperationKey];
            if (IsClaimSource(record))
            {
                var original = ResolveClaimSource(entry.OperationKey, record);
                var before = Before(original.BeforeAccount);
                if (entry.Command != 0 || entry.AccountId != original.Owner || before.AccountId != original.Owner || record.CommittedAtMs < last ||
                    original.BeforeReceiptCount != index || original.BeforeReceiptSha256 != FormationReceiptPolicy.RegistryHash(registry[..index]) ||
                    entry.RecordSha256 != FormationReceiptPolicy.RecordHash(record) || !Same(before.ClaimCenter, states.GetValueOrDefault(original.Owner)))
                    throw new InvalidDataException("Claim-center expiry source owner/append order/full registry prefix changed.");
                if (VoucherIssueService.IsIssue(record))
                {
                    AppendVoucher(before, original.Reward, entry.OperationKey);
                    if (!JsonSerializer.SerializeToUtf8Bytes(before).AsSpan().SequenceEqual(record.CrossMirrorReceipt!.AfterAccount))
                        throw new InvalidDataException("Voucher delivery receipt must append one debt without changing the balance.");
                }
                else if (original.FieldFight) AppendFieldFight(before, original.Reward, entry.OperationKey);
                else Append(before, original.Reward, entry.OperationKey);
                states[original.Owner] = before.ClaimCenter!;
                var debt = before.ClaimCenter!.Entries[^1];
                if (!entryIds.Add(Convert.ToHexString(Reward(debt).EntryId.Span)))
                    throw new InvalidDataException("Claim-center deterministic entry ID collision across real source owners.");
                sources.Add(entry.OperationKey, (original.Owner, debt, index, entry.RecordSha256));
                sourceCount++;
                last = record.CommittedAtMs;
                continue;
            }
            if (!IsReceipt(record)) continue;
            ValidateOperation(record, entry.OperationKey, entry.Command);
            var fact = record.ClaimCenterTransaction!;
            var account = Before(fact.BeforeAccount);
            if (!seen.Add(entry.OperationKey) || entry.AccountId != account.AccountId || record.CommittedAtMs < last ||
                entry.RecordSha256 != FormationReceiptPolicy.RecordHash(record) || fact.BeforeReceiptCount != index ||
                fact.BeforeReceiptSha256 != FormationReceiptPolicy.RegistryHash(registry[..index]) ||
                !Same(account.ClaimCenter, states.GetValueOrDefault(account.AccountId)))
                throw new InvalidDataException("Claim-center claim owner/time/ordered source state/full registry prefix changed.");
            var selected = Select(account, ExecuteRedPacketActionRequest.Parser.ParseFrom(fact.Request));
            for (var n = 0; n < selected.Length; n++)
            {
                var row = selected[n];
                if (!sources.TryGetValue(row.SourceOperationKey, out var source) || source.Owner != account.AccountId || source.Index >= index ||
                    source.Hash != fact.SourceRecordHashes[n] || !source.Entry.Reward.AsSpan().SequenceEqual(row.Reward) ||
                    Reward(row).CreatedAtMs > checked((ulong)record.CommittedAtMs))
                    throw new InvalidDataException("Claim-center claim has no unique prior same-owner signed maturity reward.");
            }
            ValidateClaimResourceSources(data, selected, ExecuteRedPacketActionResponse.Parser.ParseFrom(record.Response));
            MarkClaimed(account, selected);
            states[account.AccountId] = account.ClaimCenter!;
            last = record.CommittedAtMs;
        }
        if (seen.Count != data.Operations.Values.Count(IsReceipt) || sourceCount != data.Operations.Values.Count(IsClaimSource) ||
            data.Accounts.Any(account => !Same(account.ClaimCenter, states.GetValueOrDefault(account.AccountId))) ||
            states.Keys.Any(owner => data.Accounts.Count(account => account.AccountId == owner) != 1))
            throw new InvalidDataException("Claim-center physical entries/claim flags differ from complete real source and257 history.");
    }

    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        FormationReceiptPolicy.Validate(data, startupAudit);
        ValidateState(data);
        foreach (var entry in data.FormationReceiptAudit?.CurrentReceipts ?? [])
        {
            var record = data.Operations[entry.OperationKey];
            if (IsReceipt(record)) _ = Reconstruct(data, record, entry.OperationKey);
        }
    }

    private ExecuteRedPacketActionResponse Reconstruct(SaveData data, OperationRecord record, string key)
    {
        ValidateOperation(record, key, 257);
        var fact = record.ClaimCenterTransaction!;
        var registry = data.FormationReceiptAudit?.CurrentReceipts ?? throw new InvalidDataException("Claim-center replay lacks signed registry.");
        if (fact.BeforeReceiptCount >= registry.Length || registry[fact.BeforeReceiptCount].OperationKey != key ||
            registry[fact.BeforeReceiptCount].RecordSha256 != FormationReceiptPolicy.RecordHash(record) ||
            fact.BeforeReceiptSha256 != FormationReceiptPolicy.RegistryHash(registry[..fact.BeforeReceiptCount]))
            throw new InvalidDataException("Claim-center replay lost exact original registry prefix.");
        var account = Before(fact.BeforeAccount);
        var world = WorldService.ReadSavedWorld(account);
        var selected = Select(account, ExecuteRedPacketActionRequest.Parser.ParseFrom(fact.Request));
        for (var index = 0; index < selected.Length; index++)
        {
            var source = RequireSource(data, account.AccountId, selected[index]);
            var matches = registry[..fact.BeforeReceiptCount].Where(row => row.OperationKey == selected[index].SourceOperationKey).ToArray();
            if (matches.Length != 1 || matches[0].AccountId != account.AccountId || matches[0].Command != 0 ||
                matches[0].RecordSha256 != fact.SourceRecordHashes[index] || FormationReceiptPolicy.RecordHash(source) != fact.SourceRecordHashes[index])
                throw new InvalidDataException("Claim-center replay source is missing/changed/cross-owner or later than the original claim.");
        }
        var at = DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs);
        var result = ApplyClaim(record.ReceiptFormat!, data, account, world, selected, at);
        account.World = world.ToByteArray();
        if (!result.ToByteArray().AsSpan().SequenceEqual(record.Response) || AccountHash(account) != fact.AfterAccountSha256)
            throw new InvalidDataException("Claim-center cannot reconstruct the complete actual original Grant/account transition.");
        return result;
    }

    private static bool SelectedMatches(ClaimCenterEntry[] selected, ClaimCenterTransaction fact) =>
        selected.Length == fact.SelectedEntryIds.Length && selected.Select(row => Reward(row).EntryId.ToByteArray()).Zip(fact.SelectedEntryIds).All(pair => pair.First.AsSpan().SequenceEqual(pair.Second)) &&
        selected.Select(row => row.SourceOperationKey).SequenceEqual(fact.SourceOperationKeys);
    private static bool Same(ClaimCenterAccountState? left, ClaimCenterAccountState? right) => JsonSerializer.Serialize(left) == JsonSerializer.Serialize(right);
    private static bool Hex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
