namespace LocalEdition.Server;

public sealed class GuildAutoDissolveWorker(WorldService worlds) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        worlds.Guilds.SettleNow();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            worlds.Guilds.SettleNow();
    }
}
