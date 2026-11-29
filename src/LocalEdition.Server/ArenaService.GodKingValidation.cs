using System.Text.Json;
using System.Globalization;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.GodKing.V1;
using DLHH.Protocol.Mail.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    private static bool SameGodState(GodKingWorldState left, GodKingWorldState right)
    {
        var a = GodCopy(left); var b = GodCopy(right); a.ObservedAtMs = 0; b.ObservedAtMs = 0; return GodSame(a, b);
    }
    public static GodKingWorldState NewGodKingWorld(long at, string hash) => new()
    { Version = GodKingCatalog.Version, SourceSha256 = GodKingCatalog.ManifestSha256, ActivatedAtMs = at, ObservedAtMs = at, ActivationBeforeSha256 = hash };
    public static void ValidateGodKingOperation(string key, OperationRecord operation)
    {
        var r = operation.GodKingReceipt ?? throw new InvalidDataException("GodKing operation has no typed source receipt.");
        if (!IsGodKingReceipt(operation) || r.Version != GodKingCatalog.Version || r.SourceSha256 != GodKingCatalog.ManifestSha256 || r.AccountId == 0 || r.Sequence == 0 ||
            r.AtMs <= 0 || operation.CommittedAtMs != r.AtMs || r.Request is null || r.Response is null || r.Before is null || r.After is null ||
            operation.RequestSha256 != Hash(r.Request) || r.Before.NextSequence != r.Sequence || r.After.NextSequence != checked(r.Sequence + 1))
            throw new InvalidDataException("GodKing operation source, event cursor or request hash changed.");
        var client = operation.ReceiptFormat == GodKingReceiptFormat;
        var expectedResponse = client ? r.Response : JsonSerializer.SerializeToUtf8Bytes(r);
        if (!operation.Response.AsSpan().SequenceEqual(expectedResponse) || !GodSame(operation, new OperationRecord
            { ReceiptFormat = operation.ReceiptFormat, GodKingReceipt = r, Response = expectedResponse, CommittedAtMs = r.AtMs,
              RequestSha256 = Hash(r.Request), GuildWarIncomePrefix = operation.GuildWarIncomePrefix }))
            throw new InvalidDataException("GodKing canonical operation metadata or exact response was changed.");
        if (client)
        {
            ByteString id;
            ushort command;
            if (r.Kind == "battle")
            {
                var request = StartGodKingBattleRequest.Parser.ParseFrom(r.Request); id = request.OperationId; command = 208;
                if (!request.Equals(new StartGodKingBattleRequest { OperationId = id }) || r.BeforeTarget is null || r.TargetRoleInputs is null || r.Battle is null || r.MatchCandidates is not { Length: > 0 }) throw new InvalidDataException("GodKing battle target/source matching-pool evidence is missing.");
            }
            else if (r.Kind == "buy")
            {
                var request = BuyGodKingMatchCountRequest.Parser.ParseFrom(r.Request); id = request.OperationId; command = 209;
                if (request.Count == 0 || !request.Equals(new BuyGodKingMatchCountRequest { OperationId = id, Count = request.Count })) throw new InvalidDataException("GodKing purchase request was changed.");
            }
            else if (r.Kind == "claim")
            {
                var request = ClaimGodKingDailyRewardRequest.Parser.ParseFrom(r.Request); id = request.OperationId; command = 210;
                if (!request.Equals(new ClaimGodKingDailyRewardRequest { OperationId = id })) throw new InvalidDataException("GodKing claim request was changed.");
            }
            else throw new InvalidDataException("Unknown GodKing client receipt kind.");
            if (id.Length != 16 || key != Key(r.AccountId, command, id) || r.BeforeAccount is null || r.BeforeAccount.AccountId != r.AccountId || r.RoleInputs is null || r.AfterWorld is null || r.Response.Length == 0 ||
                r.Kind != "battle" && (r.BeforeTarget is not null || r.TargetRoleInputs is not null || r.Battle is not null || r.MatchCandidates is not null)) throw new InvalidDataException("GodKing original identity or frozen role inputs changed.");
        }
        else if (r.Kind is not ("daily" or "settle" or "observe") || key != GodEventKey(r.AccountId, r.Kind, r.Sequence) || r.Request.Length != 0 || r.Response.Length != 0 || r.BeforeTarget is not null || r.TargetRoleInputs is not null || r.Battle is not null || r.MatchCandidates is not null || r.AfterWorld is not null ||
            (r.Kind == "observe" ? r.BeforeAccount is null || r.RoleInputs is null || r.BeforeAccount.AccountId != r.AccountId : r.BeforeAccount is not null || r.RoleInputs is not null))
            throw new InvalidDataException("GodKing event has fabricated client/source input or an unknown purpose.");
    }
    public static void ValidateGodKingCommitted(string key, OperationRecord operation) => ValidateGodKingOperation(key, operation);
    public static void ValidateGodKingState(SaveData data)
    {
        var records = data.Operations.Where(x => IsGodKingReceipt(x.Value) || x.Value.GodKingReceipt is not null).ToArray();
        if (data.GodKing is not { } state)
        {
            if (records.Length != 0) throw new InvalidDataException("GodKing history exists without explicit domain activation.");
            return;
        }
        if (state.Version != GodKingCatalog.Version || state.SourceSha256 != GodKingCatalog.ManifestSha256 || state.ActivatedAtMs <= 0 || state.ObservedAtMs < state.ActivatedAtMs ||
            state.ActivationBeforeSha256 is not { Length: 64 } || !state.ActivationBeforeSha256.All(char.IsAsciiHexDigit) || state.Seasons is null || state.HighestObservedPower is null || state.NextSequence != checked((ulong)records.Length + 1))
            throw new InvalidDataException("GodKing activation, immutable source or complete receipt sequence is invalid.");
        var replay = NewGodKingWorld(state.ActivatedAtMs, state.ActivationBeforeSha256); ulong sequence = 1; var lastAt = state.ActivatedAtMs;
        foreach (var (key, operation) in records)
        {
            ValidateGodKingOperation(key, operation); var receipt = operation.GodKingReceipt!;
            if (receipt.Sequence != sequence++ || receipt.AtMs < lastAt || receipt.AtMs > state.ObservedAtMs || !data.Accounts.Any(x => x.AccountId == receipt.AccountId) || !SameGodState(replay, receipt.Before))
                throw new InvalidDataException("GodKing complete protected state chain, owner or ordering is discontinuous.");
            replay = receipt.After; lastAt = receipt.AtMs;
        }
        if (!SameGodState(replay, state)) throw new InvalidDataException("GodKing persisted state differs from its authenticated complete transaction chain.");
        foreach (var (id, season) in state.Seasons)
        {
            var monday = DateTimeOffset.FromUnixTimeMilliseconds(season.OpensAtMs).ToOffset(TimeSpan.FromHours(8));
            var daily = DateTimeOffset.FromUnixTimeMilliseconds(season.NextDailyAtMs).ToOffset(TimeSpan.FromHours(8));
            if (id != season.Id || id != GodDay(monday) || monday.DayOfWeek != DayOfWeek.Monday || monday.TimeOfDay != TimeSpan.Zero || season.SettlesAtMs != monday.AddDays(6).AddHours(22).ToUnixTimeMilliseconds() || season.ClosesAtMs != monday.AddDays(7).ToUnixTimeMilliseconds() ||
                season.Participants is null || season.Participants.Count == 0 || season.DailyAwards is null || season.Mails is null || daily.TimeOfDay != TimeSpan.FromHours(22) || season.NextDailyAtMs < season.OpensAtMs || season.NextDailyAtMs > season.SettlesAtMs + 86400000 || season.Settled && season.SettlesAtMs > state.ObservedAtMs)
                throw new InvalidDataException("GodKing season schedule or actually created participant set is invalid.");
            foreach (var (owner, p) in season.Participants)
            {
                if (owner != p.AccountId || !data.Accounts.Any(x => x.AccountId == owner && x.World is not null) || p.Player is null || p.Player.Length == 0 || p.Quotas is null || p.Points < 0 || p.Matches != checked(p.Wins + p.Losses) ||
                    p.Points != checked((int)(p.Wins * 30 + p.Losses * 5)) || p.Matches != p.Quotas.Values.Aggregate(0u, (sum, quota) => checked(sum + quota.FreeUsed + quota.BoughtUsed)) ||
                    p.Matches == 0 != (p.BaselinePower is null) || p.Matches == 0 != (p.ReachedSequence == 0) || p.ReachedSequence >= state.NextSequence || p.SprintReachedSequence >= state.NextSequence || p.Matches > 0 && p.PeakPower < ArenaPlayer.Parser.ParseFrom(p.Player).CombatPower ||
                    p.Quotas.Any(x => !DateTimeOffset.TryParseExact(x.Key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) || x.Value.FreeUsed > 10 || x.Value.BoughtUsed > x.Value.Bought || x.Value.Bought > 20))
                    throw new InvalidDataException("GodKing actual participant identity, points, observed peak or paid/free count changed.");
                var player = ArenaPlayer.Parser.ParseFrom(p.Player);
                if (player.Robot || player.PlayerId != owner || player.Level < 30) throw new InvalidDataException("GodKing contains an NPC or ineligible fabricated player.");
            }
            if (season.DailyAwards.Select(x => (x.AccountId, x.CutoffMs)).Distinct().Count() != season.DailyAwards.Count || season.DailyAwards.Any(x => !season.Participants.TryGetValue(x.AccountId, out var participant) || participant.Matches == 0 || x.GradeId > 6 || x.CutoffMs < state.ActivatedAtMs || x.CutoffMs >= season.NextDailyAtMs || x.CutoffMs > season.SettlesAtMs))
                throw new InvalidDataException("GodKing daily awards have duplicate or fabricated eligibility/cutoffs.");
            foreach (var fact in season.Mails)
            {
                var frozen = MailEntry.Parser.ParseFrom(fact.Mail); var current = World(Account(data, fact.AccountId)).Mailbox.Baseline.Mails.SingleOrDefault(x => x.MailId == frozen.MailId)
                    ?? throw new InvalidDataException("GodKing rank mail was removed.");
                var normalized = current.Clone(); normalized.Read = false; normalized.Claimed = false;
                if (!season.Settled || !frozen.Equals(normalized)) throw new InvalidDataException("GodKing immutable complete rank mail was changed.");
            }
        }
        var peaks = state.Seasons.Values.SelectMany(x => x.Participants.Values).Where(x => x.Matches > 0).GroupBy(x => x.AccountId).ToDictionary(x => x.Key, x => x.Max(p => p.PeakPower));
        if (peaks.Count != state.HighestObservedPower.Count || peaks.Any(x => !state.HighestObservedPower.TryGetValue(x.Key, out var value) || value != x.Value)) throw new InvalidDataException("GodKing historical observed peak was fabricated or dropped.");
    }
    public void ValidateGodKingSourceReceipts(SaveData data) => ValidateGodKingSourceReceipts(data, null);

    internal void ValidateGodKingSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        ValidateGodKingState(data); if (data.GodKing is null) return;
        FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        foreach (var (key, operation) in data.Operations.Where(x => IsGodKingReceipt(x.Value))) ValidateGodKingSource(data, key, operation.GodKingReceipt!);
    }
    private void ValidateGodKingSource(SaveData data, string key, GodKingReceipt receipt)
    {
        var expected = GodCopy(receipt.Before); var now = DateTimeOffset.FromUnixTimeMilliseconds(receipt.AtMs);
        AccountRecord? account = null; DLHH.Protocol.World.V1.EnterWorldResponse? world = null; byte[] response = [];
        if (receipt.BeforeAccount is not null)
        {
            account = Copy(receipt.BeforeAccount); world = World(account);
            var history = receipt.RoleInputs!.Restore(account, data, key); _ = Prepare(data, account, world, now, history);
            if (world.Profile.Baseline.Role.Level < GodKingRules.OpenLevel) throw new InvalidDataException("GodKing source role did not meet the actual source level gate.");
            if (receipt.Kind == "battle")
            {
                var target = Copy(receipt.BeforeTarget!); var targetHistory = receipt.TargetRoleInputs!.Restore(target, data, key);
                if (target.AccountId == receipt.AccountId || !data.Accounts.Any(x => x.AccountId == target.AccountId) || World(target).Profile.Baseline.Role.Level < GodKingRules.OpenLevel || !GodMatchesOpen(now)) throw new InvalidDataException("GodKing source target is not another eligible real local account or season is closed.");
                var candidates = receipt.MatchCandidates!;
                if (candidates.Select(x => x.Account.AccountId).Distinct().Count() != candidates.Length || candidates.Any(x => x.Account.AccountId == receipt.AccountId || !data.Accounts.Any(a => a.AccountId == x.Account.AccountId) || World(x.Account).Profile.Baseline.Role.Level < GodKingRules.OpenLevel))
                    throw new InvalidDataException("GodKing frozen local matching pool has an ineligible or duplicate real identity.");
                var selected = candidates.Select(value =>
                {
                    var candidate = Copy(value.Account); var candidateWorld = World(candidate); var candidateHistory = value.RoleInputs.Restore(candidate, data, key);
                    var power = PlayerForWorld(data, candidate, candidateWorld, 0, true, now, candidateHistory).CombatPower; var own = world.Formation.Baseline.CombatPower;
                    return (Value: value, Gap: power > own ? power - own : own - power);
                }).OrderBy(x => x.Gap).ThenBy(x => x.Value.Account.AccountId).First().Value;
                if (!GodSame(selected.Account, receipt.BeforeTarget) || !GodSame(selected.RoleInputs, receipt.TargetRoleInputs)) throw new InvalidDataException("GodKing selected opponent differs from the actual closest-power/player-id frozen pool.");
                var request = StartGodKingBattleRequest.Parser.ParseFrom(receipt.Request);
                RequireGodMatchRemaining(expected, account.AccountId, now);
                var battle = PlayGodKing(data, account, world, target, request, now, receipt.Battle, history, targetHistory);
                response = ApplyGodBattle(data, expected, account, world, target, battle, now, history, targetHistory).ToByteArray();
            }
            else if (receipt.Kind == "buy") response = ApplyGodPurchase(data, expected, account, world, BuyGodKingMatchCountRequest.Parser.ParseFrom(receipt.Request), now, history).ToByteArray();
            else if (receipt.Kind == "claim") response = ApplyGodClaim(data, expected, account, world, now, history).ToByteArray();
            else if (receipt.Kind == "observe")
            {
                var season = CurrentGodSeason(expected, now) ?? throw new InvalidDataException("GodKing power observation has no current season.");
                var participant = season.Participants[account.AccountId];
                if (season.Settled || participant.Matches == 0) throw new InvalidDataException("GodKing observed an unplayed or settled season.");
                ObserveGodPower(expected, participant, PlayerForWorld(data, account, world, 0, false, now, history), receipt.Sequence);
            }
        }
        else if (receipt.Kind == "daily")
        {
            var season = expected.Seasons.Values.Single(x => !x.Settled && x.NextDailyAtMs == receipt.AtMs && receipt.AtMs <= x.SettlesAtMs);
            FreezeGodDaily(season, receipt.AtMs);
        }
        else if (receipt.Kind == "settle")
        {
            var season = expected.Seasons.Values.Single(x => !x.Settled && x.SettlesAtMs == receipt.AtMs);
            if (season.NextDailyAtMs <= season.SettlesAtMs) throw new InvalidDataException("GodKing season settled before its final daily freeze.");
            season.Settled = true; var after = receipt.After.Seasons[season.Id];
            foreach (var sprint in new[] { false, true })
            foreach (var row in GodRanked(season, sprint).Take(100).Select((p, index) => (Participant: p, Rank: checked((uint)index + 1))))
            {
                var fact = after.Mails.Single(x => x.AccountId == row.Participant.AccountId && x.Sprint == sprint && x.Rank == row.Rank);
                var mail = MailEntry.Parser.ParseFrom(fact.Mail);
                if (mail.MailId == 0 || !GodAwardMail(mail.MailId, season, fact.AccountId, sprint, row.Rank).Equals(mail)) throw new InvalidDataException("GodKing settlement source reward mail was changed.");
                season.Mails.Add(fact);
            }
        }
        else throw new InvalidDataException("Unknown GodKing source transition.");
        expected.NextSequence++; expected.ObservedAtMs = receipt.AtMs;
        if (!SameGodState(expected, receipt.After) || !response.AsSpan().SequenceEqual(receipt.Response) || receipt.AfterWorld is not null && (world is null || !world.ToByteArray().AsSpan().SequenceEqual(receipt.AfterWorld)))
            throw new InvalidDataException("GodKing source replay differs in actual points, paid/free quota, rewards, power observation, frozen battle or exact response.");
    }
}
