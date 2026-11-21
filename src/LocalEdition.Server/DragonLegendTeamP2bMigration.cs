using System.Text.Json;

namespace LocalEdition.Server;

public sealed record DragonLegendTeamP2bActivation(
    string Version,
    string QuickInviteRuleVersion,
    string BonusRuleVersion,
    string ContractSha256,
    string BeforeSaveSha256,
    ulong BeforeDragonSequence,
    string BeforeDragonSha256,
    long AtMs,
    string Signature);

public static class DragonLegendTeamP2bMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var bytes = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(bytes) != expectedSha256 || at <= 0)
            throw new InvalidDataException("DragonLegend Phase 2B team activation requires the explicit current save SHA256 and positive clock.");
        var store = LocalStore.Open(path);
        var before = store.Read();
        FormationReceiptPolicy.RequireCurrent(before);
        if (before.DragonLegendTeamP2bActivation is not null) return new(false, null);
        var dragon = before.DragonLegend ?? throw new InvalidDataException("Enable DragonLegend before enabling Phase 2B team enhancements.");
        if (at < dragon.ObservedAtMs ||
            before.Operations.Values.Any(row => row.CommittedAtMs > at) ||
            before.Accounts.Any(account => account.World is not null &&
                (account.ObservedWorldInteractionAtMs > (ulong)at || WorldService.ReadSavedWorld(account).Ready.ServerTimeMs > (ulong)at)))
            throw new InvalidDataException("DragonLegend Phase 2B team activation cannot predate prior operations or world observations.");
        if (TemporaryVipService.HasDue(before, now))
            throw new InvalidDataException("Settle due temporary-VIP layers normally before capturing the DragonLegend Phase 2B activation SHA256.");
        if (DressService.HasTimedDue(before, now))
            throw new InvalidDataException("Settle due timed dresses normally before capturing the DragonLegend Phase 2B activation SHA256.");

        var backup = SaveManagement.WriteExactBackup(bytes, Path.Combine(Path.GetDirectoryName(path)!, "backups", "dragon-legend-team-p2b"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);

        var fixedClock = new FixedMigrationClock(now);
        store.BindTemporaryVipClock(fixedClock);
        store.BindTimedDressClock(fixedClock, static (d, t) =>
        {
            if (DressService.HasTimedDue(d, t))
                throw new InvalidDataException("Unexpected due timed dress inside DragonLegend Phase 2B activation.");
        });

        store.Commit(data =>
        {
            DragonLegendService.ActivateTeamP2b(data, expectedSha256, at);
            foreach (var account in data.Accounts.Where(row => row.World is not null))
                account.DragonLegendTeamP2bRuleVersion = DragonLegendService.TeamP2bVersion;
            DragonLegendService.ValidateState(data);
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--activate-dragon-legend-team-p2b", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-dragon-legend-team-p2b", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-dragon-legend-team-p2b <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }

    private sealed class FixedMigrationClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
