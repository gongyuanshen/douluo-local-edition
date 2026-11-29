namespace LocalEdition.Server;
public sealed class GuildWarSettlementWorker(DungeonService dungeon, ILogger<GuildWarSettlementWorker> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ZoneSettlement.TickDungeons(logger,nameof(GuildWarSettlementWorker),dungeon,zone=>zone.GuildWar.Observe());
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(1));
        while(await timer.WaitForNextTickAsync(stoppingToken))ZoneSettlement.TickDungeons(logger,nameof(GuildWarSettlementWorker),dungeon,zone=>zone.GuildWar.Observe());
    }
}
