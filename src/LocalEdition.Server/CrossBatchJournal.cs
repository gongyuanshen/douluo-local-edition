using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalEdition.Server;

internal static class CrossBatchJournal
{
    internal static string IntentPath(string sharedPath) => sharedPath + ".batch-intent";
    private const string V1 = "cross-batch-intent-v1";
    private const string V2 = "cross-batch-intent-v2";
    private sealed record Entry(uint ZoneId, string Before, string After);
    private sealed record Intent(string Id, Entry[] Entries, string Signature,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Version = null);

    internal static void Publish(string sharedPath, IReadOnlyList<ZoneCatalogEntry> zones, CrossReceiptAuthority authority,
        IReadOnlyDictionary<uint, Action<string>> writers, CrossGroupDupArchiveSegment[]? archive)
    {
        var intentPath = IntentPath(sharedPath);
        if (File.Exists(intentPath)) throw new InvalidDataException("Prior shared transaction still requires recovery.");
        var id = Guid.NewGuid().ToString("N");
        var pendingIntent = intentPath + "." + id;
        var owned = new List<string>();
        var entries = new List<Entry>();
        var publishStarted = false;
        var usesCheckpoint = false;
        try
        {
            foreach (var zoneId in writers.Keys.OrderBy(id => id == 0 ? uint.MaxValue : id))
            {
                var target = Target(sharedPath, zones, zoneId);
                var stage = Stage(target, id);
                owned.Add(stage);
                var before = Hash(target);
                writers[zoneId](stage);
                entries.Add(new Entry(zoneId, before, Hash(stage)));
                usesCheckpoint |= zoneId != 0 && SaveCheckpointStorage.HasPointer(stage);
            }

            var next = new Intent(id, entries.ToArray(), "", usesCheckpoint ? V2 : null);
            next = next with { Signature = Sign(authority.SigningKey, next) };
            using (var file = new FileStream(pendingIntent, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, next);
                file.Flush(flushToDisk: true);
            }
            File.Move(pendingIntent, intentPath);
            publishStarted = true;
            // Every new attachment was verified by its stage writer. Restart cannot rely on that in-process proof.
            Complete(sharedPath, zones, authority, archive, recovering: false);
        }
        finally
        {
            if (!publishStarted)
                foreach (var path in owned)
                    if (File.Exists(path)) File.Delete(path);
            if (File.Exists(pendingIntent)) File.Delete(pendingIntent);
        }
    }

    internal static void Recover(string sharedPath, IReadOnlyList<ZoneCatalogEntry> zones, CrossReceiptAuthority authority,
        CrossGroupDupArchiveSegment[]? archive) => Complete(sharedPath, zones, authority, archive, recovering: true);

    internal static void RequireAuthenticatedIntent(string sharedPath, CrossReceiptAuthority authority) =>
        _ = ReadAuthenticatedIntent(IntentPath(sharedPath), authority);

    private static void Complete(string sharedPath, IReadOnlyList<ZoneCatalogEntry> zones, CrossReceiptAuthority authority,
        CrossGroupDupArchiveSegment[]? archive, bool recovering)
    {
        var intentPath = IntentPath(sharedPath);
        var intent = ReadAuthenticatedIntent(intentPath, authority);

        // Check every input before replacing any further file.
        var choices = intent.Entries.Select(entry =>
        {
            var target = Target(sharedPath, zones, entry.ZoneId);
            var stage = Stage(target, intent.Id);
            var current = Hash(target);
            var publish = current != entry.After;
            if ((publish && current != entry.Before) ||
                ((publish || File.Exists(stage)) && (!File.Exists(stage) || Hash(stage) != entry.After)))
                throw new InvalidDataException("Cross-batch snapshot bytes disagree with the signed intent: " + entry.ZoneId);
            var after = publish ? stage : target;
            return (entry.ZoneId, target, stage, publish, after,
                Pointer: entry.ZoneId != 0 && SaveCheckpointStorage.HasPointer(after));
        }).ToArray();

        if ((intent.Version == V2) != choices.Any(c => c.Pointer))
            throw new InvalidDataException("Cross-batch intent version does not match its staged checkpoint roots.");

        CrossSaveData? sharedAfter = null;
        CrossGroupDupArchiveStorage? stagedArchive = null;
        if (recovering || archive is not null)
        {
            sharedAfter = JsonSerializer.Deserialize<CrossSaveData>(File.ReadAllBytes(choices[^1].after))
                ?? throw new InvalidDataException("The staged cross-store snapshot is null.");
            CrossWorldStore.ValidateSnapshot(sharedAfter, authority);
            if (!zones.SequenceEqual(sharedAfter.Zones) ||
                !(sharedAfter.GroupDupArchive ?? []).SequenceEqual(archive ?? []))
                throw new InvalidDataException("The staged cross-store zone catalog or archive head differs from this save set.");

            // Resolve from the real shared path, not the temporary root's name. Check before any target moves.
            if (recovering && archive is not null) stagedArchive = CrossGroupDupArchiveStorage.Read(sharedPath, sharedAfter);
            else CrossGroupDupArchiveStorage.VerifyFiles(sharedPath, sharedAfter);
        }

        if (recovering && (intent.Version == V2 || stagedArchive is not null))
        {
            var shared = sharedAfter!;
            var stagedHomes = choices.Where(c => c.ZoneId != 0).ToDictionary(c => c.ZoneId);
            var homes = new Dictionary<uint, SaveData>();
            // Previously archived mirrors may belong to homes untouched by this intent.
            foreach (var zoneId in stagedArchive is null ? stagedHomes.Keys.AsEnumerable() : zones.Select(zone => zone.ZoneId))
            {
                var target = Target(sharedPath, zones, zoneId);
                var after = stagedHomes.TryGetValue(zoneId, out var staged) ? staged.after : target;
                var homeAuthority = FormationReceiptPolicy.LoadAuthority(target)
                    ?? throw new InvalidDataException("Cross-batch home authority is absent: " + zoneId);
                var bytes = SaveCheckpointStorage.HasPointer(after)
                    ? SaveCheckpointStorage.ValidatePublishedRoot(target, after, homeAuthority)
                    : File.ReadAllBytes(after);
                var home = LocalStore.ValidateSnapshot(bytes, homeAuthority, requireAuthority: true);
                homes.Add(zoneId, home);
                if (zoneId == 1u)
                {
                    var activation = home.FormationReceiptAudit?.CrossFoundation;
                    if (activation is null || FormationReceiptPolicy.Identity(home) != shared.PrimaryStoreIdentity ||
                        activation.CrossStoreIdentity != shared.CrossStoreIdentity || !activation.Zones.SequenceEqual(shared.Zones))
                        throw new InvalidDataException("The staged primary home belongs to a different cross save set.");
                    if (home.FormationReceiptAudit?.DragonTreasureRank != shared.DragonTreasureRank)
                        throw new InvalidDataException("The staged primary rank activation differs from the shared save.");
                }
                else
                {
                    CrossFoundationMigration.RequireHomeZoneBinding(home, zoneId, shared);
                    if (home.FormationReceiptAudit?.DragonTreasureRank?.AtMs != shared.DragonTreasureRank?.AtMs)
                        throw new InvalidDataException("The staged secondary rank activation differs from the shared save: " + zoneId);
                }
            }
            if (stagedArchive is not null) CrossGroupDupService.ValidateCrossStore(shared, homes, stagedArchive);
        }

        foreach (var (_, target, stage, publish, _, _) in choices)
        {
            // Source and destination share a directory. Rename with replacement
            // rather than ReplaceFile's multi-step remove/rename behavior.
            if (publish) StoreWriteRetry.ContinueBatch(() => File.Move(stage, target, overwrite: true));
            else if (File.Exists(stage)) File.Delete(stage);
        }
        File.Delete(intentPath);
    }

    private static string Stage(string target, string id) => $"{target}.cross-next-{id}";

    private static Intent ReadAuthenticatedIntent(string intentPath, CrossReceiptAuthority authority)
    {
        var intent = JsonSerializer.Deserialize<Intent>(File.ReadAllBytes(intentPath))
            ?? throw new InvalidDataException("Cross-batch intent is absent.");
        if (intent.Version is not (null or V2) || !Guid.TryParseExact(intent.Id, "N", out _) || intent.Signature is not { Length: 64 } ||
            !intent.Signature.All(char.IsAsciiHexDigit) || !CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(intent.Signature), Convert.FromHexString(Sign(authority.SigningKey, intent))) ||
            intent.Entries is not { Length: >= 2 } || intent.Entries.Any(static entry => entry is null) ||
            intent.Entries[^1].ZoneId != 0 || intent.Entries.Select(e => e.ZoneId).Distinct().Count() != intent.Entries.Length)
            throw new InvalidDataException("Cross-batch intent has invalid identity, entries or signature.");
        return intent;
    }

    internal static string Target(string sharedPath, IReadOnlyList<ZoneCatalogEntry> zones, uint zoneId)
    {
        if (zoneId == 0) return sharedPath;
        var folder = Path.GetDirectoryName(sharedPath)!;
        var zone = zones.SingleOrDefault(z => z.ZoneId == zoneId)
            ?? throw new InvalidDataException($"Cross batch includes an unregistered zone: {zoneId}.");
        var full = Path.GetFullPath(Path.Combine(folder, zone.RelativeSavePath));
        var relative = Path.GetRelativePath(folder, full);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            full.Equals(sharedPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Cross-batch target escapes the activated save directory.");
        return full;
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string Sign(byte[] key, Intent intent) =>
        Convert.ToHexString(HMACSHA256.HashData(key, JsonSerializer.SerializeToUtf8Bytes(intent with { Signature = intent.Version ?? V1 })));
}
