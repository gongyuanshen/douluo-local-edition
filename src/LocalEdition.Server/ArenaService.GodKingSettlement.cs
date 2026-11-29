using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.GodKing.V1;
using DLHH.Protocol.Mail.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    public static bool GodKingDue(SaveData data, DateTimeOffset now)
    {
        if (data.GodKing is not { } state) return false;
        var at = now.ToUnixTimeMilliseconds();
        DurableClockBehindException.ThrowIfBehind("GodKing", at, state.ObservedAtMs);
        return state.Seasons.Values.Any(x => !x.Settled && (x.SettlesAtMs <= at || x.NextDailyAtMs <= at && x.NextDailyAtMs <= x.SettlesAtMs));
    }
    public void SettleGodKingDue(SaveData data, DateTimeOffset now)
    {
        if (data.GodKing is not { } state) return;
        var at = now.ToUnixTimeMilliseconds();
        DurableClockBehindException.ThrowIfBehind("GodKing", at, state.ObservedAtMs);
        foreach (var season in state.Seasons.Values.Where(x => !x.Settled).OrderBy(x => x.OpensAtMs).ToArray())
        {
            var owner = season.Participants.Keys.Min();
            while (season.NextDailyAtMs <= at && season.NextDailyAtMs <= season.SettlesAtMs)
            {
                var before = GodCopy(state); var cutoff = season.NextDailyAtMs;
                FreezeGodDaily(season, cutoff);
                SaveGodKing(data, "daily", owner, cutoff, [], [], before);
            }
            if (season.SettlesAtMs <= at)
            {
                var before = GodCopy(state); season.Settled = true;
                foreach (var sprint in new[] { false, true })
                foreach (var row in GodRanked(season, sprint).Take(100).Select((participant, index) => (Participant: participant, Rank: checked((uint)index + 1))))
                {
                    var account = Account(data, row.Participant.AccountId); var world = World(account);
                    var mailId = checked(world.Mailbox.Baseline.Mails.Select(x => x.MailId).DefaultIfEmpty().Max() + 1);
                    var mail = GodAwardMail(mailId, season, row.Participant.AccountId, sprint, row.Rank);
                    world.Mailbox.Baseline.Mails.Add(mail); MailService.ValidateMailbox(world.Mailbox); account.World = world.ToByteArray();
                    season.Mails.Add(new(account.AccountId, sprint, row.Rank, mail.ToByteArray()));
                }
                SaveGodKing(data, "settle", owner, season.SettlesAtMs, [], [], before);
            }
        }
        state.ObservedAtMs = at;
    }
    private void FreezeGodDaily(GodKingSeason season, long cutoff)
    {
        if (cutoff != season.NextDailyAtMs) throw new InvalidDataException("GodKing daily cursor is discontinuous.");
        foreach (var participant in season.Participants.Values.Where(x => x.Matches > 0).OrderBy(x => x.AccountId))
        {
            if (season.DailyAwards.Any(x => x.AccountId == participant.AccountId && x.CutoffMs == cutoff)) throw new InvalidDataException("GodKing daily award was already frozen.");
            season.DailyAwards.Add(new() { AccountId = participant.AccountId, CutoffMs = cutoff, GradeId = GodKingRules.Grade(participant.Points).GradeId });
        }
        season.NextDailyAtMs = checked(cutoff + 86400000);
    }
    private MailEntry GodAwardMail(ulong mailId, GodKingSeason season, ulong owner, bool sprint, uint rank)
    {
        var rewards = GodKingRules.RankRewards(rank, sprint);
        var mail = new MailEntry { MailId = mailId, Category = MailCategory.Battle, Action = MailAction.Arena,
            Title = sprint ? "本地神王战力冲刺奖励" : "本地神王赛季排名奖励", Content = $"同服神王之路{season.Id}，真实{(sprint ? "战力冲刺" : "积分")}排名第{rank}名；奖励长期保留。",
            CreatedAtMs = checked((ulong)season.SettlesAtMs), ExpiresAtMs = BeastService.PermanentRankMailExpiryMs };
        mail.Attachments.Add(rewards.Select(x => new MailAttachment { RewardType = x.RewardType, DefinitionId = x.RewardType switch { 52 => 50001u, 95 => 50038u, _ => x.DefinitionId }, Quantity = x.Quantity }));
        if (owner == 0 || rank == 0 || rewards.Length == 0) throw new InvalidDataException("GodKing settlement cannot fabricate a recipient or reward band.");
        return mail;
    }
    internal sealed record GodKingPollPoint(object StoreVersion, ulong AccountId, string BusinessDay);

    public GodKingChangedPush? GodKingChange(ulong accountId) => PollGodKingChange(accountId, null).Push;

    internal (GodKingChangedPush? Push, GodKingPollPoint? Point) PollGodKingChange(ulong accountId, GodKingPollPoint? prior) =>
        _store.ReadActivityProjectionWithVersion<(GodKingChangedPush?, GodKingPollPoint?)>((data, version) =>
        {
            if (data.GodKing is not { } state) return (null, null);
            var now = _clock.GetUtcNow();
            var day = GodDay(now);
            if (prior is not null && ReferenceEquals(prior.StoreVersion, version) && prior.AccountId == accountId && prior.BusinessDay == day)
                return (null, prior);
            var point = new GodKingPollPoint(version, accountId, day);
            var participant = CurrentGodSeason(state, now)?.Participants.GetValueOrDefault(accountId);
            if (participant is null || participant.Matches == 0) return (null, point);
            var quota = participant.Quotas.GetValueOrDefault(day);
            var awards = state.Seasons.Values.SelectMany(season => season.DailyAwards).Where(award => award.AccountId == accountId);
            var reward = awards.Any(award => !award.Claimed) ? 1u :
                awards.Any(award => GodDay(DateTimeOffset.FromUnixTimeMilliseconds(award.CutoffMs)) == day) ? 2u : 0u;
            var push = new GodKingChangedPush { GradeId = GodKingRules.Grade(participant.Points).GradeId, Points = participant.Points,
                MatchCount = checked(GodKingRules.DailyFreeMatches - (quota?.FreeUsed ?? 0) + (quota?.Bought ?? 0) - (quota?.BoughtUsed ?? 0)),
                DailyRewardState = reward };
            return (push, point);
        });
}
