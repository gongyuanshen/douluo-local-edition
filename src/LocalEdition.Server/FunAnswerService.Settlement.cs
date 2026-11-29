using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class FunAnswerService
{
    private const string MailTitle = "趣味答题排名奖励";

    public void SettleNow() => store.ResolveOrCommit(
        data => data.FunAnswer is null || !Due(data, clock.GetUtcNow()).Any() ? new object() : null,
        data => { SettleDue(data, clock.GetUtcNow()); return new object(); });

    internal static void SettleDue(SaveData data, DateTimeOffset now)
    {
        if (data.FunAnswer is not { } state) return;
        var at = now.ToUnixTimeMilliseconds();
        var completed = Due(data, now).Select(rows => Settlement(rows, at)).ToArray();
        if (completed.Length == 0) return;
        foreach (var award in completed.SelectMany(row => row.Placements).Where(row => row.MailId != 0))
        {
            var account = WorldService.RequireAccount(data, award.AccountId);
            var world = WorldService.ReadSavedWorld(account);
            if (world.Mailbox.Baseline.Mails.Any(row => row.MailId == award.MailId))
                throw new InvalidDataException($"Quiz rank mail {award.MailId} collides with an existing mail.");
            world.Mailbox.Baseline.Mails.Add(MailEntry.Parser.ParseFrom(award.Mail));
            MailService.ValidateMailbox(world.Mailbox);
            account.World = world.ToByteArray();
        }
        data.FunAnswer = FunAnswerMigration.Seal(data, state with { Settlements = [.. state.Settlements, .. completed] });
    }

    private static IEnumerable<IGrouping<uint, AnswerSource>> Due(SaveData data, DateTimeOffset now)
    {
        var state = data.FunAnswer!;
        var answers = Answers(data, state).ToArray();
        var at = now.ToUnixTimeMilliseconds();
        RequireClock(state, answers, at);
        var sealedRounds = state.Settlements.Select(row => row.RoundId).ToHashSet();
        return answers.Where(row => !sealedRounds.Contains(row.Fact.RoundId) && FunAnswerRules.Round(row.Fact.RoundId).EndsAtMs <= at)
            .GroupBy(row => row.Fact.RoundId).OrderBy(row => row.Key);
    }

    private static FunAnswerSettlement Settlement(IGrouping<uint, AnswerSource> entries, long at)
    {
        var round = FunAnswerRules.Round(entries.Key);
        var ranks = Rank(entries);
        var placements = ranks.Select(rank =>
        {
            var band = FunAnswerRules.Bands.SingleOrDefault(row => rank.Rank >= row.First && rank.Rank <= row.Last);
            if (band is null) return rank;
            var mail = BuildMail(round, rank, band);
            return rank with { MailId = mail.MailId, Mail = mail.ToByteArray() };
        }).ToArray();
        return new(round.Id, at, placements);
    }

    private static FunAnswerPlacement[] Rank(IEnumerable<AnswerSource> entries) =>
        entries.GroupBy(row => row.AccountId).Select(group => group.Last())
            .OrderByDescending(row => row.Fact.Score).ThenBy(row => row.Fact.AtMs).ThenBy(row => row.AccountId)
            .Select((row, index) => new FunAnswerPlacement(row.AccountId, row.Fact.Name, row.Fact.AvatarId, row.Fact.Level,
                row.Fact.Score, row.Fact.AtMs, checked((uint)index + 1), 0, [])).ToArray();

    private static MailEntry BuildMail(FunAnswerRound round, FunAnswerPlacement rank, FunAnswerBand band)
    {
        var key = FormattableString.Invariant($"{FunAnswerRules.Version}/{round.Id}/{rank.AccountId}/rank-mail");
        var id = BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData(Encoding.ASCII.GetBytes(key))) & (ulong)long.MaxValue;
        if (id == 0) throw new InvalidDataException("Quiz rank mail has zero identity.");
        var mail = new MailEntry { MailId = id, Title = MailTitle, Category = MailCategory.System,
            Content = FormattableString.Invariant($"本期趣味答题第 {rank.Rank} 名，积分 {rank.Score}。"),
            CreatedAtMs = checked((ulong)round.EndsAtMs), ExpiresAtMs = BeastService.PermanentRankMailExpiryMs };
        mail.Attachments.Add(band.Rewards.Select(reward => new MailAttachment { RewardType = reward.RewardType,
            DefinitionId = reward.RewardType switch { 52 => 50001u, 95 => 50038u, _ => reward.DefinitionId }, Quantity = reward.Quantity }));
        return mail;
    }

    private static IEnumerable<AnswerSource> Answers(SaveData data, FunAnswerState state)
    {
        foreach (var row in data.FormationReceiptAudit!.CurrentReceipts.Skip(state.PriorCount))
        {
            var operation = data.Operations[row.OperationKey];
            if (!IsReceipt(operation)) continue;
            if (operation.FunAnswerReceipt is not { } fact || row.Command != Command ||
                fact.AtMs < state.ActivatedAtMs || operation.CommittedAtMs != fact.AtMs)
                throw new InvalidDataException($"Quiz receipt {row.OperationKey} has no exact signed source.");
            yield return new(row.AccountId, row.OperationKey, fact);
        }
    }

    private static void RequireClock(FunAnswerState state, AnswerSource[] answers, long at)
    {
        var latestSettlement = state.Settlements.LastOrDefault()?.CommittedAtMs ?? state.ActivatedAtMs;
        var latestAnswer = answers.LastOrDefault()?.Fact.AtMs ?? state.ActivatedAtMs;
        DurableClockBehindException.ThrowIfBehind("Quiz signed activity", at,
            Math.Max(state.ActivatedAtMs, Math.Max(latestSettlement, latestAnswer)));
    }

    internal static bool IsReceipt(OperationRecord operation) =>
        operation.ReceiptFormat == FunAnswerRules.Version || operation.FunAnswerReceipt is not null;

    internal static void ValidateOperation(OperationRecord operation, string key, ulong owner, ushort command)
    {
        if (!IsReceipt(operation)) return;
        if (operation.FunAnswerReceipt is not { } fact || operation.ReceiptFormat != FunAnswerRules.Version || command != Command ||
            fact.AtMs <= 0 || operation.CommittedAtMs != fact.AtMs || string.IsNullOrWhiteSpace(fact.Name) || fact.Level == 0 ||
            fact.Request is not { Length: > 0 } || fact.BeforeWorld is not { Length: > 0 } || fact.BeforePartners is null ||
            operation.RequestSha256 != FormationReceiptPolicy.Hash(fact.Request) ||
            operation.ResourceRuleVersion != BanxiaResourceCatalog.Version || operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
            throw new InvalidDataException($"Quiz receipt {key} has an invalid signed answer header.");
        var request = ExecuteFeatureActionRequest.Parser.ParseFrom(fact.Request);
        AnswerQuote quote;
        try { ValidateWire(request, fact.Request); quote = ReadQuote(request); }
        catch (CommandRejectedException error) { throw new InvalidDataException($"Quiz receipt {key} contains an invalid answer request.", error); }
        if (Key(owner, request.OperationId) != key ||
            (quote.RoundId, quote.Slot, quote.QuestionId, quote.Choice) != (fact.RoundId, fact.Slot, fact.QuestionId, fact.Choice))
            throw new InvalidDataException($"Quiz receipt {key} has another round, question or request identity.");
    }

    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        FunAnswerMigration.Validate(data);
        if (data.FunAnswer is not { } state) return;
        FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        _rewards.Value.Validate(FunAnswerRules.Awards.Concat(FunAnswerRules.Bands.SelectMany(row => row.Rewards)));
        var entries = Answers(data, state).ToArray();
        if (entries.Length != data.Operations.Values.Count(IsReceipt) ||
            !entries.Select(row => row.Fact.AtMs).SequenceEqual(entries.Select(row => row.Fact.AtMs).Order()))
            throw new InvalidDataException("Quiz answer sequence is missing a signed receipt or moved backward.");
        var scores = new Dictionary<(uint Round, ulong Owner), uint>();
        var answered = new HashSet<(uint Round, ulong Owner, uint Slot)>();
        var orders = new Dictionary<uint, uint[]>();
        var authority = FunAnswerMigration.Authority(data);
        foreach (var source in entries)
        {
            var fact = source.Fact;
            var operation = data.Operations[source.Key];
            ValidateOperation(operation, source.Key, source.AccountId, Command);
            var round = FunAnswerRules.Round(fact.RoundId);
            if (!orders.TryGetValue(round.Id, out var order)) orders.Add(round.Id, order = FunAnswerRules.Order(round, authority));
            if (round.StartsAtMs < state.ActivatedAtMs || round.Phase(fact.AtMs, out var slot) != "question" ||
                slot!.Value.Number != fact.Slot || order[fact.Slot - 1] != fact.QuestionId ||
                !answered.Add((round.Id, source.AccountId, fact.Slot)))
                throw new InvalidDataException($"Quiz receipt {source.Key} differs from its exact question, time or unique slot.");
            var correct = FunAnswerRules.Questions[fact.QuestionId].Correct == fact.Choice;
            var points = FunAnswerRules.Score(slot.Value, fact.AtMs, correct);
            var scoreKey = (round.Id, source.AccountId);
            var score = checked(scores.GetValueOrDefault(scoreKey) + points);
            scores[scoreKey] = score;
            var award = correct ? FunAnswerRules.AwardIndex(authority, round.Id, fact.Slot, source.AccountId) : (uint?)null;
            var world = EnterWorldResponse.Parser.ParseFrom(fact.BeforeWorld);
            var role = world.Profile.Baseline.Role;
            if (role.PlayerId != source.AccountId || role.Name != fact.Name || role.AvatarId != fact.AvatarId ||
                role.Level != fact.Level || points != fact.Points || score != fact.Score || award != fact.AwardIndex)
                throw new InvalidDataException($"Quiz receipt {source.Key} changed its historical owner, score or deterministic award.");
            var account = new AccountRecord { AccountId = source.AccountId, Username = "quiz-source-rebuild", PasswordSalt = [], PasswordHash = [],
                ResumeCredential = [], RegistrationId = [], RegistrationRequestHash = "", PartnerState = fact.BeforePartners };
            var response = new ExecuteFeatureActionResponse { ResultJson = AnswerResult(fact, false) };
            if (award is { } index) response.Grant = Grant(account, world, DateTimeOffset.FromUnixTimeMilliseconds(fact.AtMs), index);
            if (FormationReceiptPolicy.Hash(world.ToByteArray()) != fact.AfterWorldSha256 ||
                !response.ToByteArray().AsSpan().SequenceEqual(operation.Response))
                throw new InvalidDataException($"Quiz receipt {source.Key} changed its original typed grant or actual wallet/inventory result.");
        }

        var groups = entries.ToLookup(row => row.Fact.RoundId);
        if (!state.Settlements.Select(row => row.RoundId).SequenceEqual(state.Settlements.Select(row => row.RoundId).Distinct().Order()) ||
            !state.Settlements.Select(row => row.CommittedAtMs).SequenceEqual(state.Settlements.Select(row => row.CommittedAtMs).Order()))
            throw new InvalidDataException("Quiz signed closure order moved backward.");
        foreach (var settlement in state.Settlements)
        {
            var group = groups.SingleOrDefault(row => row.Key == settlement.RoundId);
            if (group is null || FunAnswerRules.Round(settlement.RoundId).EndsAtMs > settlement.CommittedAtMs ||
                !Bytes(Settlement(group, settlement.CommittedAtMs)).Equals(Bytes(settlement)))
                throw new InvalidDataException($"Quiz closure {settlement.RoundId} differs from its exact accepted answers and payout.");
        }
        ValidateMail(data, state);
    }

    internal static bool IsQuizMail(SaveData data, MailEntry mail) => mail.Title == MailTitle ||
        data.FunAnswer?.Settlements.SelectMany(row => row.Placements).Any(row => row.MailId == mail.MailId) == true;

    internal static void RequireQuizMail(SaveData data, ulong accountId, MailEntry mail)
    {
        FunAnswerMigration.Validate(data);
        VerifyQuizMail(accountId, mail, data.FunAnswer?.Settlements.SelectMany(settlement => settlement.Placements).SingleOrDefault(source => source.MailId == mail.MailId));
    }

    internal static Action<ulong, MailEntry> CreateMailVerifier(SaveData data) =>
        MailService.IndexedVerifier<ulong, FunAnswerPlacement>(
            () => data.FunAnswer?.Settlements.SelectMany(row => row.Placements).ToLookup(row => row.MailId),
            (_, mail) => mail.MailId, mail => mail.Title == MailTitle,
            () => FunAnswerMigration.Validate(data), VerifyQuizMail);

    private static void VerifyQuizMail(ulong accountId, MailEntry mail, FunAnswerPlacement? row)
    {
        if (row is null || row.AccountId != accountId || !ImmutableMail(mail).AsSpan().SequenceEqual(row.Mail))
            throw new InvalidDataException($"Quiz rank mail {mail.MailId} differs from the signed recipient or attachments.");
    }

    private static void ValidateMail(SaveData data, FunAnswerState state)
    {
        var rows = state.Settlements.SelectMany(row => row.Placements).Where(row => row.MailId != 0).ToDictionary(row => row.MailId);
        foreach (var account in data.Accounts.Where(row => row.World is not null))
        foreach (var mail in WorldService.ReadSavedWorld(account).Mailbox.Baseline.Mails)
        {
            if (rows.Remove(mail.MailId, out var row))
            {
                if (row.AccountId != account.AccountId || !ImmutableMail(mail).AsSpan().SequenceEqual(row.Mail))
                    throw new InvalidDataException("Quiz frozen ranked payout differs from the actual mailbox.");
            }
            else if (mail.Title == MailTitle) throw new InvalidDataException("Quiz rank mail has no signed closing source.");
        }
        if (rows.Count != 0) throw new InvalidDataException("Quiz signed ranked payout is missing from the actual mailbox.");
    }

    private static byte[] ImmutableMail(MailEntry mail)
    {
        var source = mail.Clone();
        source.Read = false;
        source.Claimed = false;
        return source.ToByteArray();
    }

    private sealed record AnswerSource(ulong AccountId, string Key, FunAnswerReceipt Fact);
}

public sealed class FunAnswerWorker(WorldService worlds, ILogger<FunAnswerWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ZoneSettlement.TickWorlds(logger, nameof(FunAnswerWorker), worlds, zone => zone.FunAnswer.SettleNow());
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken)) ZoneSettlement.TickWorlds(logger, nameof(FunAnswerWorker), worlds, zone => zone.FunAnswer.SettleNow());
    }
}
