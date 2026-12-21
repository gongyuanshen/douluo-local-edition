namespace LocalEdition.Server;

public sealed class WeekTargetSettlementWorker(WorldService worlds, ILogger<WeekTargetSettlementWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        SettleAll();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            SettleAll();
    }

    public void SettleAll()
    {
        if (worlds.TryResolveZoneRegistry() is { } reg && worlds.WeekTarget.Catalog.Policy.Scope == WeekTargetScope.CrossZone)
        {
            try { StoreWriteRetry.Tick(logger, nameof(WeekTargetSettlementWorker), () => worlds.WeekTarget.SettleCrossNow(reg)); }
            catch (DurableClockBehindException error)
            {
                logger.LogError(error, "Cross WeekTarget settlement deferred until the committed clock; will retry next tick");
            }
            return;
        }

        ZoneSettlement.TickWorlds(logger, nameof(WeekTargetSettlementWorker), worlds, zone => zone.WeekTarget.SettleNow());
    }
}
