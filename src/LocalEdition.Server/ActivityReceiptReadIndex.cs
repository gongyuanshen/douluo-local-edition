using System.Collections.Frozen;
using System.Runtime.CompilerServices;

namespace LocalEdition.Server;

// Values come from successful store-bound audits. Callers never receive a live receipt or account reference.
internal static class ActivityReceiptReadIndex
{
    private sealed record Bound<T>(FormationReceiptAudit? Audit, T Value);
    private sealed record OpeningFundSummary(ulong Buyers, long LastAt);

    private sealed class Summary
    {
        public bool StoreOwned;
        public OpeningFundSummary? OpeningFund;
        public FrozenDictionary<ulong, long>? MonthCards;
        public FrozenSet<(ulong Owner, string CodeSha256)>? VoucherCodes;
        public FrozenDictionary<ulong, long>? RebateClock;
        public TemporaryVipPrefixAudit.Proof? TemporaryVipPrefixes;
        public Bound<IReadOnlyDictionary<ulong, long>>? SocialMailTimes;
        public Bound<(long LastAt, IReadOnlyDictionary<ulong, string> PrincipalKeys)>? ZeroPurchase;
        public Bound<IReadOnlyDictionary<(ulong AccountId, uint WindowId, uint OfferId), uint>>? Festival;
        public Bound<IReadOnlyDictionary<ulong, IReadOnlyList<string>>>? SoulToolKeys;
        public IReadOnlyDictionary<string, IReadOnlyList<string>>? EquipmentKeys;
        public IReadOnlyDictionary<string, IReadOnlyList<string>>? HiddenLifecycleKeys;
        public IReadOnlyDictionary<ulong, IReadOnlyList<string>>? ForbiddenShopKeys;
        public Bound<IReadOnlyDictionary<(ulong Owner, string TokenSha), string>>? PartnerRecovery;
    }

    private static readonly ConditionalWeakTable<SaveData, Summary> Summaries = new();

    internal static void Publish(SaveData verified) => Volatile.Write(ref ForAudit(verified).StoreOwned, true);

    internal static void SeedDraft(SaveData committed, SaveData draft)
    {
        var index = Summaries.GetValue(committed, _ => throw new InvalidOperationException("The committed activity receipt index was not published."));
        var seeded = new Summary();
        Volatile.Write(ref seeded.OpeningFund, Volatile.Read(ref index.OpeningFund));
        Volatile.Write(ref seeded.MonthCards, Volatile.Read(ref index.MonthCards));
        Volatile.Write(ref seeded.VoucherCodes, Volatile.Read(ref index.VoucherCodes));
        Volatile.Write(ref seeded.RebateClock, Volatile.Read(ref index.RebateClock));
        Volatile.Write(ref seeded.TemporaryVipPrefixes, Volatile.Read(ref index.TemporaryVipPrefixes));
        Volatile.Write(ref seeded.SocialMailTimes, Rebind(Volatile.Read(ref index.SocialMailTimes), committed, draft));
        Volatile.Write(ref seeded.ZeroPurchase, Rebind(Volatile.Read(ref index.ZeroPurchase), committed, draft));
        Volatile.Write(ref seeded.Festival, Rebind(Volatile.Read(ref index.Festival), committed, draft));
        Volatile.Write(ref seeded.SoulToolKeys, Rebind(Volatile.Read(ref index.SoulToolKeys), committed, draft));
        Volatile.Write(ref seeded.PartnerRecovery, Rebind(Volatile.Read(ref index.PartnerRecovery), committed, draft));
        Volatile.Write(ref seeded.StoreOwned, true);
        Summaries.Add(draft, seeded);
    }

    internal static void RecordOpeningFund(SaveData data, ulong buyers, long lastAt) =>
        Volatile.Write(ref ForAudit(data).OpeningFund, new OpeningFundSummary(buyers, lastAt));
    internal static void RecordMonthCards(SaveData data, Dictionary<ulong, long> times) =>
        Volatile.Write(ref ForAudit(data).MonthCards, times.ToFrozenDictionary());
    internal static void RecordVoucherCodes(SaveData data, HashSet<(ulong Owner, string CodeSha256)> codes) =>
        Volatile.Write(ref ForAudit(data).VoucherCodes, codes.ToFrozenSet());
    internal static void RecordRebateClock(SaveData data, Dictionary<ulong, long> times) =>
        Volatile.Write(ref ForAudit(data).RebateClock, times.ToFrozenDictionary());

    internal static (ulong Buyers, long LastAt)? OpeningFund(SaveData data) =>
        Owned(data) is { } s && Volatile.Read(ref s.OpeningFund) is { } v ? (v.Buyers, v.LastAt) : null;
    internal static IReadOnlyDictionary<ulong, long>? MonthCards(SaveData data) =>
        Owned(data) is { } s ? Volatile.Read(ref s.MonthCards) : null;
    internal static IReadOnlySet<(ulong Owner, string CodeSha256)>? VoucherCodes(SaveData data) =>
        Owned(data) is { } s ? Volatile.Read(ref s.VoucherCodes) : null;
    internal static IReadOnlyDictionary<ulong, long>? RebateClock(SaveData data) =>
        Owned(data) is { } s ? Volatile.Read(ref s.RebateClock) : null;
    internal static TemporaryVipPrefixAudit.Proof? TemporaryVipPrefixes(SaveData data) =>
        Owned(data) is { } s ? Volatile.Read(ref s.TemporaryVipPrefixes) : null;
    internal static void RecordTemporaryVipPrefixes(SaveData data, TemporaryVipPrefixAudit.Proof proof) =>
        Volatile.Write(ref ForAudit(data).TemporaryVipPrefixes, proof);

    internal static void RecordSocialMailTimes(SaveData data, Dictionary<ulong, long> times) =>
        Volatile.Write(ref ForAudit(data).SocialMailTimes, new(data.FormationReceiptAudit, times.ToFrozenDictionary()));
    internal static IReadOnlyDictionary<ulong, long>? SocialMailTimes(SaveData data) =>
        Owned(data) is { } s ? Current(Volatile.Read(ref s.SocialMailTimes), data)?.Value : null;

    internal static void RecordZeroPurchase(SaveData data, long lastAt, Dictionary<ulong, string> principalKeys) =>
        Volatile.Write(ref ForAudit(data).ZeroPurchase, new(data.FormationReceiptAudit, (lastAt, principalKeys.ToFrozenDictionary())));
    internal static (long LastAt, IReadOnlyDictionary<ulong, string> PrincipalKeys)? ZeroPurchase(SaveData data) =>
        Owned(data) is { } s ? Current(Volatile.Read(ref s.ZeroPurchase), data)?.Value : null;

    internal static void RecordFestival(SaveData data, Dictionary<(ulong AccountId, uint WindowId, uint OfferId), uint> counts) =>
        Volatile.Write(ref ForAudit(data).Festival, new(data.FormationReceiptAudit, counts.ToFrozenDictionary()));
    internal static IReadOnlyDictionary<(ulong AccountId, uint WindowId, uint OfferId), uint>? Festival(SaveData data) =>
        Owned(data) is { } s ? Current(Volatile.Read(ref s.Festival), data)?.Value : null;

    internal static void RecordSoulToolKeys(SaveData data, Dictionary<ulong, List<string>> keys) =>
        Volatile.Write(ref ForAudit(data).SoulToolKeys, new(data.FormationReceiptAudit,
            keys.ToFrozenDictionary(row => row.Key, row => (IReadOnlyList<string>)row.Value.AsReadOnly())));
    internal static IReadOnlyDictionary<ulong, IReadOnlyList<string>>? SoulToolKeys(SaveData data) =>
        Owned(data) is { } s ? Current(Volatile.Read(ref s.SoulToolKeys), data)?.Value : null;

    internal static void RecordEquipmentKeys(SaveData data, Dictionary<string, List<string>> keys) =>
        Volatile.Write(ref ForAudit(data).EquipmentKeys, keys.ToFrozenDictionary(row => row.Key, row => (IReadOnlyList<string>)row.Value.AsReadOnly(), StringComparer.Ordinal));
    internal static IReadOnlyList<string> PublishedEquipmentKeys(SaveData published, ulong owner) =>
        ((Owned(published) is { } s ? Volatile.Read(ref s.EquipmentKeys) : null)
            ?? throw new InvalidOperationException("The published root has no audited equipment key list."))
            .GetValueOrDefault(owner.ToString()) ?? [];

    internal static void RecordForbiddenShopKeys(SaveData data, Dictionary<ulong, List<string>> keys) =>
        Volatile.Write(ref ForAudit(data).ForbiddenShopKeys, keys.ToFrozenDictionary(row => row.Key, row => (IReadOnlyList<string>)row.Value.AsReadOnly()));
    internal static IReadOnlyList<string> PublishedForbiddenShopKeys(SaveData published, ulong owner) =>
        ((Owned(published) is { } s ? Volatile.Read(ref s.ForbiddenShopKeys) : null)
            ?? throw new InvalidOperationException("The published root lacks its forbidden shop history index."))
            .GetValueOrDefault(owner) ?? [];

    internal static void RecordHiddenLifecycleKeys(SaveData data, Dictionary<string, List<string>> keys) =>
        Volatile.Write(ref ForAudit(data).HiddenLifecycleKeys, keys.ToFrozenDictionary(row => row.Key, row => (IReadOnlyList<string>)row.Value.AsReadOnly(), StringComparer.Ordinal));
    internal static IReadOnlyDictionary<string, IReadOnlyList<string>> PublishedHiddenLifecycleKeys(SaveData data) =>
        (Owned(data) is { } s ? Volatile.Read(ref s.HiddenLifecycleKeys) : null)
            ?? throw new InvalidOperationException("The published root lacks its authenticated lifecycle-key scan.");

    internal static void RecordPartnerRecovery(SaveData data, Dictionary<(ulong Owner, string TokenSha), string> used) =>
        Volatile.Write(ref ForAudit(data).PartnerRecovery, new(data.FormationReceiptAudit, used.ToFrozenDictionary()));
    internal static IReadOnlyDictionary<(ulong Owner, string TokenSha), string>? PartnerRecovery(SaveData data) =>
        Owned(data) is { } s ? Current(Volatile.Read(ref s.PartnerRecovery), data)?.Value : null;

    // An accepted draft can inherit its source proof only until the next signed audit replacement.
    private static Bound<T>? Current<T>(Bound<T>? value, SaveData data) =>
        value is not null && ReferenceEquals(value.Audit, data.FormationReceiptAudit) ? value : null;

    private static Bound<T>? Rebind<T>(Bound<T>? value, SaveData committed, SaveData draft) =>
        Current(value, committed) is { } current ? new(draft.FormationReceiptAudit, current.Value) : null;

    private static Summary ForAudit(SaveData data) => Summaries.GetValue(data, _ => new Summary());
    private static Summary? Owned(SaveData data) =>
        Summaries.TryGetValue(data, out var summary) && Volatile.Read(ref summary.StoreOwned) ? summary : null;
}
