using DLHH.Protocol.GroupDup.V1;

namespace LocalEdition.Server;

public sealed record SoulCoreGroupDupCurrencyProof(string Rule, string SourceSha256, int AwardCount, string AwardReceiptsSha256, ulong Balance);

internal static class SoulCoreMigrationGroupDupProof
{
    internal const string Kind = "BackedLocalGroupDupCurrencyMigrationV1";
    internal const string Rule = "soul-core-local-group-dup-wallet-87-v1";

    private sealed class Ledger
    {
        internal readonly List<LegacyFormationReceipt> Awards = [];
        internal ulong Balance;
        internal SoulCoreGroupDupCurrencyProof? Proof() => Awards.Count == 0 ? null :
            new(Rule, GroupDupCatalog.SourceSha256, Awards.Count, FormationReceiptPolicy.RegistryHash(Awards.ToArray()), Balance);
    }

    // The caller verifies the original GroupDup source execution and Formation registry before deriving this proof.
    // A null cutoff is this migration's current snapshot; cold source replay stops at the actual Initialize operation.
    internal static Dictionary<ulong, SoulCoreGroupDupCurrencyProof?> Rebuild(SaveData data, IReadOnlyDictionary<ulong, string?> cutoffs)
    {
        var open = cutoffs.Keys.ToDictionary(owner => owner, _ => new Ledger());
        var stops = cutoffs.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Value!, pair => pair.Key, StringComparer.Ordinal);
        var verified = new Dictionary<ulong, SoulCoreGroupDupCurrencyProof?>();
        foreach (var row in data.FormationReceiptAudit!.CurrentReceipts)
        {
            if (open.Count == 0) break;
            if (stops.TryGetValue(row.OperationKey, out var owner))
            {
                if (row.AccountId != owner || !open.Remove(owner, out var ledger))
                    throw new InvalidDataException("SoulCore GroupDup carryover lost its exact authenticated activation boundary.");
                verified.Add(owner, ledger.Proof());
                continue;
            }
            var operation = data.Operations[row.OperationKey];
            if (operation.GroupDupCrossSettlement is { } cross && open.ContainsKey(row.AccountId) &&
                cross.Personal.BeforeCurrency != cross.Personal.AfterCurrency)
                throw new InvalidDataException($"SoulCore role {row.AccountId} has cross GroupDup currency 87; a complete authenticated cross-save-set migration is required.");
            if (operation.GroupDupReceipt is not { } local) continue;
            // A local pair is one operation under the captain; the participant map owns each currency delta.
            foreach (var (recipient, fact) in local.Participants)
            {
                if (!open.TryGetValue(recipient, out var ledger)) continue;
                var award = GroupDupSettlement.Parser.ParseFrom(fact.Settlement);
                var delta = checked((ulong)award.BaseCurrency + award.BonusCurrency);
                if (award.PlayerId != recipient || fact.BeforeCurrency != ledger.Balance ||
                    checked(fact.BeforeCurrency + delta) != fact.AfterCurrency)
                    throw new InvalidDataException($"SoulCore role {recipient} has an unexplained GroupDup currency 87 balance before or after {row.OperationKey}.");
                ledger.Balance = fact.AfterCurrency;
                if (delta != 0) ledger.Awards.Add(row);
            }
        }
        foreach (var (owner, ledger) in open)
        {
            if (cutoffs[owner] is not null) throw new InvalidDataException("SoulCore GroupDup carryover initialization is not in the authenticated registry.");
            verified.Add(owner, ledger.Proof());
        }
        return verified;
    }
}
