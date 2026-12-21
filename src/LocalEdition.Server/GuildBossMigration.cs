using System.Security.Cryptography;
using System.Text.Json;
namespace LocalEdition.Server;
public static class GuildBossMigration
{
    public static GuildMigrationResult Apply(string path,string expectedSha256,DateTimeOffset now)
    {
        path=Path.GetFullPath(path);using var lease=LocalStore.AcquireWriterLease(path);var bytes=File.ReadAllBytes(path);
        if(FormationReceiptPolicy.Hash(bytes)!=expectedSha256 || now.ToUnixTimeMilliseconds()<=0)throw new InvalidDataException("Boss activation requires exact current save SHA256 and positive clock.");
        var store=MigrationStoreLoader.OpenForMigration(path,now);var before=store.Read();FormationReceiptPolicy.RequireCurrent(before);
        if(before.GuildBoss is not null){GuildBossService.ValidateState(before);return new(false,null);}
        if(before.Guilds is null || before.GuildEconomy is null || before.GuildResearch is null || before.GuildDungeon is null)throw new InvalidDataException("Activate organization/economy/research/dungeon before Boss.");
        if(before.Operations.Values.Any(GuildBossService.IsReceipt) || before.Accounts.Any(account=>account.GuildBossRuleVersion is not null))throw new InvalidDataException("Boss activation cannot relabel existing history.");
        var at=now.ToUnixTimeMilliseconds();if(at<before.Guilds.ObservedAtMs || at<before.GuildEconomy.ObservedAtMs || at<before.GuildResearch.ObservedAtMs || at<before.GuildDungeon.ObservedAtMs || before.Accounts.Where(account=>account.World is not null).Any(account=>WorldService.ReadSavedWorld(account).Ready.ServerTimeMs>(ulong)at || account.ObservedWorldInteractionAtMs>(ulong)at))throw new InvalidDataException("Boss activation precedes durable observation.");
        var backup=SaveManagement.WriteExactBackup(bytes,Path.Combine(Path.GetDirectoryName(path)!,"backups","guild-boss"),now);store.CopyFormationAuthorityTo(backup);_=LocalStore.Open(backup);
        store.Commit(data=>{data.GuildBoss=GuildBossService.NewState(at,expectedSha256,RandomNumberGenerator.GetBytes(32));GuildBossService.SealActivation(data);foreach(var account in data.Accounts.Where(account=>account.World is not null))account.GuildBossRuleVersion=GuildBossService.Version;GuildBossService.ValidateState(data);return true;});return new(true,backup);
    }
    public static bool TryRun(string[] args)
    {
        if(!args.Contains("--activate-guild-boss",StringComparer.Ordinal))return false;
        if(args is not ["--activate-guild-boss",var path,var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))throw new ArgumentException("Expected --activate-guild-boss <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path,sha,DateTimeOffset.UtcNow)));return true;
    }
}
