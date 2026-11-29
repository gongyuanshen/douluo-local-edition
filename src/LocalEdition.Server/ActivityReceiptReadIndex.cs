using System.Collections.Frozen;
using System.Runtime.CompilerServices;

namespace LocalEdition.Server;

// Values come from successful store-bound audits. Callers never receive a live receipt or account reference.
internal static class ActivityReceiptReadIndex
{
    private sealed record Bound<T>(FormationReceiptAudit? Audit, T Value);

    private sealed class Summary
    {
        public bool StoreOwned;
        public (ulong Buyers, long LastAt)? OpeningFund;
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

    internal static void Publish(SaveData verified) => ForAudit(verified).StoreOwned = true;

    internal static void SeedDraft(SaveData committed, SaveData draft)
    {
        var index = Summaries.GetValue(committed, _ => throw new InvalidOperationException("The committed activity receipt index was not published."));
        Summaries.Add(draft, new Summary
        {
            StoreOwned = true, OpeningFund = index.OpeningFund, MonthCards = index.MonthCards,
            VoucherCodes = index.VoucherCodes, RebateClock = index.RebateClock,
            TemporaryVipPrefixes = index.TemporaryVipPrefixes,
            SocialMailTimes = Rebind(index.SocialMailTimes, committed, draft),
            ZeroPurchase = Rebind(index.ZeroPurchase, committed, draft),
            Festival = Rebind(index.Festival, committed, draft),
            SoulToolKeys = Rebind(index.SoulToolKeys, committed, draft),
            PartnerRecovery = Rebind(index.PartnerRecovery, committed, draft)
        });
    }

    internal static void RecordOpeningFund(SaveData data, ulong buyers, long lastAt) => ForAudit(data).OpeningFund = (buyers, lastAt);
    internal static void RecordMonthCards(SaveData data, Dictionary<ulong, long> times) => ForAudit(data).MonthCards = times.ToFrozenDictionary();
    internal static void RecordVoucherCodes(SaveData data, HashSet<(ulong Owner, string CodeSha256)> codes) =>
        ForAudit(data).VoucherCodes = codes.ToFrozenSet();
    internal static void RecordRebateClock(SaveData data, Dictionary<ulong, long> times) => ForAudit(data).RebateClock = times.ToFrozenDictionary();

    internal static (ulong Buyers, long LastAt)? OpeningFund(SaveData data) => Owned(data)?.OpeningFund;
    internal static IReadOnlyDictionary<ulong, long>? MonthCards(SaveData data) => Owned(data)?.MonthCards;
    internal static IReadOnlySet<(ulong Owner, string CodeSha256)>? VoucherCodes(SaveData data) => Owned(data)?.VoucherCodes;
    internal static IReadOnlyDictionary<ulong, long>? RebateClock(SaveData data) => Owned(data)?.RebateClock;
    internal static TemporaryVipPrefixAudit.Proof? TemporaryVipPrefixes(SaveData data) => Owned(data)?.TemporaryVipPrefixes;
    internal static void RecordTemporaryVipPrefixes(SaveData data, TemporaryVipPrefixAudit.Proof proof) =>
        ForAudit(data).TemporaryVipPrefixes = proof;

    internal static void RecordSocialMailTimes(SaveData data, Dictionary<ulong, long> times) =>
        ForAudit(data).SocialMailTimes = new(data.FormationReceiptAudit, times.ToFrozenDictionary());
    internal static IReadOnlyDictionary<ulong, long>? SocialMailTimes(SaveData data) =>
        Current(Owned(data)?.SocialMailTimes, data)?.Value;

    internal static void RecordZeroPurchase(SaveData data, long lastAt, Dictionary<ulong, string> principalKeys) =>
        ForAudit(data).ZeroPurchase = new(data.FormationReceiptAudit, (lastAt, principalKeys.ToFrozenDictionary()));
    internal static (long LastAt, IReadOnlyDictionary<ulong, string> PrincipalKeys)? ZeroPurchase(SaveData data) =>
        Current(Owned(data)?.ZeroPurchase, data)?.Value;

    internal static void RecordFestival(SaveData data, Dictionary<(ulong AccountId, uint WindowId, uint OfferId), uint> counts) =>
        ForAudit(data).Festival = new(data.FormationReceiptAudit, counts.ToFrozenDictionary());
    internal static IReadOnlyDictionary<(ulong AccountId, uint WindowId, uint OfferId), uint>? Festival(SaveData data) =>
        Current(Owned(data)?.Festival, data)?.Value;

    internal static void RecordSoulToolKeys(SaveData data, Dictionary<ulong, List<string>> keys) =>
        ForAudit(data).SoulToolKeys = new(data.FormationReceiptAudit,
            keys.ToFrozenDictionary(row => row.Key, row => (IReadOnlyList<string>)row.Value.AsReadOnly()));
    internal static IReadOnlyDictionary<ulong, IReadOnlyList<string>>? SoulToolKeys(SaveData data) =>
        Current(Owned(data)?.SoulToolKeys, data)?.Value;

    internal static void RecordEquipmentKeys(SaveData data, Dictionary<string, List<string>> keys) =>
        ForAudit(data).EquipmentKeys = keys.ToFrozenDictionary(row => row.Key, row => (IReadOnlyList<string>)row.Value.AsReadOnly(), StringComparer.Ordinal);
    internal static IReadOnlyList<string> PublishedEquipmentKeys(SaveData published, ulong owner) =>
        (Owned(published)?.EquipmentKeys ?? throw new InvalidOperationException("The published root has no audited equipment key list."))
            .GetValueOrDefault(owner.ToString()) ?? [];

    internal static void RecordForbiddenShopKeys(SaveData data, Dictionary<ulong, List<string>> keys) =>
        ForAudit(data).ForbiddenShopKeys = keys.ToFrozenDictionary(row => row.Key, row => (IReadOnlyList<string>)row.Value.AsReadOnly());
    internal static IReadOnlyList<string> PublishedForbiddenShopKeys(SaveData published, ulong owner) =>
        (Owned(published)?.ForbiddenShopKeys ?? throw new InvalidOperationException("The published root lacks its forbidden shop history index."))
            .GetValueOrDefault(owner) ?? [];

    internal static void RecordHiddenLifecycleKeys(SaveData data, Dictionary<string, List<string>> keys) =>
        ForAudit(data).HiddenLifecycleKeys = keys.ToFrozenDictionary(row => row.Key, row => (IReadOnlyList<string>)row.Value.AsReadOnly(), StringComparer.Ordinal);
    internal static IReadOnlyDictionary<string, IReadOnlyList<string>> PublishedHiddenLifecycleKeys(SaveData data) =>
        Owned(data)?.HiddenLifecycleKeys ?? throw new InvalidOperationException("The published root lacks its authenticated lifecycle-key scan.");

    internal static void RecordPartnerRecovery(SaveData data, Dictionary<(ulong Owner, string TokenSha), string> used) =>
        ForAudit(data).PartnerRecovery = new(data.FormationReceiptAudit, used.ToFrozenDictionary());
    internal static IReadOnlyDictionary<(ulong Owner, string TokenSha), string>? PartnerRecovery(SaveData data) =>
        Current(Owned(data)?.PartnerRecovery, data)?.Value;

    // An accepted draft can inherit its source proof only until the next signed audit replacement.
    private static Bound<T>? Current<T>(Bound<T>? value, SaveData data) =>
        value is not null && ReferenceEquals(value.Audit, data.FormationReceiptAudit) ? value : null;

    private static Bound<T>? Rebind<T>(Bound<T>? value, SaveData committed, SaveData draft) =>
        Current(value, committed) is { } current ? new(draft.FormationReceiptAudit, current.Value) : null;

    private static Summary ForAudit(SaveData data) => Summaries.GetValue(data, _ => new Summary());
    private static Summary? Owned(SaveData data) => Summaries.TryGetValue(data, out var summary) && summary.StoreOwned ? summary : null;
}
