using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.HorseRacing.V1;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
using LocalEdition.PlayerActions;

namespace LocalEdition.Server;

public sealed partial class HorseRacingService
{
    private const string MailTitle = "赛马助威奖励";
    internal const uint TicketMailDefinition = 50030;

    public void SettleNow() => store.ResolveOrCommit(
        data => data.HorseRacing is null || !Due(data, clock.GetUtcNow()).Any() ? new object() : null,
        data => { SettleDue(data, clock.GetUtcNow()); return new object(); });

    internal static void SettleDue(SaveData data, DateTimeOffset now)
    {
        if (data.HorseRacing is not { } state) return;
        var settlements = Due(data, now).Select(round => Rebuild(data, round.Window, now, round.Bets)).ToArray();
        if (settlements.Length == 0) return;
        foreach (var award in settlements.SelectMany(row => row.Awards))
        {
            var account = WorldService.RequireAccount(data, award.AccountId);
            var world = WorldService.ReadSavedWorld(account);
            if (world.Mailbox.Baseline.Mails.Any(mail => mail.MailId == award.MailId))
                throw new InvalidDataException($"Horse racing mail {award.MailId} collides for account {award.AccountId}.");
            world.Mailbox.Baseline.Mails.Add(MailEntry.Parser.ParseFrom(award.Mail));
            MailService.ValidateMailbox(world.Mailbox);
            account.World = world.ToByteArray();
        }
        data.HorseRacing = HorseRacingMigration.Seal(data, state with { Settlements = [.. state.Settlements, .. settlements] });
    }

    public static void ValidateSourceReceipts(SaveData data)
    {
        HorseRacingMigration.Validate(data);
        ValidatePhase2Receipts(data);
        if (data.HorseRacing is not { } state) return;
        _ = Source.Value;
        var bets = Bets(data, state).ToLookup(row => row.Fact.WindowId);
        var itemWindows = Extras(data).Where(row => row.Request.ActionKind == HorseRacingActionKind.Cheer)
            .Select(row => row.Fact.WindowId).ToHashSet();
        if (bets.Any(group => group.Select(row => row.AccountId).Distinct().Count() != group.Count()))
            throw new InvalidDataException("Horse racing contains more than one signed bet for a role and window.");
        foreach (var bet in bets.SelectMany(group => group))
            ValidateBet(data.Operations[bet.Key], bet);
        var ordered = state.Settlements.Select(row => row.WindowId).ToArray();
        if (!ordered.SequenceEqual(ordered.Distinct().Order()) ||
            !state.Settlements.Select(row => row.AtMs).SequenceEqual(state.Settlements.Select(row => row.AtMs).Order()))
            throw new InvalidDataException("Horse racing settlement windows or clocks moved backward.");
        foreach (var settlement in state.Settlements)
        {
            var window = HorseRacingRules.ParseWindow(settlement.WindowId);
            var expected = Rebuild(data, window, DateTimeOffset.FromUnixTimeMilliseconds(settlement.AtMs), bets[settlement.WindowId]);
            if (expected.Awards.Length == 0 && !itemWindows.Contains(window.Id) ||
                !JsonSerializer.SerializeToUtf8Bytes(expected).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(settlement)))
                throw new InvalidDataException($"Horse racing window {window.Id} changed its signed bets or actual payout.");
        }

        var awards = state.Settlements.SelectMany(row => row.Awards).ToDictionary(row => row.MailId);
        foreach (var account in data.Accounts.Where(row => row.World is not null))
        foreach (var mail in WorldService.ReadSavedWorld(account).Mailbox.Baseline.Mails)
        {
            if (awards.Remove(mail.MailId, out var award))
                VerifyMail(award, account.AccountId, mail);
            else if (mail.Title == MailTitle || mail.Attachments.Any(row => row.RewardType == 86))
                throw new InvalidDataException($"Horse racing mail {mail.MailId} has no matching signed settlement.");
        }
        if (awards.Count != 0) throw new InvalidDataException("A settled horse racing payout has no real mailbox entry.");
    }

    internal static bool IsReceipt(OperationRecord record) => record.ReceiptFormat == HorseRacingRules.Version || record.HorseRacingBet is not null;

    internal static void ValidateOperation(OperationRecord operation, string key, ulong owner, ushort command)
    {
        if (!IsReceipt(operation)) return;
        if (command != BetCommand || operation.HorseRacingBet is not { } fact)
            throw new InvalidDataException($"Horse racing receipt {key} is missing its typed 219 bet.");
        ValidateBet(operation, new(owner, key, operation.CommittedAtMs, fact));
    }

    internal static bool IsRewardMail(SaveData data, MailEntry mail) => mail.Title == MailTitle ||
        mail.Attachments.Any(row => row.RewardType == 86) || data.HorseRacing is { } state &&
        state.Settlements.SelectMany(row => row.Awards).Any(row => row.MailId == mail.MailId);

    internal static void RequireMail(SaveData data, ulong accountId, MailEntry mail)
    {
        HorseRacingMigration.Validate(data);
        var award = data.HorseRacing?.Settlements.SelectMany(row => row.Awards).SingleOrDefault(row => row.MailId == mail.MailId)
            ?? throw new InvalidDataException($"Horse racing mail {mail.MailId} has no real signed payout.");
        VerifyMail(award, accountId, mail);
    }

    internal static Action<ulong, MailEntry> CreateMailVerifier(SaveData data) =>
        MailService.IndexedVerifier<ulong, HorseRacingAward>(
            () => data.HorseRacing?.Settlements.SelectMany(row => row.Awards).ToLookup(row => row.MailId),
            (_, mail) => mail.MailId, mail => mail.Title == MailTitle || mail.Attachments.Any(row => row.RewardType == 86),
            () => HorseRacingMigration.Validate(data),
            (owner, mail, award) => VerifyMail(award ?? throw new InvalidDataException($"Horse racing mail {mail.MailId} has no real signed payout."), owner, mail));

    private static void VerifyMail(HorseRacingAward award, ulong accountId, MailEntry mail)
    {
        var source = mail.Clone();
        source.Read = false;
        source.Claimed = false;
        if (award.AccountId != accountId || !source.ToByteArray().AsSpan().SequenceEqual(award.Mail))
            throw new InvalidDataException($"Horse racing mail {mail.MailId} differs from its signed recipient or award.");
    }

    private static void ValidateBet(OperationRecord operation, BetSource source)
    {
        var fact = source.Fact;
        var window = HorseRacingRules.ParseWindow(fact.WindowId);
        var at = DateTimeOffset.FromUnixTimeMilliseconds(source.AtMs);
        var response = ExecuteHorseRacingActionResponse.Parser.ParseFrom(operation.Response);
        var request = new ExecuteHorseRacingActionRequest { ActivityId = ActivityId, WindowId = window.Id, OpId = response.OpId,
            ActionKind = HorseRacingActionKind.Bet, Amount = fact.Amount, HorseId = fact.HorseId };
        var legacyHash = FormationReceiptPolicy.Hash(request.ToByteArray());
        var expectedRoundRequest = request.Clone();
        HorseRacingWire.AttachExpectedRoundId(expectedRoundRequest, WindowText(window));
        var expectedRoundHash = FormationReceiptPolicy.Hash(expectedRoundRequest.ToByteArray());
        if (operation.ReceiptFormat != HorseRacingRules.Version || operation.ResourceRuleVersion != BanxiaResourceCatalog.Version ||
            operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256 || fact.HorseId is < 101 or > 104 ||
            window.Phase(at) != "ready" || response.OpId.Length != 16 || Key(source.AccountId, response.OpId) != source.Key ||
            response.ActivityId != ActivityId || response.WindowId != window.Id || response.ActionKind != HorseRacingActionKind.Bet || response.Replayed ||
            (operation.RequestSha256 != legacyHash && operation.RequestSha256 != expectedRoundHash) || response.Grant is null || response.Grant.Rewards.Count != 0)
            throw new InvalidDataException($"Horse racing receipt {source.Key} differs from its original bet contract.");
        HorseRacingRules.ValidateBet(fact.Amount);
        var before = EnterWorldResponse.Parser.ParseFrom(fact.BeforeWorld);
        var diamonds = Diamonds(before);
        if (before.Profile.Baseline.Role.PlayerId != source.AccountId || diamonds.Balance < fact.Amount)
            throw new InvalidDataException($"Horse racing receipt {source.Key} has no real owned diamonds.");
        diamonds.Balance -= fact.Amount;
        if (FormationReceiptPolicy.Hash(before.ToByteArray()) != fact.AfterWorldSha256 ||
            response.Grant.CurrencyBalances.Single(row => row.CurrencyId == DiamondWallet).Balance != diamonds.Balance)
            throw new InvalidDataException($"Horse racing receipt {source.Key} changed the actual wallet debit.");
    }

    private static HorseRacingSettlement Rebuild(SaveData data, HorseRacingWindow window, DateTimeOffset now, IEnumerable<BetSource> bets)
    {
        var rank = RaceRanking(data, window, now);
        var awards = bets.OrderBy(row => row.AccountId).Select(row =>
        {
            var place = Array.IndexOf(rank, row.Fact.HorseId) + 1;
            var payout = HorseRacingRules.Payout(row.Fact.Amount, place);
            var bytes = SHA256.HashData(Encoding.ASCII.GetBytes(FormattableString.Invariant($"{HorseRacingRules.Version}/{window.Id}/{row.AccountId}")));
            var id = BinaryPrimitives.ReadUInt64BigEndian(bytes) & (ulong)long.MaxValue;
            if (id == 0) throw new InvalidDataException("Horse racing deterministic mail identity is zero.");
            var mail = new MailEntry { MailId = id, Title = MailTitle, Category = MailCategory.System,
                Content = FormattableString.Invariant($"本期助威赛马获得第 {place} 名。"), CreatedAtMs = checked((ulong)window.FinishAt.ToUnixTimeMilliseconds()),
                ExpiresAtMs = BeastService.PermanentRankMailExpiryMs };
            if (payout.Diamonds != 0) mail.Attachments.Add(new MailAttachment { RewardType = 95, DefinitionId = 50038, Quantity = payout.Diamonds });
            mail.Attachments.Add(new MailAttachment { RewardType = 86, DefinitionId = TicketMailDefinition, Quantity = payout.Tickets });
            return new HorseRacingAward(row.AccountId, row.Key, id, mail.ToByteArray());
        }).ToArray();
        return new(window.Id, now.ToUnixTimeMilliseconds(), awards);
    }

    private static IEnumerable<(HorseRacingWindow Window, IEnumerable<BetSource> Bets)> Due(SaveData data, DateTimeOffset now)
    {
        var state = RequireActive(data, now, currentSettlement: true);
        var settled = state.Settlements.Select(row => row.WindowId).ToHashSet();
        var bets = Bets(data, state).ToLookup(row => row.Fact.WindowId);
        var windows = bets.Select(row => row.Key).Concat(Extras(data).Where(row => row.Request.ActionKind == HorseRacingActionKind.Cheer)
            .Select(row => row.Fact.WindowId)).Distinct();
        return windows.Where(id => !settled.Contains(id)).Order().Select(HorseRacingRules.ParseWindow)
            .Where(window => window.FinishAt <= now).Select(window => (window, bets[window.Id]));
    }

    private static IEnumerable<BetSource> Bets(SaveData data, HorseRacingState state)
    {
        foreach (var row in data.FormationReceiptAudit!.CurrentReceipts.Skip(state.PriorCount))
        {
            var record = data.Operations[row.OperationKey];
            if (!IsReceipt(record)) continue;
            if (record.HorseRacingBet is not { } fact || row.Command != BetCommand || record.CommittedAtMs < state.ActivatedAtMs)
                throw new InvalidDataException($"Horse racing receipt {row.OperationKey} has no valid signed source.");
            yield return new(row.AccountId, row.OperationKey, record.CommittedAtMs, fact);
        }
    }

    private sealed record BetSource(ulong AccountId, string Key, long AtMs, HorseRacingBet Fact);
}

public sealed class HorseRacingWorker(WorldService worlds, ILogger<HorseRacingWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ZoneSettlement.TickWorlds(logger, nameof(HorseRacingWorker), worlds, zone => zone.HorseRacing.SettleNow());
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken)) ZoneSettlement.TickWorlds(logger, nameof(HorseRacingWorker), worlds, zone => zone.HorseRacing.SettleNow());
    }
}
