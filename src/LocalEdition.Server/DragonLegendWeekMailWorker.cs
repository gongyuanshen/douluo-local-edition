namespace LocalEdition.Server;

public sealed class DragonLegendWeekMailWorker(WorldService worlds) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        worlds.DragonLegendWeekMail.SettleNow();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            worlds.DragonLegendWeekMail.SettleNow();
    }
}
