using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public static class ArenaMigration
{
    public static bool TryRun(string[] args, string catalogRoot)
    {
        if (!args.Contains("--migrate-arena", StringComparer.Ordinal))
            return false;
        if (args is not ["--migrate-arena", var supplied] || string.IsNullOrWhiteSpace(supplied))
            throw new ArgumentException("Arena migration requires exactly --migrate-arena <explicit-save-path>.");
        var path = Path.GetFullPath(supplied);
        using var lease = LocalStore.AcquireWriterLease(path);
        var store = MigrationStoreLoader.OpenForMigration(path);
        var tasks = new TaskCatalog(catalogRoot);
        if (store.Read().Arena is not null)
        {
            ArenaService.RequireCurrent(store.Read());
            DailyTaskMigration.RequireCurrent(store.Read());
            Console.WriteLine("Arena already activated; no duplicate backup, balance, ranking or daily state created.");
            return true;
        }
        var old = File.ReadAllBytes(path);
        var backupRoot = Path.Combine(Path.GetDirectoryName(path)!, "backups");
        var backup = new SaveManagement(store, backupRoot, TimeProvider.System).CreateBackup();
        var ids = Apply(store, tasks, catalogRoot, TimeProvider.System.GetUtcNow());
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            save = path,
            backup = Path.Combine(backupRoot, backup.BackupId),
            beforeSha256 = Convert.ToHexString(SHA256.HashData(old)),
            ruleVersion = ArenaCatalog.Version,
            sourceSha256 = ArenaCatalog.ManifestSha256,
            migratedAccountIds = ids,
            contract = "Preserve all real worlds, owned instances, investments, operations and frozen replays. Add only missing reputation59=0, preserve existing59, explicitly add daily D_JJC=0; no inferred past rank, first-highest, battle or daily settlement. Real roles remain unenrolled until their actual arena entry."
        }));
        return true;
    }
    public static IReadOnlyList<ulong> Apply(LocalStore store, TaskCatalog tasks, string catalogRoot, DateTimeOffset now)
    {
        var service = new ArenaService(store, new MigrationClock(now), catalogRoot);
        return store.Commit(data =>
        {
            if (data.Arena is not null || data.Accounts.Any(a => a.Arena is not null))
                throw new InvalidDataException("Arena migration requires a wholly unactivated historical arena state.");
            var ids = new List<ulong>();
            foreach (var account in data.Accounts.Where(a => a.World is not null))
            {
                var world = EnterWorldResponse.Parser.ParseFrom(account.World);
                var currency = world.Wallet.Baseline.Currencies.Where(c => c.CurrencyId == 59).ToArray();
                if (currency.Length > 1)
                    throw new InvalidDataException("Legacy reputation59 has duplicate currency identities; no migration is safe.");
                if (currency.Length == 0)
                {
                    world.Wallet.Baseline.Currencies.Add(new CurrencyBalance { CurrencyId = 59, Balance = 0 });
                    account.World = world.ToByteArray();
                }
                if (account.DailyTasks is { } daily)
                {
                    tasks.ValidateState(daily);
                    DailyTaskService.MigrateCounterState(daily);
                }
                ids.Add(account.AccountId);
            }
            data.Arena = ArenaService.NewWorld();
            service.SettleDue(data, now);
            service.ValidateSourceReceipts(data);
            return (IReadOnlyList<ulong>)ids;
        });
    }
    private sealed class MigrationClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
