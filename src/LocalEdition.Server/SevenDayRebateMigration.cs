using System.Text.Json;

namespace LocalEdition.Server;

public static class SevenDayRebateMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now, string catalogRoot)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var original = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || at <= 0)
            throw new InvalidDataException("Seven-day rebate activation requires the exact stopped save SHA256 and a positive clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now);
        var before = store.Read();
        _ = WorldPublicationPolicy.RequireActive(before);
        if (before.SevenDayRebate is not null) return new(false, null);
        if (before.Operations.Values.Any(row => row.CommittedAtMs > at) ||
            before.Accounts.Any(row => row.ObservedWorldInteractionAtMs > (ulong)at))
            throw new InvalidDataException("Seven-day rebate activation predates actual committed role/operation history.");
        var rules = SevenDayRebateSpending.CaptureRules(catalogRoot);
        var windows = before.Accounts.Where(row => row.World is not null).OrderBy(row => row.AccountId)
            .Select(row => new SevenDayRebateWindow(row.AccountId, at, true, row.CreationRequestHash!)).ToArray();
        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "seven-day-rebate"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        store.Commit(data =>
        {
            var state = new SevenDayRebateState(SevenDayRebateCatalog.Version, SevenDayRebateCatalog.SourceSha256,
                expectedSha256, at, before.Operations.Keys.Order(StringComparer.Ordinal).ToArray(), rules, windows, [], "");
            FormationReceiptPolicy.ActivateSevenDayRebate(data, state);
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args, string catalogRoot)
    {
        if (!args.Contains("--migrate-seven-day-rebate", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-seven-day-rebate", var path, var sha])
            throw new ArgumentException("Expected --migrate-seven-day-rebate <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow, catalogRoot)));
        return true;
    }
}
