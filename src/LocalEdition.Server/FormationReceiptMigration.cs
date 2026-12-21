using System.Text.Json;

namespace LocalEdition.Server;

public sealed record FormationReceiptMigrationResult(bool Applied,string? BackupPath,FormationReceiptAudit Audit);
public static class FormationReceiptMigration
{
    public static bool TryRun(string[] args,string backupRoot)
    {
        if(!args.Contains("--migrate-formation-receipts",StringComparer.Ordinal))return false;
        if(args.Length!=4 || args[0]!="--migrate-formation-receipts" || args.Skip(1).Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Formation receipt migration requires --migrate-formation-receipts <save-copy> <complete-trusted-legacy-backup> <explicit-backup-sha256>.");
        var target=Path.GetFullPath(args[1]);
        var result=Apply(target,args[2],args[3],Path.Combine(Path.GetDirectoryName(target)!,"backups"),DateTimeOffset.UtcNow);
        Console.WriteLine(JsonSerializer.Serialize(result));return true;
    }
    public static FormationReceiptMigrationResult Apply(string targetPath,string legacyBackupPath,string expectedBackupSha256,string backupRoot,DateTimeOffset now)
    {
        var target=Path.GetFullPath(targetPath);var source=Path.GetFullPath(legacyBackupPath);
        if(target.Equals(source,StringComparison.OrdinalIgnoreCase))throw new ArgumentException("Migration requires a separate complete trusted legacy backup.");
        using var lease=LocalStore.AcquireWriterLease(target);
        var old=File.ReadAllBytes(target);var backup=File.ReadAllBytes(source);
        var hash=FormationReceiptPolicy.Hash(backup);
        if(!hash.Equals(expectedBackupSha256,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The explicitly selected legacy backup SHA256 does not match its actual complete bytes.");
        var data=JsonSerializer.Deserialize<SaveData>(old)??throw new InvalidDataException("Legacy formation save is null.");
        if(data.FormationReceiptRulesVersion is not null || data.FormationReceiptAudit is not null || File.Exists(target+FormationReceiptPolicy.AuthoritySuffix))
        {
            var current=MigrationStoreLoader.OpenForMigration(target,now).Read();FormationReceiptPolicy.RequireCurrent(current);
            if(current.FormationReceiptAudit!.LegacyBackupSha256!=hash)
                throw new InvalidDataException("An initialized/current save cannot capture or replace its frozen legacy authority.");
            return new(false,null,current.FormationReceiptAudit);
        }
        if(!old.SequenceEqual(backup))throw new InvalidDataException("The migration target must still equal the complete explicitly selected legacy backup; current or mixed state cannot supply legacy qualifications.");
        if(now.ToUnixTimeMilliseconds()<=0)throw new InvalidDataException("Formation migration requires an actual positive operation timestamp.");
        if(data.Operations is null || data.Operations.Values.Any(FormationReceiptPolicy.V2))
            throw new InvalidDataException("A new v2 receipt cannot be imported as genuine legacy history.");
        var rows=new List<LegacyFormationReceipt>();
        foreach(var (key,record) in data.Operations.Where(pair=>FormationReceiptPolicy.V1(pair.Value)).OrderBy(pair=>pair.Key,StringComparer.Ordinal))
        {
            using var json=JsonDocument.Parse(record.Response);
            var forbidden=record.ReceiptFormat==SoulToolService.Version?
                new[]{"FormationContextVersion","PartnersBefore","HeartMethodBefore","HeartMethodAtSeconds"}:
                new[]{"FormationContextVersion","HeartMethodBefore","HeartMethodAtSeconds"};
            if(forbidden.Any(field=>json.RootElement.TryGetProperty(field,out _)))
                throw new InvalidDataException("A legacy capture contains new formation-context fields; deleting or relabeling v2 receipts is not migration evidence.");
            var parts=key.Split('/');
            if(parts.Length!=3 || !ulong.TryParse(parts[0],out var owner) || !ushort.TryParse(parts[1],out var command))
                throw new InvalidDataException("Legacy formation operation key is malformed.");
            rows.Add(new(owner,command,key,FormationReceiptPolicy.RecordHash(record)));
        }
        var entries=rows.ToArray();var authority=FormationReceiptPolicy.NewAuthority(data,entries);
        data.FormationReceiptRulesVersion=FormationReceiptPolicy.Version;
        data.FormationReceiptAudit=FormationReceiptPolicy.Audit(data,authority,hash,now.ToUnixTimeMilliseconds(),entries,source);
        data.FormationReceiptAuthority=authority;
        _=LocalStore.ValidateSnapshot(JsonSerializer.SerializeToUtf8Bytes(data),authority,true);
        var retained=SaveManagement.WriteExactBackup(old,Path.Combine(backupRoot,"formation-legacy-prestate"),now);
        data.FormationReceiptAudit=FormationReceiptPolicy.Audit(data,authority,hash,now.ToUnixTimeMilliseconds(),entries,retained);
        FormationReceiptPolicy.Validate(data);
        FormationReceiptPolicy.WriteAuthority(target,authority);
        var complete=false;
        try
        {
            LocalStore.WriteFormationMigration(target,data);complete=true;
        }
        finally
        {
            if(!complete)File.Delete(target+FormationReceiptPolicy.AuthoritySuffix);
        }
        return new(true,retained,data.FormationReceiptAudit);
    }
}
