using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed record WorldPublicationMigrationResult(bool Applied, string? BackupPath, string ActivationId);
public static class WorldPublicationMigration
{
    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--migrate-world-publication", StringComparer.Ordinal)) return false;
        if (args.Length != 3 || args[0] != "--migrate-world-publication" || args.Skip(1).Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Publication activation requires --migrate-world-publication <explicit-save-path> <current-save-sha256>.");
        var target = Path.GetFullPath(args[1]);
        var result = Apply(target, args[2], Path.Combine(Path.GetDirectoryName(target)!, "backups", "publication"), DateTimeOffset.UtcNow);
        Console.WriteLine(JsonSerializer.Serialize(result));
        return true;
    }

    public static WorldPublicationMigrationResult Apply(string targetPath, string expectedCurrentSha256, string backupRoot, DateTimeOffset now)
    {
        var target = Path.GetFullPath(targetPath);
        using var lease = LocalStore.AcquireWriterLease(target);
        var original = File.ReadAllBytes(target);
        if (!FormationReceiptPolicy.Hash(original).Equals(expectedCurrentSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Publication activation requires the exact explicitly selected current save SHA256.");
        if (now.ToUnixTimeMilliseconds() <= 0)
            throw new InvalidDataException("Publication activation requires an actual positive operation timestamp.");
        var store = MigrationStoreLoader.OpenForMigration(target, now);
        var data = store.Read();
        FormationReceiptPolicy.RequireCurrent(data);
        if (data.PublicationState is { } active)
            return new(false, null, active.ActivationId);
        var authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("Publication activation requires the existing independent formation authority; initialize that policy explicitly first.");
        if (authority.Version != FormationReceiptPolicy.Version || authority.PublicationActivationId is not null)
            throw new InvalidDataException("Publication activation found a partial or unsupported independent authority.");
        var originalAuthority = File.ReadAllBytes(target + FormationReceiptPolicy.AuthoritySuffix);
        var activationId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var nextAuthority = authority with { Version = WorldPublicationPolicy.AuthorityVersion, PublicationActivationId = activationId };
        data.FormationReceiptRulesVersion = WorldPublicationPolicy.FormationRulesVersion;
        data.FormationReceiptAuthority = nextAuthority;
        WorldPublicationPolicy.Initialize(data, activationId);
        _ = LocalStore.ValidateSnapshot(JsonSerializer.SerializeToUtf8Bytes(data), nextAuthority, true);

        var backup = SaveManagement.WriteExactBackup(original, backupRoot, now);
        using (var retained = new FileStream(backup + FormationReceiptPolicy.AuthoritySuffix, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            retained.Write(originalAuthority);
            retained.Flush(flushToDisk: true);
        }
        // Preserve the exact pair before either replacement. The two replacements are not a cross-file transaction.
        var authorityPath = target + FormationReceiptPolicy.AuthoritySuffix;
        var stagedAuthority = authorityPath + ".publication-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var staged = new FileStream(stagedAuthority, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(staged, nextAuthority);
                staged.Flush(flushToDisk: true);
            }
            LocalStore.WriteFormationMigration(target, data);
            File.Replace(stagedAuthority, authorityPath, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new IOException("Publication activation could not replace the complete save/authority pair. Reopen must reject a mismatched pair; explicitly restore the retained pair at " + backup, error);
        }
        finally
        {
            if (File.Exists(stagedAuthority)) File.Delete(stagedAuthority);
        }
        _ = LocalStore.Open(target);
        return new(true, backup, activationId);
    }
}
