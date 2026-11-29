using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Mail.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    private static ArenaRulerReceipt ReadRulerReceipt(OperationRecord operation) => JsonSerializer.Deserialize<ArenaRulerReceipt>(operation.Response)
        ?? throw new InvalidDataException("Ruler receipt is missing.");
    public static void ValidateRulerOperation(string key, OperationRecord operation)
    {
        var r = ReadRulerReceipt(operation);
        if (!IsRulerReceipt(operation) || r.Version != ArenaRulerCatalog.Version || r.SourceSha256 != ArenaRulerCatalog.ManifestSha256 || r.AccountId == 0 || r.Sequence == 0 ||
            r.AtMs != operation.CommittedAtMs || r.AtMs <= 0 || r.After is null || r.Request is null || r.Response is null || Hash(r.Request) != operation.RequestSha256 ||
            !RulerSame(operation, new OperationRecord { ReceiptFormat = operation.ReceiptFormat, RequestSha256 = operation.RequestSha256,
                CommittedAtMs = r.AtMs, Response = operation.Response, GuildWarIncomePrefix = operation.GuildWarIncomePrefix }))
            throw new InvalidDataException("Ruler receipt has changed its exact source, account, event or canonical metadata.");
        if (r.Kind == "battle")
        {
            var request = StartArenaRulerBattleRequest.Parser.ParseFrom(r.Request);
            if (operation.ReceiptFormat != RulerReceiptFormat || request.OperationId.Length != 16 || !request.Equals(new StartArenaRulerBattleRequest { OperationId = request.OperationId }) ||
                key != Key(r.AccountId, 64, request.OperationId) || r.Before is null || r.BeforeAccount is null || r.AfterWorld is null || r.RoleInputs is null || r.Battle is null || r.BeforeAccount.AccountId != r.AccountId || r.Response.Length == 0)
                throw new InvalidDataException("Ruler battle lost its exact request or complete actual source account and evidence.");
        }
        else if (operation.ReceiptFormat != RulerEventFormat || r.Kind is not ("freeze" or "respawn" or "settle") || key != RulerEventKey(r.AccountId, r.After.Id, r.Kind, r.Sequence) ||
            r.Request.Length != 0 || r.Response.Length != 0 || r.BeforeAccount is not null || r.AfterWorld is not null || r.RoleInputs is not null || r.Battle is not null || (r.Kind == "freeze") != (r.Before is null))
            throw new InvalidDataException("Ruler system event has an unknown purpose, identity or invented client request.");
    }
    public static void ValidateRulerShape(SaveData data)
    {
        var records = data.Operations.Where(x => IsRulerReceipt(x.Value)).ToArray();
        if (data.Ruler is not { } state)
        {
            if (records.Length != 0) throw new InvalidDataException("Ruler history exists without explicit domain activation.");
            return;
        }
        if (state.Version != ArenaRulerCatalog.Version || state.SourceSha256 != ArenaRulerCatalog.ManifestSha256 || state.ActivatedAtMs <= 0 || state.ObservedAtMs < state.ActivatedAtMs ||
            state.ActivationBeforeSha256 is not { Length: 64 } || !state.ActivationBeforeSha256.All(char.IsAsciiHexDigit) || state.Periods is null || state.NextSequence != checked((ulong)records.Length + 1))
            throw new InvalidDataException("Ruler domain source, explicit activation or complete event sequence is invalid.");
        var replay = new Dictionary<string, ArenaRulerPeriod>(); ulong sequence = 1;
        foreach (var (key, operation) in records)
        {
            ValidateRulerOperation(key, operation); var r = ReadRulerReceipt(operation);
            if (r.Sequence != sequence++ || r.AtMs < state.ActivatedAtMs || r.AtMs > state.ObservedAtMs || !data.Accounts.Any(x => x.AccountId == r.AccountId)) throw new InvalidDataException("Ruler event ordering or actual owner is invalid.");
            if (r.Kind == "freeze")
            {
                if (!replay.TryAdd(r.After.Id, r.After) || r.After.FreezeKey != key || r.After.FrozenAtMs != r.AtMs) throw new InvalidDataException("Ruler period was recreated or relabeled.");
            }
            else
            {
                if (!replay.TryGetValue(r.After.Id, out var prior) || !RulerSame(prior, r.Before) || prior.Settled) throw new InvalidDataException("Ruler protected period history is discontinuous or continued after settlement.");
                replay[r.After.Id] = r.After;
            }
        }
        if (replay.Count != state.Periods.Count || replay.Any(x => !state.Periods.TryGetValue(x.Key, out var actual) || !RulerSame(x.Value, actual))) throw new InvalidDataException("Ruler saved period differs from its complete protected lifecycle and battle history.");
        foreach (var (id, period) in state.Periods)
        {
            var opens = DateTimeOffset.FromUnixTimeMilliseconds(period.OpensAtMs).ToOffset(TimeSpan.FromHours(8));
            if (id != period.Id || id != opens.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) || opens.TimeOfDay != TimeSpan.FromHours(12) || period.ClosesAtMs - period.OpensAtMs != 21600000 ||
                period.FrozenAtMs < period.OpensAtMs || period.FrozenAtMs >= period.ClosesAtMs || period.FrozenAtMs < state.ActivatedAtMs || period.FirstSeat is null || period.Lives > 3 || period.CurrentHp is null || period.MaximumHp is null || period.Participants is null || period.Mails is null || period.LuckyCandidates is null ||
                period.SourceAccount is null != (period.SourceInputs is null) || period.SourceAccount is null != (period.Player.Length == 0) ||
                period.SourceAccount is null && (period.Lives != 0 || period.MaximumHp.Count != 0 || period.CurrentHp.Count != 0 || period.Participants.Count != 0) ||
                period.SourceAccount is { } source && (period.FirstSeat.Robot || period.FirstSeat.Identity != source.AccountId || period.MaximumHp.Count is < 1 or > 6 || period.MaximumHp.Any(x => x.Key is < 7 or > 12 || x.Value == 0 || x.Value > long.MaxValue) || !period.MaximumHp.Keys.Order().SequenceEqual(period.CurrentHp.Keys.Order()) || period.CurrentHp.Any(x => x.Value > period.MaximumHp[x.Key]) ||
                    period.Lives == 0 && (!period.Settled || period.CurrentHp.Values.Any(x => x != 0)) || period.RestUntilMs != 0 && (period.Lives == 0 || period.CurrentHp.Values.Any(x => x != 0))))
                throw new InvalidDataException("Ruler period timing, frozen identity, real positions or life HP is invalid.");
            foreach (var (owner, p) in period.Participants)
                if (owner != p.AccountId || p.Attempts is < 1 or > 3 || p.Player.Length == 0 || owner == period.SourceAccount?.AccountId || !data.Accounts.Any(x => x.AccountId == owner && x.World is not null) || p.Damage == 0 != (p.ReachedSequence == 0) || p.ReachedSequence >= state.NextSequence)
                    throw new InvalidDataException("Ruler participant identity, damage, attempts or tie sequence is invalid.");
            foreach (var fact in period.Mails)
            {
                var saved = MailEntry.Parser.ParseFrom(fact.Mail); var current = World(Account(data, fact.AccountId)).Mailbox.Baseline.Mails.SingleOrDefault(x => x.MailId == saved.MailId)
                    ?? throw new InvalidDataException("A settled ruler award mail was removed.");
                var normalized = current.Clone(); normalized.Read = false; normalized.Claimed = false;
                if (!saved.Equals(normalized)) throw new InvalidDataException("Ruler award mail immutable attachment or identity was changed.");
            }
        }
    }
    public void ValidateRulerSourceReceipts(SaveData data) => ValidateRulerSourceReceipts(data, null);

    internal void ValidateRulerSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        ValidateRulerShape(data);
        if (data.Ruler is null) return;
        FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        foreach (var (key, operation) in data.Operations.Where(x => IsRulerReceipt(x.Value)))
        {
            var r = ReadRulerReceipt(operation);
            if (r.Kind == "freeze") ValidateRulerFreeze(data, key, r);
            else if (r.Kind == "battle") ValidateRulerBattle(data, key, r);
            else if (r.Kind == "respawn")
            {
                var expected = RulerCopy(r.Before!);
                if (expected.Lives == 0 || expected.RestUntilMs == 0 || expected.RestUntilMs > r.AtMs || r.AtMs >= expected.ClosesAtMs) throw new InvalidDataException("Ruler respawn is outside its actual rest window.");
                expected.CurrentHp = new(expected.MaximumHp); expected.RestUntilMs = 0;
                if (!RulerSame(expected, r.After)) throw new InvalidDataException("Ruler respawn changed more than its actual life HP/rest cursor.");
            }
            else ValidateRulerSettlement(r);
        }
    }
    private void ValidateRulerFreeze(SaveData data, string key, ArenaRulerReceipt r)
    {
        var seat = new ArenaSeat(true, 1);
        foreach (var prior in data.Operations.TakeWhile(x => x.Key != key).Select(x => x.Value.ArenaReceipt).Where(x => x is not null))
            foreach (var battle in prior!.Battles.Where(x => x.Rank.After == 1 && x.Rank.Before > 1)) seat = new(false, prior.AccountId);
        var period = r.After;
        if (period.FirstSeat != seat || period.Settled || period.Participants.Count != 0 || period.Mails.Count != 0 || period.LuckyCandidates.Length != 0 || period.LuckySample is not null || period.LuckyUpperBound != 0 || period.LuckyWinnerAccountId != 0 || period.RestUntilMs != 0)
            throw new InvalidDataException("Ruler election differs from the actual preceding ordinary rank-one transitions or starts with invented participation.");
        if (period.SourceAccount is null)
        {
            if (!seat.Robot && World(Account(data, seat.Identity)).Profile.Baseline.Role.Level >= 10) throw new InvalidDataException("Eligible real ruler was silently omitted.");
            return;
        }
        var account = Copy(period.SourceAccount); var world = World(account);
        var history = period.SourceInputs!.Restore(account, data, key); var at = DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs);
        var actors = Prepare(data, account, world, at, history);
        var maximum = actors.Where(x => x.HiddenWeapon is null).ToDictionary(x => checked(x.Position + 6), x => checked(x.Hero.Health * 10));
        if (world.Profile.Baseline.Role.Level < 10 || period.Lives != 3 || !RulerSame(maximum, period.MaximumHp) || !RulerSame(maximum, period.CurrentHp) || !PlayerForWorld(data, account, world, 1, true, at, history).ToByteArray().SequenceEqual(period.Player))
            throw new InvalidDataException("Ruler frozen real role, full roster, actual cultivation or exact tenfold HP changed.");
    }
    private void ValidateRulerBattle(SaveData data, string key, ArenaRulerReceipt r)
    {
        var period = RulerCopy(r.Before!); var account = Copy(r.BeforeAccount!); var world = World(account); var at = DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs);
        if (period.SourceAccount is null || period.SourceAccount.AccountId == r.AccountId || r.AtMs < period.OpensAtMs || r.AtMs >= period.ClosesAtMs || period.Lives == 0 || r.AtMs < period.RestUntilMs || world.Profile.Baseline.Role.Level < 10 || world.Profile.Baseline.VipLevel > 20 ||
            period.Participants.TryGetValue(r.AccountId, out var participant) && participant.Attempts >= RulerCatalog.ChallengeLimit(world.Profile.Baseline.VipLevel))
            throw new InvalidDataException("Ruler receipt bypasses the real activity, ownership or per-VIP challenge boundary.");
        var history = r.RoleInputs!.Restore(account, data, key); var request = StartArenaRulerBattleRequest.Parser.ParseFrom(r.Request);
        var run = PlayRuler(data, account, world, period, request, at, r.Battle, history);
        ApplyRulerBattle(data, period, account, world, run, r.Sequence, r.AtMs, history);
        var commit = new ArenaCommit { RankBefore = account.Arena?.Rank ?? 0, Ruler = RulerProjection(period, account, world, at), RulerDamage = RulerContribution(run), BattleCompletion = run.Script.Completion };
        ReconcileRuler(commit, account, world);
        if (!RulerSame(period, r.After) || !world.ToByteArray().SequenceEqual(r.AfterWorld!) || !RulerEnvelope(run, commit).ToByteArray().SequenceEqual(r.Response))
            throw new InvalidDataException("Ruler source replay differs in actual damage, HP, attempts, rank or exact client response.");
    }
    private void ValidateRulerSettlement(ArenaRulerReceipt r)
    {
        var period = RulerCopy(r.Before!);
        if (r.AtMs < period.ClosesAtMs && (period.SourceAccount is null || period.Lives != 0)) throw new InvalidDataException("Ruler was settled before the real end condition.");
        period.Settled = true; var ranked = RulerRanked(period).ToArray(); period.LuckyCandidates = ranked.Select(x => x.AccountId).Order().ToArray();
        period.LuckyUpperBound = period.LuckyCandidates.Length;
        period.LuckySample = r.After.LuckySample;
        if (period.LuckyCandidates.Length == 0 ? period.LuckySample is not null : period.LuckySample is not { } value || value < 0 || value >= period.LuckyCandidates.Length)
            throw new InvalidDataException("Ruler lucky draw lacks its exact complete positive-damage real-account candidates.");
        period.LuckyWinnerAccountId = period.LuckySample is { } sample ? period.LuckyCandidates[sample] : 0;
        var expected = new List<(ulong Owner, string Kind, uint Rank, DLHH.Protocol.Resource.V1.ResourceRewardSummary[] Rewards)>();
        for (var index = 0; index < ranked.Length; index++)
        {
            var rank = checked((uint)index + 1); var band = RulerCatalog.RewardBands.Single(x => x.MinimumRank <= rank && (x.MaximumRank == 0 || rank <= x.MaximumRank));
            var rewards = (period.Lives == 0 ? band.Defeated : band.Survived).Select(x => x.Clone()).ToList();
            if (period.LuckySample is { } pick && period.LuckyCandidates[pick] == ranked[index].AccountId) rewards.AddRange(RulerCatalog.LuckyRewards.Select(x => x.Clone()));
            expected.Add((ranked[index].AccountId, "challenge", rank, rewards.ToArray()));
        }
        if (period.SourceAccount is { } source && period.Lives > 0 && period.Participants.Values.Any(x => x.Attempts > 0)) expected.Add((source.AccountId, "defender", 0, [RulerCatalog.DefenderReward]));
        if (r.After.Mails.Count != expected.Count) throw new InvalidDataException("Ruler complete award recipients were changed.");
        foreach (var award in expected)
        {
            var fact = r.After.Mails.Single(x => x.AccountId == award.Owner && x.Kind == award.Kind && x.Rank == award.Rank);
            var actual = MailEntry.Parser.ParseFrom(fact.Mail); var mail = CreateRulerMail(actual.MailId, period, award.Kind, award.Rank, award.Rewards, r.AtMs);
            if (actual.MailId == 0 || !actual.Equals(mail)) throw new InvalidDataException("Ruler full source reward mail differs from its exact settlement.");
            period.Mails.Add(fact);
        }
        if (!RulerSame(period, r.After)) throw new InvalidDataException("Ruler settlement changed unrelated life or participant state.");
    }
}
