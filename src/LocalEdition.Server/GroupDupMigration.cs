using System.Text.Json;

namespace LocalEdition.Server;

public static class GroupDupMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var bytes = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(bytes) != expectedSha256 || at <= 0)
            throw new InvalidDataException("GroupDup activation requires the explicit current save SHA256 and clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now);
        var before = store.Read();
        FormationReceiptPolicy.RequireCurrent(before);
        if (before.GroupDup is not null) return new(false, null);
        if (before.Operations.Values.Any(GroupDupService.IsReceipt) ||
            before.Accounts.Any(account => account.World is not null &&
                (account.ObservedWorldInteractionAtMs > (ulong)at || WorldService.ReadSavedWorld(account).Ready.ServerTimeMs > (ulong)at)))
            throw new InvalidDataException("GroupDup activation cannot predate world observations or relabel history.");
        var backup = SaveManagement.WriteExactBackup(bytes, Path.Combine(Path.GetDirectoryName(path)!, "backups", "group-dup"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        store.Commit(data =>
        {
            data.GroupDup = new()
            {
                Version = GroupDupCatalog.Version, SourceSha256 = GroupDupCatalog.SourceSha256,
                BeforeActivationSha256 = expectedSha256, ActivatedAtMs = at, ObservedAtMs = at, Signature = ""
            };
            foreach (var account in data.Accounts.Where(row => row.World is not null))
                account.GroupDupRuleVersion = GroupDupCatalog.Version;
            GroupDupService.Seal(data);
            GroupDupService.ValidateState(data);
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--activate-group-dup", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-group-dup", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-group-dup <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }
}
