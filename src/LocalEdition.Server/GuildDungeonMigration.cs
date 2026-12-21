using System.Text.Json;

namespace LocalEdition.Server;

public static class GuildDungeonMigration
{
    public static GuildMigrationResult Apply(string path,string expectedSha256,DateTimeOffset now)
    {
        path=Path.GetFullPath(path);using var lease=LocalStore.AcquireWriterLease(path);var bytes=File.ReadAllBytes(path);
        if(FormationReceiptPolicy.Hash(bytes)!=expectedSha256 || now.ToUnixTimeMilliseconds()<=0) throw new InvalidDataException("Guild dungeon activation requires the exact current save SHA256 and positive clock.");
        var store=MigrationStoreLoader.OpenForMigration(path,now);var before=store.Read();FormationReceiptPolicy.RequireCurrent(before);
        if(before.GuildDungeon is not null) { GuildDungeonService.ValidateState(before);return new(false,null); }
        if(before.Guilds is null || before.GuildEconomy is null || before.GuildResearch is null) throw new InvalidDataException("Activate original guild organization, economy and research before its dungeon.");
        if(before.Operations.Values.Any(GuildDungeonService.IsReceipt) || before.Accounts.Any(row=>row.GuildDungeonRuleVersion is not null)) throw new InvalidDataException("Dungeon activation cannot infer or relabel previous dungeon history.");
        var at=now.ToUnixTimeMilliseconds();
        if(at<before.Guilds.ObservedAtMs || at<before.GuildEconomy.ObservedAtMs || at<before.GuildResearch.ObservedAtMs || before.Accounts.Where(row=>row.World is not null).Any(row=>WorldService.ReadSavedWorld(row).Ready.ServerTimeMs>(ulong)at))
            throw new InvalidDataException("Dungeon activation precedes an actual persisted observation.");
        var backup=SaveManagement.WriteExactBackup(bytes,Path.Combine(Path.GetDirectoryName(path)!,"backups","guild-dungeon"),now);store.CopyFormationAuthorityTo(backup);_=LocalStore.Open(backup);
        store.Commit(data=>
        {
            data.GuildDungeon=GuildDungeonService.NewState(at,expectedSha256);
            foreach(var account in data.Accounts.Where(row=>row.World is not null))
            {
                account.GuildDungeonRuleVersion=GuildDungeonService.Version;
                if(account.DailyTasks is not null) DailyTaskService.MigrateDungeonCounterState(account.DailyTasks);
            }
            GuildDungeonService.ValidateState(data);return true;
        });
        return new(true,backup);
    }
    public static bool TryRun(string[] args)
    {
        if(!args.Contains("--activate-guild-dungeon",StringComparer.Ordinal)) return false;
        if(args is not ["--activate-guild-dungeon",var path,var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha)) throw new ArgumentException("Expected --activate-guild-dungeon <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path,sha,DateTimeOffset.UtcNow)));return true;
    }
}
