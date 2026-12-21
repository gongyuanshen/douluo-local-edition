using System.Text.Json;

namespace LocalEdition.Server;

public static class WonderlandCheckpointMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now, string catalogRoot)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var original = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (at <= 0 || FormationReceiptPolicy.Hash(original) != expectedSha256)
            throw new InvalidDataException("Wonderland activation needs the exact stopped pair SHA and positive explicit clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now);
        var before = store.Read();
        _ = WorldPublicationPolicy.RequireActive(before);
        if (before.WonderlandCheckpoints is not null) return new(false, null);
        if (before.Operations.Values.Any(row => row.CommittedAtMs > at) ||
            before.Accounts.Any(row => row.ObservedWorldInteractionAtMs > (ulong)at))
            throw new InvalidDataException("Wonderland activation predates actual accepted role/operation history.");
        _ = new WonderlandCheckpointCatalog(catalogRoot);
        var roles = before.Accounts.Where(row => row.World is not null).OrderBy(row => row.AccountId)
            .Select(row => new WonderlandCheckpointRole(row.AccountId, row.CreationRequestHash!, true, 0, false)).ToArray();
        var backup = SaveManagement.WriteExactBackup(original,
            Path.Combine(Path.GetDirectoryName(path)!, "backups", "wonderland-checkpoints"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        store.Commit(data =>
        {
            var state = new WonderlandCheckpointState(WonderlandCheckpointService.Version,
                WonderlandCheckpointCatalog.SourceSha256, expectedSha256, at,
                before.Operations.Keys.Order(StringComparer.Ordinal).ToArray(), roles, "");
            FormationReceiptPolicy.ActivateWonderlandCheckpoints(data, state);
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args, string catalogRoot)
    {
        if (!args.Contains("--migrate-wonderland-checkpoints", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-wonderland-checkpoints", var path, var sha])
            throw new ArgumentException("Expected --migrate-wonderland-checkpoints <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow, catalogRoot)));
        return true;
    }
}
