using System.Text.Json;

namespace LocalEdition.Server;

internal static class HistoryArchiveStorage
{
    private const string Kind = "x57-social-mail-v1";
    private static readonly JsonSerializerOptions SaveJson = new() { WriteIndented = true };

    // Only the small placement list changes if other records move in the portable JSON.
    // The content payload is keyed/sorted independently of the mutable hot positions.
    internal sealed record Content(string Key, byte[] Mail, OperationRecord Operation, LegacyFormationReceipt Audit);
    internal sealed record Placement(string Key, int MailIndex, int OperationIndex, int AuditIndex);
    private sealed record Manifest(string Format, string Store, long CutoffMs, string Original,
        string Hot, string Cold, Placement[] Placements);
    internal sealed record Bundle(byte[] ManifestBytes, byte[] Hot, byte[] Cold);

    internal static Bundle SplitSocial(ReadOnlyMemory<byte> original, string identity, long cutoffMs) =>
        SplitSocialWithOptions(original, identity, cutoffMs, null);

    internal static Bundle SplitSocialWithOptions(ReadOnlyMemory<byte> original, string identity, long cutoffMs, JsonSerializerOptions? hotOptions)
    {
        hotOptions ??= SaveJson;
        var data = Read<SaveData>(original.Span, hotOptions);
        RequireIdentity(data, identity);
        if (!original.Span.SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(data, hotOptions)))
            throw new InvalidDataException("Social archive source must be the exact canonical save representation.");
        var rows = SocialMailArchiveProjection.Extract(data, cutoffMs).OrderBy(row => row.Content.Key, StringComparer.Ordinal).ToArray();
        var hot = JsonSerializer.SerializeToUtf8Bytes(data, hotOptions);
        var cold = JsonSerializer.SerializeToUtf8Bytes(rows.Select(row => row.Content).ToArray());
        var manifest = new Manifest(Kind, identity, cutoffMs, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(original.Span)),
            FormationReceiptPolicy.Hash(hot), FormationReceiptPolicy.Hash(cold), rows.Select(row => row.Placement).ToArray());
        return new(JsonSerializer.SerializeToUtf8Bytes(manifest), hot, cold);
    }

    internal static byte[] RestoreSocial(Bundle bundle, string identity, long cutoffMs, string authenticatedManifest) =>
        RestoreSocialWithOptions(bundle, identity, cutoffMs, authenticatedManifest, null);

    internal static byte[] RestoreSocialWithOptions(Bundle bundle, string identity, long cutoffMs, string authenticatedManifest, JsonSerializerOptions? hotOptions)
    {
        RequireHash(bundle.ManifestBytes, authenticatedManifest, "manifest");
        var manifest = Read<Manifest>(bundle.ManifestBytes);
        if (manifest.Format != Kind || manifest.Store != identity || manifest.CutoffMs != cutoffMs || manifest.Placements is null)
            throw new InvalidDataException("Social archive manifest has another store, cutoff or format.");
        RequireHash(bundle.Hot, manifest.Hot, "hot payload");
        RequireHash(bundle.Cold, manifest.Cold, "cold payload");
        var bodies = Read<Content[]>(bundle.Cold);
        if (bodies.Length != manifest.Placements.Length)
            throw new InvalidDataException("Social archive content and placement counts differ.");
        var rows = new (Content, Placement)[bodies.Length];
        for (var i = 0; i < bodies.Length; i++)
        {
            var body = bodies[i]; var placement = manifest.Placements[i];
            if (body.Key != placement.Key || (i > 0 && StringComparer.Ordinal.Compare(bodies[i - 1].Key, body.Key) >= 0))
                throw new InvalidDataException("Social archive content does not have one canonical placement per signed operation.");
            rows[i] = (body, placement);
        }
        hotOptions ??= SaveJson;
        var data = Read<SaveData>(bundle.Hot, hotOptions);
        RequireIdentity(data, identity);
        SocialMailArchiveProjection.Restore(data, rows, cutoffMs);
        var full = JsonSerializer.SerializeToUtf8Bytes(data, hotOptions);
        RequireHash(full, manifest.Original, "reconstructed portable snapshot");
        return full;
    }

    private static T Read<T>(ReadOnlySpan<byte> wire, JsonSerializerOptions? options = null) =>
        JsonSerializer.Deserialize<T>(wire, options) ?? throw new InvalidDataException("Social archive contains a null JSON root.");

    private static void RequireIdentity(SaveData data, string expected)
    {
        if (string.IsNullOrEmpty(expected) || FormationReceiptPolicy.Identity(data) != expected ||
            data.FormationReceiptAudit?.StoreIdentity != expected)
            throw new InvalidDataException("Social archive does not belong to the original attributed save.");
    }

    private static void RequireHash(byte[] wire, string expected, string segment)
    {
        if (FormationReceiptPolicy.Hash(wire) != expected)
            throw new InvalidDataException($"Social archive {segment} differs from its authenticated digest.");
    }

    internal static T[] Place<T>(IReadOnlyList<T> hot, (int Index, T Value)[] cold)
    {
        var full = new T[checked(hot.Count + cold.Length)];
        Array.Sort(cold, static (a, b) => a.Index.CompareTo(b.Index));
        var hi = 0;
        var ci = 0;
        for (var i = 0; i < full.Length; i++)
        {
            if (ci < cold.Length && cold[ci].Index == i) full[i] = cold[ci++].Value;
            else if (hi < hot.Count) full[i] = hot[hi++];
            else throw new InvalidDataException("Social archive contains invalid or repeated original positions.");
        }
        return full;
    }
}
