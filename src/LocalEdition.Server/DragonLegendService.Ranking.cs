namespace LocalEdition.Server;

public readonly record struct DragonLegendRankEntry(ulong AccountId, uint Honor, int Rank);

public static class DragonLegendRankRules
{
    public static (DragonLegendRankEntry[] Rows, int SelfRank) Rank(
        IEnumerable<(ulong AccountId, uint Honor)> players, ulong viewer)
    {
        var ranked = Order(players);
        return (ranked.Take(300).ToArray(), ranked.FirstOrDefault(row => row.AccountId == viewer).Rank);
    }

    internal static DragonLegendRankEntry[] Order(IEnumerable<(ulong AccountId, uint Honor)> players) =>
        players.Where(row => row.Honor != 0).OrderByDescending(row => row.Honor).ThenBy(row => row.AccountId)
            .Select((row, index) => new DragonLegendRankEntry(row.AccountId, row.Honor, index + 1)).ToArray();
}

public sealed partial class DragonLegendService
{
    private static DragonLegendRankEntry[] CurrentRanks(SaveData data, DragonLegendWorldState state, DateTimeOffset now) =>
        DragonLegendRankRules.Order(data.Accounts.Where(account => account.World is not null)
            .Select(account => (account.AccountId, WeeklyHonor(state.Players.GetValueOrDefault(account.AccountId), now))));

    private object RankingProjection(SaveData data, ulong id, long at, HashSet<ulong> connected)
    {
        var state = RequireState(data);
        _ = EligibleRole(data, id);
        var now = DateTimeOffset.FromUnixTimeMilliseconds(at);
        var rows = CurrentRanks(data, state, now);
        var self = rows.FirstOrDefault(row => row.AccountId == id, new(id, 0, 0));
        var projection = new Dictionary<string, object?>
        {
            ["activity_state"] = "open", ["server_time"] = Seconds(at), ["view"] = "ranking", ["policy_boundary"] = "DL-rank-v1",
            ["business_week"] = DayText(BusinessWeek(now)),
            ["player"] = MemberProjection(data, state, id, at, connected, rank: self),
            ["counters"] = Counters(data, state, id, at, rank: self.Rank),
            ["rankings"] = rows.Take(300).Select(row => MemberProjection(data, state, row.AccountId, at, connected, rank: row)).ToArray()
        };
        AddTitles(projection, data.DragonLegendTitleActivation is not null ? self : null);
        return projection;
    }
}
