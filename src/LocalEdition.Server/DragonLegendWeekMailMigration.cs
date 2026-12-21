using System.Text.Json;

namespace LocalEdition.Server;

public static class DragonLegendWeekMailMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var bytes = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(bytes) != expectedSha256 || at <= 0)
            throw new InvalidDataException("DragonLegend week mail activation requires the explicit current save SHA256 and clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now);
        var before = store.Read();
        FormationReceiptPolicy.RequireCurrent(before);
        if (before.DragonLegendWeekMail is not null) return new(false, null);
        var dragon = before.DragonLegend ?? throw new InvalidDataException("Enable DragonLegend before enabling its week mail.");
        var shop = before.DragonLegendShopActivation ?? throw new InvalidDataException("Enable the DragonLegend shop before its week mail.");
        if (at < dragon.ObservedAtMs || at < shop.AtMs || before.Accounts.Any(account => account.World is not null &&
                (account.ObservedWorldInteractionAtMs > (ulong)at || WorldService.ReadSavedWorld(account).Ready.ServerTimeMs > (ulong)at)))
            throw new InvalidDataException("DragonLegend week mail activation cannot predate world observations.");

        var backup = SaveManagement.WriteExactBackup(bytes, Path.Combine(Path.GetDirectoryName(path)!, "backups", "dragon-legend-week-mail"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        store.Commit(data =>
        {
            DragonLegendWeekMailService.Activate(data, expectedSha256, now);
            foreach (var account in data.Accounts.Where(row => row.World is not null))
                account.DragonLegendWeekMailRuleVersion = DragonLegendWeekMailService.Version;
            DragonLegendWeekMailService.ValidateState(data);
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--activate-dragon-legend-week-mail", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-dragon-legend-week-mail", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-dragon-legend-week-mail <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }
}
