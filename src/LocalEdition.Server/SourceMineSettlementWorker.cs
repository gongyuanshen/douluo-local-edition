namespace LocalEdition.Server;

public sealed class SourceMineSettlementWorker(WorldService worlds, ILogger<SourceMineSettlementWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ZoneSettlement.TickWorlds(logger, nameof(SourceMineSettlementWorker), worlds, zone => zone.SourceMine.SettleNow());
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            ZoneSettlement.TickWorlds(logger, nameof(SourceMineSettlementWorker), worlds, zone => zone.SourceMine.SettleNow());
    }
}
