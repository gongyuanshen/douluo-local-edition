using System.Text.Json;

namespace LocalEdition.Server;

public static class GroupDupPurchaseMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var bytes = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(bytes) != expectedSha256 || at <= 0)
            throw new InvalidDataException("GroupDup purchase activation requires the explicit current save SHA256 and clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now);
        var before = store.Read();
        FormationReceiptPolicy.RequireCurrent(before);
        if (before.GroupDupPurchaseActivation is not null) return new(false, null);
        var group = before.GroupDup ?? throw new InvalidDataException("Enable GroupDup before enabling reward-attempt purchases.");
        if (at < group.ObservedAtMs || before.Accounts.Any(account => account.World is not null &&
                (account.ObservedWorldInteractionAtMs > (ulong)at || WorldService.ReadSavedWorld(account).Ready.ServerTimeMs > (ulong)at)))
            throw new InvalidDataException("GroupDup purchase activation cannot predate world observations.");

        var backup = SaveManagement.WriteExactBackup(bytes, Path.Combine(Path.GetDirectoryName(path)!, "backups", "group-dup-purchases"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        store.Commit(data =>
        {
            GroupDupService.ActivatePurchases(data, expectedSha256, at);
            foreach (var account in data.Accounts.Where(row => row.World is not null))
                account.GroupDupPurchaseRuleVersion = GroupDupService.PurchaseVersion;
            GroupDupService.ValidateState(data);
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--activate-group-dup-purchases", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-group-dup-purchases", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-group-dup-purchases <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }
}
