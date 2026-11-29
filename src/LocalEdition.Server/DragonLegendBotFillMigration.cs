using System.Text.Json;

namespace LocalEdition.Server;

public static class DragonLegendBotFillMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var bytes = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(bytes) != expectedSha256 || at <= 0)
            throw new InvalidDataException("DragonLegend robot fill activation requires the explicit current save SHA256 and positive clock.");
        var store = LocalStore.Open(path);
        var before = store.Read();
        FormationReceiptPolicy.RequireCurrent(before);
        if (before.DragonLegendBotFillActivation is not null) return new(false, null);
        var dragon = before.DragonLegend ?? throw new InvalidDataException("Enable DragonLegend before enabling robot seat fill.");
        if (before.DragonLegendTeamP2bActivation is null)
            throw new InvalidDataException("Enable the DragonLegend Phase 2B team rules before enabling robot seat fill.");
        if (before.FormationReceiptAudit?.CrossDragonLegend is not null)
            throw new InvalidDataException("Cross DragonLegend is active; use --activate-cross-dragon-bot-fill on the cross save set.");
        if (dragon.Teams.Values.Any(team => team.Queue is not null))
            throw new InvalidDataException("DragonLegend robot fill activation requires that no team is currently queued.");
        if (at < dragon.ObservedAtMs ||
            before.Operations.Values.Any(row => row.CommittedAtMs > at) ||
            before.Accounts.Any(account => account.World is not null &&
                (account.ObservedWorldInteractionAtMs > (ulong)at || WorldService.ReadSavedWorld(account).Ready.ServerTimeMs > (ulong)at)))
            throw new InvalidDataException("DragonLegend robot fill activation cannot predate prior operations or world observations.");
        if (TemporaryVipService.HasDue(before, now))
            throw new InvalidDataException("Settle due temporary-VIP layers normally before capturing the DragonLegend robot fill activation SHA256.");
        if (DressService.HasTimedDue(before, now))
            throw new InvalidDataException("Settle due timed dresses normally before capturing the DragonLegend robot fill activation SHA256.");

        var backup = SaveManagement.WriteExactBackup(bytes, Path.Combine(Path.GetDirectoryName(path)!, "backups", "dragon-legend-bot-fill"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);

        var fixedClock = new FixedMigrationClock(now);
        store.BindTemporaryVipClock(fixedClock);
        store.BindTimedDressClock(fixedClock, static (d, t) =>
        {
            if (DressService.HasTimedDue(d, t))
                throw new InvalidDataException("Unexpected due timed dress inside DragonLegend robot fill activation.");
        });

        store.Commit(data =>
        {
            DragonLegendService.ActivateBotFill(data, expectedSha256, at);
            DragonLegendService.ValidateState(data);
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--activate-dragon-legend-bot-fill", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-dragon-legend-bot-fill", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-dragon-legend-bot-fill <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }

    private sealed class FixedMigrationClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
