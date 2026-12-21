using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    public const string RulerReceiptFormat = "local-arena-ruler-receipt-v1";
    public const string RulerEventFormat = "local-arena-ruler-event-v1";
    public const string RulerEventNamespace = "ruler.event";
    private ArenaRulerCatalog? _rulerCatalog;
    public ArenaRulerCatalog RulerCatalog => _rulerCatalog ??= new(_dungeons.CatalogRoot);
    internal static bool IsRulerReceipt(OperationRecord value) => value.ReceiptFormat is RulerReceiptFormat or RulerEventFormat;
    private static T RulerCopy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value))!;
    private static bool RulerSame<T>(T left, T right) => JsonSerializer.SerializeToUtf8Bytes(left).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right));
    public static void RequireRulerCurrent(SaveData data)
    {
        if (data.Ruler is null) throw Reject(ResultCode.ActivityUnavailable, "本地霸主尚未显式备份启用。");
        ValidateRulerShape(data);
    }
    private (AccountRecord Account, EnterWorldResponse World) ReadRuler(SaveData data, ulong id, DateTimeOffset now)
    {
        RequireRulerCurrent(data);
        var value = Read(data, id, now);
        if (value.World.Profile.Baseline.VipLevel > 20) throw new InvalidDataException("Ruler source VIP must be0–20.");
        return value;
    }
    public GetArenaRulerResponse GetRuler(ulong id, GetArenaRulerRequest request)
    {
        if (!request.Equals(new GetArenaRulerRequest())) throw Reject(ResultCode.BadPayload, "霸主读取不能携带额外字段。");
        return _store.Commit(data =>
        {
            var now = _clock.GetUtcNow(); RequireRulerCurrent(data); SettleDue(data, now);
            var (account, world) = ReadRuler(data, id, now); account.World = world.ToByteArray();
            return new GetArenaRulerResponse { State = RulerProjection(data, account, world, now) };
        });
    }
    public ListArenaRulerRankingsResponse RulerRankings(ulong id, ListArenaRulerRankingsRequest request)
    {
        if (!request.Equals(new ListArenaRulerRankingsRequest())) throw Reject(ResultCode.BadPayload, "霸主排行不能携带额外字段。");
        return _store.Commit(data =>
        {
            var now = _clock.GetUtcNow(); RequireRulerCurrent(data); SettleDue(data, now);
            var (account, world) = ReadRuler(data, id, now); account.World = world.ToByteArray();
            var result = new ListArenaRulerRankingsResponse { State = RulerProjection(data, account, world, now) };
            var period = LatestRuler(data.Ruler!);
            if (period is not null)
            {
                result.Rankings.Add(RulerRanked(period).Select((p, i) => new ArenaRulerRanking
                {
                    Player = WithLiveRankingTitle(data, ArenaPlayer.Parser.ParseFrom(p.Player), now),
                    Damage = p.Damage, Rank = checked((uint)i + 1),
                    Lucky = period.LuckySample is { } pick && period.LuckyCandidates[pick] == p.AccountId
                }));
                result.LuckyRankings.Add(result.Rankings.Where(x => x.Lucky).Select(x => x.Clone()));
            }
            result.DefeatedRewards.Add(RulerCatalog.RewardBands.Select(x => new ArenaRankReward { StartRank = x.MinimumRank, EndRank = x.MaximumRank, Rewards = { x.Defeated.Select(RulerReward) } }));
            result.SurvivedRewards.Add(RulerCatalog.RewardBands.Select(x => new ArenaRankReward { StartRank = x.MinimumRank, EndRank = x.MaximumRank, Rewards = { x.Survived.Select(RulerReward) } }));
            result.LuckyRewards.Add(RulerCatalog.LuckyRewards.Select(RulerReward)); return result;
        });
    }
    private static ArenaReward RulerReward(DLHH.Protocol.Resource.V1.ResourceRewardSummary reward) => new() { RewardType = reward.RewardType, DefinitionId = reward.DefinitionId, Quantity = reward.Quantity };
    private static ArenaRulerPeriod? LatestRuler(ArenaRulerWorld state) => state.Periods.Values.MaxBy(x => x.OpensAtMs);
    private static IEnumerable<ArenaRulerParticipant> RulerRanked(ArenaRulerPeriod period) => period.Participants.Values.Where(x => x.Damage > 0)
        .OrderByDescending(x => x.Damage).ThenBy(x => x.ReachedSequence).ThenBy(x => x.AccountId);
    private ArenaRulerState RulerProjection(SaveData data, AccountRecord viewer, EnterWorldResponse world, DateTimeOffset now) => RulerProjection(LatestRuler(data.Ruler!), viewer, world, now);
    private ArenaRulerState RulerProjection(ArenaRulerPeriod? period, AccountRecord viewer, EnterWorldResponse world, DateTimeOffset now)
    {
        var limit = RulerCatalog.ChallengeLimit(world.Profile.Baseline.VipLevel);
        if (period is null) return new ArenaRulerState { ChallengeLimit = limit, BusinessError = 1 };
        var player = period.Player.Length == 0 ? null : ArenaPlayer.Parser.ParseFrom(period.Player);
        period.Participants.TryGetValue(viewer.AccountId, out var participant);
        var at = now.ToUnixTimeMilliseconds();
        var active = !period.Settled && at >= period.OpensAtMs && at < period.ClosesAtMs;
        var rank = RulerRanked(period).Select((x, i) => (x.AccountId, Rank: checked((uint)i + 1))).SingleOrDefault(x => x.AccountId == viewer.AccountId).Rank;
        return new ArenaRulerState { ActivityKey = period.Id, Name = player?.Name ?? "未产生真人霸主", RulerPlayerId = player?.PlayerId ?? 0,
            Sex = player?.Sex ?? 0, Quality = player?.Quality ?? 0, StartsAtMs = checked((ulong)period.OpensAtMs), EndsAtMs = checked((ulong)period.ClosesAtMs),
            MaximumHp = period.MaximumHp.Values.Aggregate(0UL, (sum, value) => checked(sum + value)), CurrentHp = period.CurrentHp.Values.Aggregate(0UL, (sum, value) => checked(sum + value)),
            LifeCount = period.Lives, NextLifeCount = period.RestUntilMs > at && period.Lives > 0 ? period.Lives : 0,
            RestUntilMs = checked((ulong)period.RestUntilMs), ChallengeLimit = limit, ChallengesUsed = participant?.Attempts ?? 0,
            PersonalDamage = participant?.Damage ?? 0, PersonalRank = rank, Defeated = player is not null && period.Lives == 0,
            CanChallenge = active && period.Lives > 0 && player is not null && player.PlayerId != viewer.AccountId && at >= period.RestUntilMs && (participant?.Attempts ?? 0) < limit,
            BusinessError = player is null ? 6u : period.Lives == 0 ? 5u : !active ? 1u :
                player.PlayerId == viewer.AccountId ? 3u : (participant?.Attempts ?? 0) >= limit ? 4u :
                at < period.RestUntilMs ? 2u : 0u };
    }
    private static string RulerEventKey(ulong owner, string period, string kind, ulong sequence) => $"{owner}/{RulerEventNamespace}/{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{ArenaRulerCatalog.Version}/{period}/{kind}/{sequence}")).AsSpan(0, 16))}";
    private static bool RulerDue(SaveData data, DateTimeOffset now)
    {
        if (data.Ruler is not { } state) return false;
        var at = now.ToUnixTimeMilliseconds(); var local = now.ToOffset(TimeSpan.FromHours(8));
        DurableClockBehindException.ThrowIfBehind("Ruler", at, state.ObservedAtMs);
        return state.Periods.Values.Any(x => !x.Settled && (x.ClosesAtMs <= at || x.RestUntilMs > 0 && x.RestUntilMs <= at)) ||
            local.Hour is >= 12 and < 18 && data.Accounts.Any(x => x.World is not null) && !state.Periods.ContainsKey(local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }
    private static void SaveRuler(SaveData data, string key, ArenaRulerReceipt receipt)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(receipt);
        var operation = new OperationRecord { ReceiptFormat = receipt.Kind == "battle" ? RulerReceiptFormat : RulerEventFormat,
            CommittedAtMs = receipt.AtMs, RequestSha256 = Hash(receipt.Request), Response = bytes };
        data.Operations.Add(key, operation); FormationReceiptPolicy.AddCurrent(data, key, operation);
    }
    private void SettleRulerDue(SaveData data, DateTimeOffset now)
    {
        if (data.Ruler is not { } state) return;
        var at = now.ToUnixTimeMilliseconds();
        DurableClockBehindException.ThrowIfBehind("Ruler", at, state.ObservedAtMs);
        foreach (var old in state.Periods.Values.Where(x => !x.Settled && x.ClosesAtMs <= at).ToArray()) SettleRuler(data, old, old.ClosesAtMs);
        var local = now.ToOffset(TimeSpan.FromHours(8));
        if (local.Hour is >= 12 and < 18 && !state.Periods.ContainsKey(local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) && data.Accounts.Any(x => x.World is not null))
        {
            var opens = new DateTimeOffset(local.Year, local.Month, local.Day, 12, 0, 0, TimeSpan.FromHours(8));
            var id = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); var seat = data.Arena!.Ranks[1];
            var owner = seat.Robot ? data.Accounts.First(x => x.World is not null).AccountId : seat.Identity;
            var sequence = state.NextSequence++; var key = RulerEventKey(owner, id, "freeze", sequence);
            var period = new ArenaRulerPeriod { Id = id, OpensAtMs = opens.ToUnixTimeMilliseconds(), ClosesAtMs = opens.AddHours(6).ToUnixTimeMilliseconds(), FrozenAtMs = at, FreezeKey = key, FirstSeat = seat };
            if (!seat.Robot)
            {
                var source = Copy(Account(data, seat.Identity)); var world = World(source);
                if (world.Profile.Baseline.Role.Level >= 10)
                {
                    var actors = Prepare(data, source, world, now); source.World = world.ToByteArray();
                    period.SourceAccount = source; period.SourceInputs = SoulCoreBattleRoleInputs.Capture(data, source);
                    period.Player = PlayerForWorld(data, source, world, 1, true, now).ToByteArray(); period.Lives = 3;
                    period.MaximumHp = actors.Where(x => x.HiddenWeapon is null).ToDictionary(x => checked(x.Position + 6), x => checked(x.Hero.Health * 10));
                    if (period.MaximumHp.Values.Any(x => x > long.MaxValue)) throw new InvalidDataException("Ruler HP exceeds the actual engine integer domain.");
                    period.CurrentHp = new(period.MaximumHp);
                }
            }
            state.Periods.Add(id, period);
            SaveRuler(data, key, new(ArenaRulerCatalog.Version, ArenaRulerCatalog.ManifestSha256, "freeze", owner, sequence, at, [], [], null, RulerCopy(period)));
        }
        foreach (var period in state.Periods.Values.Where(x => !x.Settled && x.Lives > 0 && x.RestUntilMs > 0 && x.RestUntilMs <= at && at < x.ClosesAtMs).ToArray())
        {
            var before = RulerCopy(period); period.CurrentHp = new(period.MaximumHp); period.RestUntilMs = 0;
            var sequence = state.NextSequence++; var owner = period.SourceAccount!.AccountId;
            SaveRuler(data, RulerEventKey(owner, period.Id, "respawn", sequence), new(ArenaRulerCatalog.Version, ArenaRulerCatalog.ManifestSha256, "respawn", owner, sequence, at, [], [], before, RulerCopy(period)));
        }
        state.ObservedAtMs = at;
    }
    private void SettleRuler(SaveData data, ArenaRulerPeriod period, long at)
    {
        var before = RulerCopy(period); period.Settled = true;
        var ranked = RulerRanked(period).ToArray(); period.LuckyCandidates = ranked.Select(x => x.AccountId).Order().ToArray();
        period.LuckyUpperBound = period.LuckyCandidates.Length;
        if (period.LuckyCandidates.Length != 0)
        {
            var sample = _rewardDraw(period.LuckyCandidates.Length);
            if (sample < 0 || sample >= period.LuckyCandidates.Length) throw new InvalidDataException("Ruler lucky sample is outside the exact real-account candidate set.");
            period.LuckySample = sample;
            period.LuckyWinnerAccountId = period.LuckyCandidates[sample];
        }
        for (var index = 0; index < ranked.Length; index++)
        {
            var rank = checked((uint)index + 1); var band = RulerCatalog.RewardBands.Single(x => x.MinimumRank <= rank && (x.MaximumRank == 0 || rank <= x.MaximumRank));
            var items = band is null ? new List<DLHH.Protocol.Resource.V1.ResourceRewardSummary>() : (period.Lives == 0 ? band.Defeated : band.Survived).Select(x => x.Clone()).ToList();
            if (period.LuckySample is { } pick && period.LuckyCandidates[pick] == ranked[index].AccountId) items.AddRange(RulerCatalog.LuckyRewards.Select(x => x.Clone()));
            if (items.Count != 0) AddRulerMail(data, period, ranked[index].AccountId, "challenge", rank, items, at);
        }
        if (period.SourceAccount is { } defender && period.Lives > 0 && period.Participants.Values.Any(x => x.Attempts > 0))
            AddRulerMail(data, period, defender.AccountId, "defender", 0, [RulerCatalog.DefenderReward], at);
        var sequence = data.Ruler!.NextSequence++;
        var owner = period.SourceAccount?.AccountId ?? data.Accounts.First(x => x.World is not null).AccountId;
        SaveRuler(data, RulerEventKey(owner, period.Id, "settle", sequence), new(ArenaRulerCatalog.Version, ArenaRulerCatalog.ManifestSha256, "settle", owner, sequence, at, [], [], before, RulerCopy(period)));
    }
    private static void AddRulerMail(SaveData data, ArenaRulerPeriod period, ulong owner, string kind, uint rank, IReadOnlyList<DLHH.Protocol.Resource.V1.ResourceRewardSummary> rewards, long at)
    {
        var world = World(Account(data, owner));
        var id = checked(world.Mailbox.Baseline.Mails.Select(x => x.MailId).DefaultIfEmpty().Max() + 1);
        if (world.Mailbox.Baseline.Mails.Any(x => x.MailId == id) || period.Mails.Any(x => x.AccountId == owner && x.Kind == kind)) throw new InvalidDataException("Ruler award mail identity already exists before its unique settlement.");
        var mail = CreateRulerMail(id, period, kind, rank, rewards, at);
        world.Mailbox.Baseline.Mails.Add(mail); MailService.ValidateMailbox(world.Mailbox); Account(data, owner).World = world.ToByteArray();
        period.Mails.Add(new(owner, kind, rank, mail.ToByteArray()));
    }
    private static MailEntry CreateRulerMail(ulong id, ArenaRulerPeriod period, string kind, uint rank, IReadOnlyList<DLHH.Protocol.Resource.V1.ResourceRewardSummary> rewards, long at)
    {
        var mail = new MailEntry { MailId = id, Category = MailCategory.Battle, Action = MailAction.Arena, Title = kind == "defender" ? "本地霸主守住奖励" : "本地霸主挑战奖励",
            Content = $"同服霸主{period.Id}本地规则结算，真实伤害名次{rank}；奖励长期保留。", CreatedAtMs = checked((ulong)at), ExpiresAtMs = BeastService.PermanentRankMailExpiryMs };
        mail.Attachments.Add(rewards.Select(x => new MailAttachment { RewardType = x.RewardType, DefinitionId = x.RewardType switch { 52 => 50001u, 62 => 50007u, 95 => 50038u, _ => x.DefinitionId }, Quantity = x.Quantity }));
        return mail;
    }
}
