using System.Net.Sockets;
using System.Runtime.ExceptionServices;

namespace LocalEdition.Server;

public sealed class GatewayClientFrameException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class GatewayWorker(TcpListener listener, ILogger<GatewayWorker> logger,
    ILogger<GatewaySession> sessionLogger, AccountService accounts, WorldService worlds, ShopService shop, DungeonService dungeon, HeroDevelopmentService heroes) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var sessions = new HashSet<Task>();
        var failures = new List<Exception>();
        Task<TcpClient>? accepting = null;
        listener.Start();
        logger.LogInformation("Game gateway listening at {Endpoint}", listener.LocalEndpoint);
        try
        {
            accepting = listener.AcceptTcpClientAsync(lifetime.Token).AsTask();
            while (true)
            {
                var completed = await Task.WhenAny(sessions.Append(accepting));
                if (completed == accepting)
                {
                    var completedAccept = accepting;
                    accepting = null;
                    var client = await completedAccept;
                    sessions.Add(RunSessionAsync(client, lifetime.Token));
                    accepting = listener.AcceptTcpClientAsync(lifetime.Token).AsTask();
                }
                else
                {
                    sessions.Remove(completed);
                    await completed;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            logger.LogInformation("Game gateway stopped by host cancellation");
        }
        catch (Exception error)
        {
            failures.Add(error);
        }
        finally
        {
            lifetime.Cancel();
            listener.Stop();
            if (accepting is not null)
            {
                try
                {
                    using var unhandled = await accepting;
                }
                catch (OperationCanceledException error) when (lifetime.IsCancellationRequested)
                {
                    logger.LogDebug(error, "Pending game connection accept canceled during gateway shutdown");
                }
                catch (Exception error) { failures.Add(error); }
            }
            foreach (var session in sessions)
            {
                try { await session; }
                catch (OperationCanceledException error) when (lifetime.IsCancellationRequested)
                {
                    logger.LogDebug(error, "Game session canceled during gateway shutdown");
                }
                catch (Exception error) { failures.Add(error); }
            }
        }
        if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Count > 1) throw new AggregateException("Game gateway failed; all session failures are retained.", failures);
    }

    private async Task RunSessionAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            var peer = client.Client.RemoteEndPoint;
            logger.LogInformation("Game connection opened from {Peer}", peer);
            try
            {
                await new GatewaySession(TimeProvider.System, sessionLogger, accounts, worlds, shop, dungeon, heroes).RunAsync(client.GetStream(), cancellationToken);
                logger.LogInformation("Game connection closed normally from {Peer}", peer);
            }
            catch (Exception error) when (IsConnectionFailure(error))
            {
                logger.LogError(error, "Game connection failed for {Peer}; connection ended", peer);
            }
        }
    }

    // A reader/write race can retain several connection errors; an unrelated leaf must still stop the host.
    private static bool IsConnectionFailure(Exception error) => error is GatewayClientFrameException or CrossPushQueueFullException or IOException { InnerException: SocketException } ||
        error is AggregateException aggregate && aggregate.InnerExceptions.Count > 0 && aggregate.InnerExceptions.All(IsConnectionFailure);
}
