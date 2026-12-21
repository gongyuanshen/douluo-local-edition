using System.Text.Json;

namespace LocalEdition.Server;

public static class MidasMigration
{
    public static bool TryRun(string[] args, string catalogRoot)
    {
        if (!args.Contains("--migrate-midas", StringComparer.Ordinal)) return false;
        if (args.Length != 2 || args[0] != "--migrate-midas" || string.IsNullOrWhiteSpace(args[1])) throw new ArgumentException("Midas migration requires exactly --migrate-midas <explicit-save-path>.");
        var path = Path.GetFullPath(args[1]); using var lease = LocalStore.AcquireWriterLease(path); var store = MigrationStoreLoader.OpenForMigration(path); var tasks = new TaskCatalog(catalogRoot); _ = new MidasCatalog(catalogRoot);
        foreach (var state in store.Read().Accounts.Select(a => a.DailyTasks).OfType<DailyTaskState>()) tasks.ValidateState(state);
        if (store.Read().MidasRuleVersion is not null)
        {
            MidasService.RequireCurrent(store.Read()); DailyTaskMigration.RequireCurrent(store.Read()); Console.WriteLine("Midas already activated; no migration or backup added."); return true;
        }
        var backupRoot = Path.Combine(Path.GetDirectoryName(path)!, "backups"); var backup = new SaveManagement(store, backupRoot, TimeProvider.System).CreateBackup(); var ids = Apply(store, tasks);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            save = path,
            backup = Path.Combine(backupRoot, backup.BackupId),
            ruleVersion = MidasCatalog.Version,
            sourceSha256 = MidasCatalog.ManifestSha256,
            migratedAccountIds = ids,
            contract = "Preserve every world byte, ledger receipt, date, frozen level, claim and existing counter. Add only zero Midas state and missing daily counters; current v5 adds only daily220=0. Never infer historical draws, recharge/VIP eligibility or old box claims."
        })); return true;
    }
    public static IReadOnlyList<ulong> Apply(LocalStore store, TaskCatalog tasks) => store.Commit(data =>
    {
        if (data.MidasRuleVersion is not null) throw new InvalidDataException("Midas migration requires a wholly unactivated historical save.");
        var ids = new List<ulong>();
        foreach (var account in data.Accounts.Where(a => a.World is not null))
        {
            if (account.Midas is not null) throw new InvalidDataException("Midas migration found partial state activation.");
            if (account.DailyTasks is { } state) { tasks.ValidateState(state); DailyTaskService.MigrateCounterState(state); }
            account.Midas = MidasService.NewProgress(); ids.Add(account.AccountId);
        }
        data.MidasRuleVersion = MidasCatalog.Version; return (IReadOnlyList<ulong>)ids;
    });
}
