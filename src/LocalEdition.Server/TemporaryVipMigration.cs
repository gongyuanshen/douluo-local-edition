using System.Text.Json;

namespace LocalEdition.Server;

public static class TemporaryVipMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var raw = File.ReadAllBytes(path); var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(raw) != expectedSha256 || at <= 0) throw new InvalidDataException("Temporary-VIP activation requires exact current SHA256 and a positive clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now); var data = store.Read();
        _ = WorldPublicationPolicy.RequireActive(data);
        if (data.TemporaryVipActivation is not null) return new(false, null);
        if (data.FormationReceiptAudit is null || data.Operations.Values.Any(record => record.CommittedAtMs > at) ||
            data.Accounts.Any(account => account.ObservedWorldInteractionAtMs > (ulong)at))
            throw new InvalidDataException("Temporary-VIP activation requires the protected registry and cannot predate actual source observations.");
        var backup = SaveManagement.WriteExactBackup(raw, Path.Combine(Path.GetDirectoryName(path)!, "backups", "temporary-vip"), now);
        store.CopyFormationAuthorityTo(backup); _ = LocalStore.Open(backup);
        store.Commit(next =>
        {
            var audit = next.FormationReceiptAudit!;
            var baselines = next.Accounts.Where(account => account.World is not null).OrderBy(account => account.AccountId)
                .Select(account => TemporaryVipService.Initial(next, account, at)).ToArray();
            var activation = TemporaryVipService.SealActivation(next, new(TemporaryVipCatalog.Version, TemporaryVipCatalog.SourceSha256,
                expectedSha256, at, audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts), baselines, ""));
            FormationReceiptPolicy.ActivateTemporaryVip(next, activation);
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--migrate-temporary-vip", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-temporary-vip", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --migrate-temporary-vip <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow))); return true;
    }
}
