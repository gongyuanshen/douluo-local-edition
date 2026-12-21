using System.Text.Json;
using DLHH.Protocol.Activity.V1;

namespace LocalEdition.Server;

public sealed record NightMarketBuffActivation(string Version,string SourceSha256,string BeforeSaveSha256,
    long AtMs,int BeforeAuditCount,string BeforeAuditSha256);

public static class NightMarketBuffMigration
{
    public static GuildMigrationResult Apply(string path,string expectedSha256,DateTimeOffset now)
    {
        path=Path.GetFullPath(path);
        using var lease=LocalStore.AcquireWriterLease(path);
        var original=File.ReadAllBytes(path);
        var at=now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(original)!=expectedSha256||at<=0)
            throw new InvalidDataException("Buff activation requires the exact save SHA256 and positive clock.");
        var store=MigrationStoreLoader.OpenForMigration(path,now);
        var data=store.Read();
        _=WorldPublicationPolicy.RequireActive(data);
        var audit=data.FormationReceiptAudit!;
        if (audit.NightMarket is null) throw new InvalidDataException("Buff extension requires the original night-market activation.");
        if (audit.NightMarketBuffs is not null) return new(false,null);
        if (data.Operations.Values.Any(row=>row.CommittedAtMs>at)||data.Accounts.Any(row=>row.ObservedWorldInteractionAtMs>(ulong)at))
            throw new InvalidDataException("Buff activation predates existing role/history observations.");
        _=NightMarketBuffCatalog.Shared;
        GuildWarService.RequireNightMarketBuffDefenseBases(data,now);
        var backup=SaveManagement.WriteExactBackup(original,Path.Combine(Path.GetDirectoryName(path)!,"backups","night-market-buffs"),now);
        store.CopyFormationAuthorityTo(backup); _=LocalStore.Open(backup);
        var activation=new NightMarketBuffActivation(NightMarketBuffCatalog.Version,NightMarketBuffCatalog.SourceSha256,expectedSha256,
            at,audit.CurrentReceipts.Length,FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts));
        store.Commit(next=>{FormationReceiptPolicy.ActivateNightMarketBuffs(next,activation);return true;});
        return new(true,backup);
    }
    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--migrate-night-market-buffs",StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-night-market-buffs",var path,var sha]||string.IsNullOrWhiteSpace(path)||string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --migrate-night-market-buffs <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path,sha,DateTimeOffset.UtcNow)));
        return true;
    }
    internal static void ValidateState(SaveData data)
    {
        var audit=data.FormationReceiptAudit;
        if (audit?.NightMarketBuffs is not { } activation)
        {
            if (data.Operations.Values.Any(NightMarketBuffService.IsReceipt)||data.Accounts.Any(row=>row.World is not null&&NightMarketBuffEffects.Read(WorldService.ReadSavedWorld(row)) is not null))
                throw new InvalidDataException("Night-market Buff state requires explicit signed activation.");
            return;
        }
        if (audit.NightMarket is null||activation.Version!=NightMarketBuffCatalog.Version||activation.SourceSha256!=NightMarketBuffCatalog.SourceSha256||
            activation.AtMs<=0||activation.BeforeSaveSha256 is not { Length:64 }||!activation.BeforeSaveSha256.All(char.IsAsciiHexDigit)||
            activation.BeforeAuditCount<0||activation.BeforeAuditCount>audit.CurrentReceipts.Length||
            activation.BeforeAuditSha256!=FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..activation.BeforeAuditCount]))
            throw new InvalidDataException("Night-market Buff activation changed its source or original receipt prefix.");
        _=NightMarketBuffCatalog.Shared;
        var states=new Dictionary<ulong,NightMarketBuffState>();
        var times=new Dictionary<ulong,long>();
        var counts=new Dictionary<(ulong,uint,uint,uint),uint>();
        for (var i=0;i<audit.CurrentReceipts.Length;i++)
        {
            var entry=audit.CurrentReceipts[i];var operation=data.Operations[entry.OperationKey];
            if (!NightMarketBuffService.IsReceipt(operation)) continue;
            if (i<activation.BeforeAuditCount||operation.CommittedAtMs<activation.AtMs||operation.CommittedAtMs<times.GetValueOrDefault(entry.AccountId))
                throw new InvalidDataException("Night-market Buff history crosses its signed activation/time boundary.");
            NightMarketBuffService.ValidateOperation(operation,entry.OperationKey,entry.Command);
            var fact=operation.NightMarketBuffTransaction!;
            var before=NightMarketBuffService.Before(fact);
            if (before.AccountId!=entry.AccountId) throw new InvalidDataException("Night-market Buff fact belongs to another owner.");
            var world=WorldService.ReadSavedWorld(before);
            var previous=NightMarketBuffEffects.Read(world);
            if (!SameTimeline(previous,states.GetValueOrDefault(entry.AccountId))||previous is not null&&previous.EvaluatedAtMs>operation.CommittedAtMs)
                throw new InvalidDataException("Night-market Buff fact changed its actual preceding timed-state prefix.");
            var response=ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
            if (response.ActionKind==ActivityActionKind.NightMarketBuy)
            {
                var key=(entry.AccountId,response.WindowId,response.TargetType,response.ActionId);
                if (fact.BoughtBefore!=counts.GetValueOrDefault(key)) throw new InvalidDataException("Buff material purchase changed its actual limit prefix.");
                counts[key]=checked(fact.BoughtBefore+fact.Quantity);
            }
            if (response.ActionKind==ActivityActionKind.NightMarketUseBuff)
            {
                var rows=previous?.Buffs.ToDictionary(row=>row.DefinitionId)??new Dictionary<uint,NightMarketBuffExpiry>();
                var end=checked(Math.Max(operation.CommittedAtMs,rows.GetValueOrDefault(response.ActionId)?.ExpiresAtMs??operation.CommittedAtMs)+
                    checked((long)fact.Quantity*NightMarketBuffCatalog.Shared.Buffs[response.ActionId].DurationSeconds*1000));
                rows[response.ActionId]=new(response.ActionId,end);
                states[entry.AccountId]=new(NightMarketBuffCatalog.Version,NightMarketBuffCatalog.SourceSha256,entry.AccountId,
                    checked((previous?.Sequence??0)+1),operation.CommittedAtMs,rows.Values.OrderBy(row=>row.DefinitionId).ToArray());
            }
            times[entry.AccountId]=operation.CommittedAtMs;
        }
        foreach (var account in data.Accounts.Where(row=>row.World is not null))
        {
            var state=NightMarketBuffEffects.Read(WorldService.ReadSavedWorld(account));
            if (!SameTimeline(state,states.GetValueOrDefault(account.AccountId)))
                throw new InvalidDataException("Current Buff world does not match the complete signed use history.");
        }
    }
    private static bool SameTimeline(NightMarketBuffState? a,NightMarketBuffState? b)=>a is null?b is null:b is not null&&
        a.Version==b.Version&&a.SourceSha256==b.SourceSha256&&a.AccountId==b.AccountId&&a.Sequence==b.Sequence&&a.Buffs.SequenceEqual(b.Buffs);
}
