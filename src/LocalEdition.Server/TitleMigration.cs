using System.Text.Json;
using DLHH.Protocol.Title.V1;
using Google.Protobuf;
namespace LocalEdition.Server;

public sealed record TitleMigrationResult(bool Applied,string? BackupPath);
public static class TitleMigration
{
    public static bool TryRun(string[] args)
    {
        if(!args.Contains("--migrate-titles",StringComparer.Ordinal))return false;
        if(args is not["--migrate-titles",var path,var hash]||string.IsNullOrWhiteSpace(path))throw new ArgumentException("Title migration requires --migrate-titles <explicit-save-path> <current-save-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path,hash,Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!,"backups","titles"),DateTimeOffset.UtcNow)));return true;
    }
    public static TitleMigrationResult Apply(string targetPath,string expectedSha256,string backupRoot,DateTimeOffset now)
    {
        var path=Path.GetFullPath(targetPath);using var lease=LocalStore.AcquireWriterLease(path);var original=File.ReadAllBytes(path);
        if(!FormationReceiptPolicy.Hash(original).Equals(expectedSha256,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Title migration current save SHA256 differs from explicit input.");
        var store=MigrationStoreLoader.OpenForMigration(path,now);var data=store.Read();FormationReceiptPolicy.RequireCurrent(data);_=WorldPublicationPolicy.RequireActive(data);
        if(data.FormationReceiptAudit!.Titles is not null){TitleService.ValidateState(data);return new(false,null);}
        if(now.ToUnixTimeMilliseconds()<=0)throw new InvalidDataException("Title migration requires positive operation time.");
        var rules=new TitleRulesCatalog();var imports=new List<TitleImportedAccount>();
        foreach(var account in data.Accounts.Where(x=>x.World is not null))
        {
            if(account.Titles is not null)throw new InvalidDataException("Unactivated account already has title state.");
            var raw=WorldService.ReadSavedWorld(account).Title?.Baseline??throw new InvalidDataException("Old title baseline is absent; ownership semantics are unknown.");
            ValidateImported(raw,rules);var bytes=raw.ToByteArray();imports.Add(new(account.AccountId,bytes));account.Titles=new(TitleRulesCatalog.Version,bytes.ToArray());
        }
        var authority=File.ReadAllBytes(path+FormationReceiptPolicy.AuthoritySuffix);
        // Validate every account before creating the exact retained pair or replacing the save.
        var backup=SaveManagement.WriteExactBackup(original,backupRoot,now);
        using(var file=new FileStream(backup+FormationReceiptPolicy.AuthoritySuffix,FileMode.CreateNew,FileAccess.Write,FileShare.None)){file.Write(authority);file.Flush(flushToDisk:true);}
        var activation=new TitleActivation(TitleRulesCatalog.Version,rules.SourceSha256,rules.PolicySha256,rules.CatalogSha256,FormationReceiptPolicy.Hash(original),backup,now.ToUnixTimeMilliseconds(),imports.ToArray());
        var nextAuthority=data.FormationReceiptAuthority! with{TitleActivationSha256=ActivationHash(activation)};
        data.FormationReceiptAuthority=nextAuthority;
        FormationReceiptPolicy.ActivateTitles(data,activation);
        _=LocalStore.ValidateSnapshot(JsonSerializer.SerializeToUtf8Bytes(data),data.FormationReceiptAuthority,true);
        var staged=path+".title-authority-"+Guid.NewGuid().ToString("N");
        try
        {
            using(var file=new FileStream(staged,FileMode.CreateNew,FileAccess.Write,FileShare.None)){JsonSerializer.Serialize(file,nextAuthority);file.Flush(flushToDisk:true);}
            LocalStore.WriteFormationMigration(path,data);File.Replace(staged,path+FormationReceiptPolicy.AuthoritySuffix,null);
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException)
        {throw new IOException("Title migration could not replace the complete save/authority pair. Reopen rejects a mismatched pair; explicitly restore the retained pair at "+backup,error);}
        finally{if(File.Exists(staged))File.Delete(staged);}
        _=LocalStore.Open(path);return new(true,backup);
    }
    internal static string ActivationHash(TitleActivation activation)=>FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(activation));
    internal static void ValidateActivation(TitleActivation activation)
    {
        var rules=new TitleRulesCatalog();
        if(activation.Version!=TitleRulesCatalog.Version||activation.SourceSha256!=rules.SourceSha256||activation.PolicySha256!=rules.PolicySha256||activation.CatalogSha256!=rules.CatalogSha256||activation.BeforeSaveSha256 is not{Length:64}||!activation.BeforeSaveSha256.All(char.IsAsciiHexDigit)||!Path.IsPathFullyQualified(activation.BackupPath)||activation.AtMs<=0||activation.Accounts is null||activation.Accounts.Select(x=>x.AccountId).Distinct().Count()!=activation.Accounts.Length)throw new InvalidDataException("Signed title activation source,policy,backup or account registry differs.");
        foreach(var account in activation.Accounts){if(account.AccountId==0)throw new InvalidDataException("Imported title account ID is zero.");ValidateImported(TitleBaseline.Parser.ParseFrom(account.RawBaseline),rules);}
    }
    private static void ValidateImported(TitleBaseline raw,TitleRulesCatalog rules)
    {
        if(raw.Titles.Select(x=>x.TitleId).Distinct().Count()!=raw.Titles.Count||raw.ActiveTitleId!=0&&!raw.Titles.Any(x=>x.TitleId==raw.ActiveTitleId))throw new InvalidDataException("Old title ownership or selection is ambiguous.");
        foreach(var owned in raw.Titles)
        {
            if(!rules.Contains(owned.TitleId)||owned.ActivatedAtMs==0||owned.UseExpiresAtMs!=0&&owned.UseExpiresAtMs<=owned.ActivatedAtMs)throw new InvalidDataException("Old title ownership has unknown ID or invalid original lifetime.");
            if(owned.TitleId==157)
            {
                var evidence=raw.Definitions.Where(x=>x.DefinitionId==157).ToArray();var chosen=rules.Get(157);
                if(evidence.Length!=1||evidence[0].Name!=chosen.Name||evidence[0].CommodityId!=42057||evidence[0].EffectiveDays!=7||!chosen.Bonus.Equals(evidence[0].Bonus)||owned.UseExpiresAtMs==0)throw new InvalidDataException("157 ownership semantics are unknown or differ from approved 神界尊者7days. Retain original pair and resolve this migration conflict explicitly; never shorten or re-sign.");
            }
        }
    }
}
