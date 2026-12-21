using System.Text.Json;
namespace LocalEdition.Server;
public static class GuildDungeonResetMigration
{
    public static GuildMigrationResult Apply(string path,string expectedSha256,DateTimeOffset now)
    {
        path=Path.GetFullPath(path);using var lease=LocalStore.AcquireWriterLease(path);var bytes=File.ReadAllBytes(path);
        if(FormationReceiptPolicy.Hash(bytes)!=expectedSha256 || now.ToUnixTimeMilliseconds()<=0)throw new InvalidDataException("Reset activation needs exact current save SHA256 and positive clock.");
        var store=MigrationStoreLoader.OpenForMigration(path,now);var before=store.Read();FormationReceiptPolicy.RequireCurrent(before);
        if(before.GuildDungeonReset is not null){GuildDungeonResetService.ValidateState(before);return new(false,null);}
        if(before.Guilds is null || before.GuildEconomy is null || before.GuildResearch is null || before.GuildDungeon is null)throw new InvalidDataException("Activate organization, economy, research and dungeon before reset policies.");
        if(before.Operations.Values.Any(GuildDungeonResetService.IsReceipt) || before.Accounts.Any(account=>account.GuildDungeonResetRuleVersion is not null))throw new InvalidDataException("Reset activation cannot relabel old history.");
        var at=now.ToUnixTimeMilliseconds();
        if(at<before.Guilds.ObservedAtMs || at<before.GuildEconomy.ObservedAtMs || at<before.GuildResearch.ObservedAtMs || at<before.GuildDungeon.ObservedAtMs ||
            before.Accounts.Where(account=>account.World is not null).Any(account=>WorldService.ReadSavedWorld(account).Ready.ServerTimeMs>checked((ulong)at) || account.ObservedWorldInteractionAtMs>checked((ulong)at)))throw new InvalidDataException("Reset activation precedes a durable observation.");
        var backup=SaveManagement.WriteExactBackup(bytes,Path.Combine(Path.GetDirectoryName(path)!,"backups","guild-dungeon-reset"),now);store.CopyFormationAuthorityTo(backup);_=LocalStore.Open(backup);
        store.Commit(data=>
        {
            data.GuildDungeonReset=GuildDungeonResetService.NewState(at,expectedSha256,data.GuildDungeon!.NextSequence);GuildDungeonResetService.SealActivation(data);
            foreach(var account in data.Accounts.Where(account=>account.World is not null))account.GuildDungeonResetRuleVersion=GuildDungeonResetService.Version;
            GuildDungeonResetService.ValidateState(data);return true;
        });return new(true,backup);
    }
    public static bool TryRun(string[] args)
    {
        if(!args.Contains("--activate-guild-dungeon-reset",StringComparer.Ordinal))return false;
        if(args is not ["--activate-guild-dungeon-reset",var path,var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))throw new ArgumentException("Expected --activate-guild-dungeon-reset <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path,sha,DateTimeOffset.UtcNow)));return true;
    }
}
