using System.Runtime.CompilerServices;

namespace LocalEdition.Server;

public sealed partial class GuildService
{
    public const string OnlineRuleVersion = "GD-online-session-v1";

    private sealed class GuildOnlineRegistry
    {
        public readonly object Sync = new();
        public readonly Dictionary<ulong, HashSet<long>> ActiveByAccount = [];
        public long NextToken;
    }

    private static readonly ConditionalWeakTable<LocalStore, GuildOnlineRegistry> OnlineRegistries = new();

    private GuildOnlineRegistry OnlineState => OnlineRegistries.GetOrCreateValue(store);

    public long EnterSession(ulong accountId)
    {
        if (accountId == 0) throw new ArgumentOutOfRangeException(nameof(accountId), "Guild online session requires a positive account ID.");
        var registry = OnlineState;
        var token = Interlocked.Increment(ref registry.NextToken);
        lock (registry.Sync)
        {
            if (!registry.ActiveByAccount.TryGetValue(accountId, out var sessions))
            {
                sessions = [];
                registry.ActiveByAccount.Add(accountId, sessions);
            }
            sessions.Add(token);
        }
        return token;
    }

    public void LeaveSession(ulong accountId, long token)
    {
        if (accountId == 0 || token <= 0) return;
        var registry = OnlineState;
        lock (registry.Sync)
        {
            if (!registry.ActiveByAccount.TryGetValue(accountId, out var sessions)) return;
            sessions.Remove(token);
            if (sessions.Count == 0) registry.ActiveByAccount.Remove(accountId);
        }
    }

    public bool IsOnline(ulong accountId)
    {
        if (accountId == 0) return false;
        var registry = OnlineState;
        lock (registry.Sync)
            return registry.ActiveByAccount.TryGetValue(accountId, out var sessions) && sessions.Count > 0;
    }

    public int ActiveSessionCount(ulong accountId)
    {
        if (accountId == 0) return 0;
        var registry = OnlineState;
        lock (registry.Sync)
            return registry.ActiveByAccount.TryGetValue(accountId, out var sessions) ? sessions.Count : 0;
    }
}
