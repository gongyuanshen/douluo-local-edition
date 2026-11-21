namespace LocalEdition.Server;
public sealed class GuildWarSettlementWorker(DungeonService dungeon):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        dungeon.GuildWar.Observe();
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(1));
        while(await timer.WaitForNextTickAsync(stoppingToken))dungeon.GuildWar.Observe();
    }
}
