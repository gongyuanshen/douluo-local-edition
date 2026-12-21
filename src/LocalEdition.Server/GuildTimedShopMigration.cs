using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

public static class GuildTimedShopMigration
{
    public static GuildMigrationResult Apply(string path,string expectedSha256,DateTimeOffset now)
    {
        path=Path.GetFullPath(path);using var lease=LocalStore.AcquireWriterLease(path);var bytes=File.ReadAllBytes(path);
        if(FormationReceiptPolicy.Hash(bytes)!=expectedSha256 || now.ToUnixTimeMilliseconds()<=0)throw new InvalidDataException("Timed shop activation requires the exact current save SHA256 and positive clock.");
        var store=MigrationStoreLoader.OpenForMigration(path,now);var before=store.Read();FormationReceiptPolicy.RequireCurrent(before);
        if(before.GuildTimedShop is not null) { GuildTimedShopService.ValidateState(before);return new(false,null); }
        if(before.Guilds is null || before.GuildEconomy is null || before.GuildResearch is null || before.GuildDungeon is null)throw new InvalidDataException("Activate original guild organization,economy,research and dungeon before timed shop.");
        if(before.Operations.Values.Any(GuildTimedShopService.IsReceipt) || before.Accounts.Any(account=>account.GuildTimedShopRuleVersion is not null))throw new InvalidDataException("Timed activation cannot relabel previous shop history.");
        var at=now.ToUnixTimeMilliseconds();
        if(at<before.Guilds.ObservedAtMs || at<before.GuildEconomy.ObservedAtMs || at<before.GuildResearch.ObservedAtMs || at<before.GuildDungeon.ObservedAtMs ||
            before.Accounts.Where(account=>account.World is not null).Any(account=>WorldService.ReadSavedWorld(account).Ready.ServerTimeMs>(ulong)at))throw new InvalidDataException("Timed activation precedes an actual durable observation.");
        _=GuildTimedShopService.Window(now);
        var backup=SaveManagement.WriteExactBackup(bytes,Path.Combine(Path.GetDirectoryName(path)!,"backups","guild-timed-shop"),now);store.CopyFormationAuthorityTo(backup);_=LocalStore.Open(backup);
        store.Commit(data=>
        {
            data.GuildTimedShop=GuildTimedShopService.NewState(at,expectedSha256,RandomNumberGenerator.GetBytes(32));GuildTimedShopService.SealActivation(data);
            foreach(var account in data.Accounts.Where(account=>account.World is not null))account.GuildTimedShopRuleVersion=GuildTimedShopService.Version;
            GuildTimedShopService.ValidateState(data);return true;
        });
        return new(true,backup);
    }
    public static bool TryRun(string[] args)
    {
        if(!args.Contains("--activate-guild-timed-shop",StringComparer.Ordinal))return false;
        if(args is not ["--activate-guild-timed-shop",var path,var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))throw new ArgumentException("Expected --activate-guild-timed-shop <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path,sha,DateTimeOffset.UtcNow)));return true;
    }
}
