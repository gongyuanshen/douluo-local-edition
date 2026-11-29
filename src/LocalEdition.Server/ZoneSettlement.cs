namespace LocalEdition.Server;

// Background settlement covers every zone. Zone 1 settles through the host's own services; each
// secondary zone settles through its own services from the zone registry, never through zone 1's.
internal static class ZoneSettlement
{
    internal static IEnumerable<ZoneRuntime> Secondary(WorldService primary) =>
        primary.TryResolveZoneRegistry() is { } registry
            ? registry.Zones.Where(zone => zone.Entry.ZoneId >= 2).OrderBy(zone => zone.Entry.ZoneId)
            : [];

    // Each zone's tick is independent: a refused write or clock hold does not skip the others.
    internal static void TickWorlds(ILogger logger, string worker, WorldService primary, Action<WorldService> settle)
    {
        TickZone(logger, worker, 1, () => settle(primary));
        foreach (var zone in Secondary(primary))
            TickZone(logger, worker, zone.Entry.ZoneId, () => settle(zone.Worlds));
    }

    internal static void TickDungeons(ILogger logger, string worker, DungeonService primary, Action<DungeonService> settle)
    {
        TickZone(logger, worker, 1, () => settle(primary));
        if (primary.BoundZoneRegistry is not { } registry) return;
        foreach (var zone in registry.Zones.Where(zone => zone.Entry.ZoneId >= 2).OrderBy(zone => zone.Entry.ZoneId))
            TickZone(logger, worker, zone.Entry.ZoneId, () => settle(zone.Dungeon));
    }

    private static void TickZone(ILogger logger, string worker, uint zoneId, Action settle)
    {
        try { StoreWriteRetry.Tick(logger, worker, settle); }
        catch (DurableClockBehindException error)
        {
            logger.LogError(error, "{Worker} deferred zone {ZoneId} settlement until UTC reaches the committed time; will retry next tick", worker, zoneId);
        }
    }
}
