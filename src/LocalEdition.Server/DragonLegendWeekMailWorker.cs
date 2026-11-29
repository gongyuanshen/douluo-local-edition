namespace LocalEdition.Server;

public sealed class DragonLegendWeekMailWorker(WorldService worlds, ILogger<DragonLegendWeekMailWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        SettleAll();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            SettleAll();
    }

    private void SettleAll()
    {
        ZoneSettlement.TickWorlds(logger, nameof(DragonLegendWeekMailWorker), worlds, zone => zone.DragonLegendWeekMail.SettleNow());
        if (worlds.TryResolveZoneRegistry() is { } reg)
        {
            if (!reg.CrossDragonLegend.IsActivated) return;
            try { StoreWriteRetry.Tick(logger, nameof(DragonLegendWeekMailWorker), () => reg.CrossDragonLegend.SettleDueWeekMail()); }
            catch (DurableClockBehindException error)
            {
                logger.LogError(error, "Cross Dragon Legend weekly settlement deferred until the committed clock; will retry next tick");
            }
        }
    }
}
