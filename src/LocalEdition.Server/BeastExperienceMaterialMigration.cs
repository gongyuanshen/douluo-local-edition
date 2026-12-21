using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

// Existing11-row saves keep their exact counters until this explicit, backed-up migration.
public static class BeastExperienceMaterialMigration
{
    public const string Version="local-beast-24511-source-v1";
    public static IReadOnlyList<ulong> Apply(LocalStore store)=>store.Commit(data=>
    {
        BeastMigration.RequireCurrent(data);
        var migrated=new List<ulong>();
        foreach(var account in data.Accounts.Where(x=>x.World is not null))
        {
            var day=account.BeastDay!;
            var daily=day.ShopDailyPurchases.ContainsKey(12);var lifetime=day.ShopLifetimePurchases.ContainsKey(12);
            if(daily!=lifetime)throw new InvalidDataException("Local beast24511 offer has a partial quota activation; no counters were guessed.");
            if(daily)continue;
            if(!day.ShopDailyPurchases.Keys.Order().SequenceEqual(Enumerable.Range(1,11).Select(x=>(uint)x)) ||
                !day.ShopLifetimePurchases.Keys.Order().SequenceEqual(Enumerable.Range(1,11).Select(x=>(uint)x)))
                throw new InvalidDataException("Local beast24511 migration requires the complete original11-row quota set.");
            day.ShopDailyPurchases.Add(12,0);day.ShopLifetimePurchases.Add(12,0);migrated.Add(account.AccountId);
        }
        return (IReadOnlyList<ulong>)migrated;
    });
    public static bool TryRun(string[] args,string catalogRoot)
    {
        if(!args.Contains("--migrate-beast-experience-offer",StringComparer.Ordinal))return false;
        if(args is not ["--migrate-beast-experience-offer",var supplied]||string.IsNullOrWhiteSpace(supplied))
            throw new ArgumentException("Local beast24511 activation requires --migrate-beast-experience-offer <explicit-save-path>.");
        _=new BeastCatalog(catalogRoot);var path=Path.GetFullPath(supplied);
        using var lease=LocalStore.AcquireWriterLease(path);var store=MigrationStoreLoader.OpenForMigration(path);BeastMigration.RequireCurrent(store.Read());
        if(store.Read().Accounts.Where(x=>x.World is not null).All(x=>x.BeastDay!.ShopDailyPurchases.ContainsKey(12)&&x.BeastDay.ShopLifetimePurchases.ContainsKey(12)))
        {Console.WriteLine("Local beast24511 offer already activated; no counters or rewards changed.");return true;}
        var before=store.ExportSnapshot();var backups=Path.Combine(Path.GetDirectoryName(path)!,"backups");
        var backup=new SaveManagement(store,backups,TimeProvider.System).CreateBackup();var ids=Apply(store);
        Console.WriteLine(JsonSerializer.Serialize(new{version=Version,save=path,backup=Path.Combine(backups,backup.BackupId),
            beforeSha256=Convert.ToHexString(SHA256.HashData(before)),activatedAccountIds=ids,
            contract="Add only local offer12 daily/lifetime counters at0; preserve date, all original11 counters, claims, balances, attempts and exact old operation bytes. No historical purchase credit or free rewards."}));
        return true;
    }
}
