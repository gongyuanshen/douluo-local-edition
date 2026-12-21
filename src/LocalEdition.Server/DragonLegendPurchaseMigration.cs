using System.Text.Json;

namespace LocalEdition.Server;

public static class DragonLegendPurchaseMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var bytes = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(bytes) != expectedSha256 || at <= 0)
            throw new InvalidDataException("DragonLegend purchase activation requires the explicit current save SHA256 and clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now);
        var before = store.Read();
        FormationReceiptPolicy.RequireCurrent(before);
        if (before.DragonLegendPurchaseActivation is not null) return new(false, null);
        var dragon = before.DragonLegend ?? throw new InvalidDataException("Enable DragonLegend before enabling its purchases.");
        if (at < dragon.ObservedAtMs || before.Accounts.Any(account => account.World is not null &&
                (account.ObservedWorldInteractionAtMs > (ulong)at || WorldService.ReadSavedWorld(account).Ready.ServerTimeMs > (ulong)at)))
            throw new InvalidDataException("DragonLegend purchase activation cannot predate world observations.");

        var backup = SaveManagement.WriteExactBackup(bytes, Path.Combine(Path.GetDirectoryName(path)!, "backups", "dragon-legend-purchases"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        store.Commit(data =>
        {
            DragonLegendService.ActivatePurchases(data, expectedSha256, at);
            foreach (var account in data.Accounts.Where(row => row.World is not null))
                account.DragonLegendPurchaseRuleVersion = DragonLegendService.PurchaseVersion;
            DragonLegendService.ValidateState(data);
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--activate-dragon-legend-purchases", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-dragon-legend-purchases", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-dragon-legend-purchases <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }
}
