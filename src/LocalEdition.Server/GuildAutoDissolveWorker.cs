namespace LocalEdition.Server;

public sealed class GuildAutoDissolveWorker(WorldService worlds, ILogger<GuildAutoDissolveWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ZoneSettlement.TickWorlds(logger, nameof(GuildAutoDissolveWorker), worlds, zone => zone.Guilds.SettleNow());
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            ZoneSettlement.TickWorlds(logger, nameof(GuildAutoDissolveWorker), worlds, zone => zone.Guilds.SettleNow());
    }
}
