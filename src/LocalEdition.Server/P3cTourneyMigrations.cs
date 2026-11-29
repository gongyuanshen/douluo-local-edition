using System.Text.Json;
using Microsoft.Extensions.Hosting;

namespace LocalEdition.Server;

public static class P3cTourneyMigrations
{
    public static bool TryRun(string[] args, string catalogRoot)
    {
        if (TryRunOne(args, "--activate-peak-arena", "peak-arena", catalogRoot, (host, now) =>
            {
                var notices = new CrossChampionNoticeService(host);
                var peak = new PeakArenaService(host, notices);
                peak.Activate(now);
                return (PeakArenaCatalog.Version, PeakArenaCatalog.SourceSha256);
            }))
            return true;

        if (TryRunOne(args, "--activate-cross-hegemony", "cross-hegemony", catalogRoot, (host, now) =>
            {
                var notices = new CrossChampionNoticeService(host);
                var heg = new CrossServerHegemonyService(host, notices);
                heg.Activate(now);
                return (CrossServerHegemonyCatalog.Version, CrossServerHegemonyCatalog.SourceSha256);
            }))
            return true;

        if (TryRunOne(args, "--activate-champion-notice", "champion-notice", catalogRoot, (host, now) =>
            {
                var notices = new CrossChampionNoticeService(host);
                notices.Activate(now);
                return (CrossChampionNoticeService.Version, CrossChampionNoticeService.SourceSha256);
            }))
            return true;

        return false;
    }

    private static bool TryRunOne(
        string[] args,
        string flag,
        string backupFolder,
        string catalogRoot,
        Func<P3cMultiZoneHost, DateTimeOffset, (string RuleVersion, string SourceSha256)> activate)
    {
        if (!args.Contains(flag, StringComparer.Ordinal)) return false;
        if (args.Length != 4 || args[0] != flag ||
            string.IsNullOrWhiteSpace(args[1]) || string.IsNullOrWhiteSpace(args[2]) || string.IsNullOrWhiteSpace(args[3]))
            throw new ArgumentException($"Expected {flag} <save-path> <backup-path> <expected-sha256>.");

        var fullSavePath = Path.GetFullPath(args[1]);
        var fullBackupSource = Path.GetFullPath(args[2]);
        var expectedSha = args[3];
        if (!File.Exists(fullBackupSource))
            throw new FileNotFoundException($"{flag} requires an existing trusted backup file.", fullBackupSource);

        var backupBytes = File.ReadAllBytes(fullBackupSource);
        if (!FormationReceiptPolicy.Hash(backupBytes).Equals(expectedSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Trusted backup SHA256 does not match the supplied digest.");

        using var lease = LocalStore.AcquireWriterLease(fullSavePath);
        var original = File.ReadAllBytes(fullSavePath);
        if (!FormationReceiptPolicy.Hash(original).Equals(expectedSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Save file bytes differ from the verified backup SHA256.");

        var now = TimeProvider.System.GetUtcNow();
        var store = LocalStore.Open(fullSavePath);
        var data = store.Read();
        FormationReceiptPolicy.RequireCurrent(data);
        if (data.FormationReceiptAudit?.CrossFoundation is null)
            throw new InvalidDataException($"Activate F14 cross foundation before {flag}.");
        using var crossLeases = CrossHostWriterLeases.Acquire(store);

        // Mandatory #89 guardrails: check due timed layers + bind both clocks!
        if (TemporaryVipService.HasDue(data, now))
            throw new InvalidDataException($"Settle due temporary-VIP layers normally before {flag}.");
        if (DressService.HasTimedDue(data, now))
            throw new InvalidDataException($"Settle due timed dresses normally before {flag}.");

        var fixedClock = new P3cFixedActivationClock(now);
        store.BindTemporaryVipClock(fixedClock);
        store.BindTimedDressClock(fixedClock, static (d, t) =>
        {
            if (DressService.HasTimedDue(d, t))
                throw new InvalidDataException("Unexpected due timed dress during P3C activation.");
        });

        var saveDir = Path.GetDirectoryName(fullSavePath)!;
        var backupDir = Path.Combine(saveDir, "backups", backupFolder);
        var retainedBackup = SaveManagement.WriteExactBackup(original, backupDir, now);
        store.CopyFormationAuthorityTo(retainedBackup);
        _ = LocalStore.Open(retainedBackup);

        var registry = ZoneRegistry.OpenFromPrimary(store, fixedClock, catalogRoot);
        var host = registry.Tourney.Host;

        var (ruleVersion, sourceSha) = activate(host, now);

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            activated = true,
            flag,
            ruleVersion,
            sourceSha256 = sourceSha,
            crossSavePath = registry.CrossStore.SavePath,
            backupPath = retainedBackup
        }));
        return true;
    }

    private sealed class P3cFixedActivationClock(DateTimeOffset fixedNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => fixedNow;
    }
}

public sealed class P3cTourneyWorker(WorldService worlds, Microsoft.Extensions.Logging.ILogger<P3cTourneyWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var now = TimeProvider.System.GetUtcNow();
                StoreWriteRetry.Tick(logger, nameof(P3cTourneyWorker), () => worlds.PeakArena?.AdvanceTimeline(now));
                StoreWriteRetry.Tick(logger, nameof(P3cTourneyWorker), () => worlds.CrossHegemony?.AdvanceTimeline(now));
            }
            catch (Exception error)
            {
                logger.LogError(error, "Cross-zone tournament settlement tick failed.");
                throw;
            }
        }
    }
}
