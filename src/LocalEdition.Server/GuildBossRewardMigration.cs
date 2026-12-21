using System.Text.Json;
namespace LocalEdition.Server;
public static class GuildBossRewardMigration
{
    public static GuildMigrationResult Apply(string path,string expectedSha256,DateTimeOffset now)
    {
        path=Path.GetFullPath(path);using var lease=LocalStore.AcquireWriterLease(path);var bytes=File.ReadAllBytes(path);
        if(FormationReceiptPolicy.Hash(bytes)!=expectedSha256 || now.ToUnixTimeMilliseconds()<=0)throw new InvalidDataException("Boss daily rewards require exact current save SHA256 and positive activation clock.");
        var store=MigrationStoreLoader.OpenForMigration(path,now);var before=store.Read();FormationReceiptPolicy.RequireCurrent(before);
        if(before.GuildBossRewards is not null){GuildBossRewardService.ValidateState(before);return new(false,null);}
        if(before.GuildBoss is null || before.Guilds is null || before.GuildEconomy is null || before.GuildResearch is null || before.GuildDungeon is null)throw new InvalidDataException("Boss attacks and original guild domains must be activated first.");
        if(before.Operations.Values.Any(GuildBossRewardService.IsReceipt) || before.Accounts.Any(account=>account.GuildBossRewardRuleVersion is not null))throw new InvalidDataException("Boss rewards cannot relabel historical claims.");
        var at=now.ToUnixTimeMilliseconds();if(at<before.GuildBoss.ObservedAtMs || at<before.Guilds.ObservedAtMs || at<before.GuildEconomy.ObservedAtMs || at<before.GuildResearch.ObservedAtMs || at<before.GuildDungeon.ObservedAtMs || before.Accounts.Where(account=>account.World is not null).Any(account=>WorldService.ReadSavedWorld(account).Ready.ServerTimeMs>(ulong)at || account.ObservedWorldInteractionAtMs>(ulong)at))throw new InvalidDataException("Boss rewards activation precedes a durable observation.");
        var backup=SaveManagement.WriteExactBackup(bytes,Path.Combine(Path.GetDirectoryName(path)!,"backups","guild-boss-rewards"),now);store.CopyFormationAuthorityTo(backup);_=LocalStore.Open(backup);
        store.Commit(data=>{data.GuildBossRewards=GuildBossRewardService.NewState(at,expectedSha256,data.GuildBoss!.NextSequence);GuildBossRewardService.SealActivation(data);foreach(var account in data.Accounts.Where(account=>account.World is not null))account.GuildBossRewardRuleVersion=GuildBossRewardService.Version;GuildBossRewardService.ValidateState(data);return true;});return new(true,backup);
    }
    public static bool TryRun(string[] args)
    {
        if(!args.Contains("--activate-guild-boss-rewards",StringComparer.Ordinal))return false;
        if(args is not ["--activate-guild-boss-rewards",var path,var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))throw new ArgumentException("Expected --activate-guild-boss-rewards <explicit-save> <current-sha256>.");Console.WriteLine(JsonSerializer.Serialize(Apply(path,sha,DateTimeOffset.UtcNow)));return true;
    }
}
