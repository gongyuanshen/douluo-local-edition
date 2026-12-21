using System.Text.Json;

namespace LocalEdition.Server;

// F29 cross activation: one signed cross-store marker; zone saves and the existing cross DragonLegend history stay unchanged.
public static class CrossDragonBotFillMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var crossPath = CrossWorldStore.DefaultPathForPrimary(path);
        using var crossLease = LocalStore.AcquireWriterLease(crossPath);
        var bytes = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(bytes) != expectedSha256 || at <= 0)
            throw new InvalidDataException("Cross DragonLegend robot fill activation requires the explicit current Zone 1 save SHA256 and a positive clock.");

        var store = MigrationStoreLoader.OpenForMigration(path, now);
        var before = store.Read();
        FormationReceiptPolicy.RequireCurrent(before);
        var foundation = before.FormationReceiptAudit?.CrossFoundation
            ?? throw new InvalidDataException("Cross DragonLegend robot fill requires prior --activate-cross-foundation.");
        if (before.FormationReceiptAudit?.CrossDragonLegend is null)
            throw new InvalidDataException("Cross DragonLegend robot fill requires prior --activate-cross-dragon-legend.");

        var crossStore = CrossWorldStore.Open(crossPath, FormationReceiptPolicy.Identity(before));
        var cross = crossStore.Read();
        if (cross.CrossStoreIdentity != foundation.CrossStoreIdentity)
            throw new InvalidDataException("CrossWorldStore identity disagrees with Zone 1 CrossFoundationActivation.");
        var dragon = cross.DragonLegend ?? throw new InvalidDataException("Cross DragonLegend state is missing from the cross store.");
        if (dragon.BotFill is not null) return new(false, null);
        if (dragon.Teams.Values.Any(team => team.Queue is not null))
            throw new InvalidDataException("Cross DragonLegend robot fill activation requires that no team is currently queued.");
        if (at < dragon.ObservedAtMs || at < cross.LastUpdatedAtMs)
            throw new InvalidDataException("Cross DragonLegend robot fill activation cannot predate the durable cross observation.");

        var saveDir = Path.GetDirectoryName(path)!;
        var secondary = foundation.Zones.Where(z => z.ZoneId >= 2).OrderBy(z => z.ZoneId)
            .Select(z => (Entry: z, Store: MigrationStoreLoader.OpenForMigration(Path.GetFullPath(Path.Combine(saveDir, z.RelativeSavePath)), now))).ToList();
        CrossP3bMigrationCommon.EnsureNoDueAcrossZones(before, secondary, now, "CrossDragonLegend robot fill");

        var backupDir = Path.Combine(saveDir, "backups", "cross-dragon-bot-fill");
        var backup = SaveManagement.WriteExactBackup(bytes, backupDir, now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        CrossP3bMigrationCommon.BackupCrossStore(crossPath, backupDir, now);

        crossStore.Commit(working =>
        {
            var state = working.DragonLegend!;
            if (state.BotFill is not null || state.Teams.Values.Any(team => team.Queue is not null) || at < state.ObservedAtMs)
                throw new InvalidDataException("Cross DragonLegend changed while robot fill activation was being prepared.");
            state.BotFill = new CrossDragonLegendBotFillActivation(DragonLegendBotFill.Version, DragonLegendBotFill.ContractSha256,
                expectedSha256, state.Sequence, at);
            state.ObservedAtMs = at;
            if (at > working.LastUpdatedAtMs) working.LastUpdatedAtMs = at;
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--activate-cross-dragon-bot-fill", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-cross-dragon-bot-fill", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-cross-dragon-bot-fill <zone1-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }
}
