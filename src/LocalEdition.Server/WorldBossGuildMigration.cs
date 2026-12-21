using System.Text.Json;
namespace LocalEdition.Server;
public static class WorldBossGuildMigration
{
    public static GuildMigrationResult Apply(string path,string expectedSha256,DateTimeOffset now)
    {
        path=Path.GetFullPath(path);using var lease=LocalStore.AcquireWriterLease(path);var bytes=File.ReadAllBytes(path);
        if(FormationReceiptPolicy.Hash(bytes)!=expectedSha256)throw new InvalidDataException("Guild-rank activation requires the exact current save SHA256.");
        var store=MigrationStoreLoader.OpenForMigration(path,now);var before=store.Read();FormationReceiptPolicy.RequireCurrent(before);
        if(before.WorldBossGuild is not null){WorldBossGuildService.Validate(before);return new(false,null);}
        var backup=SaveManagement.WriteExactBackup(bytes,Path.Combine(Path.GetDirectoryName(path)!,"backups","world-boss-guild"),now);store.CopyFormationAuthorityTo(backup);_=LocalStore.Open(backup);
        store.Commit(data=>{WorldBossGuildService.Activate(data,now.ToUnixTimeMilliseconds(),expectedSha256);WorldBossGuildService.Validate(data);return true;});
        return new(true,backup);
    }
    public static bool TryRun(string[] args)
    {
        if(!args.Contains("--activate-world-boss-guild",StringComparer.Ordinal))return false;
        if(args is not ["--activate-world-boss-guild",var path,var sha])throw new ArgumentException("Expected --activate-world-boss-guild <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path,sha,DateTimeOffset.UtcNow)));return true;
    }
}
