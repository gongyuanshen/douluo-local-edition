using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DLHH.Protocol.Mail.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    private const string PeakRoadMailTitle = "巅峰之路排名奖励";

    private static bool PeakRoadDue(SaveData data, DateTimeOffset now) =>
        PeakRoadOpenDue(data, now) || DuePeakClosures(data, now).Any();

    private static IEnumerable<PeakRoadOpening> DuePeakClosures(SaveData data, DateTimeOffset now)
    {
        if (PeakRoadMigration.Owner(data) is not { } owner) return [];
        var at = now.ToUnixTimeMilliseconds();
        return data.Operations.Values.Select(row => row.PeakRoadReceipt?.Opening).OfType<PeakRoadOpening>()
            .Where(open => open.Period.ClosesAtMs <= at &&
                !data.Operations.ContainsKey(PeakRoadMigration.EventKey(owner, open.Period.Id, "close")))
            .OrderBy(open => open.Period.ClosesAtMs);
    }

    private void AdvancePeakRoad(SaveData data, DateTimeOffset now)
    {
        if (data.PeakRoad is not { } active) return;
        var at = now.ToUnixTimeMilliseconds();
        DurableClockBehindException.ThrowIfBehind("PeakRoad activation", at, active.AtMs);
        if (data.Operations.Values.FirstOrDefault(row => row.PeakRoadReceipt?.AtMs > at)?.PeakRoadReceipt is { } future)
            throw new DurableClockBehindException("PeakRoad receipt", at, future.AtMs);
        foreach (var open in DuePeakClosures(data, now).ToArray())
        {
            var state = BuildPeak(data, open);
            var audit = data.FormationReceiptAudit!;
            var closure = BuildPeakClosure(state, now, audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts));
            foreach (var award in closure.Awards)
            {
                var account = Account(data, award.AccountId);
                var world = World(account);
                var mails = world.Mailbox.Baseline.Mails;
                if (mails.Any(mail => mail.MailId == award.MailId))
                    throw new InvalidDataException("PeakRoad mail collides with an existing actual mail.");
                mails.Add(MailEntry.Parser.ParseFrom(award.Mail));
                MailService.ValidateMailbox(world.Mailbox);
                account.World = world.ToByteArray();
            }
            var owner = PeakRoadMigration.Owner(data)!.Value;
            var key = PeakRoadMigration.EventKey(owner, open.Period.Id, "close");
            var bytes = PeakBytes(closure);
            SavePeak(data, key, Hash(bytes), bytes, new("close", open.Period.Id, owner, closure.ObservedAtMs, bytes, Closing: closure));
        }
        OpenPeakRoad(data, now);
    }

    private static PeakRoadParticipant[] PeakRanked(PeakRoadPeriodState state, uint accrued) =>
        state.Players.Values.Where(player => player.Challenges != 0).OrderByDescending(player => player.Total(accrued))
            .ThenBy(player => player.Role.Id).ToArray();

    private PeakRoadClosing BuildPeakClosure(PeakRoadPeriodState state, DateTimeOffset now, int count, string prefix)
    {
        var period = state.Opening.Period;
        var accrued = PeakRoadRules.FixedAccrual(period, DateTimeOffset.FromUnixTimeMilliseconds(period.ClosesAtMs));
        var awards = PeakRanked(state, accrued).Take(200).Select((player, index) =>
        {
            var rank = checked((uint)index + 1);
            var bounty = player.Total(accrued);
            var mail = BuildPeakMail(period, player.Role.Id, rank, bounty);
            return new PeakRoadAward(player.Role.Id, rank, bounty, mail.MailId, mail.ToByteArray());
        }).ToArray();
        return new(period, now.ToUnixTimeMilliseconds(), count, prefix, awards);
    }

    private MailEntry BuildPeakMail(PeakRoadPeriod period, ulong owner, uint rank, uint bounty)
    {
        var row = PeakRules.RankRewards.Single(value => rank >= value.First && rank <= value.Last);
        var id = BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"{PeakRoadRules.Version}/{period.Id}/{owner}/mail")))) & (ulong)long.MaxValue;
        if (id == 0) throw new InvalidDataException("PeakRoad award generated a zero mail ID.");
        var mail = new MailEntry
        {
            MailId = id, Category = MailCategory.Battle, Action = MailAction.Arena, Title = PeakRoadMailTitle,
            Content = FormattableString.Invariant($"巅峰之路 {period.Id} 第 {rank} 名，总赏金 {bounty}。"),
            CreatedAtMs = checked((ulong)period.ClosesAtMs), ExpiresAtMs = BeastService.PermanentRankMailExpiryMs
        };
        mail.Attachments.Add(row.Grants.Select(reward => new MailAttachment
        { RewardType = reward.RewardType, DefinitionId = reward.RewardType == 59 ? 50006u : reward.DefinitionId, Quantity = reward.Quantity }));
        return mail;
    }

    private static IEnumerable<PeakRoadAward> PeakMailSources(SaveData data) =>
        data.Operations.Values.Select(row => row.PeakRoadReceipt?.Closing).OfType<PeakRoadClosing>().SelectMany(row => row.Awards);

    internal static bool IsPeakRoadMail(SaveData data, MailEntry mail) =>
        mail.Title == PeakRoadMailTitle || data.PeakRoad is not null && PeakMailSources(data).Any(award => award.MailId == mail.MailId);

    internal static void RequirePeakRoadMail(SaveData data, ulong account, MailEntry mail)
    {
        PeakRoadMigration.Validate(data);
        FormationReceiptPolicy.RequireCurrent(data);
        VerifyPeakRoadMail(account, mail, PeakMailSources(data).SingleOrDefault(award => award.MailId == mail.MailId));
    }

    internal static Action<ulong, MailEntry> CreatePeakRoadMailVerifier(SaveData data, Action requireCurrent) =>
        MailService.IndexedVerifier<ulong, PeakRoadAward>(
            () => data.PeakRoad is null ? null : PeakMailSources(data).ToLookup(award => award.MailId),
            (_, mail) => mail.MailId, mail => mail.Title == PeakRoadMailTitle,
            () => { PeakRoadMigration.Validate(data); requireCurrent(); }, VerifyPeakRoadMail);

    private static void VerifyPeakRoadMail(ulong account, MailEntry mail, PeakRoadAward? source)
    {
        if (source is null || source.AccountId != account || !PeakImmutableMail(mail).SequenceEqual(source.Mail))
            throw new InvalidDataException("PeakRoad rank mail differs from its actual signed recipient or attachments.");
    }

    private static void ValidatePeakMailboxes(SaveData data)
    {
        var source = PeakMailSources(data).ToDictionary(row => row.MailId);
        var seen = new HashSet<ulong>();
        foreach (var account in data.Accounts.Where(row => row.World is not null))
        foreach (var mail in World(account).Mailbox.Baseline.Mails)
        {
            if (source.TryGetValue(mail.MailId, out var award))
            {
                if (award.AccountId != account.AccountId || !seen.Add(mail.MailId) || !PeakImmutableMail(mail).SequenceEqual(award.Mail))
                    throw new InvalidDataException("PeakRoad actual persisted mail differs from its original ranked source.");
            }
            else if (mail.Title == PeakRoadMailTitle)
                throw new InvalidDataException("PeakRoad mailbox contains an award without a signed close event.");
        }
        if (seen.Count != source.Count) throw new InvalidDataException("PeakRoad signed rank award is missing from its actual mailbox.");
    }

    private static byte[] PeakImmutableMail(MailEntry mail)
    {
        var immutable = mail.Clone();
        immutable.Read = false;
        immutable.Claimed = false;
        return immutable.ToByteArray();
    }
}
