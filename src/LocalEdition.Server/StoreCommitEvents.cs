using System.Diagnostics;
using System.Diagnostics.Tracing;

namespace LocalEdition.Server;

[EventSource(Name = "Douluo-WorldCommit")]
internal sealed class StoreCommitEvents : EventSource
{
    internal static readonly StoreCommitEvents Log = new();

    [NonEvent]
    internal void Complete(WorldCommitTiming timing) =>
        Write("WorldCommit", new EventSourceOptions { Level = EventLevel.Informational }, new
        {
            timing.Wait, timing.Guards, timing.Clone, timing.Prelude, timing.Business, timing.Observers,
            timing.Audit, timing.Serialize, timing.Prepare, timing.CheckpointIo, timing.Publish, timing.FullCheckpoint,
            timing.Rebased, timing.OutsideCheckpoint
        });

    [NonEvent]
    internal void PrewriteFailed(Exception error) =>
        Write("CheckpointPrewriteFailed", new EventSourceOptions { Level = EventLevel.Error },
            new { Error = error.GetType().Name, error.Message });
}

// Allocated only for World reads when a listener has explicitly enabled diagnostic events.
internal sealed class WorldCommitTiming
{
    private long _last = Stopwatch.GetTimestamp();
    public double Wait, Guards, Clone, Prelude, Business, Observers, Audit, Serialize, Prepare, CheckpointIo, Publish;
    public bool FullCheckpoint, Rebased;
    public double OutsideCheckpoint;

    internal double Split()
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = Stopwatch.GetElapsedTime(_last, now).TotalMilliseconds;
        _last = now;
        return elapsed;
    }
}
