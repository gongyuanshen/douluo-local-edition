using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

internal sealed class TemporaryVipPrefixAudit(LegacyFormationReceipt[] registry, TemporaryVipPrefixAudit.Proof? prior) : IDisposable
{
    internal sealed class Proof(LegacyFormationReceipt[] rows, FrozenDictionary<int, string> digests)
    {
        internal int SharedPrefix(LegacyFormationReceipt[] current)
        {
            var length = Math.Min(rows.Length, current.Length);
            var shared = 0;
            while (shared < length && rows[shared] == current[shared]) shared++;
            return shared;
        }

        internal bool TryDigest(int count, out string? value) => digests.TryGetValue(count, out value);

        internal string? ExactHash(LegacyFormationReceipt[] current) =>
            TryDigest(current.Length, out var value) && SharedPrefix(current) == current.Length ? value : null;
    }

    // Store startup detaches the snapshot but retains its private authority instance. A cached digest
    // still requires identical prefix contents; it is not permission to skip HMAC or domain checks.
    private sealed class SourceProof { internal Proof? Value; }
    private static readonly ConditionalWeakTable<FormationReceiptAuthority, SourceProof> AuditedAuthorities = new();

    internal static Proof? SourceAuditProof(SaveData data) =>
        data.FormationReceiptAuthority is { } authority && AuditedAuthorities.TryGetValue(authority, out var source)
            ? Volatile.Read(ref source.Value) : null;

    internal static void RememberSourceAudit(SaveData data, Proof proof)
    {
        if (data.FormationReceiptAuthority is not { } authority) return;
        var source = AuditedAuthorities.GetValue(authority, static _ => new SourceProof());
        Volatile.Write(ref source.Value, proof);
    }

    private readonly int _shared = prior?.SharedPrefix(registry) ?? 0;
    private readonly Dictionary<int, string> _digests = new();
    private readonly MemoryStream _bytes = new();
    private Utf8JsonWriter? _writer;
    private int _serialized;
    private WindowsReceiptSha256? _native;
    private int _nativeBytes;
    private bool _hashedUncachedPrefix;
    private int _largestChecked;

    internal string HashAt(int count)
    {
        if (_digests.TryGetValue(count, out var cached)) return cached;
        _largestChecked = Math.Max(_largestChecked, count);
        if (prior is not null && count <= _shared && prior.TryDigest(count, out var previous))
        {
            _digests.Add(count, previous!);
            return previous!;
        }

        // Stream canonical rows without a temporary byte[] per receipt. Each proof includes
        // the closing array delimiter, but the writer stays inside the array for later prefixes.
        if (count < _serialized || count > registry.Length)
            throw new InvalidDataException("Temporary-VIP validation requested an out-of-order receipt prefix.");
        if (_writer is null)
        {
            _writer = new Utf8JsonWriter(_bytes);
            _writer.WriteStartArray();
        }
        while (_serialized < count) JsonSerializer.Serialize(_writer, registry[_serialized++]);
        _writer.Flush();
        var prefixLength = checked((int)_bytes.Length);
        string digest;
        if (OperatingSystem.IsWindows() && _hashedUncachedPrefix)
        {
            // One catch-up after the first managed digest, then only new canonical bytes.
            _native ??= new WindowsReceiptSha256();
            _native.Append(_bytes.GetBuffer().AsSpan(_nativeBytes, prefixLength - _nativeBytes));
            _nativeBytes = prefixLength;
            digest = _native.FinishArrayPrefix();
        }
        else
        {
            _bytes.WriteByte((byte)']');
            digest = Convert.ToHexString(SHA256.HashData(_bytes.GetBuffer().AsSpan(0, prefixLength + 1)));
            _bytes.SetLength(prefixLength);
            _bytes.Position = prefixLength;
        }
        _hashedUncachedPrefix = true;
        _digests.Add(count, digest);
        return digest;
    }

    internal Proof Verified() => new(registry[.._largestChecked], _digests.ToFrozenDictionary());
    public void Dispose()
    {
        if (OperatingSystem.IsWindows()) _native?.Dispose();
        _writer?.Dispose();
        _bytes.Dispose();
    }
}
