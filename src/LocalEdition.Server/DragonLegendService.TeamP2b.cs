using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.DragonLegend.V1;

namespace LocalEdition.Server;

public sealed record DragonLegendMemberBonusFact(
    byte ExpBits,
    byte ExpBuff,
    bool ActiveBonus,
    bool FriendBonus,
    bool GuildBonus,
    ulong DailyScore,
    ulong LeaderId,
    ulong MemberGuildId,
    ulong LeaderGuildId,
    uint WindowBaseAward,
    uint BonusAward,
    bool IsMvp);

internal sealed record DragonLegendSeatBonus(
    byte ExpBits,
    byte ExpBuff,
    bool ActiveBonus,
    bool FriendBonus,
    bool GuildBonus,
    ulong DailyScore,
    ulong MemberGuildId);

internal sealed record DragonLegendTeamBonusSummary(
    uint ActiveBonusPercent,
    uint FriendBonusPercent,
    uint GuildBonusPercent,
    uint TotalBonusPercent,
    ulong LeaderId,
    ulong LeaderGuildId,
    IReadOnlyDictionary<ulong, DragonLegendSeatBonus> ByMember);

public sealed partial class DragonLegendService
{
    public const string TeamP2bVersion = "DL-team-p2b-v1";
    public const string QuickInviteRuleVersion = "DL-quick-invite-local-v1";
    public const string BonusRuleVersion = "DL-team-bonus-local-v1";
    private const string TeamP2bContractSha256 = "FDA207B830F3D537BEB3BEE4E9A67E532EEAB3723206DEB7FD6052458D3E81A6";
    private const long QuickInviteCooldownMs = 60_000;
    private const ulong ActiveScoreThreshold = 60;

    private readonly ConcurrentDictionary<string, TaskCatalog> _taskCatalogs = new(StringComparer.Ordinal);

    internal static void ActivateTeamP2b(SaveData data, string beforeSaveSha256, long at)
    {
        var dragon = RequireState(data);
        var activation = new DragonLegendTeamP2bActivation(
            TeamP2bVersion,
            QuickInviteRuleVersion,
            BonusRuleVersion,
            TeamP2bContractSha256,
            beforeSaveSha256,
            dragon.Sequence,
            DomainHash(dragon),
            at,
            "");
        data.DragonLegendTeamP2bActivation = activation with { Signature = Convert.ToHexString(SignTeamP2b(data, activation)) };
    }

    private static byte[] SignTeamP2b(SaveData data, DragonLegendTeamP2bActivation activation) => HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("DragonLegend Phase 2B activation requires the paired authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(activation with { Signature = "" }));

    private static void ValidateTeamP2bActivation(SaveData data, DragonLegendWorldState? dragon,
        (ulong Sequence, long AtMs, string DomainSha256)? boundary)
    {
        var activation = data.DragonLegendTeamP2bActivation;
        if (data.Accounts.Any(account => account.DragonLegendTeamP2bRuleVersion !=
                (activation is not null && account.World is not null ? TeamP2bVersion : null)))
            throw new InvalidDataException("DragonLegend Phase 2B activation and account version markers disagree.");
        if (activation is null) return;
        if (dragon is null ||
            activation.Version != TeamP2bVersion ||
            activation.QuickInviteRuleVersion != QuickInviteRuleVersion ||
            activation.BonusRuleVersion != BonusRuleVersion ||
            activation.ContractSha256 != TeamP2bContractSha256 ||
            !Hex(activation.BeforeSaveSha256) || !Hex(activation.BeforeDragonSha256) || !Hex(activation.Signature) ||
            boundary is not { } original || original.Sequence != activation.BeforeDragonSequence ||
            original.AtMs > activation.AtMs || original.DomainSha256 != activation.BeforeDragonSha256 ||
            !CryptographicOperations.FixedTimeEquals(SignTeamP2b(data, activation), Convert.FromHexString(activation.Signature)))
            throw new InvalidDataException("DragonLegend Phase 2B activation has no exact signed DragonLegend prefix.");
    }

    private static bool IsTeamP2bActiveAt(SaveData data, ulong sequence) =>
        data.DragonLegendTeamP2bActivation is { } act && sequence > act.BeforeDragonSequence;

    private static DragonLegendTeamP2bActivation RequireTeamP2b(SaveData data) =>
        data.DragonLegendTeamP2bActivation ?? throw Reject(ResultCode.UnsupportedCommand, "该龙神传说功能尚未显式启用。");

    private static bool HasEligibleRole(SaveData data, ulong id) =>
        data.Accounts.SingleOrDefault(a => a.AccountId == id && a.World is not null) is { } account &&
        WorldService.ReadSavedWorld(account).Profile.Baseline.Role.Level >= MinimumLevel;

    private static bool IsBlocked(IReadOnlyList<FriendEnergyBlock>? blocks, ulong first, ulong second) =>
        blocks?.Any(row => row.AccountId == first && row.TargetId == second || row.AccountId == second && row.TargetId == first) == true;

    private static string QuickInviteKey(ulong sequence, ulong targetId)
    {
        var rawId = (1UL << 63) | checked(sequence * 1_000_000UL + targetId);
        return "dl-invite-" + Number(rawId);
    }

    private TaskCatalog TaskCatalogFor(string? counterVersion)
    {
        var effective = counterVersion ?? DailyTaskService.ForbiddenCounterVersion;
        if (effective == null) effective = DailyTaskService.ForbiddenCounterVersion;
        return _taskCatalogs.GetOrAdd(effective, version =>
            version == DailyTaskService.LegacyCounterVersion
                ? new TaskCatalog(catalogRootPath, DailyTaskService.PreviousCounterVersion)
                : new TaskCatalog(catalogRootPath, version));
    }

    private ulong DailyScoreForAccount(AccountRecord account, DateOnly businessDay)
    {
        if (account.DailyTasks is not { } state) return 0UL;
        if (state.BusinessDay != DayText(businessDay)) return 0UL;
        if (state.ClaimedDefinitionIds.Count == 0) return 0UL;
        return TaskCatalogFor(state.CounterRuleVersion).Score(state);
    }

    private static ulong ActiveGuildIdLive(SaveData data, ulong accountId, long at)
    {
        if (data.Guilds is not { } guilds) return 0UL;
        if (!guilds.Accounts.TryGetValue(accountId, out var acc) || acc.GuildId == 0) return 0UL;
        if (!guilds.Guilds.TryGetValue(acc.GuildId, out var guild)) return 0UL;
        if (guild.CreatedAtMs > at || (guild.DisbandedAtMs is { } disbandedAt && at >= disbandedAt)) return 0UL;
        return acc.GuildId;
    }

    private static ulong ActiveGuildIdHistorical(SaveData data, ulong guildNextSequence, ulong accountId, long at)
    {
        if (data.Guilds is not { } guilds) return 0UL;
        var (membership, _) = GuildService.AuthorizationAt(data, accountId, guildNextSequence);
        if (membership.GuildId == 0) return 0UL;
        if (!guilds.Guilds.TryGetValue(membership.GuildId, out var guild)) return 0UL;
        if (guild.CreatedAtMs > at || (guild.DisbandedAtMs is { } disbandedAt && at >= disbandedAt)) return 0UL;
        var activePeriod = guilds.MembershipHistory.Any(row =>
            row.AccountId == accountId && row.GuildId == membership.GuildId && row.Generation == membership.MembershipGeneration &&
            row.JoinedAtMs <= at && (row.LeftAtMs is null || at <= row.LeftAtMs));
        return activePeriod ? membership.GuildId : 0UL;
    }

    private DragonLegendTeamBonusSummary ComputeTeamBonusLive(SaveData data, DragonLegendTeamRecord team, long at)
    {
        var day = BusinessDay(DateTimeOffset.FromUnixTimeMilliseconds(at));
        var leaderId = team.Leader;
        var leaderGuildId = ActiveGuildIdLive(data, leaderId, at);
        var byMember = new Dictionary<ulong, DragonLegendSeatBonus>(team.Members.Count);
        uint activeCount = 0, friendCount = 0, guildCount = 0;

        foreach (var memberId in team.Members.OrderBy(p => p.Value.Position).Select(p => p.Key))
        {
            var account = WorldService.RequireAccount(data, memberId);
            var score = DailyScoreForAccount(account, day);
            var hasActive = score >= ActiveScoreThreshold;
            var hasFriend = memberId != leaderId && CanInvite(data, leaderId, memberId);
            var memberGuildId = ActiveGuildIdLive(data, memberId, at);
            var hasGuild = memberId != leaderId && leaderGuildId != 0 && memberGuildId == leaderGuildId;

            byte bits = (byte)((hasActive ? 1 : 0) | (hasFriend ? 2 : 0) | (hasGuild ? 4 : 0));
            byte buff = (byte)((hasActive ? 2 : 0) + (hasFriend ? 2 : 0) + (hasGuild ? 2 : 0));
            if (hasActive) activeCount++;
            if (hasFriend) friendCount++;
            if (hasGuild) guildCount++;
            byMember[memberId] = new(bits, buff, hasActive, hasFriend, hasGuild, score, memberGuildId);
        }

        var activePct = activeCount * 2u;
        var friendPct = friendCount * 2u;
        var guildPct = guildCount * 2u;
        return new(activePct, friendPct, guildPct, activePct + friendPct + guildPct, leaderId, leaderGuildId, byMember);
    }

    private DragonLegendTeamBonusSummary ComputeTeamBonusReplay(
        SaveData data,
        ulong leaderId,
        DragonLegendBattleRole[] roles,
        long at,
        Func<ulong, ulong, bool> wasFriend,
        ulong guildNextSequence)
    {
        var day = BusinessDay(DateTimeOffset.FromUnixTimeMilliseconds(at));
        var leaderGuildId = ActiveGuildIdHistorical(data, guildNextSequence, leaderId, at);
        var byMember = new Dictionary<ulong, DragonLegendSeatBonus>(roles.Length);
        uint activeCount = 0, friendCount = 0, guildCount = 0;

        foreach (var role in roles)
        {
            var memberId = role.Fighter.AccountId;
            var score = DailyScoreForAccount(role.Before, day);
            var hasActive = score >= ActiveScoreThreshold;
            var hasFriend = memberId != leaderId && wasFriend(leaderId, memberId);
            var memberGuildId = ActiveGuildIdHistorical(data, guildNextSequence, memberId, at);
            var hasGuild = memberId != leaderId && leaderGuildId != 0 && memberGuildId == leaderGuildId;

            byte bits = (byte)((hasActive ? 1 : 0) | (hasFriend ? 2 : 0) | (hasGuild ? 4 : 0));
            byte buff = (byte)((hasActive ? 2 : 0) + (hasFriend ? 2 : 0) + (hasGuild ? 2 : 0));
            if (hasActive) activeCount++;
            if (hasFriend) friendCount++;
            if (hasGuild) guildCount++;
            byMember[memberId] = new(bits, buff, hasActive, hasFriend, hasGuild, score, memberGuildId);
        }

        var activePct = activeCount * 2u;
        var friendPct = friendCount * 2u;
        var guildPct = guildCount * 2u;
        return new(activePct, friendPct, guildPct, activePct + friendPct + guildPct, leaderId, leaderGuildId, byMember);
    }

    private static (HashSet<ulong> MvpAccountIds, string[] MvpNames) ComputeMatchMvps(
        DragonLegendBattleRole[] first,
        DragonLegendBattleRole[] second,
        DragonLegendFight fight)
    {
        var winningTeam = fight.FirstWon ? first : second;
        var winningIsFirst = fight.FirstWon;
        var scored = winningTeam
            .Select(role =>
            {
                var pos = role.Fighter.Position;
                var wins = fight.Rounds.Count(round =>
                    round.FirstWon == winningIsFirst &&
                    (winningIsFirst ? round.FirstPosition : round.SecondPosition) == pos);
                var name = WorldService.ReadSavedWorld(role.Before).Profile.Baseline.Role.Name;
                return (AccountId: role.Fighter.AccountId, Position: pos, Wins: wins, Name: name);
            })
            .ToArray();

        var maxWins = scored.Length == 0 ? 0 : scored.Max(x => x.Wins);
        if (maxWins <= 0)
            return ([], []);

        var selected = scored
            .Where(x => x.Wins == maxWins)
            .OrderBy(x => x.Position)
            .Take(2)
            .ToArray();

        return (selected.Select(x => x.AccountId).ToHashSet(), selected.Select(x => x.Name).ToArray());
    }

    private void ValidateBattleTeamBonuses(
        SaveData data,
        DragonLegendBattleFact battle,
        Func<ulong, ulong, bool> wasFriend,
        ulong guildNextSequence)
    {
        var p2bActive = IsTeamP2bActiveAt(data, battle.Sequence);
        if (!p2bActive)
        {
            if (battle.BonusRuleVersion is not null || battle.FirstBonusPercent != 0 || battle.SecondBonusPercent != 0 ||
                battle.MvpNames is not null || battle.First.Concat(battle.Second).Any(r => r.Bonus is not null))
                throw new InvalidDataException($"Pre-Phase2B DragonLegend match {battle.Id} carries unexpected bonus metadata.");
            return;
        }

        if (battle.BonusRuleVersion != BonusRuleVersion || battle.MvpNames is null)
            throw new InvalidDataException($"Post-Phase2B DragonLegend match {battle.Id} lacks required bonus version or MVP list.");

        var firstSummary = ComputeTeamBonusReplay(data, battle.FirstLeader, battle.First, battle.AtMs, wasFriend, guildNextSequence);
        var secondSummary = ComputeTeamBonusReplay(data, battle.SecondLeader, battle.Second, battle.AtMs, wasFriend, guildNextSequence);
        var (expectedMvpIds, expectedMvpNames) = ComputeMatchMvps(battle.First, battle.Second, battle.Fight);

        if (battle.FirstBonusPercent != firstSummary.TotalBonusPercent ||
            battle.SecondBonusPercent != secondSummary.TotalBonusPercent ||
            !battle.MvpNames.SequenceEqual(expectedMvpNames))
            throw new InvalidDataException($"DragonLegend match {battle.Id} team bonus percent or MVP names differ from source inputs.");

        var now = DateTimeOffset.FromUnixTimeMilliseconds(battle.AtMs);
        CheckSide(battle.First, firstSummary, battle.Fight.FirstWon);
        CheckSide(battle.Second, secondSummary, !battle.Fight.FirstWon);

        void CheckSide(DragonLegendBattleRole[] roles, DragonLegendTeamBonusSummary summary, bool won)
        {
            foreach (var role in roles)
            {
                var bonus = role.Bonus ?? throw new InvalidDataException($"DragonLegend participant {role.Fighter.AccountId} lacks frozen Bonus fact.");
                var seat = summary.ByMember[role.Fighter.AccountId];
                var (rawBase, windowBase, bonusAward, totalAward) = DragonLegendBattleRules.PointAwardWithTeamBonus(
                    won, role.BeforeAttempts, now, summary.TotalBonusPercent);
                var expectedFact = new DragonLegendMemberBonusFact(
                    seat.ExpBits,
                    seat.ExpBuff,
                    seat.ActiveBonus,
                    seat.FriendBonus,
                    seat.GuildBonus,
                    seat.DailyScore,
                    summary.LeaderId,
                    seat.MemberGuildId,
                    summary.LeaderGuildId,
                    windowBase,
                    bonusAward,
                    expectedMvpIds.Contains(role.Fighter.AccountId));
                if (bonus != expectedFact || role.BaseAward != rawBase || role.Award != totalAward)
                    throw new InvalidDataException($"DragonLegend participant {role.Fighter.AccountId} frozen team bonus or settlement math differs from DL-team-bonus-local-v1.");
            }
        }
    }
}
