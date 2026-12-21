using System.Text.Json;

namespace LocalEdition.Server;

public static class FieldFightMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now, string catalogRoot)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path); var original = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (at <= 0 || FormationReceiptPolicy.Hash(original) != expectedSha256)
            throw new InvalidDataException("Field-fight activation requires the exact stopped save SHA and positive accepted clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now); var before = store.Read(); _ = WorldPublicationPolicy.RequireActive(before);
        if (before.FieldFight is not null) return new(false, null);
        if (before.FormationReceiptAudit is null || before.Operations.Values.Any(row => row.CommittedAtMs > at) ||
            before.Accounts.Any(row => row.ObservedWorldInteractionAtMs > (ulong)at))
            throw new InvalidDataException("Field-fight activation predates protected history or lacks the existing receipt authority.");
        _ = new FieldFightCatalog();
        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "field-fight"), now);
        store.CopyFormationAuthorityTo(backup); _ = LocalStore.Open(backup);
        store.Commit(data =>
        {
            var state = FieldFightService.Initial(expectedSha256, at, before.Operations.Keys.Order(StringComparer.Ordinal).ToArray());
            FormationReceiptPolicy.ActivateFieldFight(data, state); return true;
        });
        return new(true, backup);
    }
    public static bool TryRun(string[] args, string catalogRoot)
    {
        if (!args.Contains("--migrate-field-fight", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-field-fight", var path, var sha]) throw new ArgumentException("Expected --migrate-field-fight <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow, catalogRoot))); return true;
    }
}
