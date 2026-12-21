using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed partial class ForbiddenService
{
    public const int MaxRankingEntries = 100;

    private sealed record ForbiddenRankingCandidate(
        ulong PlayerId,
        string PlayerName,
        uint HighestFloor,
        uint TotalStars,
        ulong AchievementSequence,
        ulong CombatPower);

    public ListForbiddenLandRankingsResponse ListRankings(ulong accountId, ListForbiddenLandRankingsRequest request, int limit = MaxRankingEntries)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        if (!request.Equals(new ListForbiddenLandRankingsRequest()))
            throw new CommandRejectedException(ResultCode.BadPayload, "神禁之地排行榜请求不接受额外字段。");

        return store.ReadActivityProjection(data =>
        {
            RequireCurrent(data);

            var viewer = data.Accounts.SingleOrDefault(row => row.AccountId == accountId)
                ?? throw new CommandRejectedException(ResultCode.InvalidCredentials, "神禁之地排行榜需要已认证的本地账号。");
            if (viewer.World is null)
                throw new CommandRejectedException(ResultCode.RoleRequired, "神禁之地排行榜需要先创建角色。");

            var viewerWorld = WorldService.ReadSavedWorldDomains(viewer.World,
                [EnterWorldResponse.ProfileFieldNumber, EnterWorldResponse.ForbiddenLandFieldNumber]);
            var viewerRole = viewerWorld.Profile?.Baseline?.Role
                ?? throw new InvalidDataException($"Saved world for account {accountId} lacks role profile.");
            if (viewerRole.Level < 22)
                throw new CommandRejectedException(ResultCode.ActivityUnavailable, "Forbidden land opens at source level22.");

            var candidates = new List<ForbiddenRankingCandidate>();
            foreach (var account in data.Accounts)
            {
                if (account.World is null || account.Forbidden is not { Opened: true } progress)
                    continue;

                var world = WorldService.ReadSavedWorldDomains(account.World,
                    [EnterWorldResponse.ProfileFieldNumber, EnterWorldResponse.ForbiddenLandFieldNumber, EnterWorldResponse.FormationFieldNumber]);
                var state = world.ForbiddenLand?.Baseline;
                if (state is null || state.TotalStars == 0 || state.HighestFloor == 0)
                    continue;

                var role = world.Profile?.Baseline?.Role
                    ?? throw new InvalidDataException($"Saved world for account {account.AccountId} lacks role profile.");
                var sequence = progress.HighestAchievementSequence == 0 ? ulong.MaxValue : progress.HighestAchievementSequence;
                var combatPower = world.Formation?.Baseline?.CombatPower ?? 0UL;
                candidates.Add(new ForbiddenRankingCandidate(
                    role.PlayerId,
                    role.Name,
                    state.HighestFloor,
                    state.TotalStars,
                    sequence,
                    combatPower));
            }

            // Authoritative A09 order: total historical stars desc -> highest floor desc ->
            // persisted achievement sequence asc -> combat power desc -> player ID asc.
            var ordered = candidates
                .OrderByDescending(row => row.TotalStars)
                .ThenByDescending(row => row.HighestFloor)
                .ThenBy(row => row.AchievementSequence)
                .ThenByDescending(row => row.CombatPower)
                .ThenBy(row => row.PlayerId)
                .ToArray();

            var response = new ListForbiddenLandRankingsResponse();
            var count = Math.Min(limit, ordered.Length);
            for (var index = 0; index < count; index++)
                response.Rankings.Add(ToRankingEntry(ordered[index], checked((uint)index + 1)));

            var myIndex = Array.FindIndex(ordered, row => row.PlayerId == accountId);
            response.Mine = myIndex >= 0
                ? ToRankingEntry(ordered[myIndex], checked((uint)myIndex + 1))
                : new ForbiddenLandRankingEntry
                {
                    Rank = 0,
                    PlayerId = viewerRole.PlayerId,
                    PlayerName = viewerRole.Name,
                    HighestFloor = 0,
                    TotalStars = 0
                };

            return response;
        });
    }

    private static ForbiddenLandRankingEntry ToRankingEntry(ForbiddenRankingCandidate row, uint rank) =>
        new()
        {
            Rank = rank,
            PlayerId = row.PlayerId,
            PlayerName = row.PlayerName,
            HighestFloor = row.HighestFloor,
            TotalStars = row.TotalStars
        };
}
