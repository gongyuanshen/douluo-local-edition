using System.Text.Json;

namespace LocalEdition.Server;

public sealed record SausageFeastActivation(string Version, string SourceSha256, string BeforeSaveSha256,
    long AtMs, int BeforeAuditCount, string BeforeAuditSha256);

public static class SausageFeastMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var original = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || at <= 0)
            throw new InvalidDataException("Copper pavilion activation requires the exact save SHA256 and a positive clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now);
        var before = store.Read();
        _ = WorldPublicationPolicy.RequireActive(before);
        if (before.RecoveryRulesVersion != ResourceRecovery.Version || before.ResourceRulesVersion != BanxiaResourceCatalog.Version)
            throw new InvalidDataException("Copper pavilion activation requires the existing source-audited resource and recovery rules.");
        var audit = before.FormationReceiptAudit!;
        if (audit.SausageFeast is not null) return new(false, null);
        if (before.Operations.Values.Any(row => row.CommittedAtMs > at) ||
            before.Accounts.Any(account => account.ObservedWorldInteractionAtMs > (ulong)at))
            throw new InvalidDataException("Copper pavilion activation must follow prior operations and role observations.");
        SausageFeastService.RequireSource();
        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "sausage-feast"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        var activation = new SausageFeastActivation(SausageFeastService.Version, SausageFeastService.SourceSha256, expectedSha256,
            at, audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts));
        store.Commit(data =>
        {
            FormationReceiptPolicy.ActivateSausageFeast(data, activation);
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--migrate-sausage-feast", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-sausage-feast", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --migrate-sausage-feast <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }

    internal static void ValidateState(SaveData data)
    {
        var audit = data.FormationReceiptAudit;
        if (audit?.SausageFeast is not { } activation)
        {
            if (data.Operations.Values.Any(SausageFeastService.IsReceipt))
                throw new InvalidDataException("Meal receipts require explicit signed copper pavilion activation.");
            return;
        }
        if (data.FormationReceiptAuthority is null || activation.Version != SausageFeastService.Version ||
            activation.SourceSha256 != SausageFeastService.SourceSha256 || activation.AtMs <= 0 ||
            activation.BeforeSaveSha256 is not { Length: 64 } || !activation.BeforeSaveSha256.All(char.IsAsciiHexDigit) ||
            activation.BeforeAuditCount < 0 || activation.BeforeAuditCount > audit.CurrentReceipts.Length ||
            activation.BeforeAuditSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..activation.BeforeAuditCount]))
            throw new InvalidDataException("Copper pavilion activation differs from its signed source or prior receipt prefix.");
        SausageFeastService.RequireSource();
        var dates = new HashSet<(ulong Account, uint Day, uint Meal)>();
        var last = new Dictionary<ulong, long>();
        for (var index = 0; index < audit.CurrentReceipts.Length; index++)
        {
            var entry = audit.CurrentReceipts[index];
            var record = data.Operations[entry.OperationKey];
            if (record.SausageFeastClaim is not { } claim) continue;
            if (index < activation.BeforeAuditCount || record.CommittedAtMs < activation.AtMs ||
                record.CommittedAtMs < last.GetValueOrDefault(entry.AccountId) || !dates.Add((entry.AccountId, claim.WindowId, claim.MealId)))
                throw new InvalidDataException($"Meal receipt {entry.OperationKey} duplicates a meal or crosses the signed activation/clock boundary.");
            last[entry.AccountId] = record.CommittedAtMs;
        }
    }
}
