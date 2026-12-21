using System.Text.Json;

namespace LocalEdition.Server;

public static class WorldBossMigration
{
    public static bool Apply(LocalStore store, TimeProvider clock)
    {
        var before = store.Read();
        if (before.WorldBosses is not null) { WorldBossService.ValidateShape(before); return false; }
        MigrationStoreLoader.BindTemporaryVipClock(store, clock);
        var hash = FormationReceiptPolicy.Hash(store.ExportSnapshot());
        return store.Commit(data =>
        {
            if (data.Operations.Values.Any(x => x.ReceiptFormat == WorldBossService.ReceiptFormat))
                throw new InvalidDataException("World-Boss legacy activation has existing receipts but no global domain.");
            data.WorldBosses = WorldBossService.NewWorld(clock.GetUtcNow().ToUnixTimeMilliseconds(), hash);
            return true;
        });
    }

    public static bool TryRun(string[] args, string catalogRoot)
    {
        if (!args.Contains("--migrate-world-boss", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-world-boss", var requestedPath] || string.IsNullOrWhiteSpace(requestedPath))
            throw new ArgumentException("World Boss migration requires exactly --migrate-world-boss <explicit-save-path>.");
        _ = new WorldBossCatalog(catalogRoot);
        var path = Path.GetFullPath(requestedPath);
        using var lease = LocalStore.AcquireWriterLease(path);
        var store = MigrationStoreLoader.OpenForMigration(path);
        if (store.Read().WorldBosses is not null)
        { WorldBossService.ValidateShape(store.Read()); Console.WriteLine("World Boss already enabled; no migration applied."); return true; }
        var backups = Path.Combine(Path.GetDirectoryName(path)!, "backups");
        var backup = new SaveManagement(store, backups, TimeProvider.System).CreateBackup();
        var changed = Apply(store, TimeProvider.System);
        Console.WriteLine(JsonSerializer.Serialize(new { save = path, backup, changed, version = WorldBossCatalog.Version,
            contract = "Enable an empty independent world-Boss domain only; preserve all account resources, existing receipts and paired authority; no retroactive participation or awards." }));
        return true;
    }
}
