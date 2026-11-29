namespace LocalEdition.Server;

public sealed class GroupDupWeekMailWorker(WorldService worlds, ILogger<GroupDupWeekMailWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ZoneSettlement.TickWorlds(logger, nameof(GroupDupWeekMailWorker), worlds, zone => zone.GroupDupWeekMail.SettleNow());
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            ZoneSettlement.TickWorlds(logger, nameof(GroupDupWeekMailWorker), worlds, zone => zone.GroupDupWeekMail.SettleNow());
    }
}
