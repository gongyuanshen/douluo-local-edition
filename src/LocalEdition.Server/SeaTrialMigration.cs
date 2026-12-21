using System.Text.Json;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record SeaTrialMigrationResult(bool Applied,string? BackupPath,IReadOnlyList<ulong> Accounts);
public static class SeaTrialMigration
{
    public static bool TryRun(string[] args,string catalogRoot)
    {
        if(!args.Contains("--activate-sea-trial",StringComparer.Ordinal))return false;
        if(args.Length!=3||args[0]!="--activate-sea-trial"||args.Skip(1).Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Trial activation requires --activate-sea-trial <explicit-save-path> <current-save-sha256>.");
        var target=Path.GetFullPath(args[1]);
        Console.WriteLine(JsonSerializer.Serialize(Apply(target,args[2],catalogRoot,DateTimeOffset.UtcNow)));
        return true;
    }
    public static SeaTrialMigrationResult Apply(string targetPath,string expectedSha256,string catalogRoot,DateTimeOffset now)
    {
        var target=Path.GetFullPath(targetPath);using var lease=LocalStore.AcquireWriterLease(target);
        var original=File.ReadAllBytes(target);
        if(FormationReceiptPolicy.Hash(original)!=expectedSha256||now.ToUnixTimeMilliseconds()<=0)
            throw new InvalidDataException("Trial explicit activation requires the exact current SHA256 and a positive timestamp.");
        var store=MigrationStoreLoader.OpenForMigration(target,now);var before=store.Read();FormationReceiptPolicy.RequireCurrent(before);
        if(before.PublicationState is null)throw new InvalidDataException("Trial requires the previously reviewed explicit world-publication activation.");
        if(before.SeaTrialRuleVersion==SeaTrialCatalog.Version)
        {
            var source=new DungeonCatalog(catalogRoot);var growth=new HeroGrowth(Path.Combine(catalogRoot,"formation-catalog.json"),Path.Combine(catalogRoot,"partner-development-catalog.json"));
            var battles=new DungeonService(store,TimeProvider.System,source,Path.Combine(catalogRoot,"ItemCatalog.bytes"),growth);
            var trials=new SeaTrialService(store,TimeProvider.System,source,growth,battles,_=>throw new InvalidDataException("Idempotent trial activation cannot request new entropy."));
            trials.ValidateSourceReceipts(before);return new(false,null,before.Accounts.Where(row=>row.SeaTrial is not null).Select(row=>row.AccountId).ToArray());
        }
        if(before.SeaTrialRuleVersion is not null||before.Accounts.Any(row=>row.SeaTrial is not null||row.World is not null&&
            EnterWorldResponse.Parser.ParseFrom(row.World).StageProgress.SelectMany(block=>block.BaselineChunk.Chapters).Any(chapter=>SeaTrialService.IsChapter(chapter.ChapterId))))
            throw new InvalidDataException("Unknown legacy trial progress/activation must be preserved and investigated, not inferred or reset.");
        var catalog=new SeaTrialCatalog(catalogRoot,new DungeonEnemyCatalog(catalogRoot));
        var backup=SaveManagement.WriteExactBackup(original,Path.Combine(Path.GetDirectoryName(target)!,"backups","sea-trial"),now);
        store.CopyFormationAuthorityTo(backup);_=LocalStore.Open(backup);
        var accounts=store.Commit(data=>
        {
            data.SeaTrialRuleVersion=SeaTrialCatalog.Version;
            var ids=new List<ulong>();
            foreach(var account in data.Accounts.Where(row=>row.World is not null))
            {
                var world=EnterWorldResponse.Parser.ParseFrom(account.World);
                SeaTrialService.Initialize(account,world,catalog,now);account.World=world.ToByteArray();ids.Add(account.AccountId);
            }
            return ids.ToArray();
        });
        return new(true,backup,accounts);
    }
}
