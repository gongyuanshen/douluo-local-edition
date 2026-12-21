using System.Text.Json;

namespace LocalEdition.Server;

public static class DailyTaskMigration
{
    public static bool TryRun(string[] args, string catalogRoot)
    {
        if (!args.Contains("--migrate-task-counters", StringComparer.Ordinal)) return false;
        if (args.Length != 2 || args[0] != "--migrate-task-counters" || string.IsNullOrWhiteSpace(args[1]))
            throw new ArgumentException("Task migration requires exactly --migrate-task-counters <explicit-save-path>.");
        var path = Path.GetFullPath(args[1]);
        using var lease = LocalStore.AcquireWriterLease(path);
        var store = MigrationStoreLoader.OpenForMigration(path);
        var catalog = new TaskCatalog(catalogRoot);
        foreach (var state in store.Read().Accounts.Select(account => account.DailyTasks).OfType<DailyTaskState>())
            catalog.ValidateState(state);
        if (store.Read().Accounts.All(account => account.DailyTasks is null || account.DailyTasks.CounterRuleVersion is DailyTaskService.CounterVersion or DailyTaskService.FriendCounterVersion or DailyTaskService.GuildCounterVersion or DailyTaskService.DungeonCounterVersion or DailyTaskService.ForbiddenCounterVersion))
        {
            Console.WriteLine($"Task counters already use {DailyTaskService.CounterVersion}; no migration applied: {path}");
            return true;
        }
        var backups = Path.Combine(Path.GetDirectoryName(path)!, "backups");
        var backup = new SaveManagement(store, backups, TimeProvider.System).CreateBackup();
        var accounts = Apply(store, catalog);
        Console.WriteLine(JsonSerializer.Serialize(new { save = path, backup = Path.Combine(backups, backup.BackupId),
            ruleVersion = DailyTaskService.CounterVersion, migratedAccountIds = accounts,
            contract = "Preserve day, frozen level, claims, ledger and every existing counter. Explicitly add only missing published counters at zero; v8 to v9 adds only D_ShenYu=0. Do not infer historical progress or upgrade automatically on day rollover. U06 gameplay activation separately requires --migrate-recruit-u06." }));
        return true;
    }

    public static IReadOnlyList<ulong> Apply(LocalStore store, TaskCatalog catalog) => store.Commit(data =>
    {
        var migrated = new List<ulong>();
        foreach (var account in data.Accounts.Where(account => account.DailyTasks is not null))
        {
            catalog.ValidateState(account.DailyTasks!);
            if (DailyTaskService.MigrateCounterState(account.DailyTasks!)) migrated.Add(account.AccountId);
        }
        return (IReadOnlyList<ulong>)migrated;
    });

    public static void RequireCurrent(SaveData data)
    {
        if (data.Accounts.Any(account => account.DailyTasks is not null && account.DailyTasks.CounterRuleVersion is not (DailyTaskService.CounterVersion or DailyTaskService.FriendCounterVersion or DailyTaskService.GuildCounterVersion or DailyTaskService.DungeonCounterVersion or DailyTaskService.ForbiddenCounterVersion)))
            throw new InvalidDataException("This save contains legacy daily-task counters. Run --migrate-task-counters <explicit-save-path> before starting the current service; no historical event counts will be inferred.");
    }
}
