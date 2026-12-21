namespace LocalEdition.Server;

public sealed record SoulCoreMigrationResult(ulong[] ActivatedAccounts,string? BackupPath,string BeforeSha256);

public static class SoulCoreMigration
{
    public static bool TryRun(string[] args,string catalogRoot)
    {
        if(!args.Contains("--migrate-soul-core",StringComparer.Ordinal))return false;
        if(args is not["--migrate-soul-core",var save,var sha]||string.IsNullOrWhiteSpace(save))throw new ArgumentException("Core migration requires exactly --migrate-soul-core <explicit-save-path> <current-save-sha256>.");
        var path=Path.GetFullPath(save);var result=Apply(path,sha,Path.Combine(Path.GetDirectoryName(path)!,"backups"),TimeProvider.System,catalogRoot);
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new{save=path,result,rule=SoulCoreCatalog.Version,source=SoulCoreCatalog.SourceSha256,contract="Explicit source activation only; preserve all previous state/receipts. Only reconciled signed local GroupDup87 may already exist; existing89 and unsupported currency provenance are refused."}));return true;
    }
    public static SoulCoreMigrationResult Apply(string savePath,string expectedSha256,string backupRoot,TimeProvider clock,string catalogRoot,Func<int,int>? draw=null)
    {
        var path=Path.GetFullPath(savePath);using var lease=LocalStore.AcquireWriterLease(path);
        var original=File.ReadAllBytes(path);var sha=FormationReceiptPolicy.Hash(original);
        if(!sha.Equals(expectedSha256,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("SoulCore migration requires the exact explicitly selected current save hash.");
        var store=MigrationStoreLoader.OpenForMigration(path,clock);var data=store.Read();WorldPublicationPolicy.RequireActive(data);
        var existing=data.Accounts.Where(x=>x.World is not null).ToArray();
        var service=new SoulCoreService(store,clock,catalogRoot,draw);service.ValidateSourceReceipts(data);
        var candidates=existing.Where(account=>account.SoulCore is null).ToArray();
        if(candidates.Length==0)return new([],null,sha);
        if(store.UsesCheckpointStorage)
            throw new InvalidDataException("SoulCore migration requires the exact portable save before-image; a checkpoint pointer is not that image.");
        var carryovers=service.VerifyGroupDupCarryovers(data,candidates.ToDictionary(account=>account.AccountId,_=>(string?)null));
        // Refuse missing or unexplained provenance before retaining a migration backup or requesting entropy.
        foreach(var account in candidates)
        {
            var wallet=WorldService.ReadSavedWorld(account).Wallet.Baseline.Currencies;
            var expected=carryovers[account.AccountId];
            if(wallet.Any(x=>x.CurrencyId==89)||!wallet.Where(x=>x.CurrencyId==87).Select(x=>x.Balance).SequenceEqual(
                expected is null?Array.Empty<ulong>():[expected.Balance]))
                throw new InvalidDataException($"SoulCore role {account.AccountId} cannot reconcile existing87/89 with a complete signed local GroupDup currency history.");
        }
        var backup=new SaveManagement(store,backupRoot,clock).CreateBackup();var backupPath=Path.Combine(Path.GetFullPath(backupRoot),backup.BackupId);
        if(!File.ReadAllBytes(backupPath).SequenceEqual(original))throw new InvalidDataException("SoulCore migration backup differs from the exact original selected bytes.");
        var activated=store.Commit(pending=>
        {
            var ids=new List<ulong>();
            foreach(var account in pending.Accounts.Where(x=>x.World is not null&&x.SoulCore is null))
            {
                var carryover=carryovers[account.AccountId];
                var kind=carryover is null?"BackedMigration":SoulCoreMigrationGroupDupProof.Kind;
                service.Initialize(pending,account,clock.GetUtcNow(),new(kind,backupPath,sha,null,carryover));
                ids.Add(account.AccountId);
            }
            return ids.ToArray();
        });
        service.ValidateSourceReceipts(store.Read());
        return new(activated,backupPath,sha);
    }
}
