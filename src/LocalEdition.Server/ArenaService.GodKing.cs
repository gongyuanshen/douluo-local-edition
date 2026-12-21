using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.GodKing.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
using ProtocolGodKingState = DLHH.Protocol.GodKing.V1.GodKingState;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    public const string GodKingReceiptFormat = "local-god-king-receipt-v1";
    public const string GodKingEventFormat = "local-god-king-event-v1";
    public const string GodKingEventNamespace = "godking.event";
    private GodKingCatalog? _godKingCatalog;
    public GodKingCatalog GodKingRules => _godKingCatalog ??= new(_dungeons.CatalogRoot);
    public static bool IsGodKingReceipt(OperationRecord operation) => operation.ReceiptFormat is GodKingReceiptFormat or GodKingEventFormat;
    private static T GodCopy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value))!;
    private static bool GodSame<T>(T left, T right) => JsonSerializer.SerializeToUtf8Bytes(left).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right));
    public static void RequireGodKingCurrent(SaveData data)
    {
        if (data.GodKing is null) throw Reject(ResultCode.ActivityUnavailable, "神王之路尚未显式备份启用。");
        ValidateGodKingState(data);
    }
    private (AccountRecord Account, EnterWorldResponse World) ReadGodKing(SaveData data, ulong id, DateTimeOffset now)
    {
        RequireGodKingCurrent(data);
        var result = Read(data, id, now);
        if (result.World.Profile.Baseline.Role.Level < GodKingRules.OpenLevel) throw Reject(ResultCode.ActivityUnavailable, "神王之路30级开启。");
        _ = GodKingRules.BuyLimit(result.World.Profile.Baseline.VipLevel);
        if (result.World.Wallet.Baseline.Currencies.Count(x => x.CurrencyId == 93) != 1) throw new InvalidDataException("GodKing requires its explicitly initialized currency93 balance.");
        return result;
    }
    public GetGodKingSnapshotResponse GetGodKing(ulong id, GetGodKingSnapshotRequest request)
    {
        if (!request.Equals(new GetGodKingSnapshotRequest())) throw Reject(ResultCode.BadPayload, "神王读取不能携带额外字段。");
        return _store.Commit(data =>
        {
            var now = _clock.GetUtcNow(); RequireGodKingCurrent(data); SettleDue(data, now);
            var (account, world) = ReadGodKing(data, id, now);
            ObserveGodKing(data, account, world, now);
            account.World = world.ToByteArray();
            return new GetGodKingSnapshotResponse { State = GodKingProjection(data, data.GodKing!, account, world, now, true, liveTitles: true) };
        });
    }
    public ListGodKingRankingsResponse GodKingRankings(ulong id, ListGodKingRankingsRequest request)
    {
        if (!request.Equals(new ListGodKingRankingsRequest { Sprint = request.Sprint })) throw Reject(ResultCode.BadPayload, "神王排行参数无效。");
        return _store.Commit(data =>
        {
            var now = _clock.GetUtcNow(); RequireGodKingCurrent(data); SettleDue(data, now);
            var (account, world) = ReadGodKing(data, id, now);
            var current = CurrentGodSeason(data.GodKing!, now);
            if (current is not null && !current.Settled)
                foreach (var participant in current.Participants.Values.Where(x => x.Matches > 0).ToArray())
                {
                    var source = Account(data, participant.AccountId); var sourceWorld = participant.AccountId == id ? world : World(source);
                    _ = Prepare(data, source, sourceWorld, now);
                    ObserveGodKing(data, source, sourceWorld, now);
                }
            account.World = world.ToByteArray();
            var response = new ListGodKingRankingsResponse { State = GodKingProjection(data, data.GodKing!, account, world, now, false, liveTitles: true) };
            if (current is not null) response.Rankings.Add(GodRanked(current, request.Sprint).Take(100).Select((p, index) => GodRankPlayer(data, p, checked((uint)index + 1), now, liveTitles: true)));
            var previous = data.GodKing!.Seasons.Values.Where(x => x.Settled && (current is null || x.OpensAtMs < current.OpensAtMs)).MaxBy(x => x.OpensAtMs);
            if (previous is not null) response.PreviousRankings.Add(GodRanked(previous, request.Sprint).Take(100).Select((p, index) => GodRankPlayer(data, p, checked((uint)index + 1), now, liveTitles: true)));
            return response;
        });
    }
    private static string GodDay(DateTimeOffset now) => now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateTimeOffset GodMonday(DateTimeOffset now)
    {
        var local = now.ToOffset(TimeSpan.FromHours(8));
        var midnight = new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, TimeSpan.FromHours(8));
        return midnight.AddDays(-(((int)local.DayOfWeek + 6) % 7));
    }
    private static GodKingSeason? CurrentGodSeason(GodKingWorldState state, DateTimeOffset now) => state.Seasons.GetValueOrDefault(GodDay(GodMonday(now)));
    private static GodKingSeason GodSeason(GodKingWorldState state, DateTimeOffset now)
    {
        var monday = GodMonday(now); var id = GodDay(monday);
        if (state.Seasons.TryGetValue(id, out var existing)) return existing;
        var local = now.ToOffset(TimeSpan.FromHours(8));
        var nextDaily = new DateTimeOffset(local.Year, local.Month, local.Day, 22, 0, 0, TimeSpan.FromHours(8));
        if (nextDaily <= now) nextDaily = nextDaily.AddDays(1);
        var result = new GodKingSeason { Id = id, OpensAtMs = monday.ToUnixTimeMilliseconds(), SettlesAtMs = monday.AddDays(6).AddHours(22).ToUnixTimeMilliseconds(), ClosesAtMs = monday.AddDays(7).ToUnixTimeMilliseconds(), NextDailyAtMs = nextDaily.ToUnixTimeMilliseconds() };
        state.Seasons.Add(id, result); return result;
    }
    private static bool GodMatchesOpen(DateTimeOffset now) => now.ToUnixTimeMilliseconds() < GodMonday(now).AddDays(6).AddHours(22).ToUnixTimeMilliseconds();
    private static GodKingParticipant GodParticipant(GodKingSeason season, ulong id, ArenaPlayer player)
    {
        if (season.Participants.TryGetValue(id, out var existing)) return existing;
        var result = new GodKingParticipant { AccountId = id, Player = player.ToByteArray() };
        season.Participants.Add(id, result); return result;
    }
    private static GodKingQuota GodQuota(GodKingParticipant participant, DateTimeOffset now)
    {
        var day = GodDay(now);
        if (participant.Quotas.TryGetValue(day, out var existing)) return existing;
        var value = new GodKingQuota(); participant.Quotas.Add(day, value); return value;
    }
    private static long GodGain(GodKingParticipant participant) => participant.BaselinePower is { } baseline && participant.PeakPower > baseline ? checked((long)(participant.PeakPower - baseline)) : 0;
    private static IEnumerable<GodKingParticipant> GodRanked(GodKingSeason season, bool sprint) => sprint
        ? season.Participants.Values.Where(x => x.Matches > 0 && GodGain(x) > GodKingCatalog.SprintMinimumPowerGain).OrderByDescending(GodGain).ThenBy(x => x.SprintReachedSequence).ThenBy(x => x.AccountId)
        : season.Participants.Values.Where(x => x.Matches > 0).OrderByDescending(x => x.Points).ThenBy(x => x.ReachedSequence).ThenBy(x => x.AccountId);
    private ArenaPlayer GodRankPlayer(SaveData data, GodKingParticipant participant, uint rank, DateTimeOffset now, bool liveTitles = false)
    {
        var player = ArenaPlayer.Parser.ParseFrom(participant.Player); player.Rank = rank; player.GodKingPoints = participant.Points;
        player.GodKingGradeId = GodKingRules.Grade(participant.Points).GradeId; player.GodKingPowerGain = GodGain(participant); player.GodKingSprintParticipated = participant.Matches > 0;
        if (liveTitles && !player.Robot)
            player.ActiveTitleId = TitleService.RankingTitleId(data, Account(data, participant.AccountId), now);
        return player;
    }
    private ProtocolGodKingState GodKingProjection(SaveData data, GodKingWorldState state, AccountRecord account, EnterWorldResponse world, DateTimeOffset now, bool opponents, SoulCoreBattleRoleInputs.HistorySelection? history = null, bool liveTitles = false)
    {
        var monday = GodMonday(now); var season = CurrentGodSeason(state, now); var participant = season?.Participants.GetValueOrDefault(account.AccountId);
        var quota = participant?.Quotas.GetValueOrDefault(GodDay(now)); var unclaimed = state.Seasons.Values.SelectMany(x => x.DailyAwards).Where(x => x.AccountId == account.AccountId && !x.Claimed).OrderBy(x => x.CutoffMs).FirstOrDefault();
        var selfPlayer = participant is null ? PlayerForWorld(data, account, world, 0, false, now, history) : GodRankPlayer(data, participant, 0, now, liveTitles);
        if (liveTitles && participant is null && !selfPlayer.Robot)
            selfPlayer.ActiveTitleId = TitleService.RankingTitleId(data, account, now);
        var result = new ProtocolGodKingState
        {
            SeasonId = GodDay(monday), Points = participant?.Points ?? 0, GradeId = GodKingRules.Grade(participant?.Points ?? 0).GradeId,
            MatchCount = checked(GodKingRules.DailyFreeMatches - (quota?.FreeUsed ?? 0) + (quota?.Bought ?? 0) - (quota?.BoughtUsed ?? 0)), BoughtMatchCount = quota?.Bought ?? 0,
            DailyRewardState = unclaimed is not null ? 1u : state.Seasons.Values.SelectMany(x => x.DailyAwards).Any(x => x.AccountId == account.AccountId && GodDay(DateTimeOffset.FromUnixTimeMilliseconds(x.CutoffMs)) == GodDay(now) && x.Claimed) ? 2u : 0u,
            DailyRewardGradeId = unclaimed?.GradeId ?? GodKingRules.Grade(participant?.Points ?? 0).GradeId,
            Wins = participant?.Wins ?? 0, Losses = participant?.Losses ?? 0, PartakeCount = participant?.Matches ?? 0,
            SprintPowerGain = participant is null ? 0 : GodGain(participant), DailyFreeMatches = GodKingRules.DailyFreeMatches, PurchaseCost = GodKingRules.PurchaseCost,
            MaximumBuyCount = GodKingRules.BuyLimit(world.Profile.Baseline.VipLevel), ServerTimeMs = checked((ulong)now.ToUnixTimeMilliseconds()), Enabled = true, OpenLevel = GodKingRules.OpenLevel,
            DailySettlementHour = GodKingCatalog.SettlementHour, SeasonSettlementWeekday = GodKingCatalog.SeasonSettlementWeekday, SeasonSettlementHour = GodKingCatalog.SettlementHour,
            SprintMinimumPowerGain = GodKingCatalog.SprintMinimumPowerGain, SeasonOpenTime = checked((ulong)monday.ToUnixTimeSeconds()),
            SeasonCloseTime = checked((ulong)monday.AddDays(6).AddHours(22).ToUnixTimeSeconds()), SeasonSettleTime = checked((ulong)monday.AddDays(6).AddHours(22).ToUnixTimeSeconds()), MatchOpen = GodMatchesOpen(now),
            SelfPlayer = selfPlayer
        };
        result.Grades.Add(GodKingRules.Grades.Select(x => x.Clone())); result.SeasonRankRewards.Add(GodKingRules.SeasonRankRewards.Select(x => x.Clone())); result.SprintRankRewards.Add(GodKingRules.SprintRankRewards.Select(x => x.Clone()));
        if (season is not null)
        {
            var ranked = GodRanked(season, false).Take(100).ToArray(); var sprint = GodRanked(season, true).Take(100).ToArray();
            result.Rankings.Add(ranked.Select((p, index) => GodRankPlayer(data, p, checked((uint)index + 1), now, liveTitles)));
            result.SeasonRank = ranked.Select((p, index) => (p.AccountId, Rank: checked((uint)index + 1))).SingleOrDefault(x => x.AccountId == account.AccountId).Rank;
            result.SprintRank = sprint.Select((p, index) => (p.AccountId, Rank: checked((uint)index + 1))).SingleOrDefault(x => x.AccountId == account.AccountId).Rank;
        }
        if (opponents) result.Opponents.Add(GodOpponents(data, account, world, now).Take(1).Select(x => x.Player));
        return result;
    }
    private IEnumerable<(AccountRecord Account, EnterWorldResponse World, ArenaPlayer Player)> GodOpponents(SaveData data, AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        var power = world.Formation.Baseline.CombatPower;
        return data.Accounts.Where(x => x.AccountId != account.AccountId && x.World is not null).Select(x => (Account: x, World: World(x)))
            .Where(x => x.World.Profile.Baseline.Role.Level >= GodKingRules.OpenLevel)
            .Select(x => (x.Account, x.World, Player: PlayerForWorld(data, x.Account, x.World, 0, true, now)))
            .OrderBy(x => x.Player.CombatPower > power ? x.Player.CombatPower - power : power - x.Player.CombatPower).ThenBy(x => x.Account.AccountId);
    }
    private void ObserveGodKing(SaveData data, AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        var current = CurrentGodSeason(data.GodKing!, now);
        if (current is null || current.Settled || !current.Participants.TryGetValue(account.AccountId, out var participant) || participant.Matches == 0) return;
        var player = PlayerForWorld(data, account, world, 0, false, now);
        if (participant.Player.AsSpan().SequenceEqual(player.ToByteArray()) && player.CombatPower <= participant.PeakPower) return;
        var before = GodCopy(data.GodKing!); account.World = world.ToByteArray(); var frozen = Copy(account); var inputs = SoulCoreBattleRoleInputs.Capture(data, account);
        ObserveGodPower(data.GodKing!, participant, player, data.GodKing!.NextSequence);
        SaveGodKing(data, "observe", account.AccountId, now.ToUnixTimeMilliseconds(), [], [], before, frozen, roleInputs: inputs);
    }
    private static void ObserveGodPower(GodKingWorldState state, GodKingParticipant participant, ArenaPlayer player, ulong sequence)
    {
        participant.Player = player.ToByteArray();
        if (participant.BaselinePower is null)
            participant.BaselinePower = state.HighestObservedPower.TryGetValue(participant.AccountId, out var previous) ? previous : player.CombatPower;
        if (player.CombatPower > participant.PeakPower) { participant.PeakPower = player.CombatPower; participant.SprintReachedSequence = sequence; }
        if (!state.HighestObservedPower.TryGetValue(participant.AccountId, out var highest) || player.CombatPower > highest) state.HighestObservedPower[participant.AccountId] = player.CombatPower;
    }
    private static string GodEventKey(ulong owner, string kind, ulong sequence) => $"{owner}/{GodKingEventNamespace}/{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{GodKingCatalog.Version}/{kind}/{sequence}")).AsSpan(0, 16))}";
    private static void SaveGodKing(SaveData data, string kind, ulong id, long at, byte[] request, byte[] response, GodKingWorldState before,
        AccountRecord? beforeAccount = null, AccountRecord? beforeTarget = null, byte[]? afterWorld = null, SoulCoreBattleRoleInputs? roleInputs = null, SoulCoreBattleRoleInputs? targetInputs = null, SeaTrialBattleEvidence? battle = null, GodKingMatchCandidate[]? candidates = null, string? key = null)
    {
        var state = data.GodKing!; var sequence = state.NextSequence++; state.ObservedAtMs = at;
        var receipt = new GodKingReceipt(GodKingCatalog.Version, GodKingCatalog.ManifestSha256, kind, id, sequence, at, request, response, before, GodCopy(state), beforeAccount, beforeTarget, afterWorld, roleInputs, targetInputs, battle, candidates);
        var record = new OperationRecord { ReceiptFormat = key is null ? GodKingEventFormat : GodKingReceiptFormat, RequestSha256 = Hash(request), CommittedAtMs = at, Response = key is null ? JsonSerializer.SerializeToUtf8Bytes(receipt) : response, GodKingReceipt = receipt };
        key ??= GodEventKey(id, kind, sequence); data.Operations.Add(key, record); FormationReceiptPolicy.AddCurrent(data, key, record);
    }
}
