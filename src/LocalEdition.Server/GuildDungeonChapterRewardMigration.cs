using System.Text.Json;

namespace LocalEdition.Server;

public static class GuildDungeonChapterRewardMigration
{
    public static GuildMigrationResult Apply(string path,string expectedSha256,DateTimeOffset now)
    {
        path=Path.GetFullPath(path);using var lease=LocalStore.AcquireWriterLease(path);var bytes=File.ReadAllBytes(path);
        if(FormationReceiptPolicy.Hash(bytes)!=expectedSha256 || now.ToUnixTimeMilliseconds()<=0)throw new InvalidDataException("Dungeon chapter reward activation requires the exact current save SHA256 and positive clock.");
        var store=MigrationStoreLoader.OpenForMigration(path,now);var before=store.Read();FormationReceiptPolicy.RequireCurrent(before);
        if(before.GuildDungeonChapterRewards is not null) { GuildDungeonChapterRewardService.ValidateState(before);return new(false,null); }
        if(before.Guilds is null || before.GuildEconomy is null || before.GuildResearch is null || before.GuildDungeon is null)throw new InvalidDataException("Activate original guild organization,economy,research and dungeon before dungeon chapter rewards.");
        if(before.Operations.Values.Any(GuildDungeonChapterRewardService.IsReceipt) || before.Accounts.Any(account=>account.GuildDungeonChapterRewardRuleVersion is not null))throw new InvalidDataException("Chapter activation cannot relabel previous chapter reward history.");
        var at=now.ToUnixTimeMilliseconds();
        if(at<before.Guilds.ObservedAtMs || at<before.GuildEconomy.ObservedAtMs || at<before.GuildResearch.ObservedAtMs || at<before.GuildDungeon.ObservedAtMs ||
            before.Accounts.Where(account=>account.World is not null).Any(account=>WorldService.ReadSavedWorld(account).Ready.ServerTimeMs>(ulong)at))throw new InvalidDataException("Chapter activation precedes an actual durable observation.");
        var backup=SaveManagement.WriteExactBackup(bytes,Path.Combine(Path.GetDirectoryName(path)!,"backups","guild-dungeon-chapter-rewards"),now);store.CopyFormationAuthorityTo(backup);_=LocalStore.Open(backup);
        store.Commit(data=>
        {
            data.GuildDungeonChapterRewards=GuildDungeonChapterRewardService.NewState(at,expectedSha256);GuildDungeonChapterRewardService.SealActivation(data);
            foreach(var account in data.Accounts.Where(account=>account.World is not null))account.GuildDungeonChapterRewardRuleVersion=GuildDungeonChapterRewardService.Version;
            GuildDungeonChapterRewardService.ValidateState(data);return true;
        });
        return new(true,backup);
    }
    public static bool TryRun(string[] args)
    {
        if(!args.Contains("--activate-guild-dungeon-chapter-rewards",StringComparer.Ordinal))return false;
        if(args is not ["--activate-guild-dungeon-chapter-rewards",var path,var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))throw new ArgumentException("Expected --activate-guild-dungeon-chapter-rewards <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path,sha,DateTimeOffset.UtcNow)));return true;
    }
}
