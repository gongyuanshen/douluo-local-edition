using System.Text.Json;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record RecruitU06Activation(string Version,string Origin,long AtMs,string? BackupPath,string? SaveSha256,string? AuthoritySha256);
public sealed record RecruitU06MigrationResult(bool Applied,string? BackupPath,string BeforeSha256);
public static class RecruitU06Migration
{
    public static bool TryRun(string[] args)
    {
        if(!args.Contains("--migrate-recruit-u06",StringComparer.Ordinal))return false;
        if(args is not["--migrate-recruit-u06",var path,var hash])throw new ArgumentException("U06 migration requires explicit save path and exact current SHA256.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path,hash,Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!,"backups","recruit-u06"),TimeProvider.System)));return true;
    }
    public static RecruitU06MigrationResult Apply(string path,string expectedSha,string backupRoot,TimeProvider clock)
    {
        path=Path.GetFullPath(path);using var lease=LocalStore.AcquireWriterLease(path);var original=File.ReadAllBytes(path);var hash=FormationReceiptPolicy.Hash(original);
        if(!hash.Equals(expectedSha,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("U06 migration requires the exact selected current save hash.");
        var store=MigrationStoreLoader.OpenForMigration(path,clock);var data=store.Read();_=WorldPublicationPolicy.RequireActive(data);
        if(data.FormationReceiptAudit!.RecruitU06 is not null)return new(false,null,hash);
        foreach(var account in data.Accounts)
        {
            if(account.RecruitU06 is not null||account.World is not null&&EnterWorldResponse.Parser.ParseFrom(account.World).Shop.Baseline.RecruitPools.Any(x=>x.PoolId is 3 or 10)||data.Operations.Values.Any(RecruitU06Service.IsReceipt))throw new InvalidDataException("Unknown prior U06 state or history cannot be reset or inferred by migration.");
            if(account.DailyTasks is{} tasks&&tasks.CounterRuleVersion is not(DailyTaskService.PatrolCounterVersion or DailyTaskService.CounterVersion or DailyTaskService.FriendCounterVersion or DailyTaskService.GuildCounterVersion or DailyTaskService.DungeonCounterVersion or DailyTaskService.ForbiddenCounterVersion))throw new InvalidDataException("First explicitly migrate older task versions to their existing current patrol counter contract.");
        }
        var authority=File.ReadAllBytes(path+FormationReceiptPolicy.AuthoritySuffix);var backup=new SaveManagement(store,backupRoot,clock).CreateBackup();var backupPath=Path.Combine(Path.GetFullPath(backupRoot),backup.BackupId);
        if(!File.ReadAllBytes(backupPath).SequenceEqual(original)||!File.ReadAllBytes(backupPath+FormationReceiptPolicy.AuthoritySuffix).SequenceEqual(authority))throw new InvalidDataException("U06 activation requires exact paired backup before mutation.");
        store.Commit(pending=>
        {
            foreach(var account in pending.Accounts.Where(x=>x.World is not null))
            {
                var world=EnterWorldResponse.Parser.ParseFrom(account.World);
                // Explicitly activate the accepted empty historical baseline before adding U06.
                // Do not settle time: old shop dates, purchases and existing pool counters stay exact.
                RecruitService.InitializeLegacyPools(world.Shop.Baseline);
                RecruitU06Service.Initialize(account,world,clock.GetUtcNow());
                if(account.DailyTasks is{} tasks)DailyTaskService.MigrateCounterState(tasks);
                account.World=world.ToByteArray();
            }
            FormationReceiptPolicy.ActivateRecruitU06(pending,new(RecruitU06Catalog.Version,"BackedMigration",clock.GetUtcNow().ToUnixTimeMilliseconds(),backupPath,hash,FormationReceiptPolicy.Hash(authority)));return true;
        });return new(true,backupPath,hash);
    }
    internal static void ValidateActivation(RecruitU06Activation? activation)
    {
        if(activation is null)return;
        if(activation.Version!=RecruitU06Catalog.Version||activation.Origin is not("NewStore" or "BackedMigration")||activation.AtMs<0)throw new InvalidDataException("U06 explicit activation identity differs.");
        if(activation.Origin=="NewStore"){if(activation.AtMs!=0||activation.BackupPath is not null||activation.SaveSha256 is not null||activation.AuthoritySha256 is not null)throw new InvalidDataException("New U06 activation invents migration history.");}
        else if(activation.BackupPath is null||!Path.IsPathFullyQualified(activation.BackupPath)||!Hex(activation.SaveSha256)||!Hex(activation.AuthoritySha256))throw new InvalidDataException("U06 activation lacks its exact paired-backup identity.");
    }
    public static void RequireActive(SaveData data)
    {FormationReceiptPolicy.RequireCurrent(data);if(data.FormationReceiptAudit!.RecruitU06 is null)throw new InvalidDataException("U06 requires explicit paired-backup --migrate-recruit-u06 activation, not an implicit query upgrade.");}
    private static bool Hex(string? value)=>value is{Length:64}&&value.All(char.IsAsciiHexDigit);
}
