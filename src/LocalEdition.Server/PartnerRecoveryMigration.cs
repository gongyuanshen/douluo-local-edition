using System.Text.Json;

namespace LocalEdition.Server;

public sealed record PartnerRecoveryActivation(string Version,string Origin,long AtMs,string? BackupPath,string? SaveSha256,string? AuthoritySha256);
public sealed record PartnerRecoveryMigrationResult(bool Applied,string? BackupPath,string BeforeSha256);

public static class PartnerRecoveryMigration
{
    public static bool TryRun(string[] args)
    {
        if(!args.Contains("--migrate-partner-recovery",StringComparer.Ordinal))return false;
        if(args is not["--migrate-partner-recovery",var save,var sha]||string.IsNullOrWhiteSpace(save))
            throw new ArgumentException("Partner recovery activation requires --migrate-partner-recovery <explicit-save-path> <current-save-sha256>.");
        var path=Path.GetFullPath(save);var result=Apply(path,sha,Path.Combine(Path.GetDirectoryName(path)!,"backups"),TimeProvider.System);
        Console.WriteLine(JsonSerializer.Serialize(result));return true;
    }
    public static PartnerRecoveryMigrationResult Apply(string path,string expectedSha,string backupRoot,TimeProvider clock)
    {
        path=Path.GetFullPath(path);using var lease=LocalStore.AcquireWriterLease(path);
        var original=File.ReadAllBytes(path);var sha=FormationReceiptPolicy.Hash(original);
        if(!sha.Equals(expectedSha,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Partner recovery activation requires the explicitly selected exact current save SHA256.");
        var store=MigrationStoreLoader.OpenForMigration(path,clock);var data=store.Read();FormationReceiptPolicy.RequireCurrent(data);
        if(data.FormationReceiptAudit!.PartnerRecovery is not null)return new(false,null,sha);
        var authority=File.ReadAllBytes(path+FormationReceiptPolicy.AuthoritySuffix);
        var backup=new SaveManagement(store,backupRoot,clock).CreateBackup();var backupPath=Path.Combine(Path.GetFullPath(backupRoot),backup.BackupId);
        if(!File.ReadAllBytes(backupPath).SequenceEqual(original)||!File.ReadAllBytes(backupPath+FormationReceiptPolicy.AuthoritySuffix).SequenceEqual(authority))
            throw new InvalidDataException("Partner recovery requires an exact paired save and independent-authority backup before activation.");
        store.Commit(pending=>
        {
            FormationReceiptPolicy.ActivatePartnerRecovery(pending,new(PartnerRecoveryService.Version,"BackedMigration",clock.GetUtcNow().ToUnixTimeMilliseconds(),backupPath,sha,FormationReceiptPolicy.Hash(authority)));
            return true;
        });
        return new(true,backupPath,sha);
    }
    internal static void Validate(PartnerRecoveryActivation? activation)
    {
        if(activation is null)return; // An old save remains unopened for184/185 until explicit activation.
        if(activation.Version!=PartnerRecoveryService.Version||activation.AtMs<0||activation.Origin is not("NewStore" or "BackedMigration"))
            throw new InvalidDataException("Partner recovery activation version or origin is invalid.");
        if(activation.Origin=="NewStore")
        {
            if(activation.BackupPath is not null||activation.SaveSha256 is not null||activation.AuthoritySha256 is not null||activation.AtMs!=0)
                throw new InvalidDataException("New-store partner recovery activation contains invented migration provenance.");
        }
        else if(activation.BackupPath is null||!Path.IsPathFullyQualified(activation.BackupPath)||!Hex(activation.SaveSha256)||!Hex(activation.AuthoritySha256))
            throw new InvalidDataException("Partner recovery migration lacks its exact paired-backup identity.");
    }
    public static void RequireActive(SaveData data)
    {
        FormationReceiptPolicy.RequireCurrent(data);
        if(data.FormationReceiptAudit!.PartnerRecovery is null)
            throw new InvalidDataException("Partner184/185 require explicit paired-backup --migrate-partner-recovery activation; existing cultivation history is never inferred.");
    }
    private static bool Hex(string? value)=>value is{Length:64}&&value.All(char.IsAsciiHexDigit);
}
