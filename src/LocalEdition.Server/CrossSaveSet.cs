using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

// Offline operations use a complete set: the coordinator, every home save,
// and each independent authority. Old single-store ZIPs stay unchanged.
internal static class CrossSaveSet
{
    private const string Manifest = "cross-save-set.json";
    private const string Version = "cross-save-set-v1";
    private sealed record FilePin(string Path, long Bytes, string Sha256);
    private sealed record Index(string Version, string Primary, FilePin[] Files);
    private sealed record RestoreReplayProof(PeakArenaService.VerifiedBattleSources? Peak,
        CrossDragonLegendService.VerifiedBattleSources? Dragon);

    internal static bool TryRun(string[] args, string catalogRoot)
    {
        if (args is [CrossGroupDupArchiveMaintenance.Command, var primaryPath, var expectedSharedSha, var freshZip])
        {
            var moved = CrossGroupDupArchiveMaintenance.ApplyWindows(primaryPath, expectedSharedSha, freshZip, catalogRoot);
            Console.WriteLine($"Cross-groupdup archive moved {moved} settled room(s); verified backup: {freshZip}");
            return true;
        }
        if (args.Contains(CrossGroupDupArchiveMaintenance.Command, StringComparer.Ordinal))
            throw new ArgumentException("Expected --archive-settled-cross-groupdup <explicit-primary> <expected-uppercase-shared-sha256> <new-zip>.");
        if (args is [var backup, var primary, var zip] && backup == "--backup-cross-set")
        {
            Backup(primary, zip, catalogRoot);
            return true;
        }
        if (args is [var restore, var package, var freshParent] && restore == "--restore-cross-set")
        {
            Restore(package, freshParent, catalogRoot);
            return true;
        }
        if (args.Any(x => x is "--backup-cross-set" or "--restore-cross-set"))
            throw new ArgumentException("Expected --backup-cross-set <explicit-primary> <new-zip> or --restore-cross-set <zip> <new-empty-save-directory>.");
        return false;
    }

    internal static void Backup(string primaryPath, string archivePath, string catalogRoot)
    {
        var primary = Path.GetFullPath(primaryPath);
        using var primaryLease = LocalStore.AcquireWriterLease(primary);
        var store = LocalStore.Open(primary);
        using var leases = CrossHostWriterLeases.Acquire(store);
        BackupOwned(store, archivePath, catalogRoot);
    }

    // Offline callers already holding every writer lease can include this archive in their operation.
    internal static void BackupOwned(LocalStore store, string archivePath, string catalogRoot, bool verifyArchive = false) =>
        BackupOwned(store, archivePath, catalogRoot, verifyArchive, writeThrough: false);

    internal static void BackupDurableOwned(LocalStore store, string archivePath, string catalogRoot) =>
        BackupOwned(store, archivePath, catalogRoot, verifyArchive: true, writeThrough: true);

    internal static void BackupHistoryGroupOwned(LocalStore store, string archivePath, string catalogRoot, ZoneRegistry registry)
    {
        if (!ReferenceEquals(registry.RequireZone(1).Store, store))
            throw new InvalidOperationException("History backup must reuse the leased registry that owns this primary.");
        BackupOwned(store, archivePath, catalogRoot, verifyArchive: true, writeThrough: OperatingSystem.IsWindows(), openedRegistry: registry);
    }

    private static void BackupOwned(LocalStore store, string archivePath, string catalogRoot, bool verifyArchive, bool writeThrough, ZoneRegistry? openedRegistry = null)
    {
        var primary = store.SavePath;
        var archive = Path.GetFullPath(archivePath);
        var (registry, _) = Validate(store, catalogRoot, openedRegistry: openedRegistry);
        var root = Path.GetDirectoryName(primary)!;
        var set = new List<FilePin>();
        var pending = archive + ".pending-" + Guid.NewGuid().ToString("N");
        var owned = false;
        try
        {
            using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                owned = true;
                using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                {
                    foreach (var (path, home) in RequiredFiles(registry))
                    {
                        var relative = Relative(root, path);
                        var local = Local(root, relative);
                        if (home is null)
                        {
                            zip.CreateEntryFromFile(local, relative, CompressionLevel.Fastest);
                            set.Add(new(relative, new FileInfo(local).Length, Sha(local)));
                            continue;
                        }
                        // A live home path may point at a checkpoint. The portable archive pins the
                        // complete logical JSON written to the ZIP, never a machine-local pointer.
                        var snapshot = home.ExportPersistedSnapshot();
                        using var target = zip.CreateEntry(relative, CompressionLevel.Fastest).Open();
                        target.Write(snapshot);
                        set.Add(new(relative, snapshot.LongLength, Convert.ToHexString(SHA256.HashData(snapshot))));
                    }
                    using var stream = zip.CreateEntry(Manifest, CompressionLevel.Fastest).Open();
                    JsonSerializer.Serialize(stream, new Index(Version, Relative(root, primary), set.ToArray()));
                }
                output.Flush(flushToDisk: true);
                if (verifyArchive) VerifyArchive(output, Relative(root, primary), set);
            }
            StoreSnapshotWrite.PublishNew(pending, archive, writeThrough);
        }
        catch (Exception error)
        {
            if (owned) StoreSnapshotWrite.DeleteAfterFailure(pending, error);
            throw;
        }
    }

    private static void VerifyArchive(Stream output, string primary, IReadOnlyList<FilePin> expected)
    {
        output.Position = 0;
        using var archive = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true);
        using var manifest = (archive.GetEntry(Manifest) ?? throw new InvalidDataException("Written backup has no manifest.")).Open();
        var actual = JsonSerializer.Deserialize<Index>(manifest);
        if (actual?.Version != Version || actual.Primary != primary || actual.Files is null ||
            !actual.Files.SequenceEqual(expected) || archive.Entries.Count != expected.Count + 1)
            throw new InvalidDataException("Written backup manifest differs from the verified input group.");
        foreach (var pin in expected)
        {
            var entry = archive.GetEntry(pin.Path) ?? throw new InvalidDataException("Written backup lost " + pin.Path);
            using var input = entry.Open();
            if (entry.Length != pin.Bytes || Convert.ToHexString(SHA256.HashData(input)) != pin.Sha256)
                throw new InvalidDataException("Written backup does not match the verified input: " + pin.Path);
        }
    }

    internal static void Restore(string archivePath, string destination, string catalogRoot)
    {
        var root = Path.GetFullPath(destination);
        if (Directory.Exists(root) || File.Exists(root))
            throw new IOException("Cross restore requires a fresh directory. It will not overwrite an existing save set.");
        var pending = root + ".pending-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(pending);
        try
        {
            using (var zip = ZipFile.OpenRead(archivePath))
            {
                if (zip.Entries.Count < 7 || zip.Entries.GroupBy(x => x.FullName, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1))
                    throw new InvalidDataException("Incomplete cross ZIP or duplicate entry names.");
                using var manifest = (zip.GetEntry(Manifest) ?? throw new InvalidDataException("Missing cross backup manifest.")).Open();
                var index = JsonSerializer.Deserialize<Index>(manifest);
                if (index?.Version != Version || index.Files is null || index.Files.Length + 1 != zip.Entries.Count ||
                    index.Files.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != index.Files.Length ||
                    index.Primary.Contains('/') || !index.Files.Any(f => f.Path == index.Primary))
                    throw new InvalidDataException("Cross backup manifest has invalid topology.");
                foreach (var pin in index.Files)
                {
                    var entry = zip.GetEntry(pin.Path) ?? throw new InvalidDataException("Missing cross backup input: " + pin.Path);
                    if (pin.Bytes < 1 || entry.Length != pin.Bytes) throw new InvalidDataException("Incorrect cross backup entry size: " + pin.Path);
                    var target = Local(pending, pin.Path);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    using (var input = entry.Open()) { input.CopyTo(output); output.Flush(flushToDisk: true); }
                    if (Sha(target) != pin.Sha256) throw new InvalidDataException("Cross backup entry SHA changed: " + pin.Path);
                }
                var (registry, battleProof) = Validate(LocalStore.Open(Local(pending, index.Primary)), catalogRoot, restoreAudit: true);
                var exact = RequiredFiles(registry).Select(file => Relative(pending, file.Path)).ToHashSet(StringComparer.Ordinal);
                if (!exact.SetEquals(index.Files.Select(f => f.Path)))
                    throw new InvalidDataException("Archive entries differ from the validated signed topology.");
                foreach (var home in registry.Zones)
                {
                    var restored = home.Store.Read();
                    if (restored.PublicationState is null) continue;
                    var nextAuthority = WorldPublicationPolicy.RotateForExplicitRestore(restored);
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(restored);
                    _ = LocalStore.ValidateSnapshot(bytes, nextAuthority, requireAuthority: true);
                    File.WriteAllBytes(home.Store.SavePath, bytes);
                    File.WriteAllBytes(home.Store.SavePath + FormationReceiptPolicy.AuthoritySuffix, JsonSerializer.SerializeToUtf8Bytes(nextAuthority));
                }
                _ = Validate(LocalStore.Open(Local(pending, index.Primary)), catalogRoot, restoreAudit: true, prior: battleProof);
            }
            Directory.Move(pending, root);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // Retain a failed operator-specified restore's exact forensic
            // staging directory; no live or pre-existing store was changed.
            throw new IOException("Cross restore did not publish; isolated input was staged at " + pending, error);
        }
    }

    private static (ZoneRegistry Registry, RestoreReplayProof? Proof) Validate(LocalStore store, string catalogRoot,
        bool restoreAudit = false, RestoreReplayProof? prior = null, ZoneRegistry? openedRegistry = null)
    {
        var registry = openedRegistry ?? ZoneRegistry.OpenFromPrimary(store, TimeProvider.System, catalogRoot);
        var primary = registry.RequireZone(1).Worlds;
        CrossDragonLegendService.VerifiedBattleSources? dragon = null;
        if (restoreAudit)
            dragon = primary.CrossFoundation.ValidateSourceReceiptsForRestore(store.Read(), prior?.Dragon);
        else
            primary.CrossFoundation.ValidateSourceReceipts(store.Read());
        primary.DragonTreasure.ValidateSourceReceipts(store.Read());
        if (restoreAudit)
            return (registry, new RestoreReplayProof(registry.Tourney.ValidateSourcesForRestore(prior?.Peak), dragon));
        registry.Tourney.ValidateSources();
        return (registry, null);
    }

    private static IEnumerable<(string Path, LocalStore? Home)> RequiredFiles(ZoneRegistry registry)
    {
        yield return (registry.CrossStore.SavePath, null);
        yield return (registry.CrossStore.SavePath + CrossWorldStore.AuthoritySuffix, null);
        foreach (var path in registry.CrossStore.ReadArchiveFiles())
            yield return (path, null);
        foreach (var zone in registry.Zones)
        {
            yield return (zone.Store.SavePath, zone.Store);
            yield return (zone.Store.SavePath + FormationReceiptPolicy.AuthoritySuffix, null);
        }
    }

    private static string Relative(string root, string file) => Path.GetRelativePath(root, file).Replace('\\', '/');
    private static string Local(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.IndexOfAny(['\\', ':']) >= 0 ||
            relative.Split('/').Any(x => x.Length == 0 || x is "." or ".."))
            throw new InvalidDataException("Invalid cross backup path: " + relative);
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (Relative(root, full) != relative) throw new InvalidDataException("Invalid cross backup path: " + relative);
        return full;
    }

    private static string Sha(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }
}
