using System.Text.Json;
using DLHH.Protocol.World.V1;
using DLHH.Protocol.Wallet.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public static class SixBoxDependencyMigration
{
    public static bool TryRun(string[] args,string catalogRoot)
    {
        if(!args.Contains("--activate-six-box-dependencies",StringComparer.Ordinal))return false;
        if(args.Length!=2||args[0]!="--activate-six-box-dependencies"||string.IsNullOrWhiteSpace(args[1]))throw new ArgumentException("Activation requires --activate-six-box-dependencies <explicit-save-path>.");
        _=new SixBoxDependencyCatalog(catalogRoot);var path=Path.GetFullPath(args[1]);using var lease=LocalStore.AcquireWriterLease(path);var store=MigrationStoreLoader.OpenForMigration(path);
        if(store.Read().DependencyRuleVersion is not null){SixBoxDependencyService.RequireCurrent(store.Read());Console.WriteLine("Six-box dependencies already active; no extra backup or grant.");return true;}
        var backupRoot=Path.Combine(Path.GetDirectoryName(path)!,"backups");var backup=new SaveManagement(store,backupRoot,TimeProvider.System).CreateBackup();
        var migrated=Apply(store,TimeProvider.System.GetUtcNow());
        Console.WriteLine(JsonSerializer.Serialize(new{save=path,backup=Path.Combine(backupRoot,backup.BackupId),migratedAccounts=migrated,
            ruleVersion=SixBoxDependencyCatalog.Version,sourceSha256=SixBoxDependencyCatalog.ManifestSha256,
            contract="Only add three zero resource-wallet rows and zero per-account source quota state. Preserve all old stacks, balances, world instances, claims and operation receipts. No free medal, recharge history, exploration world or seed rewards."}));return true;
    }
    public static IReadOnlyList<ulong> Apply(LocalStore store,DateTimeOffset now)=>store.Commit(data=>{
        if(data.DependencyRuleVersion is not null)throw new InvalidDataException("Historical activation requires a wholly unactivated save.");
        var ids=new List<ulong>();
        foreach(var account in data.Accounts.Where(row=>row.World is not null))
        {
            if(account.Dependencies is not null)throw new InvalidDataException("Historical role contains partial dependency state.");
            var world=EnterWorldResponse.Parser.ParseFrom(account.World);
            if(world.Wallet.Baseline.Currencies.Any(row=>SixBoxDependencyCatalog.ResourceWalletIds.Contains(row.CurrencyId)))throw new InvalidDataException("Unactivated historical role already contains a reserved source resource; explicit audit is required.");
            foreach(var id in SixBoxDependencyCatalog.ResourceWalletIds)world.Wallet.Baseline.Currencies.Add(new CurrencyBalance{CurrencyId=id});
            SixBoxDependencyService.RefreshHome(world);
            account.Dependencies=SixBoxDependencyService.NewProgress(now);account.World=world.ToByteArray();ids.Add(account.AccountId);
        }
        data.DependencyRuleVersion=SixBoxDependencyCatalog.Version;return(IReadOnlyList<ulong>)ids;
    });
}
