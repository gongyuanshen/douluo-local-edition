using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.Task.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed record ForbiddenDailyActivation(string Version, string ContractSha256, string BeforeSaveSha256, long AtMs,
    int BeforeAuditCount, string BeforeAuditSha256, string Signature);

public static class ForbiddenDailyMigration
{
    public const string Version = "FD-daily-v1";
    private const string ContractSha256 = "38FBC7D82FCB9E8526FA1FDADF1CDD362602BAD33D50B1B38549DF268FA274E3";

    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var bytes = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(bytes) != expectedSha256 || at <= 0)
            throw new InvalidDataException("Forbidden daily activation requires the exact current save SHA256 and positive clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now);
        var before = store.Read();
        FormationReceiptPolicy.RequireCurrent(before);
        if (before.ForbiddenDailyActivation is not null) return new(false, null);
        if (before.GuildDungeon is null || before.Forbidden is null || before.FormationReceiptAudit is not { } audit)
            throw new InvalidDataException("Forbidden daily activation requires the existing Forbidden and daily v12 domains.");
        if (before.Operations.Values.Any(row => row.CommittedAtMs > at) || before.Accounts.Where(row => row.World is not null).Any(row =>
            DailyTaskService.CurrentCounterVersion(row) != DailyTaskService.DungeonCounterVersion ||
            row.DailyTasks is { } daily && (daily.CounterRuleVersion != DailyTaskService.DungeonCounterVersion || string.CompareOrdinal(daily.BusinessDay, Day(at)) > 0) ||
            row.ObservedWorldInteractionAtMs > (ulong)at || WorldService.ReadSavedWorld(row).Ready.ServerTimeMs > (ulong)at))
            throw new InvalidDataException("Forbidden daily activation requires existing v12 counters and a clock at or after the actual saved observations.");

        var backup = SaveManagement.WriteExactBackup(bytes, Path.Combine(Path.GetDirectoryName(path)!, "backups", "forbidden-daily"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        store.Commit(data =>
        {
            var activation = new ForbiddenDailyActivation(Version, ContractSha256, expectedSha256, at,
                audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts), "");
            data.ForbiddenDailyActivation = activation with { Signature = Convert.ToHexString(Sign(data, activation)) };
            foreach (var account in data.Accounts.Where(row => row.World is not null))
            {
                account.ForbiddenDailyRuleVersion = Version;
                if (account.DailyTasks is not { } tasks) continue;
                tasks.Counters.Add(DailyTaskService.ForbiddenChallengeCounter, 0);
                tasks.CounterRuleVersion = DailyTaskService.ForbiddenCounterVersion;
            }
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--activate-forbidden-daily", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-forbidden-daily", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-forbidden-daily <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }

    internal static void RecordChallenge(AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        if (account.ForbiddenDailyRuleVersion is null) return;
        DailyTaskService.EnsureDay(account, world, now);
        DailyTaskService.Record(account, DailyTaskService.ForbiddenChallengeCounter, 1);
    }

    internal static bool IsClaimReceipt(OperationRecord operation) => operation.TaskRuleVersion == TaskCatalog.ForbiddenVersion;

    internal static void Validate(SaveData data)
    {
        var activation = data.ForbiddenDailyActivation;
        if (data.Accounts.Any(row => row.ForbiddenDailyRuleVersion != (activation is not null && row.World is not null ? Version : null) ||
            row.DailyTasks is { } daily && (daily.CounterRuleVersion == DailyTaskService.ForbiddenCounterVersion) != (row.ForbiddenDailyRuleVersion == Version)))
            throw new InvalidDataException("Forbidden daily activation and account counter markers disagree.");
        if (activation is null)
        {
            if (data.Operations.Values.Any(row => IsClaimReceipt(row) || row.ForbiddenReceipt?.AfterAccount.ForbiddenDailyRuleVersion is not null))
                throw new InvalidDataException("Forbidden daily receipts require their explicit activation.");
            return;
        }

        if (data.FormationReceiptAudit is not { } audit || data.Forbidden is null || data.GuildDungeon is null ||
            activation.Version != Version || activation.ContractSha256 != ContractSha256 || !Hex(activation.BeforeSaveSha256) ||
            activation.AtMs <= 0 || activation.BeforeAuditCount < 0 || activation.BeforeAuditCount > audit.CurrentReceipts.Length ||
            activation.BeforeAuditSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..activation.BeforeAuditCount]) ||
            !Hex(activation.Signature) || !CryptographicOperations.FixedTimeEquals(Sign(data, activation), Convert.FromHexString(activation.Signature)))
            throw new InvalidDataException("Forbidden daily activation does not match its signed prior receipt prefix.");

        Dictionary<(ulong Account, string Day), (ulong Count, uint Level)> counted = [];
        HashSet<(ulong Account, string Day)> claimed = [];
        Dictionary<ulong, string> latest = [];
        for (var i = 0; i < audit.CurrentReceipts.Length; i++)
        {
            var entry = audit.CurrentReceipts[i];
            var operation = data.Operations[entry.OperationKey];
            if (IsClaimReceipt(operation))
            {
                var key = (entry.AccountId, Day(operation.CommittedAtMs));
                var claim = ClaimTaskRewardResponse.Parser.ParseFrom(operation.Response);
                var fact = counted.GetValueOrDefault(key);
                if (i < activation.BeforeAuditCount || operation.CommittedAtMs < activation.AtMs || fact.Count < 3 || fact.Level < 20 || !claimed.Add(key) ||
                    claim.DefinitionId != 20 || claim.View?.DailyBusinessDay != key.Item2 || claim.Grant is not { Rewards.Count: 1 } grant ||
                    grant.Rewards[0].DefinitionId != (fact.Level < 30 ? 40038u : fact.Level < 50 ? 40039u : 40040u))
                    throw new InvalidDataException("Task20 claim lacks its exact eligible same-day challenge and reward history.");
                continue;
            }
            if (operation.ForbiddenReceipt is not { } receipt || !IsChallenge(operation, receipt)) continue;
            var active = i >= activation.BeforeAuditCount;
            if ((receipt.BeforeAccount.ForbiddenDailyRuleVersion == Version) != active ||
                (receipt.AfterAccount.ForbiddenDailyRuleVersion == Version) != active || active && receipt.AtMs < activation.AtMs)
                throw new InvalidDataException("Forbidden challenge receipt crosses its exact activation boundary.");
            if (!active) continue;
            var day = Day(receipt.AtMs);
            var source = receipt.AfterAccount.DailyTasks;
            var before = counted.GetValueOrDefault((entry.AccountId, day));
            var count = checked(before.Count + 1);
            if (source is null || source.CounterRuleVersion != DailyTaskService.ForbiddenCounterVersion || source.BusinessDay != day ||
                source.Counters[DailyTaskService.ForbiddenChallengeCounter] != count || before.Count != 0 && before.Level != source.LevelAtReset)
                throw new InvalidDataException("Forbidden challenge receipt does not advance the exact signed daily counter.");
            counted[(entry.AccountId, day)] = (count, source.LevelAtReset);
            latest[entry.AccountId] = day;
        }

        foreach (var account in data.Accounts.Where(row => row.World is not null))
        {
            var daily = account.DailyTasks;
            if (daily is null && !latest.ContainsKey(account.AccountId)) continue;
            if (daily is null || latest.TryGetValue(account.AccountId, out var lastDay) && string.CompareOrdinal(daily.BusinessDay, lastDay) < 0)
                throw new InvalidDataException("Forbidden daily state predates its latest signed actual challenge.");
            var key = (account.AccountId, daily.BusinessDay);
            var fact = counted.GetValueOrDefault(key);
            if (daily.Counters[DailyTaskService.ForbiddenChallengeCounter] != fact.Count || fact.Count != 0 && daily.LevelAtReset != fact.Level ||
                daily.ClaimedDefinitionIds.Contains(20) != claimed.Contains(key))
                throw new InvalidDataException("Forbidden daily state does not equal its actual signed challenge and claim history.");
        }
    }

    private static bool IsChallenge(OperationRecord operation, ForbiddenReceipt receipt)
    {
        if (operation.ForbiddenSweepStep?.Kind == "room") return true;
        if (receipt.Command != 139) return false;
        var request = StartForbiddenLandBattleRequest.Parser.ParseFrom(receipt.Request);
        return !request.Extreme && request.PatrolLandId == 0;
    }

    private static string Day(long at) => DateTimeOffset.FromUnixTimeMilliseconds(at).ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static bool Hex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    private static byte[] Sign(SaveData data, ForbiddenDailyActivation activation) => HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("Forbidden daily activation requires the paired authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(activation with { Signature = "" }));
}
