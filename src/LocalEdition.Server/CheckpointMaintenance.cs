using System.Text.Json;

namespace LocalEdition.Server;

internal static class CheckpointMaintenance
{
    private const string Migrate = "--migrate-checkpoint-store";
    private const string ArchiveMail = "--archive-expired-social-mail";
    private const string Restore = "--restore-checkpoint-backup";
    private const string Prune = "--prune-checkpoint-segments";

    internal static bool TryRun(string[] args, string catalogRoot)
    {
        if (args is [Migrate, var source, var newArchive])
        {
            Activate(source, newArchive, catalogRoot);
            return true;
        }
        if (args is [ArchiveMail, var archiveSource, var archiveBackup])
        {
            ArchiveExpiredMail(archiveSource, archiveBackup, catalogRoot);
            return true;
        }
        if (args is [Restore, var input, var destination])
        {
            RestoreSingle(input, destination);
            return true;
        }
        if (args is [Prune, var primary])
        {
            UseOfflineGroup(primary, catalogRoot, (_, registry, homes) =>
            {
                if (homes.Any(home => !home.Store.UsesCheckpointStorage))
                    throw new InvalidOperationException("Prune requires an entirely activated checkpoint save group.");
                var removed = homes.Sum(home => home.Store.PruneCheckpointSegments());
                Console.WriteLine($"Removed {removed} inactive owned segment files. The complete signed active chain was reverified.");
            });
            return true;
        }
        if (args.Any(arg => arg is Migrate or ArchiveMail or Restore or Prune))
            throw new ArgumentException($"Expected {Migrate} <primary-save> <new-backup.zip>, {ArchiveMail} <primary-save> <new-backup.zip>, {Restore} <single-backup.zip> <new-directory>, or {Prune} <primary-save>.");
        return false;
    }

    internal static void RequirePortableInputsForLegacyMigration(string[] args, string configuredSave)
    {
        if (!args.Any(a => a.StartsWith("--migrate-", StringComparison.Ordinal) || a.StartsWith("--activate-", StringComparison.Ordinal))) return;
        var inputs = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal) && File.Exists(a)).ToArray();
        if (inputs.Length == 0 && File.Exists(configuredSave)) inputs = [configuredSave];
        if (inputs.Any(SaveCheckpointStorage.HasPointer))
            throw new InvalidOperationException("Legacy domain activation expects a portable complete save, not a checkpoint root. Make an offline complete backup, restore in a new directory and run the migration there.");
    }

    private static void Activate(string source, string archivePath, string catalogRoot)
    {
        archivePath = Path.GetFullPath(archivePath);
        if (!archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Checkpoint activation requires an explicitly named new ZIP backup.");
        UseOfflineGroup(source, catalogRoot, (primary, registry, homes) =>
        {
            if (homes.Any(home => home.Store.UsesCheckpointStorage))
                throw new InvalidOperationException("This save group already has a checkpoint home. Restore a portable complete group before reactivating.");
            var expected = homes.ToDictionary(home => home.Id, home => FormationReceiptPolicy.Hash(home.Store.ExportPersistedSnapshot()));
            if (registry is null)
            {
                WriteVerifiedSingleBackup(primary, archivePath, expected[1]);
                LocalStore.ActivateCheckpointStorage(primary.SavePath, expected[1]);
            }
            else
            {
                CrossSaveSet.BackupOwned(primary, archivePath, catalogRoot, verifyArchive: true);
                registry.CrossStore.PublishStorageActivation(homes.ToDictionary(home => home.Id,
                    home => new Action<string>(stage => home.Store.StageCheckpointActivation(stage, expected[home.Id]))));
            }

            VerifyPublishedHomes(homes, expected);
            Console.WriteLine($"Activated checkpoint storage for {homes.Length} home(s). Complete pre-upgrade backup: {archivePath}");
        });
    }

    private static void ArchiveExpiredMail(string source, string archivePath, string catalogRoot)
    {
        archivePath = Path.GetFullPath(archivePath);
        if (!archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Social mail archiving requires an explicitly named new ZIP backup.");
        UseOfflineGroup(source, catalogRoot, (primary, registry, homes) =>
        {
            // Every home uses one observed UTC instant, including after the verified ZIP is written.
            var cutoff = new ArchiveCutoff(TimeProvider.System.GetUtcNow());
            var expected = homes.ToDictionary(home => home.Id, home => FormationReceiptPolicy.Hash(home.Store.ExportPersistedSnapshot()));
            if (registry is null)
            {
                WriteVerifiedSingleBackup(primary, archivePath, expected[1]);
                var root = SaveCheckpointStorage.StageSocialArchiveActivation(primary.SavePath, expected[1], cutoff);
                StoreSnapshotWrite.Publish(primary.SavePath, create: false, file => file.Write(root));
            }
            else
            {
                CrossSaveSet.BackupOwned(primary, archivePath, catalogRoot, verifyArchive: true);
                registry.CrossStore.PublishStorageActivation(homes.ToDictionary(home => home.Id, home => new Action<string>(stage =>
                {
                    var root = SaveCheckpointStorage.StageSocialArchiveActivation(home.Store.SavePath, expected[home.Id], cutoff);
                    using var file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    file.Write(root);
                    file.Flush(flushToDisk: true);
                })));
            }
            VerifyPublishedHomes(homes, expected);
            Console.WriteLine($"Archived expired social mail for {homes.Length} home(s) at {cutoff.GetUtcNow():O}. Complete pre-change backup: {archivePath}");
        }, archiveMail: true);
    }

    private sealed class ArchiveCutoff(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private static void WriteVerifiedSingleBackup(LocalStore primary, string archivePath, string expected)
    {
        var pair = SaveBackupPackage.Create(primary.SavePath);
        StoreSnapshotWrite.Publish(archivePath, create: true, file => file.Write(pair));
        using var validated = SaveBackupPackage.Extract(archivePath);
        if (FormationReceiptPolicy.Hash(File.ReadAllBytes(validated.SavePath)) != expected)
            throw new InvalidDataException("The portable activation backup differs from the exact input snapshot.");
    }

    private static void VerifyPublishedHomes((uint Id, LocalStore Store)[] homes, IReadOnlyDictionary<uint, string> expected)
    {
        foreach (var home in homes)
        {
            var reopened = LocalStore.Open(home.Store.SavePath);
            if (!reopened.UsesCheckpointStorage || FormationReceiptPolicy.Hash(reopened.ExportPersistedSnapshot()) != expected[home.Id])
                throw new InvalidDataException($"Checkpoint activation changed the logical snapshot for zone {home.Id}.");
        }
    }

    private static void RequireArchivePrimary(LocalStore primary)
    {
        var activation = primary.ReadUnsettledProjection(data => data.FormationReceiptAudit?.CrossFoundation);
        if (activation is not null) RequireArchivePrimaryPath(primary.SavePath, activation.Zones);
    }

    private static void RequireArchivePrimaryPath(string supplied, IReadOnlyList<ZoneCatalogEntry> signedZones)
    {
        var full = Path.GetFullPath(supplied);
        var signedPrimary = CrossBatchJournal.Target(CrossWorldStore.DefaultPathForPrimary(full), signedZones, 1);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(full, signedPrimary, comparison))
            throw new InvalidDataException("Social mail archiving requires the signed Zone 1 primary path.");
    }

    private static void UseOfflineGroup(string source, string catalogRoot,
        Action<LocalStore, ZoneRegistry?, (uint Id, LocalStore Store)[]> operation, bool archiveMail = false)
    {
        var path = Path.GetFullPath(source);
        // Admission is read-only before creating any lease files; repeat on the leased, verified source.
        if (archiveMail) RequireArchivePrimary(LocalStore.Open(path));
        using var primaryLease = LocalStore.AcquireWriterLease(path);
        var primary = LocalStore.Open(path);
        if (archiveMail) RequireArchivePrimary(primary);
        using var leases = CrossHostWriterLeases.Acquire(primary);
        if (archiveMail)
        {
            var intent = CrossBatchJournal.IntentPath(CrossWorldStore.DefaultPathForPrimary(path));
            if (File.Exists(intent))
                throw new InvalidOperationException("Recover the pending cross-save batch before requesting social mail archiving.");
        }
        else if (CrossWorldStore.RecoverPendingBatch(primary)) primary = LocalStore.Open(path);
        var grouped = primary.ReadUnsettledProjection(data => data.FormationReceiptAudit?.CrossFoundation is not null);
        var registry = grouped ? ZoneRegistry.OpenFromPrimary(primary, TimeProvider.System, catalogRoot) : null;
        // The registry checked the signed coordinator topology against the primary under all group leases.
        if (archiveMail && registry is not null)
            RequireArchivePrimaryPath(primary.SavePath, registry.Zones.Select(zone => zone.Entry).ToArray());
        (uint, LocalStore)[] homes = registry is null ? [(1u, primary)] :
            registry.Zones.OrderBy(zone => zone.Entry.ZoneId).Select(zone => (zone.Entry.ZoneId, zone.Store)).ToArray();
        operation(primary, registry, homes);
    }

    private static void RestoreSingle(string archivePath, string destination)
    {
        var output = Path.GetFullPath(destination);
        if (Directory.Exists(output) || File.Exists(output))
            throw new IOException("Checkpoint rollback requires a fresh destination directory.");
        using var backup = SaveBackupPackage.Extract(Path.GetFullPath(archivePath));
        var store = LocalStore.Open(backup.SavePath);
        var data = store.Read();
        if (data.FormationReceiptAudit is { } audit && (audit.CrossFoundation is not null || audit.CrossHomeZone is not null))
            throw new InvalidDataException("A cross-server rollback requires --restore-cross-set and its complete archive.");

        var directory = output + ".pending-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(directory);
        var save = Path.Combine(directory, Path.GetFileName(backup.SavePath));
        if (data.PublicationState is not null)
        {
            var authority = WorldPublicationPolicy.RotateForExplicitRestore(data);
            StoreSnapshotWrite.Publish(save, create: true, file => JsonSerializer.Serialize(file, data));
            StoreSnapshotWrite.Publish(save + FormationReceiptPolicy.AuthoritySuffix, create: true,
                file => JsonSerializer.Serialize(file, authority));
        }
        else
        {
            StoreSnapshotWrite.Publish(save, create: true, file => file.Write(store.ExportPersistedSnapshot()));
            store.CopyFormationAuthorityTo(save);
        }
        _ = LocalStore.Open(save);
        Directory.Move(directory, output);
        Console.WriteLine($"Restored a portable complete save in {output}. The backup and original directory are unchanged.");
    }
}
