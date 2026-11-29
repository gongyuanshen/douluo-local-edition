using System.Diagnostics.Tracing;
using DLHH.Protocol.Arena.V1;

namespace LocalEdition.Server;

public sealed partial class WorldService
{
    // Sampling the version and the persisted rank together replaces the old Arena authority read.
    internal (object Version, ArenaChangedPush? Push) ObserveIdleArena(ulong accountId, object? observedVersion) =>
        store.ReadUnsettledProjection<(object, ArenaChangedPush?)>((data, version) =>
        {
            if (ReferenceEquals(version, observedVersion)) return (version, null);
            var rank = data.Accounts.SingleOrDefault(row => row.AccountId == accountId)?.Arena;
            return (version, rank is null ? null : new ArenaChangedPush { Rank = rank.Rank, HighestRank = rank.HighestRank });
        });
}

[EventSource(Name = "Douluo-IdlePublishedPush")]
internal sealed class IdlePublishedPushEvents : EventSource
{
    internal static readonly IdlePublishedPushEvents Log = new();

    [Event(1, Level = EventLevel.Informational)]
    public void Arena(ulong owner, bool projected)
    {
        if (IsEnabled()) WriteEvent(1, owner, projected);
    }
}
