using System.Text.Json;

namespace LocalEdition.Server;

public sealed record ArenaRulerMigrationResult(bool Applied, string? BackupPath);
public static class ArenaRulerMigration
{
    public static ArenaRulerMigrationResult Apply(string path, string expectedSha256, string catalogRoot, DateTimeOffset now)
    {
        _ = new ArenaRulerCatalog(catalogRoot); path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path); var original = File.ReadAllBytes(path);
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || now.ToUnixTimeMilliseconds() <= 0) throw new InvalidDataException("Ruler activation requires the exact current SHA256 and positive clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now); var before = store.Read(); FormationReceiptPolicy.RequireCurrent(before); ArenaService.RequireCurrent(before);
        if (before.Ruler is not null)
        {
            new ArenaService(store, TimeProvider.System, catalogRoot, _ => throw new InvalidDataException("Idempotent ruler activation cannot draw new reward entropy."), _ => throw new InvalidDataException("Idempotent ruler activation cannot draw new battle entropy.")).ValidateRulerSourceReceipts(before);
            return new(false, null);
        }
        if (before.Operations.Values.Any(x => ArenaService.IsRulerReceipt(x))) throw new InvalidDataException("Ruler receipts without their original domain cannot be reconstructed by migration.");
        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "arena-ruler"), now);
        store.CopyFormationAuthorityTo(backup); _ = LocalStore.Open(backup);
        store.Commit(data =>
        {
            data.Ruler = new() { Version = ArenaRulerCatalog.Version, SourceSha256 = ArenaRulerCatalog.ManifestSha256, ActivatedAtMs = now.ToUnixTimeMilliseconds(), ObservedAtMs = now.ToUnixTimeMilliseconds(), ActivationBeforeSha256 = expectedSha256 };
            return true;
        });
        return new(true, backup);
    }
    public static bool TryRun(string[] args, string catalogRoot)
    {
        if (!args.Contains("--activate-arena-ruler", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-arena-ruler", var path, var hash] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(hash)) throw new ArgumentException("Expected --activate-arena-ruler <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, hash, catalogRoot, DateTimeOffset.UtcNow))); return true;
    }
}
