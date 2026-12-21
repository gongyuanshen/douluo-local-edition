using System.Text.Json;

namespace LocalEdition.Server;

public sealed record TitleAcquisitionMigrationResult(bool Applied,string? BackupPath);
public static class TitleAcquisitionMigration
{
    public static bool TryRun(string[] args)
    {
        if(!args.Contains("--migrate-title-sources",StringComparer.Ordinal))return false;
        if(args is not["--migrate-title-sources",var path,var hash]||string.IsNullOrWhiteSpace(path))throw new ArgumentException("Title source activation requires --migrate-title-sources <explicit-save-path> <current-save-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path,hash,Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!,"backups","title-sources"),DateTimeOffset.UtcNow)));return true;
    }
    public static TitleAcquisitionMigrationResult Apply(string targetPath,string expectedSha256,string backupRoot,DateTimeOffset now)
    {
        var path=Path.GetFullPath(targetPath);using var lease=LocalStore.AcquireWriterLease(path);var original=File.ReadAllBytes(path);
        if(!FormationReceiptPolicy.Hash(original).Equals(expectedSha256,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Title source activation current save SHA256 differs from explicit input.");
        var store=MigrationStoreLoader.OpenForMigration(path,now);var data=store.Read();FormationReceiptPolicy.RequireCurrent(data);_=WorldPublicationPolicy.RequireActive(data);
        if(data.FormationReceiptAudit!.Titles is null)throw new InvalidDataException("Title source policy requires explicit title/S02 activation first.");
        if(data.FormationReceiptAudit.TitleAcquisition is not null){TitleAcquisitionService.ValidateState(data);return new(false,null);}
        if(now.ToUnixTimeMilliseconds()<=0)throw new InvalidDataException("Title source activation requires positive time.");
        var roleIds=data.Accounts.Where(x=>x.World is not null).Select(x=>x.AccountId).ToArray();
        foreach(var account in data.Accounts)
        {
            if(account.TitleAcquisition is not null)throw new InvalidDataException("Unactivated account already has title-source data.");
            if(account.World is null)continue;
            if((ulong)now.ToUnixTimeMilliseconds()<WorldService.ReadSavedWorld(account).Ready.ServerTimeMs)throw new InvalidDataException("Title source activation predates the saved role clock.");
            account.TitleAcquisition=TitleAcquisitionService.Initial(now.ToUnixTimeMilliseconds());
        }
        _=new TitleAcquisitionCatalog().Routes;
        var authority=File.ReadAllBytes(path+FormationReceiptPolicy.AuthoritySuffix);var backup=SaveManagement.WriteExactBackup(original,backupRoot,now);
        using(var file=new FileStream(backup+FormationReceiptPolicy.AuthoritySuffix,FileMode.CreateNew,FileAccess.Write,FileShare.None)){file.Write(authority);file.Flush(true);}
        var activation=new TitleAcquisitionActivation(TitleAcquisitionCatalog.Version,TitleAcquisitionCatalog.SourceSha256,TitleAcquisitionCatalog.PolicySha256,
            FormationReceiptPolicy.Hash(original),backup,now.ToUnixTimeMilliseconds(),data.FormationReceiptAudit.CurrentReceipts.Length,roleIds);
        var nextAuthority=data.FormationReceiptAuthority! with{TitleAcquisitionActivationSha256=ActivationHash(activation)};data.FormationReceiptAuthority=nextAuthority;
        FormationReceiptPolicy.ActivateTitleAcquisition(data,activation);
        _=LocalStore.ValidateSnapshot(JsonSerializer.SerializeToUtf8Bytes(data),nextAuthority,true);
        var staged=path+".title-source-authority-"+Guid.NewGuid().ToString("N");
        try
        {
            using(var file=new FileStream(staged,FileMode.CreateNew,FileAccess.Write,FileShare.None)){JsonSerializer.Serialize(file,nextAuthority);file.Flush(true);}
            LocalStore.WriteFormationMigration(path,data);File.Replace(staged,path+FormationReceiptPolicy.AuthoritySuffix,null);
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException)
        {throw new IOException("Title source activation could not replace the complete save/authority pair. Reopen rejects a mismatched pair; explicitly restore the retained pair at "+backup,error);}
        finally{if(File.Exists(staged))File.Delete(staged);}
        _=LocalStore.Open(path);return new(true,backup);
    }
    internal static string ActivationHash(TitleAcquisitionActivation value)=>FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(value));
    internal static void ValidateActivation(TitleAcquisitionActivation value)
    {
        if(value.Version!=TitleAcquisitionCatalog.Version||value.SourceSha256!=TitleAcquisitionCatalog.SourceSha256||value.PolicySha256!=TitleAcquisitionCatalog.PolicySha256||
            value.BeforeSaveSha256 is not{Length:64}||!value.BeforeSaveSha256.All(char.IsAsciiHexDigit)||!Path.IsPathFullyQualified(value.BackupPath)||value.AtMs<=0||value.ExistingReceiptCount<0||
            value.ExistingRoleIds is null||value.ExistingRoleIds.Any(x=>x==0)||value.ExistingRoleIds.Distinct().Count()!=value.ExistingRoleIds.Length)
            throw new InvalidDataException("Signed title-source activation identity,source,backup,clock or zero-origin registry differs.");
    }
}
