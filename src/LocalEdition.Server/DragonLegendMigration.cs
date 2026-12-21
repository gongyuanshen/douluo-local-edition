using System.Text.Json;

namespace LocalEdition.Server;

public static class DragonLegendMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var bytes = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(bytes) != expectedSha256 || at <= 0)
            throw new InvalidDataException("DragonLegend activation requires the explicit current save SHA256 and clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now);
        var before = store.Read();
        FormationReceiptPolicy.RequireCurrent(before);
        if (before.DragonLegend is not null) return new(false, null);
        if (before.Operations.Values.Any(DragonLegendService.IsReceipt) ||
            before.Accounts.Any(account => account.World is not null &&
                (account.ObservedWorldInteractionAtMs > (ulong)at || WorldService.ReadSavedWorld(account).Ready.ServerTimeMs > (ulong)at)))
            throw new InvalidDataException("DragonLegend activation cannot predate world observations or relabel history.");
        var backup = SaveManagement.WriteExactBackup(bytes, Path.Combine(Path.GetDirectoryName(path)!, "backups", "dragon-legend"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        store.Commit(data =>
        {
            data.DragonLegend = DragonLegendService.NewState(expectedSha256, at);
            foreach (var account in data.Accounts.Where(row => row.World is not null))
                account.DragonLegendRuleVersion = DragonLegendService.Version;
            DragonLegendService.Seal(data);
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--activate-dragon-legend", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-dragon-legend", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-dragon-legend <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }
}
