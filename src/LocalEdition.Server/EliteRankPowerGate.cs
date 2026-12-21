using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

// BX-11 (N49): First entry into elite/cross-server leaderboards requires Hall of Fame combat power Top 50 in the player's home zone.
// Ranking order matches WorldService.B08 HallOfFame TopPower: CombatPower descending, then AccountId ascending.
public static class EliteRankPowerGate
{
    public const int MaxPowerRank = 50;
    public const string RuleSentence = "首次上精英榜时，需满足神魔殿战力榜前50名。";
    public const string RejectMessage = "首次进入跨服精英榜时，需满足神魔殿战力榜前50名。";

    public static HashSet<ulong> TopPowerAccounts(SaveData zoneData, int limit = MaxPowerRank)
    {
        if (limit <= 0 || zoneData.Accounts.Count == 0)
            return [];

        var ranked = new List<(ulong AccountId, ulong CombatPower)>(zoneData.Accounts.Count);
        foreach (var account in zoneData.Accounts)
        {
            if (account.World is null) continue;
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            ranked.Add((account.AccountId, world.Formation.Baseline.CombatPower));
        }

        ranked.Sort(static (left, right) =>
        {
            int byPower = right.CombatPower.CompareTo(left.CombatPower);
            return byPower != 0 ? byPower : left.AccountId.CompareTo(right.AccountId);
        });

        int count = Math.Min(limit, ranked.Count);
        var set = new HashSet<ulong>(count);
        for (int i = 0; i < count; i++)
            set.Add(ranked[i].AccountId);
        return set;
    }

    public static bool IsInHallOfFameTop50(SaveData zoneData, ulong accountId) =>
        accountId != 0 && TopPowerAccounts(zoneData, MaxPowerRank).Contains(accountId);

    public static int PowerRankOf(SaveData zoneData, ulong accountId)
    {
        if (accountId == 0) return 0;
        var ranked = new List<(ulong AccountId, ulong CombatPower)>(zoneData.Accounts.Count);
        foreach (var account in zoneData.Accounts)
        {
            if (account.World is null) continue;
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            ranked.Add((account.AccountId, world.Formation.Baseline.CombatPower));
        }

        ranked.Sort(static (left, right) =>
        {
            int byPower = right.CombatPower.CompareTo(left.CombatPower);
            return byPower != 0 ? byPower : left.AccountId.CompareTo(right.AccountId);
        });

        for (int i = 0; i < ranked.Count; i++)
        {
            if (ranked[i].AccountId == accountId)
                return i + 1;
        }
        return 0;
    }
}
