using System.Text.Json;
namespace LocalEdition.Server;
public sealed record MineMigrationResult(bool Applied,string? BackupPath);
public static class MineMigration
{
 public static bool TryRun(string[] args)
 {
  if(!args.Contains("--migrate-mine",StringComparer.Ordinal))return false;
  if(args is not["--migrate-mine",var path,var hash]||string.IsNullOrWhiteSpace(path))throw new ArgumentException("Mine migration requires --migrate-mine <explicit-save-path> <current-save-sha256>.");
  Console.WriteLine(JsonSerializer.Serialize(Apply(path,hash,Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!,"backups","mine"),DateTimeOffset.UtcNow)));return true;
 }
 public static MineMigrationResult Apply(string targetPath,string expectedSha256,string backupRoot,DateTimeOffset now)
 {
  var path=Path.GetFullPath(targetPath);using var lease=LocalStore.AcquireWriterLease(path);var original=File.ReadAllBytes(path);
  if(FormationReceiptPolicy.Hash(original)!=expectedSha256||now.ToUnixTimeMilliseconds()<=0)throw new InvalidDataException("Mine activation requires the exact current save SHA and actual positive time.");
  var store=MigrationStoreLoader.OpenForMigration(path,now);var data=store.Read();FormationReceiptPolicy.RequireCurrent(data);_=WorldPublicationPolicy.RequireActive(data);
  if(data.FormationReceiptAudit!.Mine is not null){MineStorage.ValidateState(data);return new(false,null);}
  if(data.FormationReceiptAudit.Titles is null)throw new InvalidDataException("Mine activation requires reviewed actual title history before timing can be captured.");
  var imports=new List<MineImportedAccount>();
  foreach(var account in data.Accounts.Where(x=>x.World is not null))
  {
   if(account.Mine is not null||account.Titles is null)throw new InvalidDataException("Mine activation encountered unknown existing state or absent title history.");
   var world=WorldService.ReadSavedWorld(account);MineStorage.ValidateOld(world.Mine.Baseline);
   if(now.ToUnixTimeMilliseconds()<checked((long)world.Ready.ServerTimeMs))throw new InvalidDataException("Mine activation clock precedes actual role state.");
   account.Mine=MineStorage.Initial(now);imports.Add(new(account.AccountId,account.Mine));
  }
  var authority=File.ReadAllBytes(path+FormationReceiptPolicy.AuthoritySuffix);var backup=SaveManagement.WriteExactBackup(original,backupRoot,now);
  using(var file=new FileStream(backup+FormationReceiptPolicy.AuthoritySuffix,FileMode.CreateNew,FileAccess.Write,FileShare.None)){file.Write(authority);file.Flush(true);}
  var activation=new MineActivation(MineCatalog.RuleVersion,MineStorage.SourceSha256,FormationReceiptPolicy.Hash(original),backup,now.ToUnixTimeMilliseconds(),imports.ToArray());
  var nextAuthority=data.FormationReceiptAuthority! with{MineActivationSha256=ActivationHash(activation)};data.FormationReceiptAuthority=nextAuthority;FormationReceiptPolicy.ActivateMine(data,activation);
  _=LocalStore.ValidateSnapshot(JsonSerializer.SerializeToUtf8Bytes(data),nextAuthority,true);
  var staged=path+".mine-authority-"+Guid.NewGuid().ToString("N");
  try
  {
   using(var file=new FileStream(staged,FileMode.CreateNew,FileAccess.Write,FileShare.None)){JsonSerializer.Serialize(file,nextAuthority);file.Flush(true);}
   LocalStore.WriteFormationMigration(path,data);File.Replace(staged,path+FormationReceiptPolicy.AuthoritySuffix,null);
  }
  catch(Exception error)when(error is IOException or UnauthorizedAccessException){throw new IOException("Mine paired activation was interrupted. Reopen refuses a mismatched pair; explicitly restore the retained complete pair at "+backup,error);}
  finally{if(File.Exists(staged))File.Delete(staged);}
  _=LocalStore.Open(path);return new(true,backup);
 }
 internal static string ActivationHash(MineActivation value)=>FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(value));
 internal static void ValidateActivation(MineActivation value)
 {
  if(value.Version!=MineCatalog.RuleVersion||value.SourceSha256!=MineStorage.SourceSha256||value.BeforeSaveSha256 is not{Length:64}||!value.BeforeSaveSha256.All(char.IsAsciiHexDigit)||!Path.IsPathFullyQualified(value.BackupPath)||value.AtMs<=0||value.Accounts is null||value.Accounts.Any(x=>x.AccountId==0)||value.Accounts.Select(x=>x.AccountId).Distinct().Count()!=value.Accounts.Length)throw new InvalidDataException("Mine signed activation source,backup or account identities differ.");
  foreach(var row in value.Accounts)if(!JsonSerializer.SerializeToUtf8Bytes(row.Initial).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(MineStorage.Initial(DateTimeOffset.FromUnixTimeMilliseconds(value.AtMs)))))throw new InvalidDataException("Mine imported initial state differs from the explicitly activated original empty domain.");
 }
}
