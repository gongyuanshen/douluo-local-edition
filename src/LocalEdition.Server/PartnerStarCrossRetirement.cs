using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed record PartnerStarCrossHome(uint ZoneId, string SaveSha256, string AuthoritySha256, int PaidStars);
public sealed record PartnerStarCrossInputs(string SharedSha256, string SharedAuthoritySha256, PartnerStarCrossHome[] Homes);
public sealed record PartnerStarCrossResult(Dictionary<uint, int> RetiredByZone, string? BackupPath);

public static class PartnerStarCrossRetirement
{
    private const string Plan = "--plan-retire-partner-stars-cross";
    private const string ApplyCommand = "--retire-partner-stars-cross";

    internal static bool TryRun(string[] args, string catalogRoot)
    {
        object result;
        if (args is [Plan, var primary])
            result = Inspect(primary, TimeProvider.System, catalogRoot);
        else if (args is [ApplyCommand, var home, var input, var backup])
            result = Apply(home, JsonSerializer.Deserialize<PartnerStarCrossInputs>(File.ReadAllBytes(input))
                ?? throw new InvalidDataException("Partner star cross input manifest is null."), backup, TimeProvider.System, catalogRoot);
        else if (args.Any(arg => arg is Plan or ApplyCommand))
            throw new ArgumentException("Use --plan-retire-partner-stars-cross <primary-save-path> or --retire-partner-stars-cross <primary-save-path> <exact-input-manifest> <new-backup.zip>.");
        else return false;
        Console.WriteLine(JsonSerializer.Serialize(result));
        return true;
    }

    public static PartnerStarCrossInputs Inspect(string primaryPath, TimeProvider clock, string catalogRoot)
    {
        using var primaryLease = LocalStore.AcquireWriterLease(primaryPath);
        var primary = LocalStore.Open(primaryPath);
        using var leases = CrossHostWriterLeases.Acquire(primary);
        return Capture(ZoneRegistry.OpenFromPrimary(primary, clock, catalogRoot));
    }

    public static PartnerStarCrossResult Apply(string primaryPath, PartnerStarCrossInputs expected, string backupPath,
        TimeProvider clock, string catalogRoot)
    {
        using var primaryLease = LocalStore.AcquireWriterLease(primaryPath);
        var primary = LocalStore.Open(primaryPath);
        using var leases = CrossHostWriterLeases.Acquire(primary);
        var registry = ZoneRegistry.OpenFromPrimary(primary, clock, catalogRoot);
        var before = Capture(registry);
        RequireInputs(expected, before);
        var affected = before.Homes.Where(home => home.PaidStars != 0).ToArray();
        if (affected.Length == 0)
            return new(before.Homes.ToDictionary(home => home.ZoneId, _ => 0), null);

        backupPath = Path.GetFullPath(backupPath);
        CrossSaveSet.BackupDurableOwned(LocalStore.Open(primaryPath), backupPath, catalogRoot);
        RequireInputs(before, Capture(registry));
        var growth = new HeroGrowth(Path.Combine(catalogRoot, "formation-catalog.json"), Path.Combine(catalogRoot, "partner-development-catalog.json"));
        var now = clock.GetUtcNow();
        var operationsBefore = affected.ToDictionary(home => home.ZoneId,
            home => registry.RequireZone(home.ZoneId).Store.ReadUnsettledProjection(data => data.Operations.Count));
        var retired = registry.CrossStore.CommitWithZones(affected.Select(home => (home.ZoneId, registry.RequireZone(home.ZoneId).Store)), (_, drafts) =>
        {
            // Old tournament snapshots and cross-domain state belong to their signed activities, not the home stat projection.
            var counts = before.Homes.ToDictionary(home => home.ZoneId, _ => 0);
            foreach (var home in affected)
            {
                if (PartnerStarRetirement.CountLiveStars(drafts[home.ZoneId]) != home.PaidStars)
                    throw new InvalidDataException("Cross-zone paid-star scope changed during preparation.");
                counts[home.ZoneId] = PartnerStarRetirement.RetireDraft(drafts[home.ZoneId], now, growth, operationsBefore[home.ZoneId]);
            }
            return counts;
        });
        return new(retired, backupPath);
    }

    public static void RequireReady(LocalStore primary)
    {
        var (activation, identity, primaryRank) = primary.ReadUnsettledProjection<(CrossFoundationActivation?, string?, DragonTreasureRankActivation?)>(data =>
        {
            if (PartnerStarRetirement.CountLiveStars(data) != 0)
                throw new InvalidOperationException("一区包含未下线的伙伴星级，须先执行对应备份迁移，服务未启动。");
            if (data.FormationReceiptAudit?.CrossFoundation is not { } activation)
                return (null, null, null);
            return (activation with { Zones = activation.Zones.ToArray() }, FormationReceiptPolicy.Identity(data),
                data.FormationReceiptAudit.DragonTreasureRank);
        });
        if (activation is null) return;

        // Program holds the shared and home writer leases; the ordinary startup constructs the
        // owning gameplay registry after this signed-root gate, not twice.
        var sharedPath = CrossWorldStore.DefaultPathForPrimary(primary.SavePath);
        var cross = CrossWorldStore.Open(sharedPath, identity!);
        cross.ReadProjection(shared =>
        {
            if (shared.CrossStoreIdentity != activation.CrossStoreIdentity || !shared.Zones.SequenceEqual(activation.Zones))
                throw new InvalidDataException("CrossWorldStore identity or catalog disagrees with Zone 1 CrossFoundationActivation.");
            if (primaryRank != shared.DragonTreasureRank)
                throw new InvalidDataException("F15 rank activation differs between the primary and shared save.");

            foreach (var entry in activation.Zones.Where(zone => zone.ZoneId >= 2u))
            {
                var secondary = LocalStore.Open(CrossBatchJournal.Target(sharedPath, activation.Zones, entry.ZoneId));
                if (secondary.UsesCheckpointStorage != primary.UsesCheckpointStorage)
                    throw new InvalidDataException("Cross-server home storage mode differs; recover or restore the complete save group, never an individual home.");
                secondary.ReadUnsettledProjection(home =>
                {
                    CrossFoundationMigration.RequireHomeZoneBinding(home, entry.ZoneId, shared);
                    if (home.FormationReceiptAudit?.DragonTreasureRank?.AtMs != shared.DragonTreasureRank?.AtMs)
                        throw new InvalidDataException("F15 rank activation differs between a secondary home and the shared save.");
                    if (PartnerStarRetirement.CountLiveStars(home) != 0)
                        throw new InvalidOperationException($"{entry.ZoneId} 区包含未下线的伙伴星级，须先执行成组备份迁移，服务未启动。");
                    return 0;
                });
            }
            return 0;
        });
    }

    private static PartnerStarCrossInputs Capture(ZoneRegistry registry)
    {
        var shared = registry.CrossStore.SavePath;
        return new(Sha(shared), Sha(shared + CrossWorldStore.AuthoritySuffix),
            registry.Zones.OrderBy(zone => zone.Entry.ZoneId).Select(zone =>
            {
                var path = zone.Store.SavePath;
                return new PartnerStarCrossHome(zone.Entry.ZoneId, Sha(path), Sha(path + FormationReceiptPolicy.AuthoritySuffix),
                    zone.Store.ReadUnsettledProjection(PartnerStarRetirement.CountLiveStars));
            }).ToArray());
    }

    private static void RequireInputs(PartnerStarCrossInputs expected, PartnerStarCrossInputs actual)
    {
        if (expected.SharedSha256 != actual.SharedSha256 || expected.SharedAuthoritySha256 != actual.SharedAuthoritySha256 ||
            expected.Homes is null || !expected.Homes.SequenceEqual(actual.Homes))
            throw new InvalidDataException("Cross-zone retirement requires the exact selected SHA256 and all owning home/authority files.");
    }

    private static string Sha(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }
}
