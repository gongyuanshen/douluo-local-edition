namespace LocalEdition.Server;

// Binds decoded projections to actual rows from this synchronous validation, never just a claimed SHA.
// The original formation audit still hashes every operation before exposing a binding.
internal static class SoulCoreContextAuditCache
{
    [ThreadStatic] private static Scope? _scope;

    internal readonly record struct VerifiedRow(OperationRecord Record, string Sha256);
    private sealed record BoundRows(SaveData Data, Dictionary<string, VerifiedRow> Rows);
    private sealed record CachedContext(string Format, string Sha256, byte[] Canonical);

    // Publish immutable projections only after the full validation succeeds; build the next scope separately.
    private sealed class CommittedPrefix(FormationReceiptAuthority authority)
    {
        internal FormationReceiptAuthority Authority { get; } = authority;
        internal readonly Dictionary<string, CachedContext> Contexts = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, string> PartnerProofs = new(StringComparer.Ordinal);
    }

    private sealed class LastScan { internal CommittedPrefix? Validated; }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FormationReceiptAuthority, LastScan> ByAuthority = new();

    internal static IDisposable? EnterRuntime(SaveData data, out Action? publish)
    {
        publish = null;
        if (data.FormationReceiptAuthority is not { } authority) return null;
        var owner = ByAuthority.GetValue(authority, static _ => new());
        var next = new CommittedPrefix(authority);
        var prior = Volatile.Read(ref owner.Validated);
        publish = () => Volatile.Write(ref owner.Validated, next);
        return _scope = new Scope(next, _scope, prior);
    }

    internal static Dictionary<string, VerifiedRow>? NewVerifiedRows(SaveData data) =>
        For(data) is null ? null : new(StringComparer.Ordinal);

    internal static IDisposable? BindVerifiedRows(SaveData data, Dictionary<string, VerifiedRow>? rows)
    {
        if (rows is null) return null;
        var scope = For(data) ?? throw new InvalidOperationException("Verified receipt bindings lost their authority scope.");
        var previous = scope.Bound;
        scope.Bound = new(data, rows);
        return new Binding(scope, previous);
    }

    internal static byte[] Frozen(SaveData data, string key, OperationRecord record, Func<OperationRecord, byte[]> decode)
    {
        if (!TryVerifiedRecord(data, key, record, out var scope, out var sha))
            return decode(record);
        var format = record.ReceiptFormat ?? throw new InvalidDataException("Verified frozen Core record is missing its format.");
        if ((scope.Prefix.Contexts.TryGetValue(key, out var cached) || scope.Prior?.Contexts.TryGetValue(key, out cached) == true) &&
            cached!.Format == format && cached.Sha256 == sha)
        {
            scope.Prefix.Contexts[key] = cached;
            return cached.Canonical;
        }
        var canonical = decode(record); // Always use the original strict full decoder on a new authenticated source.
        scope.Prefix.Contexts[key] = new(format, sha, canonical);
        return canonical;
    }

    internal static bool IsVerifiedPartnerProof(SaveData data, string key, OperationRecord record)
    {
        if (!TryVerifiedRecord(data, key, record, out var scope, out var sha) ||
            !(scope.Prefix.PartnerProofs.TryGetValue(key, out var previous) || scope.Prior?.PartnerProofs.TryGetValue(key, out previous) == true) ||
            previous != sha) return false;
        scope.Prefix.PartnerProofs[key] = sha;
        return true;
    }

    internal static void RememberPartnerProof(SaveData data, string key, OperationRecord record)
    {
        if (TryVerifiedRecord(data, key, record, out var scope, out var sha))
            scope.Prefix.PartnerProofs[key] = sha;
    }

    private static Scope? For(SaveData data) =>
        _scope is { } scope && ReferenceEquals(data.FormationReceiptAuthority, scope.Prefix.Authority) ? scope : null;

    private static bool TryVerifiedRecord(SaveData data, string key, OperationRecord record,
        out Scope scope, out string sha)
    {
        var candidate = For(data);
        if (candidate?.Bound is { } bound && ReferenceEquals(bound.Data, data) &&
            bound.Rows.TryGetValue(key, out var row) && ReferenceEquals(row.Record, record))
        {
            scope = candidate;
            sha = row.Sha256;
            return true;
        }
        scope = null!;
        sha = "";
        return false;
    }

    private sealed class Scope(CommittedPrefix prefix, Scope? enclosing = null, CommittedPrefix? prior = null) : IDisposable
    {
        internal CommittedPrefix Prefix { get; } = prefix;
        internal CommittedPrefix? Prior { get; } = prior;
        internal BoundRows? Bound;

        public void Dispose()
        {
            if (!ReferenceEquals(_scope, this) || Bound is not null)
                throw new InvalidOperationException("The audit scope must close on its owning thread after its last binding.");
            _scope = enclosing;
        }
    }

    private sealed class Binding(Scope scope, BoundRows? previous) : IDisposable
    {
        public void Dispose() => scope.Bound = previous;
    }
}
