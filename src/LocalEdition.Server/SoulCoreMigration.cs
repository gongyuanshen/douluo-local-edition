namespace LocalEdition.Server;

public sealed record SoulCoreMigrationResult(ulong[] ActivatedAccounts,string? BackupPath,string BeforeSha256);

public static class SoulCoreMigration
{
    public static bool TryRun(string[] args,string catalogRoot)
    {
        if(!args.Contains("--migrate-soul-core",StringComparer.Ordinal))return false;
        if(args is not["--migrate-soul-core",var save,var sha]||string.IsNullOrWhiteSpace(save))throw new ArgumentException("Core migration requires exactly --migrate-soul-core <explicit-save-path> <current-save-sha256>.");
        var path=Path.GetFullPath(save);var result=Apply(path,sha,Path.Combine(Path.GetDirectoryName(path)!,"backups"),TimeProvider.System,catalogRoot);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new{save=path,result,rule=SoulCoreCatalog.Version,source=SoulCoreCatalog.SourceSha256,contract="Explicit source activation only; preserve all previous state/receipts. Actual87/89 must be absent; no inferred history."}));return true;
    }
    public static SoulCoreMigrationResult Apply(string savePath,string expectedSha256,string backupRoot,TimeProvider clock,string catalogRoot,Func<int,int>? draw=null)
    {
        var path=Path.GetFullPath(savePath);using var lease=LocalStore.AcquireWriterLease(path);
        var original=File.ReadAllBytes(path);var sha=FormationReceiptPolicy.Hash(original);
        if(!sha.Equals(expectedSha256,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("SoulCore migration requires the exact explicitly selected current save hash.");
        var store=LocalStore.Open(path);var data=store.Read();WorldPublicationPolicy.RequireActive(data);
        var existing=data.Accounts.Where(x=>x.World is not null).ToArray();
        var service=new SoulCoreService(store,clock,catalogRoot,draw);service.ValidateSourceReceipts(data);
        if(existing.All(x=>x.SoulCore is not null))return new([],null,sha);
        // Refuse partial/unknown currencies before retaining any migration backup or requesting entropy.
        foreach(var account in existing.Where(x=>x.SoulCore is null))
            if(WorldService.ReadSavedWorld(account).Wallet.Baseline.Currencies.Any(x=>x.CurrencyId is 87 or 89))throw new InvalidDataException("SoulCore explicit migration cannot infer existing87/89 currency provenance.");
        var backup=new SaveManagement(store,backupRoot,clock).CreateBackup();var backupPath=Path.Combine(Path.GetFullPath(backupRoot),backup.BackupId);
        var activated=store.Commit(pending=>
        {
            var ids=new List<ulong>();
            foreach(var account in pending.Accounts.Where(x=>x.World is not null&&x.SoulCore is null)){service.Initialize(pending,account,clock.GetUtcNow(),new("BackedMigration",backupPath,sha,null));ids.Add(account.AccountId);}
            return ids.ToArray();
        });
        service.ValidateSourceReceipts(store.Read());
        if(!File.ReadAllBytes(backupPath).SequenceEqual(original))throw new InvalidDataException("SoulCore migration backup no longer has the exact original selected bytes.");
        return new(activated,backupPath,sha);
    }
}
