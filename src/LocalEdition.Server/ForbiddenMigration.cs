using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record ForbiddenMigrationResult(bool Applied, string? BackupPath, string? BeforeSaveSha256, ulong[] AccountIds);

public static class ForbiddenMigration
{
    public static bool TryRun(string[] args, string catalogRoot)
    {
        if (!args.Contains("--migrate-forbidden-land", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-forbidden-land", var supplied] || string.IsNullOrWhiteSpace(supplied))
            throw new ArgumentException("Forbidden migration requires exactly --migrate-forbidden-land <explicit-save-path>.");
        var path = Path.GetFullPath(supplied);
        var result = Apply(path, catalogRoot, Path.Combine(Path.GetDirectoryName(path)!, "backups"), TimeProvider.System);
        Console.WriteLine(JsonSerializer.Serialize(result)); return true;
    }

    public static ForbiddenMigrationResult Apply(string savePath, string catalogRoot, string backupRoot, TimeProvider clock)
    {
        var path = Path.GetFullPath(savePath);
        using var lease = LocalStore.AcquireWriterLease(path);
        var store = MigrationStoreLoader.OpenForMigration(path, clock); var data = store.Read();
        var service = new ForbiddenService(store, clock, catalogRoot);
        if (data.Forbidden is not null)
        {
            service.ValidateSourceReceipts(data); DailyTaskMigration.RequireCurrent(data);
            return new(false, null, null, []);
        }
        var tasks = new TaskCatalog(catalogRoot); var now = clock.GetUtcNow();
        ValidateBefore(data, tasks, now);
        var original = File.ReadAllBytes(path); var beforeHash = Hash(original);
        var backup = SaveManagement.WriteExactBackup(original, Path.GetFullPath(backupRoot), now);
        var paired = false;
        try
        {
            store.CopyFormationAuthorityTo(backup);
            _ = LocalStore.Open(backup);
            if (!File.ReadAllBytes(backup).AsSpan().SequenceEqual(original)) throw new InvalidDataException("Forbidden pre-migration backup differs from its exact original save bytes.");
            paired = true;
        }
        finally { if (!paired) File.Delete(backup); }
        var authorityHash = Hash(File.ReadAllBytes(backup + FormationReceiptPolicy.AuthoritySuffix));
        var ids = data.Accounts.Where(account => account.World is not null).Select(account => account.AccountId).Order().ToArray();
        store.Commit(pending =>
        {
            ValidateBefore(pending, tasks, now);
            pending.Forbidden = ForbiddenService.NewWorld();
            // Keep the existing provenance schema: these are the two Forbidden-owned task keys.
            // The explicit daily migration has already created them; activation does not write counters.
            pending.Forbidden.Activation = new(ForbiddenCatalog.Version, ForbiddenCatalog.ManifestSha256, now.ToUnixTimeMilliseconds(), beforeHash, backup, authorityHash,
                ids, [DailyTaskService.PatrolAssistCounter, DailyTaskService.PatrolHoursCounter]);
            foreach (var account in pending.Accounts.Where(row => row.World is not null))
            {
                account.Forbidden = ForbiddenService.NewUnopenedAccount();
            }
            service.ValidateSourceReceipts(pending);
            return true;
        });
        return new(true, backup, beforeHash, ids);
    }

    private static void ValidateBefore(SaveData data, TaskCatalog tasks, DateTimeOffset now)
    {
        FormationReceiptPolicy.RequireCurrent(data); ResourceMigration.RequireCurrent(data);
        DailyTaskMigration.RequireCurrent(data);
        if (now.ToUnixTimeMilliseconds() <= 0 || data.Forbidden is not null || data.Accounts.Any(account => account.Forbidden is not null) ||
            data.Operations.Values.Any(operation => operation.ForbiddenReceipt is not null || operation.ForbiddenFriendReceipt is not null || operation.ForbiddenPatrolEvent is not null ||
                operation.ForbiddenRuleVersion is not null || operation.ForbiddenSourceSha256 is not null))
            throw new InvalidDataException("Forbidden migration requires a wholly unactivated historical domain and an actual positive activation time; unknown history will not be reset.");
        foreach (var account in data.Accounts.Where(account => account.World is not null))
        {
            var world = EnterWorldResponse.Parser.ParseFrom(account.World); var empty = world.ForbiddenLand.Baseline.Clone(); empty.BusinessDay = 0;
            if (!empty.Equals(new ForbiddenLandState())) throw new InvalidDataException("Historical forbidden state is nonempty without verifiable source history; no migration can overwrite it as zero.");
            if (checked((ulong)now.ToUnixTimeMilliseconds()) < world.Ready.ServerTimeMs)
                throw new InvalidDataException("Forbidden migration time moved behind the actual saved world observation.");
            if (account.DailyTasks is not { } daily) continue;
            tasks.ValidateState(daily);
            if (daily.Counters[DailyTaskService.PatrolAssistCounter] != 0 || daily.Counters[DailyTaskService.PatrolHoursCounter] != 0)
                throw new InvalidDataException("An inactive forbidden domain already claims nonzero patrol events or time; no history will be inferred.");
        }
    }

    public static void ValidateMetadata(SaveData data)
    {
        if (data.Forbidden?.Activation is not { } audit) return;
        if (audit.RuleVersion != ForbiddenCatalog.Version || audit.SourceSha256 != ForbiddenCatalog.ManifestSha256 || audit.ActivatedAtMs <= 0 ||
            !Hex(audit.BeforeSaveSha256) || !Hex(audit.AuthoritySha256) || string.IsNullOrWhiteSpace(audit.BackupPath) || !Path.IsPathFullyQualified(audit.BackupPath) ||
            audit.AccountIds is null || audit.AccountIds.Distinct().Count() != audit.AccountIds.Length || audit.AccountIds.Any(id => !data.Accounts.Any(account => account.AccountId == id && account.World is not null)) ||
            audit.AddedCounterKeys is null || !audit.AddedCounterKeys.SequenceEqual(new[] { DailyTaskService.PatrolAssistCounter, DailyTaskService.PatrolHoursCounter }))
            throw new InvalidDataException("Forbidden activation provenance lost exact source, real time, original paired backup or the two real task keys.");
    }
    private static bool Hex(string text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigit);
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
