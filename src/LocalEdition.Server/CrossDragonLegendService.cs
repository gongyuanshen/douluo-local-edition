using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Chat.V1;
using DLHH.Protocol.DragonLegend.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Social.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class CrossDragonLegendService
{
    public const string Version = "DL-cross-team-local-v1";
    public const string MirrorFeature = "dragonlegend";
    public const string MailMirrorFeature = "dragonlegend-mail";
    public const string PodiumDomain = "f22-podium-snapshot-v1";
    public const string PodiumSourceMode = "dragon_legend_weekly";
    public const string CrossMailTitle = "跨服龙神传说周榜奖励";

    private const uint MinimumLevel = 65;
    private const int TeamSize = 5;
    private const uint FreeAttempts = 3;
    private const uint DragonPoints = 72;
    private const uint DiamondsCurrency = 3;
    private const long InvitationLifetimeMs = 60_000;
    private const long FightDeadlineMs = 30_000;
    private const long QueueLifetimeMs = 300_000;
    private const long QuickInviteCooldownMs = 60_000;
    private const ulong ActiveScoreThreshold = 60;

    private const ResultCode Changed = (ResultCode)9;
    private const ResultCode RoomUnavailable = (ResultCode)24;
    private const ResultCode NotLeader = (ResultCode)40;
    private const ResultCode Closed = (ResultCode)46;
    private const ResultCode InvalidTarget = (ResultCode)190;

    private readonly ZoneRegistry _registry;
    private readonly TimeProvider _clock;
    private readonly string _catalogRoot;
    private readonly Func<int, int> _draw;
    private readonly Lazy<AcquisitionRewards> _rewards;
    private readonly ConcurrentDictionary<string, TaskCatalog> _taskCatalogs = new(StringComparer.Ordinal);
    private readonly object _mutations = new();
    private readonly HashSet<ByteString> _teamChatIds = [];
    private readonly Dictionary<ulong, long> _teamChatLatestBySender = [];
    private int _teamChatIndexed;
    private ViewRankSource? _viewRanks;

    public CrossDragonLegendService(ZoneRegistry registry, TimeProvider clock, string catalogRoot, Func<int, int> draw)
    {
        _registry = registry;
        _clock = clock;
        _catalogRoot = catalogRoot;
        _draw = draw;
        _rewards = new(() => new(catalogRoot));
    }

    public bool IsActivated => _registry.CrossStore.ReadProjection(static cross => cross.DragonLegend is not null);

    public static bool IsCrossWeekMail(SaveData data, ulong accountId, MailEntry mail) =>
        WeekMailSources(data, accountId, mail.MailId).Any();

    private static IEnumerable<OperationRecord> WeekMailOperations(SaveData data) =>
        data.Operations.Values.Where(op => op.CrossMirrorReceipt is not null && op.CrossDragonLegendMirror is { Kind: "week-mail" });

    private static IEnumerable<CrossDragonLegendMirrorReceipt> WeekMailSources(SaveData data, ulong accountId, ulong mailId) =>
        WeekMailOperations(data).Where(op => op.CrossMirrorReceipt!.RoleAccountId == accountId && op.CrossDragonLegendMirror!.MailId == mailId)
            .Select(op => op.CrossDragonLegendMirror!);

    internal static ILookup<(ulong Owner, ulong MailId), CrossDragonLegendMirrorReceipt> IndexWeekMailSources(SaveData data) =>
        WeekMailOperations(data).ToLookup(op => (op.CrossMirrorReceipt!.RoleAccountId, op.CrossDragonLegendMirror!.MailId), op => op.CrossDragonLegendMirror!);

    public static void VerifyProtectedWeekMail(SaveData data, ulong accountId, MailEntry mail) =>
        VerifyProtectedWeekMail(accountId, mail, WeekMailSources(data, accountId, mail.MailId));

    internal static void VerifyProtectedWeekMail(ulong accountId, MailEntry mail, IEnumerable<CrossDragonLegendMirrorReceipt> sources)
    {
        var source = sources.SingleOrDefault();
        if (source is null) return;
        if (source.ImmutableMailBytes is not { } expected || !ImmutableMailBytes(mail).AsSpan().SequenceEqual(expected))
            throw new InvalidDataException($"Cross DragonLegend weekly mail {mail.MailId} for account {accountId} failed protected source verification.");
    }

    private bool IsPlayerOnline(ulong crossPlayerId)
    {
        if (_registry.Sessions.IsOnline(crossPlayerId)) return true;
        if (!CrossRoleKey.TryDecode(crossPlayerId, out var zId, out _, out _)) return false;
        return _registry.TryGetZone(zId, out var z) && z!.Dungeon.DragonLegend.IsLocallyOnline(crossPlayerId);
    }

    private HashSet<ulong> ConnectedAllZones()
    {
        var set = new HashSet<ulong>();
        foreach (var z in _registry.Zones)
        {
            var roleIds = z.Store.ReadUnsettledProjection(static data =>
                data.Accounts.Where(a => a.World is not null).Select(a => a.AccountId).ToArray());
            foreach (var id in roleIds)
            {
                if (IsPlayerOnline(id))
                    set.Add(id);
            }
        }
        return set;
    }

    private HashSet<ulong> ViewPresence()
    {
        var connected = _registry.Sessions.Snapshot().Select(session => session.CrossPlayerId).ToHashSet();
        foreach (var zone in _registry.Zones)
            foreach (var player in zone.Dungeon.DragonLegend.SnapshotLocallyOnline())
                if (CrossRoleKey.TryDecode(player, out var zoneId, out _, out _) && zoneId == zone.Entry.ZoneId)
                    connected.Add(player);
        return connected;
    }

    public string? Revision(uint callerZoneId, ulong id)
    {
        var snapshot = _registry.CrossStore.ReadProjection(cross =>
        {
            if (cross.DragonLegend is not { } state) return null;
            var (teamId, team) = FindTeam(state, id);
            return new
            {
                TeamId = teamId,
                Team = JsonSerializer.SerializeToElement(team),
                Leader = team?.Leader ?? 0UL,
                Members = team is null ? Array.Empty<ulong>() : OrderedMembers(team),
                Invites = state.Invites.Where(p => p.Value.Target == id).Select(p => p.Key).Order(StringComparer.Ordinal).ToArray(),
                Battles = state.Battles.Count
            };
        });
        if (snapshot is null) return null;
        var now = _clock.GetUtcNow();
        var nowMs = now.ToUnixTimeMilliseconds();
        (bool Muted, string Pending) CallerStatus(SaveData data)
        {
            var player = HomePlayer(data, id);
            return (player?.InvitationsMuted ?? false, player?.Pending ?? "");
        }
        (bool Muted, string Pending)? callerStatus = null;
        var bonusPct = snapshot.Team.ValueKind == JsonValueKind.Null ? 0u : ComputeTeamBonusLive(snapshot.Leader, snapshot.Members, nowMs, (zoneId, project) =>
            _registry.RequireZone(zoneId).Store.ReadUnsettledProjection(data =>
            {
                if (zoneId == callerZoneId) callerStatus = CallerStatus(data);
                return project(data);
            })).TotalBonusPercent;
        var (muted, pending) = callerStatus ??
            _registry.RequireZone(callerZoneId).Store.ReadUnsettledProjection(CallerStatus);
        return JsonSerializer.Serialize(new
        {
            teamId = snapshot.TeamId,
            team = snapshot.Team,
            invites = snapshot.Invites,
            muted,
            bonusPct,
            pending,
            week = DayText(DragonLegendService.BusinessWeek(now)),
            battles = snapshot.Battles
        });
    }

    public void Advance()
    {
        if (!IsActivated) return;
        lock (_mutations)
        {
            var now = _clock.GetUtcNow();
            // Matching must use the new week's frozen titles; only the settlement worker publishes them.
            if (HasUnsettledWeek(now)) return;
            AdvanceInternal(now.ToUnixTimeMilliseconds(), match: true);
        }
    }

    private bool HasUnsettledWeek(DateTimeOffset now) =>
        _registry.CrossStore.ReadProjection(cross => (cross.DragonLegend ??
            throw new InvalidDataException("CrossDragonLegend is not activated.")).NextWeek < DragonLegendService.BusinessWeek(now));

    private long RequireSettledWeek()
    {
        var now = _clock.GetUtcNow();
        if (HasUnsettledWeek(now))
            throw Reject(ResultCode.Retry, "龙神传说上周奖励尚在结算，请稍后重试。");
        return now.ToUnixTimeMilliseconds();
    }

    public void SettleDueWeekMail()
    {
        var nextWeek = _registry.CrossStore.ReadProjection(static cross => cross.DragonLegend?.NextWeek);
        if (nextWeek is not { } pendingWeek) return;
        var now = _clock.GetUtcNow();
        var currentWeek = DragonLegendService.BusinessWeek(now);
        if (pendingWeek >= currentWeek) return;

        var allZones = _registry.Zones.Select(z => (z.Entry.ZoneId, z.Store)).ToArray();
        var broadcasts = _registry.CrossStore.CommitWithZones(allZones, (working, zoneDataById) =>
        {
            var notices = new List<DLHH.Protocol.Chat.V1.SystemBarrageMessage>();
            var state = working.DragonLegend!;
            var commitNow = _clock.GetUtcNow();
            var at = commitNow.ToUnixTimeMilliseconds();
            var curWeek = DragonLegendService.BusinessWeek(commitNow);
            DurableClockBehindException.ThrowIfBehind("Cross Dragon Legend weekly settlement", at, state.ObservedAtMs);

            while (state.NextWeek < curWeek)
            {
                var week = state.NextWeek;
                var fromMs = WeekStartMs(week);
                var cutoffMs = WeekStartMs(week.AddDays(7));
                var periodId = DayText(week);

                var weekBattles = state.Battles.Values
                    .Where(b => b.AtMs >= fromMs && b.AtMs < cutoffMs)
                    .OrderBy(b => b.Sequence)
                    .ToArray();

                var ranked = RankSettlingWeek(state, week, weekBattles);
                var ordered = ranked.Take(300).ToArray();
                (state.FrozenTitleWeeks ??= []).Add(DayText(week.AddDays(7)), ranked.Select((entry, index) =>
                    new DragonLegendRankEntry(entry.Key, entry.Value.Honor, index + 1)).ToArray());

                var crossSettleKey = $"dragon-week/{periodId}";
                var awards = new List<CrossDragonLegendWeekAward>(ordered.Length);
                var podiumRows = new List<CrossDragonPodiumRow>(Math.Min(3, ordered.Length));

                // Pre-build mails & podium records
                var mailEntries = new List<(ulong Pid, uint ZoneId, string ZoneName, int Rank, uint Honor, long UpdatedAt, uint Points, ulong Gold, MailEntry Mail)>();
                for (var idx = 0; idx < ordered.Length; idx++)
                {
                    var pid = ordered[idx].Key;
                    var (honor, updatedAt) = ordered[idx].Value;
                    var rank = idx + 1;
                    var awardBand = DragonLegendWeekMailService.AwardFor(rank)
                        ?? throw new InvalidDataException($"Missing DragonLegend week reward tier for rank {rank}.");
                    var (zId, _, _) = CrossRoleKey.Decode(pid);
                    var zRuntime = _registry.RequireZone(zId);
                    var zName = zRuntime.Summary.Name;
                    var mail = BuildCrossWeekMail(week, pid, rank, honor, awardBand.Points, awardBand.Gold, cutoffMs);
                    mailEntries.Add((pid, zId, zName, rank, honor, updatedAt, awardBand.Points, awardBand.Gold, mail));

                    if (rank <= 3 && zoneDataById.TryGetValue(zId, out var zData))
                    {
                        var acc = WorldService.RequireAccount(zData, pid);
                        var world = WorldService.ReadSavedWorld(acc);
                        var profile = world.Profile.Baseline;
                        var role = profile.Role;
                        var hero = world.Heroes.SelectMany(c => c.BaselineChunk.Heroes).Single(h => h.HeroInstanceId == 1);
                        var app = _rewards.Value.Growth.PartnerBattle.Appearance(hero.HeroDefinitionId, hero.BreakthroughLevel, hero.AscensionLevel, hero.GoldAdvanced);
                        var titleId = acc.Titles is { } ts ? TitleService.Project(ts, commitNow).ActiveTitleId : world.Title.Baseline.ActiveTitleId;
                        podiumRows.Add(new CrossDragonPodiumRow(
                            checked((uint)rank),
                            pid,
                            zId,
                            zName,
                            role.Name,
                            role.Level,
                            profile.VipLevel,
                            role.AvatarId,
                            profile.VipLevel,
                            app.DisplayQuality,
                            (uint)role.Sex,
                            app.ModelId,
                            world.Formation.Baseline.CombatPower,
                            titleId,
                            GuildService.CurrentGuildName(zData, pid),
                            honor));
                    }
                }

                var podiumUnsigned = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    RuleVersion = Version,
                    SourceMode = PodiumSourceMode,
                    PeriodId = periodId,
                    SettledAtMs = at,
                    Podium = podiumRows.ToArray()
                });
                var podiumSha = FormationReceiptPolicy.Hash(podiumUnsigned);
                var podiumSig = _registry.CrossStore.SignPayload(PodiumDomain, podiumUnsigned);
                var podiumSnapshot = new CrossPodiumSnapshot(
                    Version, PodiumSourceMode, periodId, at, podiumRows.ToArray(), podiumSha, podiumSig);

                var opPayload = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    schema = "cross-dragon-week-settlement-v1",
                    week = periodId,
                    cutoff_ms = cutoffMs,
                    committed_at_ms = at,
                    battle_sequences = weekBattles.Select(b => b.Sequence).ToArray(),
                    winner_count = mailEntries.Count,
                    podium_sha256 = podiumSha
                });
                var crossOp = _registry.CrossStore.RecordOperation(working, crossSettleKey, MailMirrorFeature, Version, at, opPayload);

                foreach (var entry in mailEntries)
                {
                    var zData = zoneDataById[entry.ZoneId];
                    var acc = WorldService.RequireAccount(zData, entry.Pid);
                    var beforeBytes = JsonSerializer.SerializeToUtf8Bytes(acc);
                    var world = WorldService.ReadSavedWorld(acc);
                    if (world.Mailbox.Baseline.Mails.Any(m => m.MailId == entry.Mail.MailId))
                        throw new InvalidDataException($"Cross DragonLegend week mail ID collision for {entry.Pid} in week {periodId}.");
                    world.Mailbox.Baseline.Mails.Add(entry.Mail);
                    MailService.ValidateMailbox(world.Mailbox);
                    acc.World = world.ToByteArray();
                    var afterBytes = JsonSerializer.SerializeToUtf8Bytes(acc);
                    var immutableBytes = ImmutableMailBytes(entry.Mail);

                    var hex32 = Convert.ToHexString(SHA256.HashData(
                        Encoding.UTF8.GetBytes(FormattableString.Invariant($"{Version}/week-mail/{periodId}/{entry.Pid}"))).AsSpan(0, 16));
                    var audit = zData.FormationReceiptAudit!;
                    var mirrorKey = CrossFoundationService.MirrorOperationKey(entry.Pid, MailMirrorFeature, hex32);
                    var mirror = new CrossHomeMirrorReceipt(
                        CrossWorldStore.RuleVersion,
                        MailMirrorFeature,
                        crossOp.Key,
                        crossOp.PayloadSha256,
                        entry.ZoneId,
                        entry.Pid,
                        at,
                        beforeBytes,
                        afterBytes,
                        audit.CurrentReceipts.Length,
                        FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts));
                    var dlMirror = new CrossDragonLegendMirrorReceipt(
                        "week-mail", 0, at, 0, entry.Points, entry.Mail.MailId, immutableBytes, periodId, entry.Rank, entry.Honor);
                    var opRec = new OperationRecord
                    {
                        ReceiptFormat = CrossFoundationService.MirrorReceiptFormat,
                        RequestSha256 = crossOp.PayloadSha256,
                        CommittedAtMs = at,
                        Response = immutableBytes,
                        CrossMirrorReceipt = mirror,
                        CrossDragonLegendMirror = dlMirror
                    };
                    zData.Operations.Add(mirrorKey, opRec);
                    FormationReceiptPolicy.AddCurrent(zData, mirrorKey, opRec);

                    awards.Add(new CrossDragonLegendWeekAward(
                        entry.Pid, entry.ZoneId, entry.ZoneName, entry.Rank, entry.Honor, entry.UpdatedAt,
                        entry.Points, entry.Gold, immutableBytes, mirrorKey));
                }

                state.WeekSettlements.Add(new CrossDragonLegendWeekSettlement(
                    week, cutoffMs, at, weekBattles.Select(b => b.Sequence).ToArray(), awards.ToArray(), periodId));
                state.PodiumSnapshots.Add(podiumSnapshot);
                var validUntil = WeekStartMs(week.AddDays(14));
                if (at < validUntil && podiumRows.Count != 0)
                    notices.AddRange(_registry.Tourney.Notices.RecordPodiumSettlementInTransaction(
                        working, PodiumSourceMode, periodId,
                        podiumRows.Select(row => new CrossPodiumCandidate(
                            row.Rank, row.ZoneId, row.CrossPlayerId, row.CrossPlayerId, row.ZoneName, row.RoleName, row.Quality)).ToArray(),
                        at, validUntil));
                state.NextWeek = state.NextWeek.AddDays(7);
            }

            state.ObservedAtMs = Math.Max(state.ObservedAtMs, at);
            return notices;
        });
        if (broadcasts.Count > 0) _registry.Tourney.Notices.PublishSettlements(_clock.GetUtcNow().ToUnixTimeMilliseconds());
    }

    public GetDragonLegendViewResponse GetView(uint callerZoneId, ulong id, GetDragonLegendViewRequest request)
    {
        if (request.View is not ("state" or "team" or "friends" or "invitations" or "records" or "result" or "store" or "ranking") ||
            !request.Equals(new GetDragonLegendViewRequest { View = request.View }))
            throw Reject(ResultCode.BadPayload, "无效的龙神传说页面。");

        lock (_mutations)
        {
            var at = RequireSettledWeek();
            if (request.View is not ("store" or "ranking"))
                AdvanceInternal(at, match: false);

            if (request.View == "store")
            {
                var shopState = _registry.CrossStore.ReadSection(static cross => cross.DragonLegend)
                    ?? throw new InvalidDataException("CrossDragonLegend is not activated.");
                var store = _registry.RequireZone(callerZoneId).Store;
                return store.ReadUnsettledProjection(home => new GetDragonLegendViewResponse
                {
                    ProjectionJson = JsonBytes(ShopProjection(shopState, home, id, at))
                });
            }

            var week = DragonLegendService.BusinessWeek(DateTimeOffset.FromUnixTimeMilliseconds(at));
            var prior = _viewRanks;
            var capture = _registry.CrossStore.ReadProjection(cross =>
            {
                if (prior is not null && prior.CrossIdentity == cross.CrossStoreIdentity &&
                    prior.Signature == cross.Signature && prior.Week == week)
                    return (cross.CrossStoreIdentity, cross.Signature, State: (byte[]?)null);

                var state = cross.DragonLegend ?? throw new InvalidDataException("CrossDragonLegend is not activated.");
                // Pair exact detached bytes and authority before releasing the cross lock.
                return (cross.CrossStoreIdentity, cross.Signature, State: JsonSerializer.SerializeToUtf8Bytes(state));
            });
            var source = capture.State is { } bytes
                ? _viewRanks = new(capture.CrossStoreIdentity, capture.Signature, week,
                    JsonSerializer.Deserialize<CrossDragonLegendState>(bytes)!, prior)
                : prior!;
            var crossState = source.State;
            HashSet<uint>? homes = null;
            HashSet<ulong> connected;
            if (request.View == "ranking") connected = ViewPresence();
            else
            {
                var visible = PotentialViewRoles(crossState, id, at);
                var friends = request.View == "friends";
                connected = friends ? ViewPresence() : visible.Where(IsPlayerOnline).ToHashSet();
                homes = [callerZoneId];
                if (friends)
                    foreach (var role in connected)
                        if (CrossRoleKey.TryDecode(role, out var onlineZone, out _, out _)) homes.Add(onlineZone);

                RankRow? lastVisible = null;
                foreach (var role in visible)
                {
                    if (CrossRoleKey.TryDecode(role, out var roleZone, out _, out _)) homes.Add(roleZone);
                    NotePlayerRank(role);
                }
                if (friends)
                {
                    // Same-home friends may appear even when they are offline.
                    if (source.Bounds.TryGetValue(callerZoneId, out var local)) NoteRank(local.Last);
                    foreach (var role in connected) NotePlayerRank(role);
                }

                if (lastVisible is { } cutoff)
                    foreach (var (home, bounds) in source.Bounds)
                        if (bounds.First.CompareTo(cutoff) <= 0) homes.Add(home);

                void NotePlayerRank(ulong role)
                {
                    if (crossState.Players.GetValueOrDefault(role) is { } player && player.Week == week && player.Honor > 0)
                        NoteRank(new RankRow(role, player.Honor, player.HonorUpdatedAtMs));
                }

                void NoteRank(RankRow row)
                {
                    if (lastVisible is not { } last || row.CompareTo(last) > 0) lastVisible = row;
                }
            }

            var zones = _registry.Zones.Where(zone => homes is null || homes.Contains(zone.Entry.ZoneId))
                .OrderBy(zone => zone.Entry.ZoneId).ToArray();
            bool ranking = request.View == "ranking";
            var zoneReads = new Dictionary<uint, SaveData>(zones.Length);
            var versions = new (uint Zone, object Version)[zones.Length];
            var homeRanks = new HomeRankRows[zones.Length];
            var coldInputs = new RankRow[]?[zones.Length];
            var projection = ReadLocked(0, deferColdSort: true);
            zoneReads.Clear();
            if (projection is null)
            {
                // Sort detached rows outside all home gates, then check the exact roots before serving.
                for (int i = 0; i < coldInputs.Length; i++)
                    if (coldInputs[i] is { } inputs) StoreHomeRanks(i, inputs);
                if (ranking) StoreFullRanks();
                projection = ReadLocked(0, deferColdSort: false);
            }
            return new GetDragonLegendViewResponse { ProjectionJson = JsonBytes(projection!) };

            void StoreHomeRanks(int index, RankRow[] rows) =>
                source.Homes[versions[index].Zone] = homeRanks[index] = new HomeRankRows(versions[index].Version, rows);

            ViewRankSlice StoreFullRanks() => source.AllHomes =
                new ViewRankSlice(versions.ToArray(), homeRanks.SelectMany(home => home.Rows).ToArray());

            object? ReadLocked(int index, bool deferColdSort)
            {
                if (index == zones.Length)
                {
                    bool captured = false;
                    for (int i = 0; i < versions.Length; i++)
                    {
                        var (zoneId, version) = versions[i];
                        if (source.Homes.TryGetValue(zoneId, out var home) && ReferenceEquals(home.Version, version))
                        {
                            homeRanks[i] = home;
                            continue;
                        }

                        var inputs = RankedHomeRoles(crossState, zoneReads[zoneId], week).ToArray();
                        if (deferColdSort)
                        {
                            coldInputs[i] = inputs;
                            captured = true;
                        }
                        // A concurrent publication overtook the detached sort; derive once from the locked roots.
                        else StoreHomeRanks(i, inputs);
                    }

                    var ranks = source.AllHomes;
                    bool needsFull = ranking && (ranks is null || !ranks.Versions.AsSpan().SequenceEqual(versions));
                    if (deferColdSort && (captured || needsFull)) return null;

                    return ranking
                        ? RankingProjection(crossState, zoneReads, callerZoneId, id, at, connected, needsFull ? StoreFullRanks() : ranks!)
                        : Project(crossState, zoneReads, callerZoneId, id, request.View, at, connected, homeRanks);
                }

                // Borrow committed homes under the same ZoneId order used by cross-batch publishing.
                var zone = zones[index];
                return zone.Store.ReadUnsettledProjection((data, version) =>
                {
                    zoneReads.Add(zone.Entry.ZoneId, data);
                    versions[index] = (zone.Entry.ZoneId, version);
                    return ReadLocked(index + 1, deferColdSort);
                });
            }
        }
    }

    private static HashSet<ulong> PotentialViewRoles(CrossDragonLegendState state, ulong id, long at)
    {
        var visible = new HashSet<ulong> { id };
        var team = FindTeam(state, id).Value;
        if (team is not null) visible.UnionWith(team.Members.Keys);
        foreach (var invite in state.Invites.Values)
            if (invite.Target == id && !Expired(invite, at) && state.Teams.TryGetValue(invite.TeamId, out var invitingTeam) &&
                invitingTeam.Members.Count < TeamSize && invitingTeam.Queue is null)
                visible.Add(invitingTeam.Leader);
        return visible;
    }

    public ExecuteDragonLegendResponse Execute(uint callerZoneId, ulong id, ExecuteDragonLegendRequest request)
    {
        var expected = DragonLegendService.ValidateRequestStatic(request);
        var raw = request.ToByteArray();
        var rawHash = FormationReceiptPolicy.Hash(raw);
        var crossOpKey = $"dragon/{id}/{Convert.ToHexString(request.OperationId.Span)}";

        lock (_mutations)
        {
            var at = RequireSettledWeek();
            if (request.Action is not ("buy-attempt" or "buy-store-item" or "claim-result"))
                AdvanceInternal(at, match: false);

            var crossRead = _registry.CrossStore.Read();
            var preState = crossRead.DragonLegend ?? throw new InvalidDataException("CrossDragonLegend is not activated.");
            var preZones = CaptureAllZoneReads();
            _ = DragonLegendService.EligibleRoleStatic(preZones[callerZoneId], id);

            if (crossRead.Operations.TryGetValue(crossOpKey, out var priorOp))
            {
                using var doc = JsonDocument.Parse(priorOp.Payload);
                if (doc.RootElement.GetProperty("request_sha256").GetString() != rawHash)
                    throw Reject(ResultCode.RequestConflict, "龙神传说操作 ID 已被其他参数使用。");
                if (expected.TeamId != 0) _ = ScopedTeam(preState, id, expected);
                if (request.Action == "claim-result")
                {
                    var claimRes = ReadBattleAction(preState, preZones, callerZoneId, id, request, at, ConnectedAllZones());
                    claimRes.Replayed = true;
                    return claimRes;
                }
                if (doc.RootElement.TryGetProperty("response_base64", out var respProp) && respProp.GetString() is { Length: > 0 } b64)
                {
                    var saved = ExecuteDragonLegendResponse.Parser.ParseFrom(Convert.FromBase64String(b64));
                    saved.Replayed = true;
                    return saved;
                }
                return BuildActionReply(preState, preZones, callerZoneId, id, request, at, ConnectedAllZones(), null, replayed: true);
            }

            if (request.Action is "buy-attempt" or "buy-store-item")
                return ExecuteEconomyAction(callerZoneId, id, request, raw, rawHash, crossOpKey);

            var admittedOnline = ConnectedAllZones();
            CheckAdmission(preState, preZones, callerZoneId, id, request, expected, admittedOnline, at);

            var pushedPeers = new HashSet<ulong>();
            var needMatchAfter = false;

            var homeTargets = request.Action is "mute-invitations" or "confirm-result"
                ? new[] { (callerZoneId, _registry.RequireZone(callerZoneId).Store) } : [];
            _registry.CrossStore.CommitWithZones(homeTargets, (working, homes) =>
            {
                var state = working.DragonLegend!;
                var commitAt = _clock.GetUtcNow().ToUnixTimeMilliseconds();
                if (commitAt < state.ObservedAtMs)
                    throw new InvalidDataException("CrossDragonLegend clock predates durable observation.");

                var seq = checked(state.Sequence + 1);
                var watermark = state.NextChatSequence - 1;
                var connected = admittedOnline;
                var zones = preZones.ToDictionary(z => z.Key,
                    z => homes.TryGetValue(z.Key, out var home) ? home : z.Value);

                ApplyCrossRoomAction(state, zones, callerZoneId, id, request, expected, seq, commitAt, watermark, connected, pushedPeers);
                if (request.Action == "start-battle" && EligibleQueues(state, zones, connected).Take(2).Count() == 2)
                    needMatchAfter = true;

                state.Sequence = seq;
                state.ObservedAtMs = commitAt;
                var opPayload = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    schema = "cross-dragon-op-v1",
                    sequence = seq,
                    actor = id,
                    actor_zone = callerZoneId,
                    action = request.Action,
                    request_sha256 = rawHash,
                    request_base64 = Convert.ToBase64String(raw)
                });
                var crossOp = _registry.CrossStore.RecordOperation(working, crossOpKey, MirrorFeature, Version, commitAt, opPayload);
                if (homes.TryGetValue(callerZoneId, out var home) &&
                    (request.Action != "confirm-result" || HomePlayer(home, id)?.Pending == request.TargetId))
                {
                    var accountBytes = JsonSerializer.SerializeToUtf8Bytes(WorldService.RequireAccount(home, id));
                    var fact = new CrossDragonLegendMirrorReceipt(request.Action, seq, commitAt, 0, 0, 0, null, null, 0, 0, Request: raw);
                    WritePersonalMirror(home, callerZoneId, id, crossOp, fact, accountBytes, accountBytes, raw);
                }
                return true;
            });

            CrossDragonLegendBattleFact? matchedBattle = null;
            if (needMatchAfter)
                matchedBattle = TryRunCrossMatch(pushedPeers);

            foreach (var peer in pushedPeers)
            {
                if (peer != id)
                    _registry.Sessions.EnqueuePush(peer, 204, []);
            }

            var finalState = _registry.CrossStore.Read().DragonLegend!;
            var finalZones = CaptureAllZoneReads();
            var finalConnected = ConnectedAllZones();
            var replyAt = _clock.GetUtcNow().ToUnixTimeMilliseconds();

            if (request.Action == "claim-result")
                return ReadBattleAction(finalState, finalZones, callerZoneId, id, request, replyAt, finalConnected);

            return BuildActionReply(finalState, finalZones, callerZoneId, id, request, replyAt, finalConnected, matchedBattle, replayed: false);
        }
    }

    // ========================================================================
    // Channel 4 Cross-Zone Team Chat (133 SendChatMessage / 252 GetChatHistory)
    // ========================================================================

    public SendChatMessageResponse SendTeamChat(uint callerZoneId, ulong id, SendChatMessageRequest request)
    {
        var teamExp = DragonLegendService.ValidateTeamChatSendStatic(request);
        var raw = request.ToByteArray();
        var rawHash = FormationReceiptPolicy.Hash(raw);
        var crossOpKey = $"dragon-chat/{id}/{Convert.ToHexString(request.MessageId.Span)}";

        lock (_mutations)
        {
            AdvanceInternal(_clock.GetUtcNow().ToUnixTimeMilliseconds(), match: true);
            var priorPayload = _registry.CrossStore.ReadProjection(cross =>
            {
                RequireChatMembership(cross.DragonLegend ?? throw Reject((ResultCode)205, "Team chat requires activated CrossDragonLegend."), id, teamExp);
                return cross.Operations.TryGetValue(crossOpKey, out var prior) ? prior.Payload.ToArray() : null;
            });
            if (priorPayload is not null)
            {
                using var doc = JsonDocument.Parse(priorPayload);
                if (doc.RootElement.GetProperty("request_sha256").GetString() != rawHash)
                    throw Reject(ResultCode.RequestConflict, "Chat message_id is already committed with different exact parameters.");
                var savedResp = Convert.FromBase64String(doc.RootElement.GetProperty("response_base64").GetString()!);
                return SendChatMessageResponse.Parser.ParseFrom(savedResp);
            }

            SendChatMessageResponse response = null!;
            ChatMessage builtMessage = null!;
            Dictionary<ulong, ulong> recipientGenerations = [];

            _registry.CrossStore.Commit(working =>
            {
                var state = working.DragonLegend ?? throw Reject((ResultCode)205, "Team chat requires activated CrossDragonLegend.");
                var now = _clock.GetUtcNow();
                var at = now.ToUnixTimeMilliseconds();
                if (at < state.ObservedAtMs)
                    throw new InvalidDataException("Cross team chat clock moved behind durable observation.");

                RequireChatMembership(state, id, teamExp);
                var team = state.Teams[teamExp.TeamId];

                IndexCommittedTeamChat(state);
                if (_teamChatIds.Contains(request.MessageId))
                    throw Reject(ResultCode.RequestConflict, "Chat message_id was already accepted from another sender.");

                var callerZone = _registry.RequireZone(callerZoneId);
                var (speaker, prevAt) = callerZone.Store.ReadUnsettledProjection(homeData =>
                {
                    var actor = WorldService.RequireAccount(homeData, id);
                    var world = WorldService.ReadSavedWorld(actor);
                    if (world.Profile.Baseline.Role.Level < ChatService.MinimumLevel)
                        throw Reject((ResultCode)203, "Chat requires player level 20.");

                    var prevHome = homeData.Chat?.Messages.LastOrDefault(m => m.AccountId == id) is { } hm
                        ? checked((long)ChatMessage.Parser.ParseFrom(hm.Message).SentAtMs) : 0L;
                    var previous = Math.Max(_teamChatLatestBySender.GetValueOrDefault(id), prevHome);
                    if (previous != 0 && at - previous < 5000)
                        throw Reject((ResultCode)208, "All chat channels share a five-second successful-send interval.");

                    var summary = callerZone.Worlds.Friends.Summary(homeData, id);
                    summary.PlayerId = id;
                    summary.TitleId = actor.Titles is { } title ? TitleService.Project(title, now).ActiveTitleId : world.Title.Baseline.ActiveTitleId;
                    foreach (var (memberId, member) in team.Members)
                        if (CrossRoleKey.Decode(memberId).ZoneId != callerZoneId ||
                            !DragonLegendService.IsBlockedStatic(homeData.FriendEnergy?.Blocks, id, memberId))
                            recipientGenerations[memberId] = member.Generation;
                    return (summary, previous);
                });

                var msgSeq = state.NextChatSequence;
                builtMessage = new ChatMessage
                {
                    MessageId = request.MessageId,
                    Channel = ChatChannel.Team,
                    Text = request.Text,
                    Sequence = msgSeq,
                    SentAtMs = checked((ulong)at),
                    TeamId = teamExp.TeamId.ToString(CultureInfo.InvariantCulture),
                    Speaker = new ChatIdentity
                    {
                        PlayerId = speaker.PlayerId,
                        Name = speaker.Name,
                        AvatarId = speaker.AvatarId,
                        AvatarFrameId = speaker.AvatarFrameId,
                        Quality = speaker.Quality,
                        VipLevel = speaker.VipLevel,
                        TitleId = speaker.TitleId
                    }
                };
                response = DragonTeamChatProtocol.Bind(new SendChatMessageResponse
                {
                    MessageId = request.MessageId,
                    AcceptedAtMs = checked((ulong)at)
                }, teamExp);

                var msgRecord = new CrossDragonTeamChatMessage(
                    msgSeq, id, callerZoneId, teamExp.TeamId, teamExp.MembershipGeneration,
                    at, prevAt, raw, response.ToByteArray(), builtMessage.ToByteArray(), speaker.ToByteArray());

                state.TeamChatMessages.Add(msgRecord);
                state.NextChatSequence = checked(msgSeq + 1);
                state.ObservedAtMs = at;

                var opPayload = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    schema = "cross-dragon-chat-v1",
                    sequence = msgSeq,
                    sender = id,
                    sender_zone = callerZoneId,
                    team_id = teamExp.TeamId,
                    generation = teamExp.MembershipGeneration,
                    request_sha256 = rawHash,
                    response_base64 = Convert.ToBase64String(response.ToByteArray())
                });
                _registry.CrossStore.RecordOperation(working, crossOpKey, MirrorFeature, Version, at, opPayload);
                return true;
            });

            // Push 134 immediately to all online team members across all zones (including sender so local UI cursor updates cleanly)
            foreach (var (memberId, gen) in recipientGenerations)
            {
                var batch = new ChatMessageBatchPush();
                batch.Messages.Add(builtMessage);
                var bound = DragonTeamChatProtocol.Bind(batch, new DragonTeamChatExpectation(teamExp.TeamId, gen));
                _registry.Sessions.EnqueuePush(memberId, 134, bound.ToByteArray());
            }

            return response;
        }
    }

    // Only this service appends team chat, under _mutations; never index the message being written.
    private void IndexCommittedTeamChat(CrossDragonLegendState state)
    {
        if (_teamChatIndexed > state.TeamChatMessages.Count)
            throw new InvalidDataException("Committed cross team chat history moved backwards.");
        for (; _teamChatIndexed < state.TeamChatMessages.Count; _teamChatIndexed++)
        {
            var entry = state.TeamChatMessages[_teamChatIndexed];
            _teamChatIds.Add(ChatMessage.Parser.ParseFrom(entry.Message).MessageId);
            _teamChatLatestBySender[entry.SenderCrossId] = entry.AtMs;
        }
    }

    public GetChatHistoryResponse GetTeamChatHistory(uint callerZoneId, ulong id, GetChatHistoryRequest request)
    {
        var teamExp = DragonLegendService.ValidateTeamChatHistoryStatic(request);
        lock (_mutations)
        {
            AdvanceInternal(_clock.GetUtcNow().ToUnixTimeMilliseconds(), match: true);
            var cross = _registry.CrossStore.Read();
            var state = cross.DragonLegend ?? throw Reject((ResultCode)205, "Team chat requires activated CrossDragonLegend.");
            var homeData = _registry.RequireZone(callerZoneId).Store.Read();
            var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(homeData, id));
            if (world.Profile.Baseline.Role.Level < ChatService.MinimumLevel)
                throw Reject((ResultCode)203, "Chat requires player level 20.");

            var membership = RequireChatMembership(state, id, teamExp);

            var visible = state.TeamChatMessages.Where(m =>
                m.TeamId == teamExp.TeamId &&
                m.Sequence > membership.JoinedAfterChatSequence &&
                (m.SenderZoneId != callerZoneId || !DragonLegendService.IsBlockedStatic(homeData.FriendEnergy?.Blocks, m.SenderCrossId, id)));

            var rows = request.AfterSequence == 0
                ? visible.TakeLast(checked((int)request.Limit)).ToArray()
                : visible.Where(m => m.Sequence > request.AfterSequence).Take(checked((int)request.Limit)).ToArray();

            var messages = rows.Select(r => ChatMessage.Parser.ParseFrom(r.Message)).ToArray();
            var response = new GetChatHistoryResponse
            {
                Messages = { messages },
                NextSequence = messages.Length == 0 ? request.AfterSequence : messages[^1].Sequence
            };
            return DragonTeamChatProtocol.Bind(response, teamExp);
        }
    }

    private static DragonLegendMembership RequireChatMembership(CrossDragonLegendState state, ulong id, DragonTeamChatExpectation expectation)
    {
        if (!state.Teams.TryGetValue(expectation.TeamId, out var team) ||
            !team.Members.TryGetValue(id, out var member) || member.Generation != expectation.MembershipGeneration ||
            !state.Memberships.TryGetValue(member.Generation, out var membership) || membership.LeftAtMs is not null)
            throw Reject(ResultCode.RequestConflict, "Dragon team membership changed. Read the current room before using its chat.");
        return membership;
    }

    // ========================================================================
    // Internal Match, Economy, Room & Projection Logic
    // ========================================================================

    private void AdvanceInternal(long at, bool match)
    {
        var pre = _registry.CrossStore.ReadWhen(cross => cross.DragonLegend is { } state &&
            (state.Teams.Values.Any(team => Due(team, at)) || state.Invites.Values.Any(invite => Expired(invite, at)) ||
             match && (HasLiveQueuePair(state, at) || HasDueBotFill(state, at))))?.DragonLegend;
        if (pre is null) return;
        var anyTimeout = pre.Teams.Values.Any(t => Due(t, at)) || pre.Invites.Values.Any(inv => Expired(inv, at));
        var canMatch = false;
        if (match && HasLiveQueuePair(pre, at))
        {
            var connected = ConnectedAllZones();
            canMatch = EligibleQueues(pre, CaptureAllZoneReads(), connected).Where(q => at < q.Value.Queue!.ExpiresAtMs).Take(2).Count() == 2;
        }
        var canBotFill = match && HasDueBotFill(pre, at);
        if (!anyTimeout && !canMatch && !canBotFill) return;

        var pushed = new HashSet<ulong>();
        if (anyTimeout)
        {
            _registry.CrossStore.Commit(working =>
            {
                var state = working.DragonLegend!;
                var commitAt = Math.Max(at, state.ObservedAtMs);
                var watermark = state.NextChatSequence - 1;
                AdvanceRooms(state, commitAt, watermark, pushed);
                state.ObservedAtMs = commitAt;
                return true;
            });
        }

        if (match)
        {
            // Real full teams pair first; only then may one due queue receive robots.
            _ = TryRunCrossMatch(pushed);
            if (canBotFill)
                _ = TryRunCrossBotFill(pushed);
        }

        foreach (var p in pushed)
            _registry.Sessions.EnqueuePush(p, 204, []);
    }

    private CrossDragonLegendBattleFact? TryRunCrossMatch(HashSet<ulong> pushedPeers) => RunCrossBattle(pushedPeers, robots: false);

    // F29: after real pairs, the earliest due queue fights a frozen robot fill (DL-bot-fill-local-v1).
    private CrossDragonLegendBattleFact? TryRunCrossBotFill(HashSet<ulong> pushedPeers) => RunCrossBattle(pushedPeers, robots: true);

    private static bool HasDueBotFill(CrossDragonLegendState state, long at) =>
        state.BotFill is { } activation && at >= activation.AtMs && state.Teams.Values.Any(team => DragonLegendBotFill.Due(team, at));

    private static KeyValuePair<uint, DragonLegendTeamRecord>[] SelectCrossBattle(CrossDragonLegendState state,
        IReadOnlyDictionary<uint, SaveData> zones, HashSet<ulong> connected, long at, bool robots)
    {
        if (!robots)
        {
            var pair = EligibleQueues(state, zones, connected).Where(r => at < r.Value.Queue!.ExpiresAtMs).Take(2).ToArray();
            return pair.Length == 2 ? pair : [];
        }
        if (state.BotFill is not { } activation || at < activation.AtMs) return [];
        var now = DateTimeOffset.FromUnixTimeMilliseconds(at);
        foreach (var candidate in state.Teams.Where(p => p.Value.Queue is not null)
                     .OrderBy(p => p.Value.Queue!.EnqueuedAtMs).ThenBy(p => p.Key))
        {
            var team = candidate.Value;
            if (DragonLegendBotFill.Due(team, at) && team.Members.Keys.All(connected.Contains) && CanMatch(zones, team) &&
                team.Members.Keys.All(pid => Remaining(HomePlayer(zones[CrossRoleKey.Decode(pid).ZoneId], pid), now) > 0))
                return [candidate];
        }
        return [];
    }

    private static CrossDragonLegendBattleSeat BotSeat(DragonLegendBattleRole role) => new(0, DragonLegendBotFill.ZoneName, "", role);

    private sealed class MatchSelectionChangedException : Exception { }

    private CrossDragonLegendBattleFact? RunCrossBattle(HashSet<ulong> pushedPeers, bool robots)
    {
        var snap = _registry.CrossStore.Read().DragonLegend;
        if (snap is null) return null;
        var nowMs = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (robots ? !HasDueBotFill(snap, nowMs) : !HasLiveQueuePair(snap, nowMs)) return null;
        var connected = ConnectedAllZones();
        var zoneReads = CaptureAllZoneReads();
        var selected = SelectCrossBattle(snap, zoneReads, connected, nowMs, robots);
        if (selected.Length == 0) return null;

        var allParticipantZoneIds = selected
            .SelectMany(p => p.Value.Members.Keys)
            .Select(pid => CrossRoleKey.Decode(pid).ZoneId)
            .Distinct()
            .Order()
            .ToArray();

        var zoneTargets = allParticipantZoneIds
            .Select(zId => (zId, _registry.RequireZone(zId).Store))
            .ToArray();

        CrossDragonLegendBattleFact? created = null;

        try { _registry.CrossStore.CommitWithZones(zoneTargets, CommitMatch); }
        catch (MatchSelectionChangedException) { return null; }
        return created;

        bool CommitMatch(CrossSaveData working, IReadOnlyDictionary<uint, SaveData> lockedZones)
        {
            var state = working.DragonLegend!;
            var commitNow = _clock.GetUtcNow();
            var at = commitNow.ToUnixTimeMilliseconds();
            if (at < state.ObservedAtMs)
                throw new InvalidDataException("CrossDragonLegend match clock moved behind durable observation.");
            var week = DragonLegendService.BusinessWeek(commitNow);
            if (week < state.NextWeek)
                throw new InvalidDataException("CrossDragonLegend match clock is behind an already settled week.");
            if (week > state.NextWeek)
                throw new MatchSelectionChangedException();

            var fullZones = zoneReads.ToDictionary(z => z.Key,
                z => lockedZones.TryGetValue(z.Key, out var home) ? home : z.Value);
            var live = SelectCrossBattle(state, fullZones, connected, at, robots);
            if (live.Length != selected.Length || !live.Select(p => p.Key).SequenceEqual(selected.Select(p => p.Key)))
                // Returning false would still publish every prepared zone draft.
                throw new MatchSelectionChangedException();

            var seq = checked(state.Sequence + 1);
            // Build full read map for rankings/bonuses (lockedZones overrides read snapshots)

            var firstBonus = ComputeTeamBonusLive(fullZones, live[0].Value, at);
            var secondBonus = robots ? null : ComputeTeamBonusLive(fullZones, live[1].Value, at);

            // These zones are already locked by CommitWithZones, and no paid ledger has changed in the drafts.
            var equipmentKeys = live.SelectMany(row => row.Value.Members.Keys)
                .GroupBy(id => CrossRoleKey.Decode(id).ZoneId)
                .SelectMany(group => _registry.RequireZone(group.Key).Dungeon.ReadHomeBattleEquipmentKeys(group))
                .ToDictionary(pair => pair.Key, pair => pair.Value);
            var sourceInputs = lockedZones.ToDictionary(row => row.Key, row => new SoulCoreBattleRoleInputs.BeforeCurrentAction(row.Value));

            CrossDragonLegendBattleSeat[] FreezeTeam(DragonLegendTeamRecord team)
            {
                return team.Members.OrderBy(r => r.Value.Position).Select(r =>
                {
                    var pid = r.Key;
                    var (zId, _, _) = CrossRoleKey.Decode(pid);
                    var zRuntime = _registry.RequireZone(zId);
                    var zData = lockedZones[zId];
                    var account = WorldService.RequireAccount(zData, pid);
                    var world = DragonLegendService.EligibleRoleStatic(zData, pid);
                    if (account.ObservedWorldInteractionAtMs > (ulong)at || world.Ready.ServerTimeMs > (ulong)at)
                        throw new InvalidDataException($"CrossDragonLegend match predates participant {pid} durable observation.");

                    var actors = zRuntime.Dungeon.PrepareCurrentBattlePlayersWithEquipmentKeys(zData, account,
                        world.Clone(), commitNow, equipmentKeys[pid], dressPvp: true);
                    var rankEntry = FrozenRank(state, week, pid);
                    var dlTitleDef = DragonLegendTitleRules.Resolve(rankEntry.Honor, rankEntry.Rank);
                    var dlTitle = new DragonLegendFighterTitle(
                        DragonLegendService.TitleVersion, week, pid, rankEntry.Honor, rankEntry.Rank,
                        dlTitleDef.Id, dlTitleDef.DamageAddPpm, dlTitleDef.DamageReducePpm);

                    GroupDupFighterTitle? gdTitle = null;
                    if (zData.GroupDupTitleActivation is not null && zData.GroupDup is { } gdState)
                    {
                        var gdRanked = GroupDupService.CurrentRanks(zData, gdState, commitNow);
                        var gdRank = GroupDupRankRules.RankOf(gdRanked, pid);
                        var gdScore = gdRank == 0 ? 0UL : gdRanked[gdRank - 1].Score;
                        var gdDef = GroupDupTitleRules.Resolve(gdScore, gdRank);
                        gdTitle = new GroupDupFighterTitle(GroupDupTitleService.Version, GroupDupService.BusinessWeek(commitNow),
                            pid, gdScore, gdRank, gdDef.Id, gdDef.DamageAddPpm, gdDef.DamageReducePpm);
                    }

                    var fighter = new DragonLegendFighter(
                        pid, r.Value.Generation, r.Value.Position,
                        DungeonBattleSimulation.CaptureActors(actors).ToArray(),
                        dlTitle, gdTitle);

                    var playerRec = HomePlayer(zData, pid);
                    var rem = Remaining(playerRec, commitNow);
                    var role = new DragonLegendBattleRole(
                        fighter,
                        DragonLegendService.BattleAccountStatic(account),
                        sourceInputs[zId].Capture(account),
                        "",
                        rem,
                        0,
                        0);
                    return new CrossDragonLegendBattleSeat(zId, zRuntime.Summary.Name, GuildService.CurrentGuildName(zData, pid), role);
                }).ToArray();
            }

            CrossDragonLegendBattleSeat[] firstPre;
            CrossDragonLegendBattleSeat[] secondPre;
            if (!robots)
            {
                firstPre = FreezeTeam(live[0].Value);
                secondPre = FreezeTeam(live[1].Value);
            }
            else
            {
                var humans = FreezeTeam(live[0].Value);
                var (own, opponents) = DragonLegendBotFill.Fill(DragonLegendBotFill.Arena(_catalogRoot), seq,
                    humans.Select(s => s.Role).ToArray(), DragonLegendBotFill.RealPower);
                firstPre = own.Select(role => role.Bot is null
                    ? humans.Single(s => s.Role.Fighter.AccountId == role.Fighter.AccountId) : BotSeat(role)).ToArray();
                secondPre = opponents.Select(BotSeat).ToArray();
            }

            var fight = DragonLegendBattleRules.Play(
                seq,
                firstPre.Select(s => s.Role.Fighter).ToArray(),
                secondPre.Select(s => s.Role.Fighter).ToArray(),
                _draw);

            var (mvpIds, mvpNames) = DragonLegendService.ComputeMatchMvpsStatic(
                firstPre.Select(s => s.Role).ToArray(),
                secondPre.Select(s => s.Role).ToArray(),
                fight);

            var beforeAccounts = new Dictionary<ulong, byte[]>();
            foreach (var seat in firstPre.Concat(secondPre).Where(s => s.Role.Bot is null))
            {
                var acc = WorldService.RequireAccount(lockedZones[seat.ZoneId], seat.Role.Fighter.AccountId);
                beforeAccounts[seat.Role.Fighter.AccountId] = JsonSerializer.SerializeToUtf8Bytes(acc);
            }

            CrossDragonLegendBattleSeat[] GrantSide(CrossDragonLegendBattleSeat[] seats, bool won, DragonLegendTeamBonusSummary bonusSummary)
            {
                return seats.Select(seat =>
                {
                    if (seat.Role.Bot is not null) return seat;
                    var pid = seat.Role.Fighter.AccountId;
                    var sb = bonusSummary.ByMember[pid];
                    var (rawBase, windowBase, bonusAward, totalAward) = DragonLegendBattleRules.PointAwardWithTeamBonus(
                        won, seat.Role.BeforeAttempts, commitNow, bonusSummary.TotalBonusPercent);
                    var bonusFact = new DragonLegendMemberBonusFact(
                        sb.ExpBits, sb.ExpBuff, sb.ActiveBonus, sb.FriendBonus, sb.GuildBonus,
                        sb.DailyScore, bonusSummary.LeaderId, sb.MemberGuildId, bonusSummary.LeaderGuildId,
                        windowBase, bonusAward, mvpIds.Contains(pid));

                    var zData = lockedZones[seat.ZoneId];
                    var account = WorldService.RequireAccount(zData, pid);
                    if (totalAward != 0)
                    {
                        var world = WorldService.ReadSavedWorld(account);
                        var grant = new ResourceRewardSummary { RewardType = DragonPoints, Quantity = totalAward };
                        _rewards.Value.Validate([grant]);
                        _rewards.Value.Grant(account, world, commitNow, [grant]);
                        account.World = world.ToByteArray();
                    }
                    account.ObservedWorldInteractionAtMs = checked((ulong)at);
                    var updatedRole = seat.Role with
                    {
                        BaseAward = rawBase,
                        Award = totalAward,
                        AfterWorldSha256 = FormationReceiptPolicy.Hash(account.World!),
                        Bonus = bonusFact
                    };
                    return seat with { Role = updatedRole };
                }).ToArray();
            }

            var firstGranted = GrantSide(firstPre, fight.FirstWon, firstBonus);
            var secondGranted = robots ? secondPre : GrantSide(secondPre, !fight.FirstWon, secondBonus!);
            var battleId = seq.ToString(CultureInfo.InvariantCulture);
            var crossMatchOpKey = $"dragon-match/{battleId}";

            var opPayload = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = "cross-dragon-match-v1",
                battle_id = battleId,
                sequence = seq,
                at_ms = at,
                first_team = live[0].Key,
                second_team = robots ? 0u : live[1].Key,
                first_won = fight.FirstWon,
                first_bonus_pct = firstBonus.TotalBonusPercent,
                second_bonus_pct = secondBonus?.TotalBonusPercent ?? 0u,
                awards = firstGranted.Concat(secondGranted).Where(s => s.Role.Bot is null).Select(s => new
                {
                    player_id = s.Role.Fighter.AccountId,
                    zone_id = s.ZoneId,
                    award = s.Role.Award,
                    after_world_sha256 = s.Role.AfterWorldSha256
                }).ToArray()
            });
            var crossOp = _registry.CrossStore.RecordOperation(working, crossMatchOpKey, MirrorFeature, Version, at, opPayload);

            var mirrorKeys = new Dictionary<ulong, string>();
            foreach (var seat in firstGranted.Concat(secondGranted).Where(s => s.Role.Bot is null))
            {
                var pid = seat.Role.Fighter.AccountId;
                var zData = lockedZones[seat.ZoneId];
                var acc = WorldService.RequireAccount(zData, pid);
                var afterBytes = JsonSerializer.SerializeToUtf8Bytes(acc);
                var fact = new CrossDragonLegendMirrorReceipt(
                    "battle-award", seq, at, 0, seat.Role.Award, 0, null, DayText(week), 0, seat.Role.Award,
                    BattleId: battleId, BeforeAttempts: seat.Role.BeforeAttempts);
                mirrorKeys[pid] = WritePersonalMirror(zData, seat.ZoneId, pid, crossOp, fact, beforeAccounts[pid], afterBytes,
                    Encoding.UTF8.GetBytes(battleId));
                pushedPeers.Add(pid);
            }

            created = new CrossDragonLegendBattleFact(
                battleId, seq, at,
                live[0].Key, robots ? 0u : live[1].Key,
                live[0].Value.Leader, robots ? secondGranted[0].Role.Fighter.AccountId : live[1].Value.Leader,
                live[0].Value.Queue!.Id, robots ? "" : live[1].Value.Queue!.Id,
                firstGranted, secondGranted, fight,
                DragonLegendService.BonusRuleVersion,
                firstBonus.TotalBonusPercent, secondBonus?.TotalBonusPercent ?? 0u,
                mvpNames, mirrorKeys,
                robots ? DragonLegendBotFill.Version : null);

            ApplyCrossMatchToState(state, created, commitNow);
            state.Sequence = seq;
            state.ObservedAtMs = at;
            return true;
        }
    }

    private void ApplyCrossMatchToState(CrossDragonLegendState state, CrossDragonLegendBattleFact battle, DateTimeOffset now)
    {
        UpdateSide(battle.FirstTeamId, battle.First, battle.Fight.FirstWon);
        if (battle.BotFillRuleVersion is null)
            UpdateSide(battle.SecondTeamId, battle.Second, !battle.Fight.FirstWon);
        state.Battles.Add(battle.Id, battle);

        void UpdateSide(uint teamId, CrossDragonLegendBattleSeat[] seats, bool won)
        {
            var team = state.Teams[teamId];
            // F29 robot seats never create player records, honor, wins or recent battles.
            foreach (var seat in seats.Where(s => s.Role.Bot is null))
            {
                var pid = seat.Role.Fighter.AccountId;
                if (!state.Players.TryGetValue(pid, out var player))
                {
                    player = new CrossDragonLegendPlayerRecord { ZoneId = seat.ZoneId };
                    state.Players.Add(pid, player);
                }
                player.ZoneId = seat.ZoneId;
                var week = DragonLegendService.BusinessWeek(now);
                var prevHonor = player.Week == week ? player.Honor : 0u;
                var nextHonor = checked(prevHonor + seat.Role.Award);
                if (seat.Role.Award > 0 || player.Week != week)
                    player.HonorUpdatedAtMs = seat.Role.Award > 0 ? battle.AtMs : 0;
                player.Honor = nextHonor;
                player.Week = week;
                if (won) player.Wins = checked(player.Wins + 1);
                else player.Losses = checked(player.Losses + 1);
                player.Recent.Insert(0, battle.Id);
                if (player.Recent.Count > 5) player.Recent.RemoveAt(5);
            }
            ClearReadiness(team);
            team.UpdatedAtMs = battle.AtMs;
        }
    }

    private ExecuteDragonLegendResponse ExecuteEconomyAction(
        uint callerZoneId,
        ulong id,
        ExecuteDragonLegendRequest request,
        byte[] raw,
        string rawHash,
        string crossOpKey)
    {
        var callerZone = _registry.RequireZone(callerZoneId);
        ExecuteDragonLegendResponse response = null!;

        _registry.CrossStore.CommitWithZones([(callerZoneId, callerZone.Store)], (working, lockedZones) =>
        {
            var state = working.DragonLegend!;
            var homeData = lockedZones[callerZoneId];
            var commitNow = _clock.GetUtcNow();
            var at = commitNow.ToUnixTimeMilliseconds();
            if (at < state.ObservedAtMs)
                throw new InvalidDataException("CrossDragonLegend economy clock predates durable observation.");

            var account = WorldService.RequireAccount(homeData, id);
            var beforeBytes = JsonSerializer.SerializeToUtf8Bytes(account);
            var world = DragonLegendService.EligibleRoleStatic(homeData, id);
            var day = DragonLegendService.BusinessDayStatic(commitNow);
            var seq = checked(state.Sequence + 1);

            var player = HomePlayer(homeData, id);

            ulong diamondCost = 0;
            string mirrorKind;

            if (request.Action == "buy-attempt")
            {
                if (homeData.DragonLegendPurchaseActivation is null)
                    throw Reject(Closed, "龙神传说购买次数尚未显式启用。");
                var limit = DragonLegendService.PurchaseLimitForTier(world.Profile.Baseline.VipLevel);
                var bought = player?.Purchases is { } p && p.Day == day ? p.Count : 0u;
                if (request.TargetUuid != DayText(day) || request.Selection != bought)
                    throw Reject(Changed, "龙神传说报价已变化，请刷新后重新确认。");
                if (bought + request.Count > limit)
                    throw Reject(ResultCode.ShopPurchaseLimit, "龙神传说今日购买次数不足。");
                var cost = DragonLegendService.PurchaseCost(bought, request.Count);
                var diamonds = world.Wallet.Baseline.Currencies.Single(r => r.CurrencyId == DiamondsCurrency);
                if (diamonds.Balance < cost) throw Reject((ResultCode)32, "钻石不足。");

                diamonds.Balance -= cost;
                account.World = world.ToByteArray();
                account.ObservedWorldInteractionAtMs = checked((ulong)at);
                diamondCost = cost;
                mirrorKind = "buy-attempt";

                var nextBought = checked(bought + request.Count);
                response = new ExecuteDragonLegendResponse
                {
                    ResultJson = JsonBytes(new
                    {
                        activity_state = "open",
                        server_time = at / 1000,
                        action = "buy-attempt",
                        bought_count = request.Count,
                        diamond_cost = cost,
                        attempts = checked(Remaining(player, commitNow) + request.Count),
                        bought_attempts = nextBought,
                        maximum_daily_purchases = limit,
                        next_purchase_cost = nextBought < limit ? DragonLegendService.PurchasePrices[checked((int)nextBought)] : 0,
                        purchase_day = DayText(day)
                    })
                };
                response.CurrencyBalances.Add(diamonds.Clone());
            }
            else
            {
                if (homeData.DragonLegendShopActivation is null)
                    throw Reject(Closed, "龙王积分商店尚未显式启用。");
                var offer = DragonLegendShopCatalog.Get(request.Selection);
                var bought = StoreBought(player?.Shop, offer, day);
                if (request.TargetUuid != DayText(day) || request.TargetId != Number(bought))
                    throw Reject(Changed, "龙王积分商店报价已变化，请刷新后重新确认。");
                var level = world.Profile.Baseline.Role.Level;
                var honor = WeeklyHonor(state.Players.GetValueOrDefault(id), commitNow);
                var points = Points(world);
                var quote = DragonLegendShopCatalog.Quote(offer, level, honor, bought, points);
                if (quote.Rejection is { } reason) throw Reject(reason, quote.Reason);
                if (offer.Limit != 0 && request.Count > offer.Limit - bought)
                    throw Reject(ResultCode.ShopPurchaseLimit, "超过龙王积分商店剩余限购。");
                if (request.Count > quote.Maximum) throw Reject((ResultCode)103, "龙王积分不足。");

                var cost = checked((ulong)offer.Price * request.Count);
                var reward = offer.Reward(request.Count);
                _rewards.Value.Validate([reward]);
                world.Wallet.Baseline.Currencies.Single(r => r.CurrencyId == DragonPoints).Balance -= cost;
                _rewards.Value.Grant(account, world, commitNow, [reward]);
                account.World = world.ToByteArray();
                account.ObservedWorldInteractionAtMs = checked((ulong)at);

                mirrorKind = "buy-store-item";

                var projectedPlayer = player is null ? null : JsonSerializer.Deserialize<DragonLegendPlayerRecord>(JsonSerializer.SerializeToUtf8Bytes(player));
                var nextPlayer = DragonLegendService.ReplayCrossPersonal(projectedPlayer,
                    new CrossDragonLegendMirrorReceipt(mirrorKind, seq, at, 0, 0, 0, null, null, 0, 0, Request: raw));
                var storeView = ShopProjection(state, homeData, id, at, nextPlayer);
                response = new ExecuteDragonLegendResponse
                {
                    ResultJson = JsonBytes(new
                    {
                        activity_state = "open",
                        server_time = at / 1000,
                        action = "buy-store-item",
                        offer_id = offer.Id,
                        count = request.Count,
                        cost,
                        store = storeView
                    })
                };
                response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Where(r => r.CurrencyId == DragonPoints || r.CurrencyId == offer.RewardWallet));
                if (offer.RewardType == 4)
                    response.ItemStacks.Add(world.Inventory.Baseline.Items.Where(r => r.ItemId == offer.DefinitionId && r.Quantity > 0));
            }

            state.Sequence = seq;
            state.ObservedAtMs = at;
            var respBytes = response.ToByteArray();
            var opPayload = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = "cross-dragon-economy-v1",
                sequence = seq,
                actor = id,
                actor_zone = callerZoneId,
                action = request.Action,
                diamond_cost = diamondCost,
                request_sha256 = rawHash,
                response_base64 = Convert.ToBase64String(respBytes)
            });
            var crossOp = _registry.CrossStore.RecordOperation(working, crossOpKey, MirrorFeature, Version, at, opPayload);

            var afterBytes = JsonSerializer.SerializeToUtf8Bytes(account);
            var fact = new CrossDragonLegendMirrorReceipt(mirrorKind, seq, at, diamondCost, 0, 0, null, null, 0, 0, Request: raw);
            WritePersonalMirror(homeData, callerZoneId, id, crossOp, fact, beforeBytes, afterBytes, respBytes);
            return true;
        });

        return response;
    }

    private static string WritePersonalMirror(SaveData home, uint zoneId, ulong id, CrossOperationRecord crossOp,
        CrossDragonLegendMirrorReceipt fact, byte[] beforeAccount, byte[] afterAccount, byte[] response)
    {
        var state = home.DragonLegend!;
        var beforeDomain = DragonLegendService.DomainHash(state);
        DragonLegendService.ApplyCrossPersonal(state, id, fact);
        DragonLegendService.Seal(home);
        var audit = home.FormationReceiptAudit!;
        var hex32 = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(FormattableString.Invariant($"{Version}/personal/{crossOp.Key}/{id}"))).AsSpan(0, 16));
        var key = CrossFoundationService.MirrorOperationKey(id, MirrorFeature, hex32);
        var operation = new OperationRecord
        {
            ReceiptFormat = CrossFoundationService.MirrorReceiptFormat,
            RequestSha256 = crossOp.PayloadSha256,
            CommittedAtMs = fact.AtMs,
            Response = response,
            CrossMirrorReceipt = new CrossHomeMirrorReceipt(CrossWorldStore.RuleVersion, MirrorFeature, crossOp.Key,
                crossOp.PayloadSha256, zoneId, id, fact.AtMs, beforeAccount, afterAccount,
                audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts)),
            CrossDragonLegendMirror = fact with { HomeSequence = state.Sequence, BeforeDomainSha256 = beforeDomain,
                AfterDomainSha256 = DragonLegendService.DomainHash(state) }
        };
        home.Operations.Add(key, operation);
        FormationReceiptPolicy.AddCurrent(home, key, operation);
        return key;
    }

    private void CheckAdmission(
        CrossDragonLegendState state,
        IReadOnlyDictionary<uint, SaveData> zoneReads,
        uint callerZoneId,
        ulong id,
        ExecuteDragonLegendRequest request,
        DragonLegendExpectation expected,
        HashSet<ulong> connected,
        long at)
    {
        switch (request.Action)
        {
            case "invite":
            {
                var room = ScopedTeam(state, id, expected);
                if (room.Members.Count == TeamSize) throw Reject(RoomUnavailable, "龙神传说队伍已满。");
                var target = ParseId(request.TargetId);
                if (target == id || !CrossRoleKey.TryDecode(target, out var targetZoneId, out _, out _) ||
                    !zoneReads.TryGetValue(targetZoneId, out var targetZoneData) || !connected.Contains(target))
                    throw Reject(InvalidTarget, "只有在线的合格角色可以受邀。");
                if (targetZoneId != callerZoneId || !DragonLegendService.CanInviteStatic(zoneReads[callerZoneId], id, target))
                    throw Reject(InvalidTarget, "同服邀请需要未屏蔽的好友关系。");
                _ = DragonLegendService.EligibleRoleStatic(targetZoneData, target);
                break;
            }
            case "quick-invite":
            {
                var room = ScopedTeam(state, id, expected, leader: true);
                if (room.Members.Count == TeamSize || room.Queue is not null)
                    throw Reject(RoomUnavailable, "龙神传说队伍已满或正在匹配中。");
                if (room.LatestInviteAtMs != 0 && at - room.LatestInviteAtMs < QuickInviteCooldownMs)
                    throw Reject(Changed, "邀请太频繁，1分钟内不能重复邀请。");
                break;
            }
            case "respond-invite" when request.Selection == 1:
            {
                var offer = InviteFor(state, request.TargetUuid, id);
                var (inviterZoneId, _, _) = CrossRoleKey.Decode(offer.Inviter);
                if (inviterZoneId == callerZoneId)
                {
                    if (offer.Broadcast)
                    {
                        if (DragonLegendService.IsBlockedStatic(zoneReads[callerZoneId].FriendEnergy?.Blocks, offer.Inviter, id))
                            throw Reject(InvalidTarget, "邀请关系已经改变。");
                    }
                    else if (!DragonLegendService.CanInviteStatic(zoneReads[callerZoneId], offer.Inviter, id))
                    {
                        throw Reject(InvalidTarget, "邀请关系已经改变。");
                    }
                }
                break;
            }
            case "start-battle":
            {
                var room = ScopedTeam(state, id, expected, leader: true);
                var botFill = state.BotFill is { } activation && at >= activation.AtMs;
                if (!DragonLegendBotFill.QueueReady(room, botFill))
                    throw Reject(RoomUnavailable, botFill
                        ? "其余真人队员均已准备后才能开战，空席由机器人补齐。"
                        : "需要五名队员，且四名非队长队员均已准备。");
                if (!room.Members.Keys.All(connected.Contains) || !CanMatch(zoneReads, room))
                    throw Reject(Changed, botFill ? "全部真人队员必须在线并确认旧战果后才能匹配。" : "五位队员必须在线并确认旧战果后才能匹配。");
                var now = DateTimeOffset.FromUnixTimeMilliseconds(at);
                if (!AllReady(room) && room.Members.Keys.Any(pid =>
                        Remaining(HomePlayer(zoneReads[CrossRoleKey.Decode(pid).ZoneId], pid), now) == 0))
                    throw Reject(RoomUnavailable, "机器人补席需要每名真人队员都有挑战次数。");
                break;
            }
        }
    }

    private void ApplyCrossRoomAction(
        CrossDragonLegendState state,
        IReadOnlyDictionary<uint, SaveData> zoneReads,
        uint callerZoneId,
        ulong id,
        ExecuteDragonLegendRequest request,
        DragonLegendExpectation expected,
        ulong sequence,
        long at,
        ulong chatWatermark,
        HashSet<ulong> connected,
        HashSet<ulong> pushedPeers)
    {
        switch (request.Action)
        {
            case "create-team":
            {
                RequireUnassigned(state, id);
                var teamId = checked((uint)sequence);
                var team = new DragonLegendTeamRecord { Leader = id, Open = true, CreatedAtMs = at, UpdatedAtMs = at };
                state.Teams.Add(teamId, team);
                Join(state, teamId, team, id, sequence, at, chatWatermark, pushedPeers);
                return;
            }
            case "auto-match":
            {
                RequireUnassigned(state, id);
                var (teamId, team) = state.Teams
                    .Where(p => p.Value.Open && p.Value.Members.Count < TeamSize && p.Value.Queue is null)
                    .OrderBy(p => p.Value.CreatedAtMs).ThenBy(p => p.Key)
                    .FirstOrDefault();
                if (team is null) throw Reject(RoomUnavailable, "没有开放且有空席的龙神传说队伍。");
                Join(state, teamId, team, id, sequence, at, chatWatermark, pushedPeers);
                return;
            }
            case "mute-invitations":
            {
                if (request.Selection == 1)
                {
                    foreach (var k in state.Invites.Where(p => p.Value.Target == id).Select(p => p.Key).ToArray())
                        state.Invites.Remove(k);
                }
                return;
            }
            case "respond-invite":
            {
                var offer = InviteFor(state, request.TargetUuid, id);
                if (Expired(offer, at) || !state.Teams.TryGetValue(offer.TeamId, out var team))
                    throw Reject(InvalidTarget, "龙神传说邀请已到期或队伍已解散。");
                state.Invites.Remove(request.TargetUuid);
                if (request.Selection == 0) return;
                RequireUnassigned(state, id);
                if (team.Members.Count == TeamSize || team.Queue is not null)
                    throw Reject(RoomUnavailable, "龙神传说队伍已满或已开始匹配。");
                Join(state, offer.TeamId, team, id, sequence, at, chatWatermark, pushedPeers);
                return;
            }
            case "claim-result":
                if (HomePlayer(zoneReads[callerZoneId], id)?.Pending != request.TargetId)
                    throw new CommandRejectedException(ResultCode.RequestConflict, "龙神传说战果不存在、已确认或不属于当前角色。");
                return;
            case "confirm-result":
            {
                if (HomePlayer(zoneReads[callerZoneId], id) is not { } player)
                    throw new CommandRejectedException(ResultCode.RequestConflict, "龙神传说战果不存在、已确认或不属于当前角色。");
                if (player.Confirmed.ContainsKey(request.TargetId)) return;
                if (player.Pending != request.TargetId)
                    throw new CommandRejectedException(ResultCode.RequestConflict, "龙神传说战果不存在、已确认或不属于当前角色。");
                return;
            }
        }

        var leaderOnly = request.Action is "set-room" or "kick" or "change-position" or "start-battle" or "cancel-match" or "quick-invite";
        var current = ScopedTeam(state, id, expected, leaderOnly);
        foreach (var m in current.Members.Keys) pushedPeers.Add(m);

        switch (request.Action)
        {
            case "set-room":
                current.Open = request.Selection == 1;
                break;
            case "invite":
            {
                var target = ParseId(request.TargetId);
                RequireUnassigned(state, target);
                if (current.Members.Count == TeamSize) throw Reject(RoomUnavailable, "龙神传说队伍已满。");
                if (state.Invites.Values.Any(o => o.TeamId == expected.TeamId && o.Target == target))
                    throw Reject(Changed, "该角色已有此队伍的未处理邀请。");
                state.Invites.Add("dl-invite-" + Number(sequence), new DragonLegendInviteRecord(expected.TeamId, id, expected.MembershipGeneration, target, at));
                pushedPeers.Add(target);
                break;
            }
            case "quick-invite":
            {
                if (current.Members.Count == TeamSize || current.Queue is not null)
                    throw Reject(RoomUnavailable, "龙神传说队伍已满或正在匹配中。");
                if (current.LatestInviteAtMs != 0 && at - current.LatestInviteAtMs < QuickInviteCooldownMs)
                    throw Reject(Changed, "邀请太频繁，1分钟内不能重复邀请。");
                var callerBlocks = zoneReads[callerZoneId].FriendEnergy?.Blocks;
                var targets = connected.Where(target => target != id).ToHashSet();
                var assigned = new HashSet<ulong>();
                foreach (var team in state.Teams.Values)
                    foreach (var member in team.Members.Keys)
                        if (targets.Contains(member) && !assigned.Add(member))
                            throw new InvalidDataException("Cross Dragon Legend has an invite target in more than one room.");
                var oldInvites = state.Invites.Where(pair => pair.Value.TeamId == expected.TeamId)
                    .ToLookup(pair => pair.Value.Target, pair => pair.Key);
                var accountsByZone = new Dictionary<uint, Dictionary<ulong, AccountRecord>>();
                foreach (var targetId in targets.Order())
                {
                    if (assigned.Contains(targetId)) continue;
                    if (!CrossRoleKey.TryDecode(targetId, out var tZoneId, out _, out _) || !zoneReads.TryGetValue(tZoneId, out var tZoneData)) continue;
                    if (!accountsByZone.TryGetValue(tZoneId, out var accounts))
                    {
                        accounts = tZoneData.Accounts.Where(account => account.World is not null && targets.Contains(account.AccountId))
                            .ToDictionary(account => account.AccountId);
                        accountsByZone.Add(tZoneId, accounts);
                    }
                    if (!accounts.TryGetValue(targetId, out var acc) || WorldService.ReadSavedRoleHeader(acc).Profile.Baseline.Role.Level < MinimumLevel) continue;
                    if (HomePlayer(tZoneData, targetId)?.InvitationsMuted == true) continue;
                    if (tZoneId == callerZoneId && DragonLegendService.IsBlockedStatic(callerBlocks, id, targetId)) continue;

                    foreach (var oldKey in oldInvites[targetId])
                        state.Invites.Remove(oldKey);
                    state.Invites.Add(QuickInviteKeyCross(sequence, targetId),
                        new DragonLegendInviteRecord(expected.TeamId, id, expected.MembershipGeneration, targetId, at, Broadcast: true));
                    pushedPeers.Add(targetId);
                }
                current.LatestInviteAtMs = at;
                break;
            }
            case "leave":
                Depart(state, expected.TeamId, current, id, at, chatWatermark, pushedPeers);
                return;
            case "kick":
            {
                var target = ParseId(request.TargetId);
                if (target == id || !current.Members.ContainsKey(target))
                    throw Reject(InvalidTarget, "只能踢出当前队伍的其他成员。");
                pushedPeers.Add(target);
                Depart(state, expected.TeamId, current, target, at, chatWatermark, pushedPeers);
                return;
            }
            case "change-position":
            {
                var source = current.Members.Values.SingleOrDefault(m => m.Position == request.Count)
                    ?? throw Reject(InvalidTarget, "原出战位置已空。");
                var target = current.Members.Values.SingleOrDefault(m => m.Position == request.Selection);
                if (target is not null) target.Position = request.Count;
                source.Position = request.Selection;
                ClearReadiness(current);
                break;
            }
            case "ready":
            {
                if (current.Leader == id) throw Reject(Changed, "龙神传说队长直接发起匹配。");
                var member = current.Members[id];
                if (request.Selection == 0 && current.Queue is not null) ClearReadiness(current);
                else
                {
                    member.Ready = request.Selection == 1;
                    current.FightDeadlineAtMs = AllReady(current) && current.Queue is null
                        ? (current.FightDeadlineAtMs == 0 ? checked(at + FightDeadlineMs) : current.FightDeadlineAtMs)
                        : 0;
                }
                break;
            }
            case "start-battle":
                if (AllReady(current))
                {
                    if (current.Queue is not null || current.FightDeadlineAtMs <= at)
                        throw Reject(Changed, "当前龙神传说队伍不再处于可开战状态。");
                }
                else if (state.BotFill is { } botFill && at >= botFill.AtMs && DragonLegendBotFill.PartialReady(current))
                {
                    // F29: one to four real roles queue without the full-team countdown.
                    if (current.Queue is not null) throw Reject(Changed, "当前龙神传说队伍不再处于可开战状态。");
                }
                else throw Reject(RoomUnavailable, state.BotFill is not null
                    ? "其余真人队员均已准备后才能开战，空席由机器人补齐。"
                    : "需要五名队员，且四名非队长队员均已准备。");
                current.Queue = new DragonLegendQueue("dl-queue-" + Number(sequence), at, checked(at + QueueLifetimeMs));
                current.FightDeadlineAtMs = 0;
                break;
            case "cancel-match":
                if (current.Queue is not { } q || q.Id != expected.QueueId)
                    throw Reject(Changed, "龙神传说本次排队已经结束。");
                ClearReadiness(current);
                break;
            default:
                throw new InvalidOperationException($"Unsupported CrossDragonLegend action: {request.Action}");
        }
        current.UpdatedAtMs = at;
    }

    // ========================================================================
    // Projections & Team Bonus
    // ========================================================================

    internal DragonLegendTeamBonusSummary ComputeTeamBonusLive(
        IReadOnlyDictionary<uint, SaveData> zoneReads,
        DragonLegendTeamRecord team,
        long at) =>
        ComputeTeamBonusLive(team.Leader, OrderedMembers(team), at, (zoneId, project) => project(zoneReads[zoneId]));

    private static ulong[] OrderedMembers(DragonLegendTeamRecord team) =>
        team.Members.OrderBy(p => p.Value.Position).Select(p => p.Key).ToArray();

    private readonly record struct SeatBonusInput(ulong Id, bool SameHome, ulong Score, bool Friend, ulong GuildId);

    private DragonLegendTeamBonusSummary ComputeTeamBonusLive(ulong leaderId, ulong[] orderedIds, long at,
        Func<uint, Func<SaveData, SeatBonusInput[]>, SeatBonusInput[]> readHome)
    {
        var day = DragonLegendService.BusinessDayStatic(DateTimeOffset.FromUnixTimeMilliseconds(at));
        var (leaderZoneId, _, _) = CrossRoleKey.Decode(leaderId);
        // Capture compact bonus facts one home at a time; no home lock nests with another.
        var inputs = orderedIds.GroupBy(id => CrossRoleKey.Decode(id).ZoneId).OrderBy(home => home.Key).SelectMany(home =>
            readHome(home.Key, data => home.Select(id =>
            {
                var sameHome = home.Key == leaderZoneId;
                var account = WorldService.RequireAccount(data, id);
                return new SeatBonusInput(id, sameHome, DailyScoreForAccount(account, day),
                    id != leaderId && sameHome && DragonLegendService.CanInviteStatic(data, leaderId, id),
                    DragonLegendService.ActiveGuildIdLiveStatic(data, id, at));
            }).ToArray())).ToDictionary(row => row.Id);
        var leaderGuildId = inputs[leaderId].GuildId;

        var byMember = new Dictionary<ulong, DragonLegendSeatBonus>(orderedIds.Length);
        uint activeCount = 0, friendCount = 0, guildCount = 0;

        foreach (var memberId in orderedIds)
        {
            var (_, sameHome, score, hasFriend, memberGuildId) = inputs[memberId];
            var hasActive = score >= ActiveScoreThreshold;
            var hasGuild = memberId != leaderId && sameHome && leaderGuildId != 0 && memberGuildId == leaderGuildId;

            byte bits = (byte)((hasActive ? 1 : 0) | (hasFriend ? 2 : 0) | (hasGuild ? 4 : 0));
            byte buff = (byte)((hasActive ? 2 : 0) + (hasFriend ? 2 : 0) + (hasGuild ? 2 : 0));
            if (hasActive) activeCount++;
            if (hasFriend) friendCount++;
            if (hasGuild) guildCount++;
            byMember[memberId] = new DragonLegendSeatBonus(bits, buff, hasActive, hasFriend, hasGuild, score, memberGuildId);
        }

        var activePct = activeCount * 2u;
        var friendPct = friendCount * 2u;
        var guildPct = guildCount * 2u;
        return new DragonLegendTeamBonusSummary(
            activePct, friendPct, guildPct, activePct + friendPct + guildPct, leaderId, leaderGuildId, byMember);
    }

    private ulong DailyScoreForAccount(AccountRecord account, DateOnly businessDay)
    {
        if (account.DailyTasks is not { } state) return 0UL;
        if (state.BusinessDay != DayText(businessDay)) return 0UL;
        if (state.ClaimedDefinitionIds.Count == 0) return 0UL;
        var effective = state.CounterRuleVersion ?? DailyTaskService.ForbiddenCounterVersion;
        var cat = _taskCatalogs.GetOrAdd(effective, v =>
            v == DailyTaskService.LegacyCounterVersion
                ? new TaskCatalog(_catalogRoot, DailyTaskService.PreviousCounterVersion)
                : new TaskCatalog(_catalogRoot, v));
        return cat.Score(state);
    }

    private readonly record struct RankRow(ulong Id, uint Honor, long UpdatedAt) : IComparable<RankRow>
    {
        public int CompareTo(RankRow other)
        {
            var honor = other.Honor.CompareTo(Honor);
            if (honor != 0) return honor;
            var awardedAt = UpdatedAt.CompareTo(other.UpdatedAt);
            return awardedAt != 0 ? awardedAt : Id.CompareTo(other.Id);
        }
    }

    private static IEnumerable<RankRow> RankedHomeRoles(CrossDragonLegendState state, SaveData home, DateOnly week)
    {
        foreach (var acc in home.Accounts.Where(a => a.World is not null))
            if (state.Players.GetValueOrDefault(acc.AccountId) is { } p && p.Week == week && p.Honor > 0)
                yield return new RankRow(acc.AccountId, p.Honor, p.HonorUpdatedAtMs);
    }

    private sealed class ViewRankSource
    {
        public string CrossIdentity { get; }
        public string Signature { get; }
        public DateOnly Week { get; }
        public CrossDragonLegendState State { get; }
        public Dictionary<uint, (RankRow First, RankRow Last)> Bounds { get; }
        public ViewRankSlice? AllHomes { get; set; }
        public Dictionary<uint, HomeRankRows> Homes { get; }

        public ViewRankSource(string crossIdentity, string signature, DateOnly week, CrossDragonLegendState state, ViewRankSource? prior)
        {
            (CrossIdentity, Signature, Week, State) = (crossIdentity, signature, week, state);
            // Unrelated signed operations can rotate the cross envelope without changing the rank inputs.
            if (prior is not null && prior.CrossIdentity == crossIdentity && prior.Week == week &&
                SameRankInputs(prior.State, state, week))
            {
                (Bounds, Homes, AllHomes) = (prior.Bounds, prior.Homes, prior.AllHomes);
            }
            else
            {
                Bounds = RankBounds(state, week);
                Homes = [];
            }
        }

        private static bool SameRankInputs(CrossDragonLegendState before, CrossDragonLegendState after, DateOnly week)
        {
            int matched = 0;
            foreach (var (id, player) in after.Players)
            {
                if (player.Week != week || player.Honor == 0) continue;
                if (!before.Players.TryGetValue(id, out var old) || old.Week != week || old.Honor != player.Honor ||
                    old.HonorUpdatedAtMs != player.HonorUpdatedAtMs) return false;
                matched++;
            }
            return matched == before.Players.Count(pair => pair.Value.Week == week && pair.Value.Honor > 0);
        }

        private static Dictionary<uint, (RankRow First, RankRow Last)> RankBounds(CrossDragonLegendState state, DateOnly week)
        {
            var result = new Dictionary<uint, (RankRow First, RankRow Last)>();
            foreach (var (role, player) in state.Players)
            {
                if (player.Week != week || player.Honor == 0 || !CrossRoleKey.TryDecode(role, out var zone, out _, out _))
                    continue;
                var row = new RankRow(role, player.Honor, player.HonorUpdatedAtMs);
                result[zone] = result.TryGetValue(zone, out var bounds)
                    ? (row.CompareTo(bounds.First) < 0 ? row : bounds.First, row.CompareTo(bounds.Last) > 0 ? row : bounds.Last)
                    : (row, row);
            }
            return result;
        }
    }

    private sealed class HomeRankRows
    {
        public object Version { get; }
        public RankRow[] Rows { get; }

        public HomeRankRows(object version, RankRow[] rows)
        {
            Version = version;
            Rows = rows;
            Array.Sort(rows);
        }
    }

    private sealed class ViewRankSlice
    {
        public (uint Zone, object Version)[] Versions { get; }
        public DragonLegendRankEntry[] Rows { get; }
        public Dictionary<ulong, DragonLegendRankEntry> ById { get; }

        public ViewRankSlice((uint Zone, object Version)[] versions, RankRow[] inputs)
        {
            Versions = versions;
            Array.Sort(inputs);
            Rows = new DragonLegendRankEntry[inputs.Length];
            ById = new Dictionary<ulong, DragonLegendRankEntry>(inputs.Length);
            for (int i = 0; i < inputs.Length; i++)
            {
                var row = inputs[i];
                var rank = new DragonLegendRankEntry(row.Id, row.Honor, i + 1);
                Rows[i] = rank;
                ById.Add(row.Id, rank);
            }
        }
    }

    private static Dictionary<ulong, DragonLegendRankEntry> SelectedViewRanks(CrossDragonLegendState state,
        HomeRankRows[] homes, IEnumerable<ulong> ids, DateOnly week)
    {
        var ranks = new Dictionary<ulong, DragonLegendRankEntry>();
        foreach (var id in ids.Distinct())
        {
            if (state.Players.GetValueOrDefault(id) is not { } player || player.Week != week || player.Honor == 0)
                continue;

            var wanted = new RankRow(id, player.Honor, player.HonorUpdatedAtMs);
            int ahead = 0;
            bool found = false;
            foreach (var home in homes)
            {
                var index = Array.BinarySearch(home.Rows, wanted);
                if (index >= 0) found = true;
                // An insertion point counts every strictly preceding eligible row in this home.
                ahead += index >= 0 ? index : ~index;
            }
            if (found) ranks.Add(id, new(id, player.Honor, ahead + 1));
        }
        return ranks;
    }

    private static Dictionary<ulong, DragonLegendRankEntry> SelectedRanks(CrossDragonLegendState state,
        IReadOnlyDictionary<uint, SaveData> zoneReads, IEnumerable<ulong> ids, DateTimeOffset now)
    {
        var week = DragonLegendService.BusinessWeek(now);
        var wanted = ids.Distinct().Where(id => state.Players.GetValueOrDefault(id) is { } p && p.Honor > 0 && p.Week == week)
            .Select(id => new RankRow(id, state.Players[id].Honor, state.Players[id].HonorUpdatedAtMs)).Order().ToArray();
        if (wanted.Length == 0) return [];

        var increments = new int[wanted.Length + 1];
        var found = new bool[wanted.Length];
        foreach (var row in zoneReads.Values.SelectMany(home => RankedHomeRoles(state, home, week)))
        {
            var match = Array.BinarySearch(wanted, row);
            if (match >= 0) found[match] = true;
            // This row precedes all requested rows after its insertion point, but not itself.
            increments[match >= 0 ? match + 1 : ~match]++;
        }
        var ranked = new Dictionary<ulong, DragonLegendRankEntry>(wanted.Length);
        int ahead = 0;
        for (int i = 0; i < wanted.Length; i++)
        {
            ahead += increments[i];
            if (found[i]) ranked.Add(wanted[i].Id, new(wanted[i].Id, wanted[i].Honor, ahead + 1));
        }
        return ranked;
    }

    private object Project(
        CrossDragonLegendState state,
        IReadOnlyDictionary<uint, SaveData> zoneReads,
        uint callerZoneId,
        ulong id,
        string view,
        long at,
        HashSet<ulong> connected,
        HomeRankRows[] homeRanks)
    {
        var callerData = zoneReads[callerZoneId];
        var world = DragonLegendService.EligibleRoleStatic(callerData, id);
        var now = DateTimeOffset.FromUnixTimeMilliseconds(at);
        var player = state.Players.GetValueOrDefault(id);
        var storeAvailable = callerData.DragonLegendShopActivation is not null &&
            ShopRewardAvailable(HomePlayer(callerData, id), world.Profile.Baseline.Role.Level, WeeklyHonor(player, now), DragonLegendService.BusinessDayStatic(now), Points(world));

        var friendIds = new List<ulong>();
        if (view == "friends")
        {
            var added = new HashSet<ulong>();
            foreach (var peer in callerData.Accounts
                .Where(p => p.AccountId != id && p.World is not null && DragonLegendService.CanInviteStatic(callerData, id, p.AccountId) &&
                            WorldService.ReadSavedRoleHeader(p).Profile.Baseline.Role.Level >= MinimumLevel)
                .OrderByDescending(p => connected.Contains(p.AccountId)).ThenBy(p => p.AccountId))
            {
                added.Add(peer.AccountId);
                friendIds.Add(peer.AccountId);
            }
            if (friendIds.Count < 50)
            {
                var crossPeers = new List<(ulong Pid, ulong Power)>();
                foreach (var (zId, zData) in zoneReads)
                {
                    if (zId == callerZoneId) continue;
                    foreach (var peer in zData.Accounts.Where(p => p.World is not null && connected.Contains(p.AccountId)))
                    {
                        if (added.Contains(peer.AccountId)) continue;
                        var pw = MemberWorld(peer, includeHeroes: false);
                        if (pw.Profile.Baseline.Role.Level < MinimumLevel) continue;
                        crossPeers.Add((peer.AccountId, pw.Formation.Baseline.CombatPower));
                    }
                }
                friendIds.AddRange(crossPeers.OrderByDescending(x => x.Power).ThenBy(x => x.Pid)
                    .Take(50 - friendIds.Count).Select(cp => cp.Pid));
            }
        }

        var (_, currentTeam) = FindTeam(state, id);
        var visibleInvites = VisibleInvitations(state, callerData, callerZoneId, id, at);
        var requested = friendIds.Concat(visibleInvites.Select(inv => state.Teams[inv.Value.TeamId].Leader))
            .Concat(currentTeam is null ? Array.Empty<ulong>() : currentTeam.Members.Keys).Append(id);
        var ranks = SelectedViewRanks(state, homeRanks, requested, DragonLegendService.BusinessWeek(now));
        var selfRank = ranks.GetValueOrDefault(id, new DragonLegendRankEntry(id, 0, 0));
        var invitations = InvitationsProjection(state, zoneReads, callerZoneId, at, connected, ranks, visibleInvites);
        var friends = friendIds.Select(peer => MemberProjection(zoneReads, peer, at, connected,
            rank: ranks.GetValueOrDefault(peer, new(peer, 0, 0)))).ToArray();
        var teamBonus = currentTeam is not null ? ComputeTeamBonusLive(zoneReads, currentTeam, at) : null;

        var projection = new Dictionary<string, object?>
        {
            ["activity_state"] = "open",
            ["server_time"] = at / 1000,
            ["view"] = view,
            ["policy_boundary"] = Version,
            ["player"] = MemberProjection(zoneReads, id, at, connected, rank: selfRank, world: world),
            ["counters"] = CountersProjection(state, callerData, world, id, at, selfRank.Rank),
            ["team"] = TeamProjection(state, zoneReads, id, at, connected, ranks, teamBonus),
            ["friends"] = friends,
            ["invitations"] = invitations,
            ["records"] = view == "records" ? BattleRecordsProjection(state, id) : Array.Empty<object>(),
            ["pending_result"] = PendingResultProjection(state, callerData.DragonLegend!, id),
            ["invitation_red_point"] = invitations.Length != 0,
            ["store_balance"] = Points(world),
            ["store_reward_available"] = storeAvailable,
            ["active_bonus_percent"] = (int)(teamBonus?.ActiveBonusPercent ?? 0),
            ["friend_bonus_percent"] = (int)(teamBonus?.FriendBonusPercent ?? 0),
            ["guild_bonus_percent"] = (int)(teamBonus?.GuildBonusPercent ?? 0),
            ["total_bonus_percent"] = (int)(teamBonus?.TotalBonusPercent ?? 0)
        };
        AddTitles(projection, FrozenRank(state, DragonLegendService.BusinessWeek(now), id));
        return projection;
    }

    private static KeyValuePair<string, DragonLegendInviteRecord>[] VisibleInvitations(
        CrossDragonLegendState state, SaveData callerData, uint viewerZoneId, ulong id, long at)
    {
        if (HomePlayer(callerData, id)?.InvitationsMuted == true)
            return [];

        var callerBlocks = callerData.FriendEnergy?.Blocks;
        return state.Invites
            .Where(pair => pair.Value.Target == id && !Expired(pair.Value, at) &&
                           state.Teams.TryGetValue(pair.Value.TeamId, out var invTeam) &&
                           invTeam.Members.Count < TeamSize && invTeam.Queue is null)
            .Where(pair =>
            {
                var (inviterZone, _, _) = CrossRoleKey.Decode(pair.Value.Inviter);
                if (inviterZone != viewerZoneId) return true;
                return pair.Value.Broadcast
                    ? !DragonLegendService.IsBlockedStatic(callerBlocks, pair.Value.Inviter, id)
                    : DragonLegendService.CanInviteStatic(callerData, pair.Value.Inviter, id);
            }).ToArray();
    }

    private object[] InvitationsProjection(CrossDragonLegendState state, IReadOnlyDictionary<uint, SaveData> zoneReads,
        uint viewerZoneId, long at, HashSet<ulong> connected, IReadOnlyDictionary<ulong, DragonLegendRankEntry> ranks,
        KeyValuePair<string, DragonLegendInviteRecord>[] visible) =>
        visible.Select(pair =>
            {
                var leaderId = state.Teams[pair.Value.TeamId].Leader;
                var (leaderZoneId, _, _) = CrossRoleKey.Decode(leaderId);
                return (object)new
                {
                    id = pair.Key,
                    team_id = Number(pair.Value.TeamId),
                    created_at = pair.Value.CreatedAtMs / 1000,
                    leader = MemberProjection(
                        zoneReads,
                        leaderId,
                        at,
                        connected,
                        rank: ranks.GetValueOrDefault(leaderId, new(leaderId, 0, 0)),
                        prefixCrossZoneInFaction: leaderZoneId != viewerZoneId)
                };
            }).ToArray();

    private object? TeamProjection(
        CrossDragonLegendState state,
        IReadOnlyDictionary<uint, SaveData> zoneReads,
        ulong id,
        long at,
        HashSet<ulong> connected,
        IReadOnlyDictionary<ulong, DragonLegendRankEntry>? ranks = null,
        DragonLegendTeamBonusSummary? precomputedBonus = null)
    {
        var (teamId, team) = FindTeam(state, id);
        if (team is null) return null;
        ranks ??= SelectedRanks(state, zoneReads, team.Members.Keys, DateTimeOffset.FromUnixTimeMilliseconds(at));
        var bonus = precomputedBonus ?? ComputeTeamBonusLive(zoneReads, team, at);
        return new Dictionary<string, object?>
        {
            ["id"] = Number(teamId),
            ["leader_id"] = Number(team.Leader),
            ["open"] = team.Open,
            ["members"] = team.Members.OrderBy(p => p.Value.Position)
                .Select(p => MemberProjection(zoneReads, p.Key, at, connected, p.Value,
                    ranks.GetValueOrDefault(p.Key, new(p.Key, 0, 0)),
                    bonus.ByMember.GetValueOrDefault(p.Key))).ToArray(),
            ["membership_generation"] = team.Members[id].Generation,
            ["queue_id"] = team.Queue?.Id ?? "",
            ["queue_deadline_at"] = (team.Queue?.ExpiresAtMs ?? 0) / 1000,
            ["latest_invite_at"] = team.LatestInviteAtMs / 1000,
            ["fight_deadline_at"] = team.FightDeadlineAtMs / 1000,
            ["created_at"] = team.CreatedAtMs / 1000,
            ["updated_at"] = team.UpdatedAtMs / 1000,
            ["bonus_percent"] = (int)bonus.TotalBonusPercent,
            ["active_bonus_percent"] = (int)bonus.ActiveBonusPercent,
            ["friend_bonus_percent"] = (int)bonus.FriendBonusPercent,
            ["guild_bonus_percent"] = (int)bonus.GuildBonusPercent
        };
    }

    private static EnterWorldResponse MemberWorld(AccountRecord account, bool includeHeroes)
    {
        var wire = account.World ?? throw new CommandRejectedException(ResultCode.RoleRequired, "The account has not created a role.");
        var world = includeHeroes
            ? WorldService.ReadSavedWorldDomains(wire, [EnterWorldResponse.ProfileFieldNumber, EnterWorldResponse.ReadyFieldNumber,
                EnterWorldResponse.FormationFieldNumber, EnterWorldResponse.HeroesFieldNumber])
            : WorldService.ReadSavedWorldDomains(wire, [EnterWorldResponse.ProfileFieldNumber, EnterWorldResponse.ReadyFieldNumber,
                EnterWorldResponse.FormationFieldNumber]);
        if (world.Profile?.Baseline?.Role?.PlayerId != account.AccountId || world.Ready is null)
            throw new InvalidDataException($"Saved world for account {account.AccountId} has invalid role identity or lacks its Ready barrier.");
        return world;
    }

    private Dictionary<string, object> MemberProjection(
        IReadOnlyDictionary<uint, SaveData> zoneReads,
        ulong id,
        long at,
        HashSet<ulong> connected,
        DragonLegendTeamMember? member = null,
        DragonLegendRankEntry? rank = null,
        DragonLegendSeatBonus? seatBonus = null,
        bool prefixCrossZoneInFaction = false,
        EnterWorldResponse? world = null)
    {
        var (zId, _, _) = CrossRoleKey.Decode(id);
        var zName = _registry.RequireZone(zId).Summary.Name;
        var zData = zoneReads[zId];
        world ??= MemberWorld(WorldService.RequireAccount(zData, id), includeHeroes: true);
        var role = world.Profile.Baseline.Role;
        var hero = world.Heroes.SelectMany(r => r.BaselineChunk.Heroes).Single(r => r.HeroInstanceId == 1);
        var app = _rewards.Value.Growth.PartnerBattle.Appearance(hero.HeroDefinitionId, hero.BreakthroughLevel, hero.AscensionLevel, hero.GoldAdvanced);
        var rawGuild = GuildService.CurrentGuildName(zData, id);
        var faction = prefixCrossZoneInFaction
            ? $"【{zName}】{(string.IsNullOrWhiteSpace(rawGuild) ? "暂无公会" : rawGuild)}"
            : rawGuild;

        var view = new Dictionary<string, object>
        {
            ["player_id"] = Number(id),
            ["name"] = role.Name,
            ["server_id"] = (int)zId,
            ["server_name"] = zName,
            ["position"] = member?.Position ?? 0,
            ["level"] = role.Level,
            ["vip_level"] = world.Profile.Baseline.VipLevel,
            ["avatar_id"] = role.AvatarId,
            ["model_id"] = app.ModelId,
            ["quality"] = app.DisplayQuality,
            ["battle_power"] = world.Formation.Baseline.CombatPower,
            ["ready"] = member?.Ready ?? false,
            ["robot"] = false,
            ["faction_name"] = faction,
            ["last_active_at"] = connected.Contains(id) ? at / 1000 : 0
        };
        if (rank is { } r)
        {
            view["rank"] = r.Rank;
            view["honor"] = r.Honor;
        }
        if (seatBonus is not null)
        {
            view["exp_bits"] = (int)seatBonus.ExpBits;
            view["exp_buff"] = (int)seatBonus.ExpBuff;
            view["active_bonus"] = seatBonus.ActiveBonus;
            view["friend_bonus"] = seatBonus.FriendBonus;
            view["guild_bonus"] = seatBonus.GuildBonus;
        }
        return view;
    }

    private object RankingProjection(
        CrossDragonLegendState state,
        IReadOnlyDictionary<uint, SaveData> zoneReads,
        uint callerZoneId,
        ulong id,
        long at,
        HashSet<ulong> connected,
        ViewRankSlice ranks)
    {
        var callerData = zoneReads[callerZoneId];
        var world = DragonLegendService.EligibleRoleStatic(callerData, id);
        var now = DateTimeOffset.FromUnixTimeMilliseconds(at);
        var self = ranks.ById.GetValueOrDefault(id, new DragonLegendRankEntry(id, 0, 0));
        var player = MemberProjection(zoneReads, id, at, connected, rank: self, world: world);
        var projection = new Dictionary<string, object?>
        {
            ["activity_state"] = "open",
            ["server_time"] = at / 1000,
            ["view"] = "ranking",
            ["policy_boundary"] = Version,
            ["business_week"] = DayText(DragonLegendService.BusinessWeek(now)),
            ["player"] = player,
            ["counters"] = CountersProjection(state, callerData, world, id, at, self.Rank),
            ["rankings"] = ranks.Rows.Take(300).Select(r => r.AccountId == id ? player : MemberProjection(zoneReads, r.AccountId, at, connected, rank: r)).ToArray()
        };
        AddTitles(projection, FrozenRank(state, DragonLegendService.BusinessWeek(now), id));
        return projection;
    }

    private object ShopProjection(CrossDragonLegendState state, SaveData callerData, ulong id, long at, DragonLegendPlayerRecord? projected = null)
    {
        if (callerData.DragonLegendShopActivation is null)
            throw Reject(Closed, "龙王积分商店尚未显式启用。");
        var world = DragonLegendService.EligibleRoleStatic(callerData, id);
        var level = world.Profile.Baseline.Role.Level;
        var now = DateTimeOffset.FromUnixTimeMilliseconds(at);
        var day = DragonLegendService.BusinessDayStatic(now);
        var player = projected ?? HomePlayer(callerData, id);
        var honor = WeeklyHonor(state.Players.GetValueOrDefault(id), now);
        var points = Points(world);
        static int Display(ulong v) => checked((int)Math.Min(v, int.MaxValue));
        return new
        {
            activity_state = "open",
            server_time = at / 1000,
            mode = "dragon-score",
            view = "store",
            title = "龙王积分商店",
            business_day = DayText(day),
            store_balance = Display(points),
            store_reward_available = ShopRewardAvailable(player, level, honor, day, points),
            counters = new { dragon_honor = Display(honor) },
            goods = DragonLegendShopCatalog.Rows.Select(offer =>
            {
                var purchased = StoreBought(player?.Shop, offer, day);
                var quote = DragonLegendShopCatalog.Quote(offer, level, honor, purchased, points);
                var owned = offer.RewardWallet is { } c
                    ? world.Wallet.Baseline.Currencies.SingleOrDefault(r => r.CurrencyId == c)?.Balance ?? 0
                    : world.Inventory.Baseline.Items.SingleOrDefault(r => r.ItemId == offer.DefinitionId)?.Quantity ?? 0;
                return new
                {
                    id = offer.Id, tab = offer.Tab, sort_weight = offer.Id, item_type = offer.RewardType,
                    item_id = offer.DefinitionId, name = offer.Name, quantity = offer.Quantity, owned = Display(owned),
                    compose_required = 0, need_level = DragonLegendShopCatalog.MinimumLevel, condition = offer.Honor,
                    costs = new[] { new { reward_type = DragonPoints, definition_id = 0, quantity = offer.Price } },
                    purchased, purchase_limit = offer.Limit, max_purchase_count = quote.Maximum, available = quote.Maximum != 0,
                    unavailable_reason = quote.Reason, lifetime_limit = offer.LifetimeLimit != 0
                };
            }).ToArray()
        };
    }

    private ExecuteDragonLegendResponse ReadBattleAction(
        CrossDragonLegendState state,
        IReadOnlyDictionary<uint, SaveData> zoneReads,
        uint callerZoneId,
        ulong id,
        ExecuteDragonLegendRequest request,
        long at,
        HashSet<ulong> connected)
    {
        var world = DragonLegendService.EligibleRoleStatic(zoneReads[callerZoneId], id);
        var home = zoneReads[callerZoneId];
        if (home.DragonLegend!.Battles.ContainsKey(request.TargetId))
            return _registry.RequireZone(callerZoneId).Dungeon.DragonLegend.ReadLocalCrossCutoverBattle(home, id, request, at);
        if (HomePlayer(home, id)?.Pending != request.TargetId || !state.Battles.TryGetValue(request.TargetId, out var battle))
            throw new CommandRejectedException(ResultCode.RequestConflict, "龙神传说战果不存在、已确认或不属于当前角色。");

        var now = DateTimeOffset.FromUnixTimeMilliseconds(at);
        var result = new Dictionary<string, object?>
        {
            ["activity_state"] = "open",
            ["server_time"] = at / 1000,
            ["action"] = request.Action,
            ["result_id"] = battle.Id,
            ["team"] = TeamProjection(state, zoneReads, id, at, connected),
            ["record"] = BattleRecordProjection(battle, id),
            ["settlement"] = BattleSettlementProjection(battle, id)
        };
        AddTitles(result, FrozenRank(state, DragonLegendService.BusinessWeek(now), id));
        var response = new ExecuteDragonLegendResponse { ResultJson = JsonBytes(result) };
        response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Where(r => r.CurrencyId == DragonPoints));
        return response;
    }

    private ExecuteDragonLegendResponse BuildActionReply(
        CrossDragonLegendState state,
        IReadOnlyDictionary<uint, SaveData> zoneReads,
        uint callerZoneId,
        ulong id,
        ExecuteDragonLegendRequest request,
        long at,
        HashSet<ulong> connected,
        CrossDragonLegendBattleFact? matchedBattle,
        bool replayed)
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(at);
        var battle = matchedBattle;
        if (request.Action == "confirm-result" && state.Battles.TryGetValue(request.TargetId, out var confirmed))
            battle = confirmed;
        if (battle is not null && !battle.First.Concat(battle.Second).Any(s => s.Role.Fighter.AccountId == id))
            battle = null;

        var home = zoneReads[callerZoneId].DragonLegend!;
        var confirmationId = request.Action == "confirm-result" ? request.TargetId : battle?.Id;
        var confirmedAt = confirmationId is null ? 0L : (home.Players.GetValueOrDefault(id)?.Confirmed.GetValueOrDefault(confirmationId) ?? 0L);
        var localResult = battle is null && confirmationId is not null && confirmedAt > 0 && home.Battles.ContainsKey(confirmationId)
            ? DragonLegendService.ProjectLocalCrossCutoverBattle(home, id, confirmationId, confirmedAt) : null;
        var invitedCount = request.Action switch
        {
            "invite" => 1,
            "quick-invite" => state.Invites.Values.Count(inv => inv.Broadcast && inv.Inviter == id),
            _ => 0
        };
        var result = new Dictionary<string, object?>
        {
            ["activity_state"] = "open",
            ["server_time"] = at / 1000,
            ["action"] = request.Action,
            ["result_id"] = battle?.Id ?? (localResult is null ? "" : confirmationId),
            ["team"] = TeamProjection(state, zoneReads, id, at, connected),
            ["settlement"] = battle is null ? localResult : BattleSettlementProjection(battle, id, confirmedAt),
            ["record"] = battle is null || request.Action == "confirm-result" ? null : BattleRecordProjection(battle, id),
            ["invited"] = invitedCount,
            ["target_id"] = request.TargetId
        };
        AddTitles(result, FrozenRank(state, DragonLegendService.BusinessWeek(now), id));
        var response = new ExecuteDragonLegendResponse { ResultJson = JsonBytes(result), Replayed = replayed };
        if (battle is not null || localResult is not null)
        {
            var world = DragonLegendService.EligibleRoleStatic(zoneReads[callerZoneId], id);
            response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Where(r => r.CurrencyId == DragonPoints));
        }
        return response;
    }

    private static Dictionary<string, object> CountersProjection(
        CrossDragonLegendState state,
        SaveData callerData,
        EnterWorldResponse world,
        ulong id,
        long at,
        int rank)
    {
        var ranked = state.Players.GetValueOrDefault(id);
        var player = HomePlayer(callerData, id);
        var now = DateTimeOffset.FromUnixTimeMilliseconds(at);
        var counters = new Dictionary<string, object>
        {
            ["points"] = Points(world),
            ["honor"] = WeeklyHonor(ranked, now),
            ["attempts"] = Remaining(player, now),
            ["wins"] = ranked?.Wins ?? 0,
            ["losses"] = ranked?.Losses ?? 0,
            ["rank"] = rank,
            ["invitations_muted"] = player?.InvitationsMuted ?? false
        };
        if (callerData.DragonLegendPurchaseActivation is not null)
        {
            var day = DragonLegendService.BusinessDayStatic(now);
            var bought = player?.Purchases is { } p && p.Day == day ? p.Count : 0u;
            var limit = DragonLegendService.PurchaseLimitForTier(world.Profile.Baseline.VipLevel);
            counters["purchase_day"] = DayText(day);
            counters["bought_attempts"] = bought;
            counters["maximum_daily_purchases"] = limit;
            counters["next_purchase_cost"] = bought < limit ? DragonLegendService.PurchasePrices[checked((int)bought)] : 0;
            counters["purchase_costs"] = DragonLegendService.PurchasePrices;
        }
        return counters;
    }

    private static object? PendingResultProjection(CrossDragonLegendState state, DragonLegendWorldState home, ulong id) =>
        home.Players.GetValueOrDefault(id)?.Pending is not { } bid ? null
        : state.Battles.TryGetValue(bid, out var b) ? BattleSettlementProjection(b, id)
        : DragonLegendService.ProjectLocalCrossCutoverBattle(home, id, bid);

    private static object[] BattleRecordsProjection(CrossDragonLegendState state, ulong id) =>
        state.Players.TryGetValue(id, out var p)
            ? p.Recent.Where(state.Battles.ContainsKey).Select(k => BattleRecordProjection(state.Battles[k], id)).ToArray()
            : [];

    private static object BattleSettlementProjection(CrossDragonLegendBattleFact battle, ulong id, long? confirmedAtMs = null)
    {
        var isFirst = battle.First.Any(s => s.Role.Fighter.AccountId == id);
        var seat = battle.First.Concat(battle.Second).Single(s => s.Role.Fighter.AccountId == id);
        var role = seat.Role;
        var won = isFirst == battle.Fight.FirstWon;
        var bonus = role.Bonus!;
        var teamPct = isFirst ? battle.FirstBonusPercent : battle.SecondBonusPercent;
        var honorMultiplier = DragonLegendBattleRules.IsDoubleHour(DateTimeOffset.FromUnixTimeMilliseconds(battle.AtMs)) ? 2 : 1;
        return new
        {
            id = battle.Id + "/" + id.ToString(CultureInfo.InvariantCulture),
            battle_id = battle.Id,
            player_id = id.ToString(CultureInfo.InvariantCulture),
            outcome = won ? "win" : "lose",
            points_change = role.Award,
            honor_change = role.Award,
            base_points = bonus.WindowBaseAward,
            base_honor = bonus.WindowBaseAward,
            bonus_points = bonus.BonusAward,
            bonus_honor = bonus.BonusAward,
            bonus_percent = (int)teamPct,
            honor_multiplier = honorMultiplier,
            attempts_left = role.BeforeAttempts == 0 ? 0 : role.BeforeAttempts - 1,
            rewarded = role.Award != 0,
            created_at = battle.AtMs / 1000,
            claimed_at = (confirmedAtMs ?? 0) / 1000,
            rewards = role.Award != 0 ? new[] { new { reward_type = DragonPoints, definition_id = 50019u, quantity = role.Award } } : []
        };
    }

    private static object BattleRecordProjection(CrossDragonLegendBattleFact battle, ulong id)
    {
        var first = battle.First.Any(s => s.Role.Fighter.AccountId == id);
        var friends = first ? battle.First : battle.Second;
        var opponents = first ? battle.Second : battle.First;
        var enemyLeader = first ? battle.SecondLeader : battle.FirstLeader;
        var self = friends.Single(s => s.Role.Fighter.AccountId == id).Role;

        var rounds = battle.Fight.Rounds.Select(round => new
        {
            winner_side = first == round.FirstWon ? "friend" : "enemy",
            friend_position = first ? round.FirstPosition : round.SecondPosition,
            enemy_position = first ? round.SecondPosition : round.FirstPosition,
            friend_hp_left = DragonLegendBattleRules.Total((first ? round.FirstHp : round.SecondHp).Values),
            enemy_hp_left = DragonLegendBattleRules.Total((first ? round.SecondHp : round.FirstHp).Values),
            friend_retired = first ? round.FirstRetired : round.SecondRetired,
            enemy_retired = first ? round.SecondRetired : round.FirstRetired
        }).ToArray();

        var enemyLeaderRole = opponents.Single(s => s.Role.Fighter.AccountId == enemyLeader).Role;
        var enemyName = enemyLeaderRole.Bot is { } enemyBot ? enemyBot.Name
            : WorldService.ReadSavedWorld(enemyLeaderRole.RealBefore()).Profile.Baseline.Role.Name;
        return new Dictionary<string, object?>
        {
            ["id"] = battle.Id,
            ["outcome"] = first == battle.Fight.FirstWon ? "win" : "lose",
            ["created_at"] = battle.AtMs / 1000,
            ["point_change"] = self.Award,
            ["honor_change"] = self.Award,
            ["enemy_name"] = enemyName,
            ["members"] = friends.Select(s => SeatView(s, true)).Concat(opponents.Select(s => SeatView(s, false))).ToArray(),
            ["rounds"] = rounds,
            ["mvps"] = battle.MvpNames,
            ["bonus_percent"] = (int)(first ? battle.FirstBonusPercent : battle.SecondBonusPercent)
        };

        object SeatView(CrossDragonLegendBattleSeat seat, bool friend)
        {
            var row = seat.Role;
            if (row.Bot is not null) return DragonLegendBotFill.MemberView(row, battle.Fight, friend, first);
            var world = WorldService.ReadSavedWorld(row.RealBefore());
            var profile = world.Profile.Baseline;
            var fighter = row.Fighter;
            var heroes = fighter.Actors.Where(a => a.HiddenWeapon is null)
                .Select(a => (Actor: a, Hero: DLHH.Protocol.Formation.V1.HeroSummary.Parser.ParseFrom(a.HeroSnapshot))).ToArray();
            var main = heroes.Single(p => p.Hero.HeroInstanceId == 1).Actor;
            var maximum = DragonLegendBattleRules.Total(heroes.Select(p => p.Hero.Health));
            var member = new Dictionary<string, object>
            {
                ["player_id"] = Number(fighter.AccountId),
                ["name"] = profile.Role.Name,
                ["server_id"] = (int)seat.ZoneId,
                ["server_name"] = seat.ZoneName,
                ["position"] = fighter.Position,
                ["level"] = profile.Role.Level,
                ["vip_level"] = profile.VipLevel,
                ["avatar_id"] = profile.Role.AvatarId,
                ["model_id"] = main.ModelId,
                ["quality"] = main.DisplayQuality,
                ["battle_power"] = world.Formation.Baseline.CombatPower,
                ["side"] = friend ? "friend" : "enemy",
                ["maximum_hp"] = maximum,
                ["current_hp"] = maximum,
                ["win_times"] = battle.Fight.Rounds.Count(round => friend == (round.FirstWon == first) &&
                    fighter.Position == (friend == first ? round.FirstPosition : round.SecondPosition))
            };
            if (fighter.Title is { } t)
            {
                member["honor"] = t.Honor;
                member["rank"] = t.Rank;
            }
            if (row.Bonus is { } b)
            {
                member["mvp"] = b.IsMvp;
                member["exp_bits"] = (int)b.ExpBits;
                member["exp_buff"] = (int)b.ExpBuff;
                member["active_bonus"] = b.ActiveBonus;
                member["friend_bonus"] = b.FriendBonus;
                member["guild_bonus"] = b.GuildBonus;
            }
            return member;
        }
    }

    // ========================================================================
    // Helpers & Cross-Store Source Validation
    // ========================================================================

    public static string QuickInviteKeyCross(ulong sequence, ulong targetCrossId)
    {
        Span<byte> buf = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(buf, sequence);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[8..], targetCrossId);
        var digest = SHA256.HashData(buf);
        var hash63 = BinaryPrimitives.ReadUInt64LittleEndian(digest) & 0x7FFF_FFFF_FFFF_FFFFUL;
        if (hash63 == 0) hash63 = 1;
        var rawId = (1UL << 63) | hash63;
        return "dl-invite-" + Number(rawId);
    }

    private static MailEntry BuildCrossWeekMail(DateOnly week, ulong crossPlayerId, int rank, uint honor, uint points, ulong gold, long cutoffMs)
    {
        var weekStr = DayText(week);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{Version}/week-mail/{weekStr}/{crossPlayerId}")));
        var mailId = BinaryPrimitives.ReadUInt64BigEndian(digest) & (ulong)long.MaxValue;
        if (mailId == 0) mailId = 1;
        var mail = new MailEntry
        {
            MailId = mailId,
            Category = MailCategory.System,
            Title = CrossMailTitle,
            Content = FormattableString.Invariant($"跨服龙神传说 {weekStr} 周荣誉榜第 {rank} 名，荣誉 {honor}。"),
            CreatedAtMs = checked((ulong)cutoffMs),
            ExpiresAtMs = BeastService.PermanentRankMailExpiryMs
        };
        mail.Attachments.Add(new MailAttachment { RewardType = 72, DefinitionId = 50019, Quantity = points });
        mail.Attachments.Add(new MailAttachment { RewardType = 52, DefinitionId = 50001, Quantity = gold });
        return mail;
    }

    private static byte[] ImmutableMailBytes(MailEntry mail)
    {
        var clone = mail.Clone();
        clone.Read = false;
        clone.Claimed = false;
        return clone.ToByteArray();
    }

    private IReadOnlyDictionary<uint, SaveData> CaptureAllZoneReads() =>
        _registry.Zones.ToDictionary(z => z.Entry.ZoneId, z => z.Store.Read());

    private static DragonLegendPlayerRecord? HomePlayer(SaveData data, ulong id) => data.DragonLegend!.Players.GetValueOrDefault(id);

    private static bool CanMatch(IReadOnlyDictionary<uint, SaveData> homes, DragonLegendTeamRecord team) =>
        team.Members.Keys.All(id => HomePlayer(homes[CrossRoleKey.Decode(id).ZoneId], id)?.Pending is null);

    private static bool HasLiveQueuePair(CrossDragonLegendState state, long at) =>
        state.Teams.Values.Where(t => t.Queue is { } q && at < q.ExpiresAtMs).Take(2).Count() == 2;

    private static IEnumerable<KeyValuePair<uint, DragonLegendTeamRecord>> EligibleQueues(CrossDragonLegendState state,
        IReadOnlyDictionary<uint, SaveData> homes, HashSet<ulong> connected) =>
        state.Teams.Where(p => p.Value.Queue is not null && p.Value.Members.Count == TeamSize &&
                p.Value.Members.Keys.All(connected.Contains) && CanMatch(homes, p.Value))
            .OrderBy(p => p.Value.Queue!.EnqueuedAtMs).ThenBy(p => p.Key);

    private static bool AllReady(DragonLegendTeamRecord team) =>
        team.Members.Count == TeamSize && team.Members.All(p => p.Key == team.Leader || p.Value.Ready);

    private static void ClearReadiness(DragonLegendTeamRecord team)
    {
        team.Queue = null;
        team.FightDeadlineAtMs = 0;
        foreach (var m in team.Members.Values) m.Ready = false;
    }

    private static void Join(CrossDragonLegendState state, uint teamId, DragonLegendTeamRecord team, ulong id,
        ulong sequence, long at, ulong chatWatermark, HashSet<ulong> pushedPeers)
    {
        foreach (var existing in team.Members.Keys) pushedPeers.Add(existing);
        var pos = Enumerable.Range(1, TeamSize).Select(v => (uint)v).First(v => team.Members.Values.All(m => m.Position != v));
        team.Members.Add(id, new DragonLegendTeamMember { Generation = sequence, Position = pos });
        state.Memberships.Add(sequence, new DragonLegendMembership(teamId, id, at, chatWatermark));
        foreach (var k in state.Invites.Where(p => p.Value.Target == id).Select(p => p.Key).ToArray())
            state.Invites.Remove(k);
        ClearReadiness(team);
        team.UpdatedAtMs = at;
    }

    private static void Depart(CrossDragonLegendState state, uint teamId, DragonLegendTeamRecord team, ulong id,
        long at, ulong chatWatermark, HashSet<ulong> pushedPeers)
    {
        var gen = team.Members[id].Generation;
        state.Memberships[gen] = state.Memberships[gen] with { LeftAtMs = at, LeftAfterChatSequence = chatWatermark };
        team.Members.Remove(id);
        foreach (var m in team.Members.Keys) pushedPeers.Add(m);
        foreach (var k in state.Invites.Where(p => p.Value.TeamId == teamId && (team.Members.Count == 0 || p.Value.Inviter == id)).Select(p => p.Key).ToArray())
            state.Invites.Remove(k);
        if (team.Members.Count == 0)
        {
            state.Teams.Remove(teamId);
            return;
        }
        if (id == team.Leader) team.Leader = team.Members.MinBy(p => p.Value.Position).Key;
        ClearReadiness(team);
        team.UpdatedAtMs = at;
    }

    private static void AdvanceRooms(CrossDragonLegendState state, long at, ulong chatWatermark, HashSet<ulong> pushedPeers)
    {
        foreach (var (teamId, team) in state.Teams.OrderBy(p => p.Key).ToArray())
        {
            if (team.FightDeadlineAtMs != 0 && team.FightDeadlineAtMs <= at)
                Depart(state, teamId, team, team.Leader, at, chatWatermark, pushedPeers);
            else if (team.Queue is { } q && q.ExpiresAtMs <= at)
            {
                foreach (var m in team.Members.Keys) pushedPeers.Add(m);
                ClearReadiness(team);
                team.UpdatedAtMs = at;
            }
        }
        foreach (var k in state.Invites.Where(p => Expired(p.Value, at)).Select(p => p.Key).ToArray())
            state.Invites.Remove(k);
    }

    private static bool Due(DragonLegendTeamRecord team, long at) =>
        team.FightDeadlineAtMs != 0 && team.FightDeadlineAtMs <= at || team.Queue is { } q && q.ExpiresAtMs <= at;

    private static bool Expired(DragonLegendInviteRecord invite, long at) => invite.CreatedAtMs + InvitationLifetimeMs <= at;

    private static KeyValuePair<uint, DragonLegendTeamRecord> FindTeam(CrossDragonLegendState state, ulong id) =>
        state.Teams.SingleOrDefault(p => p.Value.Members.ContainsKey(id));

    private static void RequireUnassigned(CrossDragonLegendState state, ulong id)
    {
        if (FindTeam(state, id).Value is not null) throw Reject(Changed, "该角色已有龙神传说队伍。");
    }

    private static DragonLegendInviteRecord InviteFor(CrossDragonLegendState state, string inviteId, ulong id)
    {
        if (!state.Invites.TryGetValue(inviteId, out var inv) || inv.Target != id)
            throw Reject(InvalidTarget, "龙神传说邀请无效或不属于该角色。");
        return inv;
    }

    private static DragonLegendTeamRecord ScopedTeam(CrossDragonLegendState state, ulong id, DragonLegendExpectation expected, bool leader = false)
    {
        if (!state.Teams.TryGetValue(expected.TeamId, out var team) ||
            !team.Members.TryGetValue(id, out var member) || member.Generation != expected.MembershipGeneration)
            throw Reject(Changed, "龙神传说队伍或入队代际已经改变。");
        if (leader && team.Leader != id) throw Reject(NotLeader, "该操作仅限龙神传说队长。");
        return team;
    }

    private static KeyValuePair<ulong, (uint Honor, long UpdatedAt)>[] RankSettlingWeek(CrossDragonLegendState state, DateOnly week,
        IEnumerable<CrossDragonLegendBattleFact> battles)
    {
        var tallies = week == state.FirstWeek && state.InitialWeekHonor is { } seed
            ? seed.ToDictionary(row => row.Key, row => (Honor: row.Value.Honor, UpdatedAt: row.Value.UpdatedAtMs)) : [];
        foreach (var b in battles)
            foreach (var seat in b.First.Concat(b.Second))
            {
                if (seat.Role.Award == 0) continue;
                var pid = seat.Role.Fighter.AccountId;
                tallies[pid] = (checked(tallies.GetValueOrDefault(pid).Honor + seat.Role.Award), b.AtMs);
            }
        return tallies.OrderByDescending(row => row.Value.Honor).ThenBy(row => row.Value.UpdatedAt).ThenBy(row => row.Key).ToArray();
    }

    private static DragonLegendRankEntry FrozenRank(CrossDragonLegendState state, DateOnly week, ulong id) =>
        state.FrozenTitleWeeks?.GetValueOrDefault(DayText(week))?.FirstOrDefault(row => row.AccountId == id,
            new DragonLegendRankEntry(id, 0, 0)) ?? new DragonLegendRankEntry(id, 0, 0);

    private static void AddTitles(Dictionary<string, object?> projection, DragonLegendRankEntry self)
    {
        projection["title"] = DragonLegendTitleRules.Project(DragonLegendTitleRules.Resolve(self.Honor, self.Rank));
        projection["titles"] = DragonLegendTitleRules.ProjectedRows;
    }

    private static uint Remaining(DragonLegendPlayerRecord? player, DateTimeOffset now) =>
        player is not null && player.Day == DragonLegendService.BusinessDayStatic(now) ? player.Remaining : FreeAttempts;

    private static uint WeeklyHonor(CrossDragonLegendPlayerRecord? player, DateTimeOffset now) =>
        player is not null && player.Week == DragonLegendService.BusinessWeek(now) ? player.Honor : 0u;

    internal static uint StoreBought(DragonLegendShopCounters? book, DragonLegendShopOffer offer, DateOnly day)
    {
        if (book is null) return 0;
        if (offer.LifetimeLimit != 0) return book.Lifetime.GetValueOrDefault(offer.Id);
        return offer.DailyLimit != 0 && book.DailyDay == day ? book.Daily.GetValueOrDefault(offer.Id) : 0;
    }

    private static bool ShopRewardAvailable(DragonLegendPlayerRecord? player, uint level, uint honor, DateOnly day, ulong points) =>
        DragonLegendShopCatalog.Rows.Any(offer => offer.Tab == 2 &&
            DragonLegendShopCatalog.Quote(offer, level, honor, StoreBought(player?.Shop, offer, day), points).Maximum != 0);

    private static ulong Points(EnterWorldResponse world) =>
        world.Wallet.Baseline.Currencies.SingleOrDefault(r => r.CurrencyId == DragonPoints)?.Balance ?? 0;

    private static ulong ParseId(string text) =>
        ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 && text == Number(id)
            ? id : throw Reject(ResultCode.BadPayload, "无效的角色编号。");

    private static string Number(ulong v) => v.ToString(CultureInfo.InvariantCulture);
    private static string DayText(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static long WeekStartMs(DateOnly w) => new DateTimeOffset(w.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
    private static ByteString JsonBytes(object v) => ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(v));
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);

    public static void ValidateZoneState(SaveData zoneData)
    {
        var sources = IndexWeekMailSources(zoneData);
        foreach (var acc in zoneData.Accounts.Where(a => a.World is not null))
        {
            foreach (var mail in WorldService.ReadSavedWorld(acc).Mailbox.Baseline.Mails)
            {
                VerifyProtectedWeekMail(acc.AccountId, mail, sources[(acc.AccountId, mail.MailId)]);
            }
        }
    }

    public void ValidateCrossStore(CrossSaveData crossData, IReadOnlyDictionary<uint, SaveData> zoneDataById) =>
        ValidateCrossStoreCore(crossData, zoneDataById, replayBattles: true);

    // A proof exists only after real engine replay of the authenticated root in this restore.
    internal sealed class VerifiedBattleSources
    {
        private readonly string _identity;
        private readonly string _signature;

        private VerifiedBattleSources(CrossSaveData cross) => (_identity, _signature) = (cross.CrossStoreIdentity, cross.Signature);

        internal static VerifiedBattleSources? Validate(CrossDragonLegendService owner, CrossSaveData cross,
            IReadOnlyDictionary<uint, SaveData> homes, VerifiedBattleSources? prior)
        {
            if (cross.DragonLegend is null && prior is null) return null;
            owner._registry.CrossStore.RequireAuthenticatedAuditSnapshot(cross);
            if (prior is not null && (prior._identity != cross.CrossStoreIdentity || prior._signature != cross.Signature))
                throw new InvalidDataException("Restored CrossDragonLegend source root changed after its original battle proof.");

            // The newly opened homes and their mirrors must still be checked after publication identity rotation.
            owner.ValidateCrossStoreCore(cross, homes, replayBattles: prior is null);
            return prior ?? new VerifiedBattleSources(cross);
        }
    }

    private void ValidateCrossStoreCore(CrossSaveData crossData, IReadOnlyDictionary<uint, SaveData> zoneDataById, bool replayBattles)
    {
        if (crossData.DragonLegend is not { } state) return;
        if (state.Version != Version || state.ActivatedAtMs <= 0 || state.ObservedAtMs < state.ActivatedAtMs || state.NextChatSequence == 0)
            throw new InvalidDataException("CrossDragonLegendState header is invalid.");

        foreach (var zData in zoneDataById.Values)
            ValidateZoneState(zData);

        if (state.BotFill is { } botFill &&
            (botFill.Version != DragonLegendBotFill.Version || botFill.ContractSha256 != DragonLegendBotFill.ContractSha256 ||
             !CrossP3bMigrationCommon.IsHex64(botFill.BeforeSaveSha256) || botFill.AtMs < state.ActivatedAtMs ||
             botFill.AtMs > state.ObservedAtMs || botFill.BeforeSequence > state.Sequence))
            throw new InvalidDataException("CrossDragonLegend robot fill activation header is invalid.");

        foreach (var (battleId, battle) in state.Battles)
        {
            if (battle.First.Length != TeamSize || battle.Second.Length != TeamSize)
                throw new InvalidDataException($"CrossDragonLegend battle {battleId} does not have 5v5 seats.");
            var seats = battle.First.Concat(battle.Second).ToArray();
            if (battle.BotFillRuleVersion is not null)
            {
                if (battle.BotFillRuleVersion != DragonLegendBotFill.Version || state.BotFill is not { } activation ||
                    battle.AtMs < activation.AtMs || battle.Sequence <= activation.BeforeSequence ||
                    battle.SecondTeamId != 0 || battle.SecondQueueId.Length != 0 || battle.SecondBonusPercent != 0 ||
                    battle.SecondLeader != battle.Second[0].Role.Fighter.AccountId ||
                    seats.Where(s => s.Role.Bot is not null).Any(s => s.ZoneId != 0 || s.ZoneName != DragonLegendBotFill.ZoneName ||
                        s.GuildName.Length != 0 || battle.HomeMirrorKeys.ContainsKey(s.Role.Fighter.AccountId)) ||
                    battle.MvpNames.Length > 2)
                    throw new InvalidDataException($"CrossDragonLegend robot battle {battleId} violates its F29 activation or seat identity.");
                if (replayBattles)
                {
                    // Fill reads power for the average and again at the corresponding opponent seat.
                    var frozenPower = new Dictionary<DragonLegendBattleRole, ulong>(ReferenceEqualityComparer.Instance);
                    DragonLegendBotFill.ValidateFill(DragonLegendBotFill.Arena(_catalogRoot), battle.Sequence,
                        battle.First.Select(s => s.Role).ToArray(), battle.Second.Select(s => s.Role).ToArray(), role =>
                            frozenPower.TryGetValue(role, out var power) ? power : frozenPower[role] = DragonLegendBotFill.RealPower(role));
                }
            }
            else if (seats.Any(s => s.Role.Bot is not null))
                throw new InvalidDataException($"CrossDragonLegend real battle {battleId} carries robot seats without the F29 rule version.");
            if (replayBattles)
                DragonLegendBattleRules.Replay(
                    battle.Sequence,
                    battle.First.Select(s => s.Role.Fighter).ToArray(),
                    battle.Second.Select(s => s.Role.Fighter).ToArray(),
                    battle.Fight);

            foreach (var seat in seats.Where(s => s.Role.Bot is null))
            {
                var pid = seat.Role.Fighter.AccountId;
                if (!battle.HomeMirrorKeys.TryGetValue(pid, out var mKey) ||
                    !zoneDataById.TryGetValue(seat.ZoneId, out var zData) ||
                    !zData.Operations.TryGetValue(mKey, out var op) ||
                    op.CrossDragonLegendMirror is not { Kind: "battle-award" } dm ||
                    dm.PointsGranted != seat.Role.Award || dm.Honor != seat.Role.Award ||
                    (dm.HomeSequence != 0 && (dm.BattleId != battleId || dm.CrossSequence != battle.Sequence ||
                        dm.BeforeAttempts != seat.Role.BeforeAttempts)))
                    throw new InvalidDataException($"CrossDragonLegend battle {battleId} participant {pid} failed Points==Honor mirror reconciliation.");
            }
        }

        if (state.InitialWeekHonor is not null && state.FrozenTitleWeeks is null)
            throw new InvalidDataException("CrossDragonLegend frozen title schedule is missing after activation.");
        var frozen = state.FrozenTitleWeeks;
        if (frozen is not null && frozen.Count != state.WeekSettlements.Count)
            throw new InvalidDataException("CrossDragonLegend frozen title schedule differs from the settled week count.");
        // Only the second restore pass can omit this pure shared replay, after authenticating
        // the exact shared snapshot already proved in the first pass.
        if (replayBattles && frozen is not null)
        {
            const long dayMs = 86_400_000;
            var byPeriodStart = state.WeekSettlements.Select(row => WeekStartMs(row.Week)).Distinct()
                .ToDictionary(start => start, _ => new List<CrossDragonLegendBattleFact>());
            if (byPeriodStart.Count != 0)
            {
                var first = byPeriodStart.Keys.Min();
                var last = byPeriodStart.Keys.Max();
                foreach (var battle in state.Battles.Values)
                {
                    if (battle.AtMs < first || battle.AtMs >= last + 7 * dayMs) continue;
                    var dayStart = battle.AtMs - (battle.AtMs - first) % dayMs;
                    // Keep the original [start, start+7d) proof even for older explicit settlement dates.
                    for (var start = Math.Min(dayStart, last); start >= first && start > dayStart - 7 * dayMs; start -= dayMs)
                        if (byPeriodStart.TryGetValue(start, out var rows)) rows.Add(battle);
                }
            }
            foreach (var settlement in state.WeekSettlements)
            {
                var week = settlement.Week;
                var battles = byPeriodStart[WeekStartMs(week)].OrderBy(b => b.Sequence);
                var expected = RankSettlingWeek(state, week, battles).Select((row, index) =>
                    new DragonLegendRankEntry(row.Key, row.Value.Honor, index + 1));
                if (!frozen.TryGetValue(DayText(week.AddDays(7)), out var ranked) || !ranked.SequenceEqual(expected))
                    throw new InvalidDataException($"CrossDragonLegend frozen title rankings for {week} do not replay.");
            }
        }

        foreach (var podium in state.PodiumSnapshots)
        {
            if (podium.RuleVersion != Version || podium.SourceMode != PodiumSourceMode || podium.Podium.Length > 3)
                throw new InvalidDataException($"CrossDragonLegend F22 podium snapshot {podium.PeriodId} has invalid header or count.");
            var unsigned = JsonSerializer.SerializeToUtf8Bytes(new
            {
                podium.RuleVersion,
                podium.SourceMode,
                podium.PeriodId,
                podium.SettledAtMs,
                podium.Podium
            });
            if (FormationReceiptPolicy.Hash(unsigned) != podium.SnapshotSha256 ||
                !_registry.CrossStore.VerifyPayload(PodiumDomain, unsigned, podium.Signature))
                throw new InvalidDataException($"CrossDragonLegend F22 podium snapshot {podium.PeriodId} failed HMAC verification.");
        }
    }
}
