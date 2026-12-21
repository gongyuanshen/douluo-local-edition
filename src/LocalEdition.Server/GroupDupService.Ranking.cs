using DLHH.Protocol.GroupDup.V1;

namespace LocalEdition.Server;

public readonly record struct GroupDupRankEntry(ulong AccountId, ulong Score);

public static class GroupDupRankRules
{
    public static (GroupDupRankEntry[] Rows, uint MyRank) Rank(IEnumerable<GroupDupRankEntry> scores, ulong viewer)
    {
        var ranked = Order(scores);
        return (ranked.Take(50).ToArray(), RankOf(ranked, viewer));
    }

    internal static GroupDupRankEntry[] Order(IEnumerable<GroupDupRankEntry> scores) =>
        scores.Where(row => row.Score > 0).OrderByDescending(row => row.Score).ThenBy(row => row.AccountId).ToArray();

    internal static uint RankOf(GroupDupRankEntry[] ranked, ulong viewer) =>
        checked((uint)(Array.FindIndex(ranked, row => row.AccountId == viewer) + 1));
}

public sealed partial class GroupDupService
{
    internal static GroupDupRankEntry[] CurrentRanks(SaveData data, GroupDupWorldState state, DateTimeOffset now)
    {
        var accounts = data.Accounts.Where(account => account.World is not null).Select(account => account.AccountId).ToHashSet();
        return GroupDupRankRules.Order(state.Players.Where(row => accounts.Contains(row.Key))
            .Select(row => new GroupDupRankEntry(row.Key, WeeklyScore(row.Value, now))));
    }

    private void ProjectRankings(SaveData data, GroupDupState projection, GroupDupRankEntry[] ranked, DateTimeOffset now)
    {
        var accounts = data.Accounts.ToDictionary(account => account.AccountId);
        foreach (var row in ranked.Take(50))
        {
            var account = accounts[row.AccountId];
            var world = WorldService.ReadSavedWorld(account);
            var role = world.Profile.Baseline.Role;
            var entry = new GroupDupRank
            {
                PlayerId = row.AccountId, PlayerName = role.Name, AvatarId = role.AvatarId, Level = role.Level,
                Quality = HeroAppearance(world).DisplayQuality, Score = row.Score
            };
            RankingTitleProtocol.Bind(entry, TitleService.RankingTitleId(data, account, now));
            projection.Rankings.Add(entry);
        }
    }
}
