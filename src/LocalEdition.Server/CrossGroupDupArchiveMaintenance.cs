using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace LocalEdition.Server;

internal static class CrossGroupDupArchiveMaintenance
{
    internal const string Command = "--archive-settled-cross-groupdup";

    internal static int ApplyWindows(string primaryPath, string expectedSharedSha, string backupPath, string catalogRoot)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The cross-groupdup archive command requires a local fixed NTFS volume on Windows.");
        if (expectedSharedSha is not { Length: 64 } || !expectedSharedSha.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F'))
            throw new ArgumentException("Cross-groupdup archive requires a 64-digit uppercase shared SHA256.");
        if (!Path.IsPathFullyQualified(primaryPath) || !Path.IsPathFullyQualified(backupPath) ||
            !string.Equals(Path.GetExtension(backupPath), ".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Cross-groupdup archive requires an absolute primary path and an absolute new .zip path.");
        return ApplyCore(primaryPath, expectedSharedSha, backupPath, catalogRoot, new(StringComparer.OrdinalIgnoreCase));
    }

    // Keeps the existing portable internal verification path; only ApplyWindows is registered with the CLI.
    internal static int Apply(string primaryPath, string expectedSharedSha, string backupPath, string catalogRoot) =>
        ApplyCore(primaryPath, expectedSharedSha, backupPath, catalogRoot, null);

    private static int ApplyCore(string primaryPath, string expectedSharedSha, string backupPath, string catalogRoot,
        HashSet<string>? approvedVolumes)
    {
        primaryPath = Path.GetFullPath(primaryPath);
        backupPath = Path.GetFullPath(backupPath);
        var saveRoot = Path.GetDirectoryName(primaryPath)!;
        var crossPath = CrossWorldStore.DefaultPathForPrimary(primaryPath);
        if (approvedVolumes is not null)
        {
            if (CheckPath(backupPath, approvedVolumes, mayBeMissing: true))
                throw new IOException("Cross-groupdup backup must be a new .zip; existing targets are never replaced.");
            CheckStore(primaryPath, FormationReceiptPolicy.AuthoritySuffix, approvedVolumes);
            CheckStore(crossPath, CrossWorldStore.AuthoritySuffix, approvedVolumes);
            // Reject a noncanonical signed input before creating even its writer lock.
            _ = CanonicalZones(LocalStore.Open(primaryPath), crossPath);
        }

        using var primaryLease = LocalStore.AcquireWriterLease(primaryPath);
        var primary = LocalStore.Open(primaryPath);
        if (approvedVolumes is not null)
        {
            var zones = CanonicalZones(primary, crossPath);
            var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { primaryPath, crossPath };
            foreach (var entry in zones.Where(zone => zone.ZoneId >= 2))
            {
                var home = CrossBatchJournal.Target(crossPath, zones, entry.ZoneId);
                if (!unique.Add(home)) throw new InvalidDataException("Signed cross homes must have distinct save paths: " + home);
                CheckStore(home, FormationReceiptPolicy.AuthoritySuffix, approvedVolumes);
            }
        }
        using var crossLeases = CrossHostWriterLeases.Acquire(primary);
        if (approvedVolumes is not null)
        {
            if (CheckPath(CrossBatchJournal.IntentPath(crossPath), approvedVolumes, mayBeMissing: true))
                throw new InvalidDataException("A cross-store batch needs recovery before archiving.");
            // Validate cold path nodes before the ordinary registry opens any references. It still verifies every signed digest.
            foreach (var cold in Directory.EnumerateFileSystemEntries(saveRoot, "cross-groupdup-*.cold.json"))
                CheckPath(cold, approvedVolumes);
        }
        if (FormationReceiptPolicy.Hash(File.ReadAllBytes(crossPath)) != expectedSharedSha)
            throw new InvalidDataException("Cross-groupdup archive requires the exact current shared SHA256.");

        var registry = ZoneRegistry.OpenFromPrimary(primary, TimeProvider.System, catalogRoot);
        var homes = registry.Zones.ToDictionary(zone => zone.Entry.ZoneId, zone => zone.Store.Read());
        // The signed root is untouched unless the full backup and then the immutable cold bytes have both published.
        if (approvedVolumes is not null) CrossSaveSet.BackupDurableOwned(primary, backupPath, catalogRoot);
        else CrossSaveSet.BackupOwned(primary, backupPath, catalogRoot, verifyArchive: true);
        return registry.CrossStore.ArchiveGroupDup(expectedSharedSha, homes);
    }

    private static ZoneCatalogEntry[] CanonicalZones(LocalStore primary, string crossPath)
    {
        var zones = primary.ReadUnsettledProjection(data => data.FormationReceiptAudit?.CrossFoundation?.Zones
            ?? throw new InvalidDataException("Cross-groupdup archive requires the activated primary Zone 1."));
        if (!string.Equals(CrossBatchJournal.Target(crossPath, zones, 1), primary.SavePath, StringComparison.Ordinal))
            throw new InvalidDataException("Cross-groupdup archive requires the exact registered primary Zone 1 path.");
        return zones;
    }

    private static void CheckStore(string path, string authoritySuffix, HashSet<string> approvedVolumes)
    {
        CheckPath(path, approvedVolumes);
        CheckPath(path + authoritySuffix, approvedVolumes);
        CheckPath(path + ".writer-lock", approvedVolumes, mayBeMissing: true);
    }

    private static bool CheckPath(string path, HashSet<string> approvedVolumes, bool mayBeMissing = false)
    {
        var root = Path.GetPathRoot(path);
        if (root is not { Length: 3 } || !char.IsAsciiLetter(root[0]) || root[1] != ':' || root[2] != '\\' ||
            path.Length == root.Length || path.AsSpan(root.Length).Contains(':'))
            throw new IOException("Archive requires a normal NTFS drive-letter file path: " + path);
        if (!approvedVolumes.Contains(root))
        {
            var drive = new DriveInfo(root);
            if (drive.DriveType != DriveType.Fixed || !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Archive requires a local fixed NTFS volume: " + root);
            var target = new StringBuilder(1024);
            if (QueryDosDevice(root[..2], target, target.Capacity) == 0)
                throw new IOException("Cannot identify the actual archive volume: " + root, new Win32Exception(Marshal.GetLastWin32Error()));
            const string disk = @"\Device\HarddiskVolume";
            var device = target.ToString();
            if (!device.StartsWith(disk, StringComparison.OrdinalIgnoreCase) || device.Length == disk.Length ||
                !device[disk.Length..].All(char.IsAsciiDigit))
                throw new IOException("Archive requires a directly mounted NTFS disk, not a drive alias: " + root);
            approvedVolumes.Add(root);
        }

        var parts = path[root.Length..].Split(Path.DirectorySeparatorChar);
        var current = root;
        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index];
            if (part.Length == 0 || part.EndsWith(' ') || part.EndsWith('.'))
                throw new IOException("Archive requires an unambiguous local path: " + path);
            current = Path.Combine(current, part);
            var leaf = index == parts.Length - 1;
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (FileNotFoundException) when (leaf && mayBeMissing) { return false; }
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                ((attributes & FileAttributes.Directory) != 0) == leaf)
                throw new IOException("Archive path is not an ordinary local file or directory: " + current);
        }
        return true;
    }

    [DllImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint QueryDosDevice(string name, StringBuilder target, int capacity);
}
