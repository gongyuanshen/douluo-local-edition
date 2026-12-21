using System.Text.Json;
namespace LocalEdition.Server;
public static class GuildWarMigration
{
    public static GuildMigrationResult Apply(string path,string sha,DateTimeOffset now)
    {
        path=Path.GetFullPath(path);using var lease=LocalStore.AcquireWriterLease(path);var bytes=File.ReadAllBytes(path);
        if(FormationReceiptPolicy.Hash(bytes)!=sha||now.ToUnixTimeMilliseconds()<=0)throw new InvalidDataException("War activation requires exact current saveSHA and positive clock.");
        var store=MigrationStoreLoader.OpenForMigration(path,now);var before=store.Read();FormationReceiptPolicy.RequireCurrent(before);
        if(before.GuildWar is not null){GuildWarService.ValidateState(before);return new(false,null);}
        if(before.Guilds is null||before.GuildEconomy is null||before.GuildResearch is null||before.GuildDungeon is null)throw new InvalidDataException("War activation requires organization/economy/research/dungeon.");
        if(before.Operations.Values.Any(GuildWarService.IsReceipt)||before.Accounts.Any(x=>x.GuildWarRuleVersion is not null))throw new InvalidDataException("War activation cannot relabel historical facts.");
        var at=now.ToUnixTimeMilliseconds();if(at<before.Guilds.ObservedAtMs||at<before.GuildEconomy.ObservedAtMs||at<before.GuildResearch.ObservedAtMs||at<before.GuildDungeon.ObservedAtMs||before.Accounts.Where(x=>x.World is not null).Any(x=>WorldService.ReadSavedWorld(x).Ready.ServerTimeMs>(ulong)at||x.ObservedWorldInteractionAtMs>(ulong)at))throw new InvalidDataException("War activation precedes durable observations.");
        var backup=SaveManagement.WriteExactBackup(bytes,Path.Combine(Path.GetDirectoryName(path)!,"backups","guild-war"),now);store.CopyFormationAuthorityTo(backup);_=LocalStore.Open(backup);
        store.Commit(data=>{data.GuildWar=GuildWarService.NewState(at,sha,data.FormationReceiptAudit!.CurrentReceipts.Length);GuildWarService.SealActivation(data);foreach(var a in data.Accounts.Where(x=>x.World is not null))a.GuildWarRuleVersion=GuildWarService.Version;GuildWarService.ValidateState(data);return true;});return new(true,backup);
    }
    public static bool TryRun(string[] args)
    {
        if(!args.Contains("--activate-guild-war",StringComparer.Ordinal))return false;
        if(args is not ["--activate-guild-war",var path,var sha])throw new ArgumentException("Expected --activate-guild-war <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path,sha,DateTimeOffset.UtcNow)));return true;
    }
}
