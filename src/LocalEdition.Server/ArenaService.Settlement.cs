using System.Globalization;
using System.Security.Cryptography;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    public void SettleNow()
    {
        // The timer observes an upcoming cutoff without rewriting the entire save each second.
        // Actual requests and due cutoffs still serialize through the same authoritative transaction.
        if (!_store.ReadSettlementDecision(data =>
        {
            var now = _clock.GetUtcNow();
            var ms = now.ToUnixTimeMilliseconds();
            var current = data.Arena;
            if (current is not null)
                DurableClockBehindException.ThrowIfBehind("Arena", ms, current.ObservedAtMs);
            return !(current is { ActivatedAtMs: > 0 } && ms < current.NextSettlementAtMs) ||
                RulerDue(data, now) || GodKingDue(data, now) || PeakRoadDue(data, now);
        }))
            return;
        _store.Commit(data => { SettleDue(data, _clock.GetUtcNow()); return true; });
    }
    public void SettleDue(SaveData data, DateTimeOffset now)
    {
        RequireCurrent(data);
        SettleRulerDue(data,now);
        SettleGodKingDue(data,now);
        AdvancePeakRoad(data, now);
        var state = data.Arena!;
        var ms = now.ToUnixTimeMilliseconds();
        if (state.ActivatedAtMs == 0)
        {
            state.ActivatedAtMs = ms;
            state.ObservedAtMs = ms;
            var local = now.ToOffset(TimeSpan.FromHours(8));
            var next = new DateTimeOffset(local.Year, local.Month, local.Day, 20, 0, 0, TimeSpan.FromHours(8));
            if (next < now)
                next = next.AddDays(1);
            state.NextSettlementAtMs = next.ToUnixTimeMilliseconds();
        }
        DurableClockBehindException.ThrowIfBehind("Arena", ms, state.ObservedAtMs);
        while (ms >= state.NextSettlementAtMs)
        {
            var cutoff = state.NextSettlementAtMs;
            var awards = new List<ArenaDailyAward>();
            foreach (var pair in state.Ranks.Where(p => !p.Value.Robot && p.Key <= 1000).OrderBy(p => p.Key))
            {
                var account = Account(data, pair.Value.Identity);
                if (account.Arena!.EnrolledAtMs >= cutoff)
                    continue;
                var world = World(account);
                var source = _catalog.RankRewards.Single(r => pair.Key >= r.StartRank && pair.Key <= r.EndRank);
                var id = checked(world.Mailbox.Baseline.Mails.Select(m => m.MailId).DefaultIfEmpty().Max() + 1);
                var day = DateTimeOffset.FromUnixTimeMilliseconds(cutoff).ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var mail = new MailEntry
                {
                    MailId = id,
                    Category = MailCategory.Battle,
                    Action = MailAction.Arena,
                    Title = "竞技场每日排名奖励",
                    Content = $"本地竞技场{day}20:00冻结排名第{pair.Key}名的完整源奖励。邮件长期保留。",
                    CreatedAtMs = checked((ulong)cutoff),
                    ExpiresAtMs = BeastService.PermanentRankMailExpiryMs
                };
                mail.Attachments.Add(source.Rewards.Select(r => new MailAttachment { RewardType = r.RewardType, DefinitionId = r.RewardType switch { 59 => 50006u, 52 => 50001u, _ => r.DefinitionId }, Quantity = r.Quantity }));
                world.Mailbox.Baseline.Mails.Add(mail);
                MailService.ValidateMailbox(world.Mailbox);
                account.World = world.ToByteArray();
                awards.Add(new(account.AccountId, pair.Key, id, AttachmentHash(mail)));
            }
            state.Settlements.Add(new(cutoff, ArenaCatalog.Version, ArenaCatalog.ManifestSha256, awards.ToArray()));
            state.NextSettlementAtMs = checked(cutoff + 86400000);
        }
        state.ObservedAtMs = ms;
    }
    private static byte[] AttachmentHash(MailEntry mail)
    {
        var stable = new MailEntry();
        stable.Attachments.Add(mail.Attachments.Select(a => a.Clone()));
        return SHA256.HashData(stable.ToByteArray());
    }
    public static void ValidateShape(SaveData data)
    {
        var state = data.Arena;
        if (state is null)
        {
            if (data.Accounts.Any(a => a.Arena is not null) || data.Operations.Values.Any(o => o.ArenaRuleVersion is not null || o.ArenaReceipt is not null))
                throw new InvalidDataException("Unactivated legacy arena save contains partial arena account or receipt state.");
            return;
        }
        if (state.RuleVersion != ArenaCatalog.Version || state.SourceSha256 != ArenaCatalog.ManifestSha256 || state.NextRank < 5001 || state.NextBattleSequence == 0 || state.NextPurchaseSequence == 0 || state.Ranks is null || state.Ranks.Count != state.NextRank - 1 ||
            !state.Ranks.Keys.Order().SequenceEqual(Enumerable.Range(1, state.Ranks.Count).Select(i => (uint)i)) ||
            state.Ranks.Values.Any(v => v is null || v.Identity == 0) || state.Ranks.Values.Distinct().Count() != state.Ranks.Count ||
            !state.Ranks.Values.Where(s => s.Robot).Select(s => s.Identity).Order().SequenceEqual(Enumerable.Range(1, 5000).Select(i => (ulong)i)) ||
            state.Settlements is null || state.ActivatedAtMs < 0 || state.ObservedAtMs < state.ActivatedAtMs || state.ActivatedAtMs == 0 && (state.NextSettlementAtMs != 0 || state.NextRank != 5001 || state.Settlements.Count != 0))
            throw new InvalidDataException("Arena rank board, exact5000 NPC identities, activation or immutable source is invalid.");
        foreach (var account in data.Accounts)
        {
            if (account.Arena is not { } a)
                continue;
            if (account.World is null || a.InitialShop is null || a.InitialShop.Length == 0 || a.LastPurchaseSequence >= state.NextPurchaseSequence || a.InitialRank < 5001 || a.InitialRank >= state.NextRank || a.Rank == 0 || a.HighestRank == 0 || a.HighestRank > a.Rank || !state.Ranks.TryGetValue(a.Rank, out var seat) || seat != new ArenaSeat(false, account.AccountId) ||
                a.EnrolledAtMs < state.ActivatedAtMs || a.EnrolledAtMs > state.ObservedAtMs || a.LastBattleAtMs != 0 && (a.LastBattleAtMs < a.EnrolledAtMs || a.LastBattleAtMs > state.ObservedAtMs) || a.Candidates is null || a.Candidates.Count > 21 || a.Candidates.Any(p => p.Key == 0 || p.Value.Identity == 0) ||
                a.RankingCandidates is null || a.RankingCandidates.Count > 1000 || a.RankingCandidates.Any(p => p.Key is < 1 or > 1000 || p.Value.Identity == 0))
                throw new InvalidDataException($"Arena account{account.AccountId} rank/record/candidate/cooldown cursor is invalid.");
        }
        foreach (var seat in state.Ranks.Where(p => !p.Value.Robot))
            if (!data.Accounts.Any(a => a.AccountId == seat.Value.Identity && a.Arena?.Rank == seat.Key))
                throw new InvalidDataException("Arena contains a fabricated real player or an unowned rank.");
        var purchases = data.Operations.Values.Where(o => o.ArenaReceipt?.Command == 71).Select(o => o.ArenaReceipt!).OrderBy(r => r.PurchaseSequence).ToArray();
        if (state.NextPurchaseSequence != checked((ulong)purchases.Length + 1) || !purchases.Select(r => r.PurchaseSequence).SequenceEqual(Enumerable.Range(1, purchases.Length).Select(i => (ulong)i)))
            throw new InvalidDataException("Arena purchase cursor has a deleted, duplicated or reordered canonical receipt.");
        var latestPurchaseByOwner = new Dictionary<ulong, ulong>();
        foreach (var receipt in purchases) latestPurchaseByOwner[receipt.AccountId] = receipt.PurchaseSequence;
        foreach (var account in data.Accounts.Where(a => a.Arena is not null))
            if (account.Arena!.LastPurchaseSequence != latestPurchaseByOwner.GetValueOrDefault(account.AccountId))
                throw new InvalidDataException("Arena current account consumption marker has missing canonical purchase history.");
        if (!data.Accounts.Where(a => a.Arena is not null).Select(a => a.Arena!.InitialRank).Order().SequenceEqual(Enumerable.Range(5001, checked((int)state.NextRank - 5001)).Select(i => (uint)i)))
            throw new InvalidDataException("Arena real enrolment order is discontinuous or duplicated.");
        if (state.Settlements.Select(s => s.CutoffMs).Distinct().Count() != state.Settlements.Count || !state.Settlements.Select(s => s.CutoffMs).SequenceEqual(state.Settlements.Select(s => s.CutoffMs).Order()))
            throw new InvalidDataException("Arena cutoff history is duplicated or reordered.");
        if (state.ActivatedAtMs > 0)
        {
            var activated = DateTimeOffset.FromUnixTimeMilliseconds(state.ActivatedAtMs).ToOffset(TimeSpan.FromHours(8));
            var first = new DateTimeOffset(activated.Year, activated.Month, activated.Day, 20, 0, 0, TimeSpan.FromHours(8));
            if (first.ToUnixTimeMilliseconds() < state.ActivatedAtMs)
                first = first.AddDays(1);
            var firstMs = first.ToUnixTimeMilliseconds();
            var count = state.ObservedAtMs < firstMs ? 0 : checked((int)((state.ObservedAtMs - firstMs) / 86400000 + 1));
            if (state.Settlements.Count != count || state.NextSettlementAtMs != checked(firstMs + (long)count * 86400000) ||
                !state.Settlements.Select(s => s.CutoffMs).SequenceEqual(Enumerable.Range(0, count).Select(i => checked(firstMs + (long)i * 86400000))))
                throw new InvalidDataException("Arena20:00 cutoff cursor has missing or fabricated activation-era settlements.");
        }
        foreach (var settled in state.Settlements)
        {
            var t = DateTimeOffset.FromUnixTimeMilliseconds(settled.CutoffMs).ToOffset(TimeSpan.FromHours(8));
            if (settled.RuleVersion != ArenaCatalog.Version || settled.SourceSha256 != ArenaCatalog.ManifestSha256 || settled.CutoffMs < state.ActivatedAtMs || settled.CutoffMs >= state.NextSettlementAtMs ||
                t.Hour != 20 || t.Minute != 0 || t.Second != 0 || t.Millisecond != 0 || settled.Awards.Select(a => a.AccountId).Distinct().Count() != settled.Awards.Length)
                throw new InvalidDataException("Arena settlement lacks the exact daily20:00 source freeze.");
            foreach (var award in settled.Awards)
            {
                var account = Account(data, award.AccountId);
                var mail = World(account).Mailbox.Baseline.Mails.SingleOrDefault(m => m.MailId == award.MailId);
                if (award.Rank is < 1 or > 1000 || account.Arena is null || account.Arena.EnrolledAtMs >= settled.CutoffMs || mail is null || mail.CreatedAtMs != (ulong)settled.CutoffMs || mail.ExpiresAtMs != BeastService.PermanentRankMailExpiryMs ||
                    !CryptographicOperations.FixedTimeEquals(AttachmentHash(mail), award.AttachmentsSha256))
                    throw new InvalidDataException("Arena daily mail is missing, fabricated or differs from its frozen complete attachments.");
            }
        }
    }
}

public sealed class ArenaSettlementWorker(WorldService worlds, ILogger<ArenaSettlementWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Unexpected persistence/source errors propagate to the host; a missed tick is never reported as success.
        // A save write refused by another process only skips this tick (logged as an error).
        ZoneSettlement.TickWorlds(logger, nameof(ArenaSettlementWorker), worlds, zone => zone.Arena.SettleNow());
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            ZoneSettlement.TickWorlds(logger, nameof(ArenaSettlementWorker), worlds, zone => zone.Arena.SettleNow());
            logger.LogDebug("Arena daily cutoff checked.");
        }
    }
}
