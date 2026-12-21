using System.Buffers.Binary;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class PeakArenaService
{
    private const string AutomaticSignupKeyPrefix = "peakarena/auto-signup/";
    private const string AutomaticSignupSource = "server-arena-top10-v1";

    // The single-winner bracket awards a simulated draw to the second player.
    internal static bool PlayerOneWins(BattleCompletionReason outcome) => outcome switch
    {
        BattleCompletionReason.Victory => true,
        BattleCompletionReason.Defeat or BattleCompletionReason.Draw => false,
        _ => throw new InvalidDataException($"Peak Arena battle did not finish with a result: {outcome}.")
    };

    private sealed record AutomaticSignupEntrant(ulong CrossPlayerId, uint ZoneId, uint Rank, string SnapshotSha256);
    private sealed record AutomaticSignupBatch(string Source, string SeasonId, long ObservedAtMs, AutomaticSignupEntrant[] Entrants);

    private readonly P3cMultiZoneHost _host;
    private readonly CrossChampionNoticeService _notices;
    public PeakArenaCatalog Catalog { get; }

    public PeakArenaService(P3cMultiZoneHost host, CrossChampionNoticeService notices)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _notices = notices ?? throw new ArgumentNullException(nameof(notices));
        Catalog = new PeakArenaCatalog(host.CatalogRoot);
    }

    public static bool IsHomeReceipt(OperationRecord record) =>
        record.ReceiptFormat == PeakArenaCatalog.Version ||
        record.ReceiptFormat == PeakArenaCatalog.ShopVersion ||
        record.PeakArenaHomeTx is not null;

    public static bool IsProtectedMail(MailEntry mail) =>
        mail.Category == MailCategory.Battle &&
        mail.Action == MailAction.Arena &&
        (mail.Title.StartsWith("巅峰斗魂场", StringComparison.Ordinal) || mail.Title.StartsWith("巅峰助威", StringComparison.Ordinal));

    public static void RequireProtectedMail(SaveData data, ulong accountId, MailEntry mail) =>
        P3cMultiZoneHost.ValidateProtectedMail(data, accountId, mail, "peakarena");

    public bool IsActivated() => _host.ProjectCross(c => c.PeakArenaActivation is not null);

    public void Activate(DateTimeOffset now)
    {
        var anchorZone = _host.RequireZone(1u);
        var anchorBytes = anchorZone.Store.ExportSnapshot();
        var anchorData = anchorZone.Store.Read();
        if (TemporaryVipService.HasDue(anchorData, now) || DressService.HasTimedDue(anchorData, now))
            throw new InvalidDataException("Settle due temporary VIP and timed dresses before activating PA-cross-local-v1.");

        _host.CommitCross(Array.Empty<uint>(), (cross, _) =>
        {
            if (cross.PeakArenaActivation is not null)
                throw new InvalidDataException("PA-cross-local-v1 is already activated.");
            var atMs = now.ToUnixTimeMilliseconds();
            cross.PeakArenaActivation = new P3cFeatureActivation(
                PeakArenaCatalog.Version,
                PeakArenaCatalog.SourceSha256,
                atMs,
                1u,
                FormationReceiptPolicy.Hash(anchorBytes));
            cross.PeakArena ??= new PeakArenaCrossState();
            _host.AppendCrossOperation(
                cross,
                $"peakarena/activate/{atMs}",
                "peakarena",
                PeakArenaCatalog.Version,
                PeakArenaCatalog.SourceSha256,
                atMs,
                new { action = "activate", atMs },
                []);
            return true;
        });
    }

    // 212 GetPeakArenaState
    public GetPeakArenaStateResponse GetState(uint callerZoneId, ulong callerRoleAccountId, GetPeakArenaStateRequest request)
    {
        if (!request.Equals(new GetPeakArenaStateRequest()))
            throw new CommandRejectedException(ResultCode.BadPayload, "巅峰斗魂场状态读取不接受额外参数。");

        var now = _host.Clock.GetUtcNow();
        AdvanceTimeline(now);

        var zone = _host.RequireZone(callerZoneId);
        zone.Store.ReadUnsettledProjection(data =>
        {
            var account = WorldService.RequireAccount(data, callerRoleAccountId);
            if (account.World is null)
                throw new CommandRejectedException(ResultCode.RoleRequired, "角色尚未创建。");
            _ = WorldService.ReadSavedRoleHeader(account);
            return true;
        });
        var state = _host.ProjectCross(cross =>
        {
            RequireActivated(cross);
            return BuildProjection(cross, ResolveWindow(cross, now), callerZoneId, callerRoleAccountId, now);
        });
        state.Player ??= ReadLivePlayer(zone, callerRoleAccountId, now);
        return new GetPeakArenaStateResponse { State = state };
    }

    // 213 remains readable for old clients and historical operation IDs.
    public RegisterPeakArenaResponse Register(uint callerZoneId, ulong callerRoleAccountId, RegisterPeakArenaRequest request)
    {
        RequireOpId(request.OperationId);
        var now = _host.Clock.GetUtcNow();
        AdvanceTimeline(now);

        string homeKey = FormattableString.Invariant($"{callerRoleAccountId}/213/{Convert.ToHexString(request.OperationId.Span)}");
        var zone = _host.RequireZone(callerZoneId);
        // A cross batch publishes under cross -> home locks; borrow both committed snapshots in that order.
        var state = _host.ProjectCross(cross => zone.Store.ReadUnsettledProjection(zData =>
        {
            var account = WorldService.RequireAccount(zData, callerRoleAccountId);
            if (account.World is null)
                throw new CommandRejectedException(ResultCode.RoleRequired, "角色尚未创建。");
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.Settle(world, now); // detached for compatibility; no home publication
            var prior = zData.Operations.TryGetValue(homeKey, out var row)
                ? (row.RequestSha256, Valid: row.PeakArenaHomeTx is { Command: 213, Action: "register" })
                : ((string RequestSha256, bool Valid)?)null;
            RequireActivated(cross);
            var window = ResolveWindow(cross, now);
            if (prior is { } original)
            {
                if (original.RequestSha256 != FormationReceiptPolicy.Hash(request.ToByteArray()) || !original.Valid)
                    throw new CommandRejectedException(ResultCode.RequestConflict, "巅峰斗魂场报名操作号冲突。");
            }
            else
            {
                if (!window.IsActiveWeek || window.Phase != 2u)
                    throw new CommandRejectedException(ResultCode.RequestConflict, "当前不在巅峰斗魂场报名阶段（比赛周周一02:00-14:00开放）。");
                var crossId = CrossRoleKey.ForHomeRole(callerZoneId, callerRoleAccountId);
                if (!cross.PeakArena!.Seasons.TryGetValue(window.SeasonIndex, out var season) ||
                    !season.Registrants.ContainsKey(crossId))
                    throw new CommandRejectedException(ResultCode.ActivityUnavailable, "报名阶段按各服斗魂场真实前十名及等级条件自动报名。");
            }

            return BuildProjection(cross, window, callerZoneId, callerRoleAccountId, now,
                () => LivePlayer(zone, zData, account, world, now));
        }));
        return new RegisterPeakArenaResponse { Commit = new PeakArenaCommit { State = state } };
    }

    // 214 CheerPeakArena
    public CheerPeakArenaResponse Cheer(uint callerZoneId, ulong callerRoleAccountId, CheerPeakArenaRequest request)
    {
        RequireOpId(request.OperationId);
        if (string.IsNullOrWhiteSpace(request.MatchId) || request.TargetPlayerId == 0)
            throw new CommandRejectedException(ResultCode.BadPayload, "巅峰斗魂场助威参数不完整。");

        var now = _host.Clock.GetUtcNow();
        AdvanceTimeline(now);

        string opHex = Convert.ToHexString(request.OperationId.Span);
        string homeKey = $"{callerRoleAccountId}/214/{opHex}";
        string reqSha = FormationReceiptPolicy.Hash(request.ToByteArray());
        ulong callerCrossId = CrossRoleKey.ForHomeRole(callerZoneId, callerRoleAccountId);

        var response = _host.CommitCross([callerZoneId], (cross, zones) =>
        {
            RequireActivated(cross);
            var zData = zones[callerZoneId];
            var zone = _host.RequireZone(callerZoneId);
            var account = WorldService.RequireAccount(zData, callerRoleAccountId);
            if (account.World is null)
                throw new CommandRejectedException(ResultCode.RoleRequired, "角色尚未创建。");
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.Settle(world, now);

            if (zData.Operations.TryGetValue(homeKey, out var prior))
            {
                if (prior.RequestSha256 != reqSha || prior.PeakArenaHomeTx is null)
                    throw new CommandRejectedException(ResultCode.RequestConflict, "巅峰斗魂场助威操作号冲突。");
                var winReplay = ResolveWindow(cross, now);
                var replayCommit = new PeakArenaCommit
                {
                    State = BuildProjection(cross, winReplay, callerZoneId, callerRoleAccountId, now, () => LivePlayer(zone, zData, account, world, now))
                };
                replayCommit.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Where(c => c.CurrencyId == 3u).Select(c => c.Clone()));
                return new CheerPeakArenaResponse { Commit = replayCommit };
            }

            var window = ResolveWindow(cross, now);
            if (!window.IsActiveWeek || window.Phase is not (4u or 6u or 8u or 10u or 12u or 16u))
                throw new CommandRejectedException(ResultCode.RequestConflict, "当前不在正赛准备助威阶段（每日00:00-14:00开放助威）。");

            var season = EnsureSeason(cross.PeakArena!, window);
            var match = season.Matches.SingleOrDefault(m => m.MatchId == request.MatchId)
                ?? throw new CommandRejectedException(ResultCode.BadPayload, "指定的助威比赛不存在。");
            if (match.CheerPhase != window.Phase)
                throw new CommandRejectedException(ResultCode.RequestConflict, "该场比赛不在当前轮助威期内。");
            if (match.PlayerTwoCrossId == 0 || match.WinnerCrossId != 0)
                throw new CommandRejectedException(ResultCode.RequestConflict, "轮空场次或已结束场次无需助威。");
            if (request.TargetPlayerId != match.PlayerOneCrossId && request.TargetPlayerId != match.PlayerTwoCrossId)
                throw new CommandRejectedException(ResultCode.BadPayload, "助威目标不属于该场对阵选手。");
            if (season.Cheers.Any(c => c.CheererCrossId == callerCrossId && c.MatchId == match.MatchId))
                throw new CommandRejectedException(ResultCode.RequestConflict, "每场战斗只可任选一方助威一次。");

            // Debit 50 Diamonds from Wallet CurrencyId = 3 (single balance, Fix #1!)
            var diamondWallet = world.Wallet.Baseline.Currencies.SingleOrDefault(c => c.CurrencyId == 3u);
            if (diamondWallet is null || diamondWallet.Balance < PeakArenaCatalog.CheerCostDiamonds)
                throw new CommandRejectedException(ResultCode.ShopCurrencyNotEnough, "钻石不足50，无法助威。");

            account.World = world.ToByteArray();
            var beforeAcc = JsonSerializer.SerializeToUtf8Bytes(account);

            diamondWallet.Balance -= PeakArenaCatalog.CheerCostDiamonds;
            account.World = world.ToByteArray();

            if (request.TargetPlayerId == match.PlayerOneCrossId)
                match.PlayerOneCheerCount = checked(match.PlayerOneCheerCount + 1u);
            else
                match.PlayerTwoCheerCount = checked(match.PlayerTwoCheerCount + 1u);

            season.CheerPool = checked(season.CheerPool + PeakArenaCatalog.CheerCostDiamonds);
            long nowMs = now.ToUnixTimeMilliseconds();
            season.Cheers.Add(new PeakArenaCheerEntry(
                callerCrossId,
                callerZoneId,
                callerRoleAccountId,
                match.MatchId,
                window.Phase,
                request.TargetPlayerId,
                PeakArenaCatalog.CheerCostDiamonds,
                nowMs));

            var commit = new PeakArenaCommit
            {
                State = BuildProjection(cross, window, callerZoneId, callerRoleAccountId, now, () => LivePlayer(zone, zData, account, world, now))
            };
            commit.CurrencyBalances.Add(diamondWallet.Clone());
            var resp = new CheerPeakArenaResponse { Commit = commit };

            RecordHomeTx(zData, homeKey, reqSha, resp.ToByteArray(), nowMs, new PeakArenaHomeTxReceipt(
                PeakArenaCatalog.Version,
                PeakArenaCatalog.SourceSha256,
                214,
                "cheer",
                window.SeasonId,
                match.MatchId,
                request.TargetPlayerId,
                PeakArenaCatalog.CheerCostDiamonds,
                beforeAcc,
                FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(account))));

            _host.AppendCrossOperation(
                cross,
                $"peakarena/cheer/{window.SeasonId}/{match.MatchId}/{callerCrossId}/{opHex}",
                "peakarena",
                PeakArenaCatalog.Version,
                PeakArenaCatalog.SourceSha256,
                nowMs,
                new { action = "cheer", seasonId = window.SeasonId, matchId = match.MatchId, callerCrossId, targetId = request.TargetPlayerId },
                []);

            return resp;
        });

        var winAfter = _host.ProjectCross(c => ResolveWindow(c, now));
        _host.BroadcastPeakArenaChanged(winAfter.SeasonId, winAfter.Phase);
        return response;
    }

    // 215 GetPeakArenaReplay: return persisted PeakArenaReplayStateOps and deterministically backfill legacy saves with empty StateOps.
    public GetPeakArenaReplayResponse GetReplay(uint callerZoneId, ulong callerRoleAccountId, GetPeakArenaReplayRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.MatchId))
            throw new CommandRejectedException(ResultCode.BadPayload, "巅峰斗魂场战报回放缺少场次编号。");

        var now = _host.Clock.GetUtcNow();
        AdvanceTimeline(now);

        var frozen = _host.ProjectCross(cross =>
        {
            RequireActivated(cross);
            var window = ResolveWindow(cross, now);
            var season = FindSeasonForMatch(cross.PeakArena!, window, request.MatchId);
            var match = season?.Matches.SingleOrDefault(m => m.MatchId == request.MatchId);
            if (match is null || match.PlayerTwoCrossId == 0 || match.FrozenBattleResultBytes is not { Length: > 0 } ||
                !IsMatchRevealed(match, window, ComputeBattleRevealCount(season, window, now.ToUnixTimeMilliseconds())))
                return null;
            return new
            {
                season!.SeasonId, match.MatchId, match.WinnerCrossId, match.PlayerOneWon,
                First = season.Registrants[match.PlayerOneCrossId].FrozenSnapshot.ArenaPlayerBytes.ToArray(),
                Second = season.Registrants[match.PlayerTwoCrossId].FrozenSnapshot.ArenaPlayerBytes.ToArray(),
                Battle = match.FrozenBattleResultBytes.ToArray()
            };
        });
        if (frozen is null) return new GetPeakArenaReplayResponse { Available = false, MatchId = request.MatchId };
        var playerOne = ArenaPlayer.Parser.ParseFrom(frozen.First);
        var playerTwo = ArenaPlayer.Parser.ParseFrom(frozen.Second);
        var battleResult = BattleResult.Parser.ParseFrom(frozen.Battle);
        if (battleResult.StateOps.IsEmpty)
        {
            battleResult.StateOps = BuildReplayStateOps(
                frozen.SeasonId,
                frozen.MatchId,
                frozen.WinnerCrossId,
                frozen.PlayerOneWon,
                playerOne,
                playerTwo).ToByteString();
        }
        return new GetPeakArenaReplayResponse
        {
            Available = true,
            SeasonId = frozen.SeasonId,
            MatchId = frozen.MatchId,
            WinnerPlayerId = frozen.WinnerCrossId,
            PlayerOneWon = frozen.PlayerOneWon,
            PlayerOne = playerOne,
            PlayerTwo = playerTwo,
            BattleResult = battleResult
        };
    }

    internal static PeakArenaReplayStateOps BuildReplayStateOps(
        string seasonId,
        string matchId,
        ulong winnerCrossId,
        bool playerOneWon,
        ArenaPlayer playerOne,
        ArenaPlayer playerTwo) =>
        new()
        {
            SeasonId = seasonId,
            MatchId = matchId,
            WinnerPlayerId = winnerCrossId,
            PlayerOne = playerOne.Clone(),
            PlayerTwo = playerTwo.Clone(),
            Available = true,
            PlayerOneWon = playerOneWon
        };

    private static BattleResult BuildPeakReplayEnvelope(
        string seasonId,
        string matchId,
        ulong winnerCrossId,
        bool playerOneWon,
        P3cParticipantSnapshot first,
        P3cParticipantSnapshot second,
        DungeonBattleRun run)
    {
        var br = ArenaService.BuildStandaloneBattleEnvelope(run);
        br.StateOps = BuildReplayStateOps(
            seasonId,
            matchId,
            winnerCrossId,
            playerOneWon,
            ArenaPlayer.Parser.ParseFrom(first.ArenaPlayerBytes),
            ArenaPlayer.Parser.ParseFrom(second.ArenaPlayerBytes)).ToByteString();
        return br;
    }

    // 232 SettlePeakArena
    public SettlePeakArenaResponse Settle(uint callerZoneId, ulong callerRoleAccountId, SettlePeakArenaRequest request)
    {
        RequireOpId(request.OperationId);
        var now = _host.Clock.GetUtcNow();
        AdvanceTimeline(now);

        string opHex = Convert.ToHexString(request.OperationId.Span);
        string homeKey = $"{callerRoleAccountId}/232/{opHex}";
        string reqSha = FormationReceiptPolicy.Hash(request.ToByteArray());
        ulong callerCrossId = CrossRoleKey.ForHomeRole(callerZoneId, callerRoleAccountId);

        var (resp, mailDelivered) = _host.CommitCross([callerZoneId], (cross, zones) =>
        {
            RequireActivated(cross);
            var zData = zones[callerZoneId];
            var zone = _host.RequireZone(callerZoneId);
            var account = WorldService.RequireAccount(zData, callerRoleAccountId);
            if (account.World is null)
                throw new CommandRejectedException(ResultCode.RoleRequired, "角色尚未创建。");
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.Settle(world, now);

            if (zData.Operations.TryGetValue(homeKey, out var prior))
            {
                if (prior.RequestSha256 != reqSha || prior.PeakArenaHomeTx is null)
                    throw new CommandRejectedException(ResultCode.RequestConflict, "巅峰斗魂场结算操作号冲突。");
                var winReplay = ResolveWindow(cross, now);
                return (new SettlePeakArenaResponse
                {
                    Commit = new PeakArenaCommit { State = BuildProjection(cross, winReplay, callerZoneId, callerRoleAccountId, now, () => LivePlayer(zone, zData, account, world, now)) }
                }, false);
            }

            var window = ResolveWindow(cross, now);
            var season = EnsureSeason(cross.PeakArena!, window);
            if (ComputeRewardState(season, window, callerCrossId) != 1u)
                throw new CommandRejectedException(ResultCode.RequestConflict, "当前没有待结算的巅峰斗魂场奖励。");

            long nowMs = now.ToUnixTimeMilliseconds();
            var links = new List<P3cHomeMailLink>();
            DeliverDuePlayerSettlementInTx(cross, season, zones, callerCrossId, nowMs, links);
            season.SettledCommandPlayers.Add(callerCrossId);

            // Re-read updated world after mail delivery
            world = WorldService.ReadSavedWorld(account);
            var beforeAcc = JsonSerializer.SerializeToUtf8Bytes(account);
            var responseObj = new SettlePeakArenaResponse
            {
                Commit = new PeakArenaCommit
                {
                    State = BuildProjection(cross, window, callerZoneId, callerRoleAccountId, now, () => LivePlayer(zone, zData, account, world, now))
                }
            };

            RecordHomeTx(zData, homeKey, reqSha, responseObj.ToByteArray(), nowMs, new PeakArenaHomeTxReceipt(
                PeakArenaCatalog.Version,
                PeakArenaCatalog.SourceSha256,
                232,
                "settle",
                season.SeasonId,
                null,
                null,
                0UL,
                beforeAcc,
                FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(account))));

            _host.AppendCrossOperation(
                cross,
                $"peakarena/settle-cmd/{season.SeasonId}/{callerCrossId}/{opHex}",
                "peakarena",
                PeakArenaCatalog.Version,
                PeakArenaCatalog.SourceSha256,
                nowMs,
                new { action = "settle-cmd", seasonId = season.SeasonId, callerCrossId },
                []);

            return (responseObj, links.Count > 0);
        });

        if (mailDelivered)
            _host.NotifyMailboxChanged(callerZoneId, callerRoleAccountId, _host.RequireZone(callerZoneId));

        return resp;
    }

    public void AdvanceTimeline(DateTimeOffset now)
    {
        var mailNotifications = new List<(uint ZoneId, ulong RoleAccountId)>();
        IReadOnlyList<DLHH.Protocol.Chat.V1.SystemBarrageMessage> podiumBarrages = [];
        string? enrolledSeason = null;

        _host.AdvanceCross(cross => TimelineZones(cross, now), (cross, zones) =>
        {
            long nowMs = now.ToUnixTimeMilliseconds();
            cross.LastObservedAtMs = nowMs;

            var currentWin = ResolveWindow(cross, now);
            // Settle any previous seasons first, then advance current active season up to nowMs
            foreach (var s in cross.PeakArena!.Seasons.Values.OrderBy(x => x.SeasonIndex).ToArray())
            {
                if (s.SeasonIndex < currentWin.SeasonIndex || (!currentWin.IsActiveWeek && s.SeasonIndex == currentWin.SeasonIndex))
                {
                    AdvanceSeasonToPhase(cross, s, 99u, s.CycleMondayMs + 7L * 86_400_000L, zones, mailNotifications, ref podiumBarrages);
                }
            }
            if (currentWin.IsActiveWeek)
            {
                var curSeason = EnsureSeason(cross.PeakArena, currentWin);
                if (currentWin.Phase == 2u && !cross.Operations.ContainsKey(AutomaticSignupKeyPrefix + curSeason.SeasonId))
                {
                    var observed = _host.Clock.GetUtcNow();
                    var observedWindow = ResolveWindow(cross, observed);
                    if (observed >= now && observedWindow.Phase == 2u && observedWindow.SeasonIndex == curSeason.SeasonIndex)
                    {
                        CaptureAutomaticSignups(cross, curSeason, zones, observed);
                        cross.LastObservedAtMs = observed.ToUnixTimeMilliseconds();
                        enrolledSeason = curSeason.SeasonId;
                    }
                }
                AdvanceSeasonToPhase(cross, curSeason, currentWin.Phase, nowMs, zones, mailNotifications, ref podiumBarrages);
            }
        });

        foreach (var (zId, rId) in mailNotifications.Distinct())
            _host.NotifyMailboxChanged(zId, rId, _host.RequireZone(zId));
        if (podiumBarrages.Count > 0) _notices.PublishSettlements(now.ToUnixTimeMilliseconds());
        if (enrolledSeason is not null) _host.BroadcastPeakArenaChanged(enrolledSeason, 2u);
    }

    private uint[]? TimelineZones(CrossSaveData cross, DateTimeOffset now)
    {
        if (!NeedsTimelineAdvance(cross, now)) return null;
        var window = ResolveWindow(cross, now);
        var seasons = cross.PeakArena!.Seasons;
        var current = seasons.GetValueOrDefault(window.SeasonIndex);
        if (window.IsActiveWeek && window.Phase == 2u &&
            (current is null || !cross.Operations.ContainsKey(AutomaticSignupKeyPrefix + current.SeasonId)))
            return _host.Zones.Select(z => z.ZoneId).ToArray(); // Enrollment needs the true top ten in every zone.

        var targets = new HashSet<uint>();
        foreach (var season in seasons.Values)
        {
            bool old = season.SeasonIndex < window.SeasonIndex || (!window.IsActiveWeek && season.SeasonIndex == window.SeasonIndex);
            if (!old && (!window.IsActiveWeek || season != current)) continue;
            uint phase = old ? 99u : window.Phase;
            long at = old ? season.CycleMondayMs + 7L * 86_400_000L : now.ToUnixTimeMilliseconds();
            bool sweep = old && !season.SundayFinalSweepDone;
            // Until this advancement determines winners, any registered role can earn the next due band payout.
            var dueBands = KnockoutStages(season.CycleMondayMs).Where(s => s.EliminatedBand != 0 && at >= s.DayEndMs &&
                !season.DailyEliminationSettledPhases.Contains(s.BattlePhase)).ToArray();
            bool unassigned = dueBands.Any(s => !season.SimulatedBattlePhases.Contains(s.BattlePhase)) ||
                (phase >= 4u && !season.AuditionCutFinalized && season.Registrants.Count > 64);
            targets.UnionWith(season.Registrants.Values.Where(r => !season.RankMailDeliveredPlayers.Contains(r.CrossPlayerId) &&
                (sweep || unassigned || dueBands.Any(s => s.EliminatedBand == r.FinalRankBand))).Select(r => r.ZoneId));
            if (sweep)
                targets.UnionWith(season.Cheers.Where(c => !season.CheerDividendDeliveredPlayers.Contains(c.CheererCrossId)).Select(c => CrossRoleKey.Decode(c.CheererCrossId).ZoneId));
        }
        foreach (var zone in _host.Zones)
            if (!targets.Contains(zone.ZoneId) && zone.Store.HasAutomaticSettlementWork())
                targets.Add(zone.ZoneId);
        return targets.ToArray();
    }

    private void CaptureAutomaticSignups(CrossSaveData cross, PeakArenaSeasonRecord season,
        IReadOnlyDictionary<uint, SaveData> zones, DateTimeOffset observed)
    {
        long observedAtMs = observed.ToUnixTimeMilliseconds();
        var entrants = new List<AutomaticSignupEntrant>();
        foreach (var (zoneId, zone) in zones.OrderBy(pair => pair.Key))
        {
            if (zone.Arena is not { } arena) continue;
            for (uint rank = 1; rank <= PeakArenaCatalog.MaxArenaSignupRank; rank++)
            {
                if (!arena.Ranks.TryGetValue(rank, out var seat) || seat.Robot) continue;
                var account = WorldService.RequireAccount(zone, seat.Identity);
                if (account.Arena?.Rank != rank || account.World is null)
                    throw new InvalidDataException($"PeakArena automatic signup rank {rank} has no matching saved role in zone {zoneId}.");
                if (WorldService.ReadSavedWorld(account).Profile.Baseline.Role.Level < PeakArenaCatalog.OpenLevel) continue;

                ulong crossId = CrossRoleKey.ForHomeRole(zoneId, account.AccountId);
                if (season.Registrants.ContainsKey(crossId)) continue; // Keep historical, client-signed enrollment intact.
                var snapshot = _host.CaptureParticipant(zoneId, zone, account.AccountId, observed);
                season.Registrants.Add(crossId, new PeakArenaRegistrant
                {
                    CrossPlayerId = crossId,
                    ZoneId = zoneId,
                    RoleAccountId = account.AccountId,
                    ZoneName = snapshot.ZoneName,
                    RegisteredAtMs = observedAtMs,
                    ArenaRankAtSignup = rank,
                    FrozenSnapshot = snapshot
                });
                entrants.Add(new AutomaticSignupEntrant(crossId, zoneId, rank, SnapshotSha256(snapshot)));
            }
        }

        _host.AppendCrossOperation(cross, AutomaticSignupKeyPrefix + season.SeasonId, "peakarena",
            PeakArenaCatalog.Version, PeakArenaCatalog.SourceSha256, observedAtMs,
            new AutomaticSignupBatch(AutomaticSignupSource, season.SeasonId, observedAtMs, entrants.ToArray()), []);
    }

    private static string SnapshotSha256(P3cParticipantSnapshot snapshot) =>
        FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(snapshot));

    private static bool NeedsTimelineAdvance(CrossSaveData cross, DateTimeOffset now)
    {
        if (cross.PeakArenaActivation is null || cross.PeakArena is not { } data ||
            now.ToUnixTimeMilliseconds() < cross.LastObservedAtMs)
            return false;
        var window = ResolveWindow(cross, now);
        if (data.Seasons.Values.Any(s => !s.SundayFinalSweepDone &&
            (s.SeasonIndex < window.SeasonIndex || (!window.IsActiveWeek && s.SeasonIndex == window.SeasonIndex))))
            return true;
        if (!window.IsActiveWeek) return false;
        var current = data.Seasons.Values.SingleOrDefault(s => s.SeasonIndex == window.SeasonIndex);
        if (current is null) return true;
        if (window.Phase == 2u && !cross.Operations.ContainsKey(AutomaticSignupKeyPrefix + current.SeasonId)) return true;
        if (window.Phase >= 19 && !current.PodiumRecorded || window.Phase >= 4 && !current.AuditionCutFinalized) return true;
        var at = now.ToUnixTimeMilliseconds();
        const long H = 3_600_000L;
        if (window.Phase >= 3u && current.Registrants.Count > 0 &&
            current.CompletedAuditionRounds < (window.Phase > 3u ? 8 : Math.Clamp((int)((at - (current.CycleMondayMs + 14 * H)) / H) + 1, 0, 8)))
            return true;
        return KnockoutStages(current.CycleMondayMs).Any(s =>
            (window.Phase >= s.BattlePhase && !current.SimulatedBattlePhases.Contains(s.BattlePhase)) ||
            (s.NextCheerPhase < 19 && window.Phase >= s.NextCheerPhase &&
              current.Matches.Any(m => m.BattlePhase == s.BattlePhase && m.WinnerCrossId != 0) &&
              !current.Matches.Any(m => m.BattlePhase == s.NextCheerPhase + 1)) ||
            (s.EliminatedBand > 0u && at >= s.DayEndMs && !current.DailyEliminationSettledPhases.Contains(s.BattlePhase)));
    }

    private static (uint BattlePhase, string RoundName, uint NextCheerPhase, string NextRoundName, uint EliminatedBand, long DayEndMs)[]
        KnockoutStages(long mon)
    {
        const long D = 86_400_000L;
        return
        [
            (5u,  "64强", 6u,  "32强", 64u, mon + 2 * D),
            (7u,  "32强", 8u,  "16强", 32u, mon + 3 * D),
            (9u,  "16强", 10u, "8强",  16u, mon + 4 * D),
            (11u, "8强",  12u, "4强",  8u,  mon + 5 * D),
            (13u, "4强",  16u, "决赛", 0u,  mon + 6 * D),
            (17u, "决赛", 19u, "",     0u,  mon + 7 * D)
        ];
    }

    private void AdvanceSeasonToPhase(
        CrossSaveData cross,
        PeakArenaSeasonRecord season,
        uint targetPhase,
        long nowMs,
        IReadOnlyDictionary<uint, SaveData> zones,
        List<(uint ZoneId, ulong RoleAccountId)> mailNotifications,
        ref IReadOnlyList<DLHH.Protocol.Chat.V1.SystemBarrageMessage> podiumBarrages)
    {
        const long H = 3_600_000L;
        const long D = 24L * H;
        long mon = season.CycleMondayMs;
        FrozenPvpReplay? battles = null;

        // 1. Audition Swiss rounds during/after Phase 3 (Mon 14:00..21:00 -> 8 rounds)
        if (targetPhase >= 3u && season.Registrants.Count > 0)
        {
            int dueRounds = targetPhase > 3u
                ? 8
                : Math.Clamp((int)((nowMs - (mon + 14 * H)) / H) + 1, 0, 8);
            while (season.CompletedAuditionRounds < dueRounds)
            {
                int r = season.CompletedAuditionRounds + 1;
                RunAuditionRound(season, r, battles ??= new());
                season.CompletedAuditionRounds = r;
            }
        }

        // 2. Finalize Audition Top-64 cut & seed R64 bracket at Phase >= 4 (Tue 00:00)
        if (targetPhase >= 4u && !season.AuditionCutFinalized)
        {
            FinalizeAuditionAndSeedR64(cross, season, mon + D, zones, mailNotifications);
            season.AuditionCutFinalized = true;
        }

        // 3. Knockout rounds progression
        foreach (var st in KnockoutStages(mon))
        {
            if (targetPhase >= st.BattlePhase && !season.SimulatedBattlePhases.Contains(st.BattlePhase))
            {
                SimulateKnockoutPhase(season, st.BattlePhase, st.RoundName, battles ??= new());
                season.SimulatedBattlePhases.Add(st.BattlePhase);
            }
            if (st.NextCheerPhase < 19u && targetPhase >= st.NextCheerPhase)
            {
                SeedNextKnockoutRoundIfAbsent(season, st.BattlePhase, st.RoundName, st.NextCheerPhase, st.NextRoundName);
            }
            // Daily 24:00 elimination reward settlement (help.lua:766)
            if (st.EliminatedBand > 0u && nowMs >= st.DayEndMs && !season.DailyEliminationSettledPhases.Contains(st.BattlePhase))
            {
                SettleEliminatedBandMails(cross, season, st.EliminatedBand, st.DayEndMs, zones, mailNotifications);
                season.DailyEliminationSettledPhases.Add(st.BattlePhase);
            }
        }

        // A first read can jump straight into the finals. Count only real matches after seeding.
        long finalCutoffMs = PeakArenaCatalog.FinalsRevealEndMs(mon, CountFinalBattles(season));
        if (targetPhase >= 17u && nowMs >= finalCutoffMs && !season.PodiumRecorded)
        {
            AssignTop4FinalRanks(season);
            RecordChampionAndF22Podium(cross, season, finalCutoffMs, ref podiumBarrages);
            season.PodiumRecorded = true;
        }

        // 5. At Sunday 24:00 rollover (targetPhase == 99): auto-deliver all remaining Top-4 rank mails & cheer pool dividends/refunds
        if (targetPhase == 99u && !season.SundayFinalSweepDone)
        {
            SweepSundayFinalMailsAndCheerPool(cross, season, mon + 7 * D, zones, mailNotifications);
            season.SundayFinalSweepDone = true;
        }
    }

    private static void RunAuditionRound(PeakArenaSeasonRecord season, int roundNumber, FrozenPvpReplay battles)
    {
        var ordered = season.Registrants.Values
            .OrderByDescending(r => r.AuditionPoints)
            .ThenBy(r => r.RegisteredAtMs)
            .ThenBy(r => r.CrossPlayerId)
            .ToList();

        if (ordered.Count == 1)
        {
            ordered[0].AuditionPoints += 30u;
            ordered[0].AuditionWins += 1u;
            ordered[0].HadAuditionBye = true;
            return;
        }

        PeakArenaRegistrant? byePlayer = null;
        if (ordered.Count % 2 == 1)
        {
            byePlayer = ordered.LastOrDefault(x => !x.HadAuditionBye) ?? ordered[^1];
            ordered.Remove(byePlayer);
            byePlayer.AuditionPoints += 30u;
            byePlayer.AuditionWins += 1u;
            byePlayer.HadAuditionBye = true;
        }

        var used = new HashSet<ulong>();
        for (int i = 0; i < ordered.Count; i++)
        {
            var p1 = ordered[i];
            if (used.Contains(p1.CrossPlayerId)) continue;
            used.Add(p1.CrossPlayerId);

            // Prefer opponent not yet faced; fallback to closest available
            PeakArenaRegistrant? p2 = null;
            for (int j = i + 1; j < ordered.Count; j++)
            {
                if (!used.Contains(ordered[j].CrossPlayerId) && !p1.AuditionOpponentHistory.Contains(ordered[j].CrossPlayerId))
                {
                    p2 = ordered[j];
                    break;
                }
            }
            p2 ??= ordered.Skip(i + 1).First(x => !used.Contains(x.CrossPlayerId));
            used.Add(p2.CrossPlayerId);

            p1.AuditionOpponentHistory.Add(p2.CrossPlayerId);
            p2.AuditionOpponentHistory.Add(p1.CrossPlayerId);

            var seedPayload = FormattableString.Invariant($"{season.SeasonId}/R{roundNumber}/{p1.CrossPlayerId}/{p2.CrossPlayerId}");
            var seed = HMACSHA256.HashData("PA-audition-v1"u8, Encoding.UTF8.GetBytes(seedPayload));
            var run = battles.Simulate(
                seed,
                p1.FrozenSnapshot.BattleActors,
                p2.FrozenSnapshot.BattleActors);
            bool p1Won = PlayerOneWins(run.Script.Completion);
            (season.AuditionBattles ??= []).Add(new PeakArenaAuditionFight(
                roundNumber, p1.CrossPlayerId, p2.CrossPlayerId,
                BattleId(seed), p1Won, FormationReceiptPolicy.Hash(run.Script.ToByteArray())));
            if (p1Won)
            {
                p1.AuditionPoints += 30u;
                p1.AuditionWins += 1u;
                p2.AuditionPoints += 10u;
            }
            else
            {
                p2.AuditionPoints += 30u;
                p2.AuditionWins += 1u;
                p1.AuditionPoints += 10u;
            }
        }
    }

    private void FinalizeAuditionAndSeedR64(
        CrossSaveData cross,
        PeakArenaSeasonRecord season,
        long cutoffMs,
        IReadOnlyDictionary<uint, SaveData> zones,
        List<(uint ZoneId, ulong RoleAccountId)> mailNotifications)
    {
        // Strict tie-break per help.lua:759: (Points DESC, RegisteredAtMs ASC, CrossPlayerId ASC)
        var ranked = season.Registrants.Values
            .OrderByDescending(r => r.AuditionPoints)
            .ThenBy(r => r.RegisteredAtMs)
            .ThenBy(r => r.CrossPlayerId)
            .ToArray();

        int m = Math.Min(64, ranked.Length);
        season.SeededCrossPlayerIds = ranked.Take(m).Select(x => x.CrossPlayerId).ToArray();
        season.SeaSelectCutoff = m > 0 ? ranked[m - 1].AuditionPoints : 0u;

        // Registrants ranked > 64 receive RankBand = 0 participation reward at Mon 24:00
        for (int i = 64; i < ranked.Length; i++)
            ranked[i].FinalRankBand = 0u;
        if (ranked.Length > 64)
            SettleEliminatedBandMails(cross, season, 0u, cutoffMs, zones, mailNotifications);

        if (m == 0) return;

        // Standard 64-seed fold with honest <64 real byes (Case A double-empty omitted, Case B single-player bye, Case C 2-player match)
        int revealIdx = 0;
        for (uint b = 0; b < 32u; b++)
        {
            int s1 = PeakArenaCatalog.Seeds64[2 * b];
            int s2 = PeakArenaCatalog.Seeds64[2 * b + 1];
            ulong p1 = s1 <= m ? season.SeededCrossPlayerIds[s1 - 1] : 0UL;
            ulong p2 = s2 <= m ? season.SeededCrossPlayerIds[s2 - 1] : 0UL;
            if (p1 == 0 && p2 == 0) continue; // Case A: omit double-empty slot
            if (p1 == 0 && p2 != 0) (p1, p2) = (p2, 0UL); // Normalize single player into PlayerOne

            season.Matches.Add(new PeakArenaMatchRecord
            {
                MatchId = $"S{season.SeasonId}-R64-{b}",
                Round = "64强",
                CheerPhase = 4u,
                BattlePhase = 5u,
                BracketIndex = b,
                PlayerOneCrossId = p1,
                PlayerTwoCrossId = p2,
                RevealOrderIndex = p2 == 0 ? -1 : revealIdx++
            });
        }
    }

    private static void SimulateKnockoutPhase(PeakArenaSeasonRecord season, uint battlePhase, string roundName, FrozenPvpReplay battles)
    {
        var roundMatches = season.Matches
            .Where(m => m.BattlePhase == battlePhase)
            .OrderBy(m => m.Round == "季军赛" ? 0 : 1)
            .ThenBy(m => m.BracketIndex)
            .ToArray();

        uint eliminatedBand = roundName switch
        {
            "64强" => 64u,
            "32强" => 32u,
            "16强" => 16u,
            "8强" => 8u,
            _ => 9999u
        };

        foreach (var m in roundMatches)
        {
            if (m.PlayerTwoCrossId == 0)
            {
                // Case B: Honest real bye -> PlayerOne advances directly with zero fake battle script!
                m.WinnerCrossId = m.PlayerOneCrossId;
                m.PlayerOneWon = true;
                continue;
            }

            var r1 = season.Registrants[m.PlayerOneCrossId];
            var r2 = season.Registrants[m.PlayerTwoCrossId];
            var run = battles.Simulate(
                KnockoutSeed(season.SeasonId, m.MatchId),
                r1.FrozenSnapshot.BattleActors,
                r2.FrozenSnapshot.BattleActors);

            bool p1Won = PlayerOneWins(run.Script.Completion);
            m.PlayerOneWon = p1Won;
            m.WinnerCrossId = p1Won ? m.PlayerOneCrossId : m.PlayerTwoCrossId;
            ulong loserId = p1Won ? m.PlayerTwoCrossId : m.PlayerOneCrossId;
            if (eliminatedBand != 9999u)
                season.Registrants[loserId].FinalRankBand = eliminatedBand;

            var br = BuildPeakReplayEnvelope(
                season.SeasonId,
                m.MatchId,
                m.WinnerCrossId,
                p1Won,
                r1.FrozenSnapshot,
                r2.FrozenSnapshot,
                run);
            m.FrozenBattleResultBytes = br.ToByteArray();
        }
    }

    private static void SeedNextKnockoutRoundIfAbsent(
        PeakArenaSeasonRecord season,
        uint prevBattlePhase,
        string prevRoundName,
        uint nextCheerPhase,
        string nextRoundName)
    {
        uint nextBattlePhase = nextCheerPhase + 1u;
        if (season.Matches.Any(m => m.BattlePhase == nextBattlePhase))
            return;

        if (prevRoundName == "4强")
        {
            var sfs = season.Matches.Where(m => m.Round == "4强").OrderBy(m => m.BracketIndex).ToArray();
            if (sfs.Length == 0) return;

            ulong sf0Win = sfs.ElementAtOrDefault(0)?.WinnerCrossId ?? 0UL;
            ulong sf1Win = sfs.ElementAtOrDefault(1)?.WinnerCrossId ?? 0UL;
            ulong sf0Lose = sfs.ElementAtOrDefault(0) is { } m0 && m0.PlayerTwoCrossId != 0
                ? (m0.WinnerCrossId == m0.PlayerOneCrossId ? m0.PlayerTwoCrossId : m0.PlayerOneCrossId)
                : 0UL;
            ulong sf1Lose = sfs.ElementAtOrDefault(1) is { } m1 && m1.PlayerTwoCrossId != 0
                ? (m1.WinnerCrossId == m1.PlayerOneCrossId ? m1.PlayerTwoCrossId : m1.PlayerOneCrossId)
                : 0UL;

            int rev = 0;
            if (sf0Lose != 0 || sf1Lose != 0)
            {
                if (sf0Lose == 0) (sf0Lose, sf1Lose) = (sf1Lose, 0UL);
                season.Matches.Add(new PeakArenaMatchRecord
                {
                    MatchId = $"S{season.SeasonId}-THIRD-0",
                    Round = "季军赛",
                    CheerPhase = 16u,
                    BattlePhase = 17u,
                    BracketIndex = 0u,
                    PlayerOneCrossId = sf0Lose,
                    PlayerTwoCrossId = sf1Lose,
                    RevealOrderIndex = sf1Lose == 0 ? -1 : rev++
                });
            }
            if (sf0Win != 0 || sf1Win != 0)
            {
                if (sf0Win == 0) (sf0Win, sf1Win) = (sf1Win, 0UL);
                season.Matches.Add(new PeakArenaMatchRecord
                {
                    MatchId = $"S{season.SeasonId}-FINAL-0",
                    Round = "决赛",
                    CheerPhase = 16u,
                    BattlePhase = 17u,
                    BracketIndex = 0u,
                    PlayerOneCrossId = sf0Win,
                    PlayerTwoCrossId = sf1Win,
                    RevealOrderIndex = sf1Win == 0 ? -1 : rev++
                });
            }
            return;
        }

        int parentCount = prevRoundName switch { "64强" => 16, "32强" => 8, "16强" => 4, "8强" => 2, _ => 0 };
        var prevBySlot = season.Matches.Where(m => m.Round == prevRoundName).ToDictionary(m => m.BracketIndex);
        int reveal = 0;
        for (uint b = 0; b < (uint)parentCount; b++)
        {
            ulong p1 = prevBySlot.TryGetValue(2 * b, out var c1) ? c1.WinnerCrossId : 0UL;
            ulong p2 = prevBySlot.TryGetValue(2 * b + 1, out var c2) ? c2.WinnerCrossId : 0UL;
            if (p1 == 0 && p2 == 0) continue;
            if (p1 == 0 && p2 != 0) (p1, p2) = (p2, 0UL);

            season.Matches.Add(new PeakArenaMatchRecord
            {
                MatchId = $"S{season.SeasonId}-{nextRoundName}-{b}",
                Round = nextRoundName,
                CheerPhase = nextCheerPhase,
                BattlePhase = nextBattlePhase,
                BracketIndex = b,
                PlayerOneCrossId = p1,
                PlayerTwoCrossId = p2,
                RevealOrderIndex = p2 == 0 ? -1 : reveal++
            });
        }
    }

    private static void AssignTop4FinalRanks(PeakArenaSeasonRecord season)
    {
        var finalMatch = season.Matches.SingleOrDefault(m => m.Round == "决赛");
        if (finalMatch is not null && finalMatch.WinnerCrossId != 0)
        {
            season.Registrants[finalMatch.WinnerCrossId].FinalRankBand = 1u;
            if (finalMatch.PlayerTwoCrossId != 0)
            {
                ulong runnerUp = finalMatch.WinnerCrossId == finalMatch.PlayerOneCrossId
                    ? finalMatch.PlayerTwoCrossId
                    : finalMatch.PlayerOneCrossId;
                season.Registrants[runnerUp].FinalRankBand = 2u;
            }
        }
        var thirdMatch = season.Matches.SingleOrDefault(m => m.Round == "季军赛");
        if (thirdMatch is not null && thirdMatch.WinnerCrossId != 0)
        {
            season.Registrants[thirdMatch.WinnerCrossId].FinalRankBand = 3u;
            if (thirdMatch.PlayerTwoCrossId != 0)
            {
                ulong fourth = thirdMatch.WinnerCrossId == thirdMatch.PlayerOneCrossId
                    ? thirdMatch.PlayerTwoCrossId
                    : thirdMatch.PlayerOneCrossId;
                season.Registrants[fourth].FinalRankBand = 4u;
            }
        }
    }

    private void RecordChampionAndF22Podium(
        CrossSaveData cross,
        PeakArenaSeasonRecord season,
        long settledAtMs,
        ref IReadOnlyList<DLHH.Protocol.Chat.V1.SystemBarrageMessage> podiumBarrages)
    {
        var champion = season.Registrants.Values.SingleOrDefault(r => r.FinalRankBand == 1u);
        if (champion is not null && !cross.PeakArena!.Champions.Any(c => c.SeasonIndex == season.SeasonIndex))
        {
            var champPlayer = ArenaPlayer.Parser.ParseFrom(champion.FrozenSnapshot.ArenaPlayerBytes);
            champPlayer.Rank = 1u;
            champPlayer.PeakArenaSeasonId = season.SeasonId;
            cross.PeakArena.Champions.Insert(0, new PeakArenaChampionEntry(
                season.SeasonIndex,
                season.SeasonId,
                champion.CrossPlayerId,
                champion.ZoneId,
                champion.ZoneName,
                champPlayer.ToByteArray(),
                settledAtMs));
        }

        var podiumCandidates = season.Registrants.Values
            .Where(r => r.FinalRankBand is 1u or 2u or 3u)
            .OrderBy(r => r.FinalRankBand)
            .Select(r => new CrossPodiumCandidate(
                r.FinalRankBand,
                r.ZoneId,
                r.RoleAccountId,
                r.CrossPlayerId,
                r.ZoneName,
                r.FrozenSnapshot.RoleName,
                r.FrozenSnapshot.Quality))
            .ToArray();

        if (podiumCandidates.Length > 0)
        {
            // Valid until next active week's Sunday 14:00 (14 days)
            long validUntilMs = season.CycleMondayMs + 20L * 86_400_000L + 14L * 3_600_000L;
            podiumBarrages = _notices.RecordPodiumSettlementInTransaction(
                cross,
                CrossChampionNoticeService.ModePeakArena64,
                $"PA-{season.SeasonId}",
                podiumCandidates,
                settledAtMs,
                validUntilMs);
        }
    }

    private void SettleEliminatedBandMails(
        CrossSaveData cross,
        PeakArenaSeasonRecord season,
        uint rankBand,
        long settledAtMs,
        IReadOnlyDictionary<uint, SaveData> zones,
        List<(uint ZoneId, ulong RoleAccountId)> mailNotifications)
    {
        var recipients = season.Registrants.Values
            .Where(r => r.FinalRankBand == rankBand && !season.RankMailDeliveredPlayers.Contains(r.CrossPlayerId))
            .OrderBy(r => r.CrossPlayerId)
            .ToArray();
        if (recipients.Length == 0) return;

        string crossOpKey = $"peakarena/settle-band/{season.SeasonId}/{rankBand}";
        var opPayload = new { action = "settle-band", seasonId = season.SeasonId, rankBand, recipients = recipients.Select(x => x.CrossPlayerId).ToArray() };
        string payloadSha = FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(opPayload));

        var links = new List<P3cHomeMailLink>(recipients.Length);
        foreach (var reg in recipients)
        {
            var tier = PeakArenaCatalog.TierForBand(rankBand);
            string eventHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{crossOpKey}/{reg.CrossPlayerId}")).AsSpan(0, 16));
            var link = _host.DeliverProtectedCrossMail(
                zones[reg.ZoneId],
                reg.ZoneId,
                reg.RoleAccountId,
                "peakarena",
                eventHex,
                PeakArenaCatalog.Version,
                crossOpKey,
                payloadSha,
                settledAtMs,
                mailId => BuildRankRewardMail(mailId, season.SeasonId, tier, settledAtMs));
            links.Add(link);
            season.RankMailDeliveredPlayers.Add(reg.CrossPlayerId);
            mailNotifications.Add((reg.ZoneId, reg.RoleAccountId));
        }

        _host.AppendCrossOperation(
            cross,
            crossOpKey,
            "peakarena",
            PeakArenaCatalog.Version,
            PeakArenaCatalog.SourceSha256,
            settledAtMs,
            opPayload,
            links.ToArray());
    }

    private void DeliverDuePlayerSettlementInTx(
        CrossSaveData cross,
        PeakArenaSeasonRecord season,
        IReadOnlyDictionary<uint, SaveData> zones,
        ulong targetCrossId,
        long settledAtMs,
        List<P3cHomeMailLink> links)
    {
        if (season.Registrants.TryGetValue(targetCrossId, out var reg) &&
            reg.FinalRankBand != 9999u &&
            !season.RankMailDeliveredPlayers.Contains(targetCrossId))
        {
            var tier = PeakArenaCatalog.TierForBand(reg.FinalRankBand);
            string crossOpKey = $"peakarena/rank-mail/{season.SeasonId}/{targetCrossId}";
            var opPayload = new { action = "rank-mail", seasonId = season.SeasonId, targetCrossId, rankBand = reg.FinalRankBand };
            string payloadSha = FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(opPayload));
            string eventHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(crossOpKey)).AsSpan(0, 16));
            var link = _host.DeliverProtectedCrossMail(
                zones[reg.ZoneId],
                reg.ZoneId,
                reg.RoleAccountId,
                "peakarena",
                eventHex,
                PeakArenaCatalog.Version,
                crossOpKey,
                payloadSha,
                settledAtMs,
                mailId => BuildRankRewardMail(mailId, season.SeasonId, tier, settledAtMs));
            links.Add(link);
            season.RankMailDeliveredPlayers.Add(targetCrossId);
            _host.AppendCrossOperation(
                cross,
                crossOpKey,
                "peakarena",
                PeakArenaCatalog.Version,
                PeakArenaCatalog.SourceSha256,
                settledAtMs,
                opPayload,
                [link]);
        }

        if (!season.CheerDividendDeliveredPlayers.Contains(targetCrossId))
        {
            var (diamonds, refunded) = ComputeCheerPayoutForPlayer(season, targetCrossId);
            if (diamonds > 0)
            {
                var (zId, _, rId) = CrossRoleKey.Decode(targetCrossId);
                string crossOpKey = $"peakarena/cheer-mail/{season.SeasonId}/{targetCrossId}";
                var opPayload = new { action = "cheer-mail", seasonId = season.SeasonId, targetCrossId, diamonds, refunded };
                string payloadSha = FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(opPayload));
                string eventHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(crossOpKey)).AsSpan(0, 16));
                var link = _host.DeliverProtectedCrossMail(
                    zones[zId],
                    zId,
                    rId,
                    "peakarena",
                    eventHex,
                    PeakArenaCatalog.Version,
                    crossOpKey,
                    payloadSha,
                    settledAtMs,
                    mailId => BuildCheerDividendMail(mailId, season.SeasonId, diamonds, refunded, settledAtMs));
                links.Add(link);
                _host.AppendCrossOperation(
                    cross,
                    crossOpKey,
                    "peakarena",
                    PeakArenaCatalog.Version,
                    PeakArenaCatalog.SourceSha256,
                    settledAtMs,
                    opPayload,
                    [link]);
            }
            season.CheerDividendDeliveredPlayers.Add(targetCrossId);
        }
    }

    private void SweepSundayFinalMailsAndCheerPool(
        CrossSaveData cross,
        PeakArenaSeasonRecord season,
        long settledAtMs,
        IReadOnlyDictionary<uint, SaveData> zones,
        List<(uint ZoneId, ulong RoleAccountId)> mailNotifications)
    {
        var allCandidates = season.Registrants.Keys
            .Concat(season.Cheers.Select(c => c.CheererCrossId))
            .Distinct()
            .OrderBy(x => x)
            .ToArray();

        var links = new List<P3cHomeMailLink>();
        foreach (var cid in allCandidates)
        {
            int before = links.Count;
            DeliverDuePlayerSettlementInTx(cross, season, zones, cid, settledAtMs, links);
            if (links.Count > before)
            {
                mailNotifications.Add((links[^1].ZoneId, links[^1].RoleAccountId));
            }
        }
        season.CheerPool = 0UL; // Cleared after Sunday 24:00 settlement per help.lua:773!
    }

    public static (ulong Diamonds, bool IsZeroWinnerRefund) ComputeCheerPayoutForPlayer(PeakArenaSeasonRecord season, ulong cheererCrossId)
    {
        if (season.CheerPool == 0 || !season.Cheers.Any(c => c.CheererCrossId == cheererCrossId))
            return (0UL, false);

        var (myScore, totalScore) = ComputeCheerScores(season, cheererCrossId,
            season.Matches.ToDictionary(match => match.MatchId, match => match.WinnerCrossId));
        if (totalScore > 0)
        {
            if (myScore == 0) return (0UL, false);
            ulong share = (ulong)((UInt128)season.CheerPool * myScore / totalScore);
            return (share, false);
        }

        // Fix #3 Zero-winner fallback: refund proportionally by wagered cheer count!
        int totalCount = season.Cheers.Count;
        int myCount = season.Cheers.Count(c => c.CheererCrossId == cheererCrossId);
        if (totalCount == 0 || myCount == 0) return (0UL, false);
        ulong refund = (ulong)((UInt128)season.CheerPool * (uint)myCount / (uint)totalCount);
        return (refund, true);
    }

    private static (uint PlayerScore, uint TotalScore) ComputeCheerScores(
        PeakArenaSeasonRecord season, ulong cheererCrossId, IReadOnlyDictionary<string, ulong> matchWinners)
    {
        uint playerScore = 0u;
        uint totalScore = 0u;
        foreach (var cheer in season.Cheers)
        {
            if (!matchWinners.TryGetValue(cheer.MatchId, out var winner) || winner == 0)
                continue;
            bool won = cheer.TargetCrossId == winner;
            if (won) totalScore += PeakArenaCatalog.CheerWinPoints;
            if (cheer.CheererCrossId == cheererCrossId)
                playerScore += won ? PeakArenaCatalog.CheerWinPoints : PeakArenaCatalog.CheerLosePoints;
        }
        return (playerScore, totalScore);
    }

    private static MailEntry BuildRankRewardMail(ulong mailId, string seasonId, PeakArenaRewardTier tier, long createdAtMs)
    {
        var mail = new MailEntry
        {
            MailId = mailId,
            Category = MailCategory.Battle,
            Action = MailAction.Arena,
            Title = $"巅峰斗魂场第{seasonId}届{tier.Name}",
            Content = $"恭喜您在第{seasonId}届跨服巅峰斗魂场获得【{tier.Name}】，请查收奖励！",
            CreatedAtMs = checked((ulong)Math.Max(1L, createdAtMs)),
            ExpiresAtMs = BeastService.PermanentRankMailExpiryMs
        };
        // Guardrail M4: Currency 85 -> display DefinitionId 50029u; Currency 95 -> 50038u!
        mail.Attachments.Add(tier.Rewards.Select(r => new MailAttachment
        {
            RewardType = r.RewardType,
            DefinitionId = r.RewardType switch { 85u => 50029u, 95u => 50038u, 52u => 50001u, _ => r.DefinitionId },
            Quantity = r.Quantity
        }));
        return mail;
    }

    private static MailEntry BuildCheerDividendMail(ulong mailId, string seasonId, ulong diamonds, bool isRefund, long createdAtMs)
    {
        var mail = new MailEntry
        {
            MailId = mailId,
            Category = MailCategory.Battle,
            Action = MailAction.Arena,
            Title = isRefund ? $"巅峰助威第{seasonId}届奖池返还" : $"巅峰助威第{seasonId}届奖池分红",
            Content = isRefund
                ? $"第{seasonId}届巅峰斗魂场无人命中助威结果，按您的助威次数等比例返还奖池钻石{diamonds}！"
                : $"恭喜您在第{seasonId}届巅峰斗魂场助威活动中瓜分奖池钻石{diamonds}！",
            CreatedAtMs = checked((ulong)Math.Max(1L, createdAtMs)),
            ExpiresAtMs = BeastService.PermanentRankMailExpiryMs
        };
        mail.Attachments.Add(new MailAttachment { RewardType = 95u, DefinitionId = 50038u, Quantity = diamonds });
        return mail;
    }

    // Assemble the unregistered viewer's live formation without holding the shared cross-store lock.
    private static ArenaPlayer ReadLivePlayer(P3cZoneEntry zone, ulong accountId, DateTimeOffset now) =>
        zone.Store.ReadUnsettledProjection(data =>
        {
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            return LivePlayer(zone, data, account, world, now);
        });

    private static ArenaPlayer LivePlayer(P3cZoneEntry zone, SaveData data, AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        var player = zone.Arena.CaptureCrossPlayerSnapshot(data, account, world, zone.ZoneId, zone.ZoneName, now, out _);
        player.PlayerId = CrossRoleKey.ForHomeRole(zone.ZoneId, account.AccountId);
        return player;
    }

    private PeakArenaState BuildProjection(CrossSaveData cross, PeakArenaWindowInfo window,
        uint zoneId, ulong accountId, DateTimeOffset now, Func<ArenaPlayer>? livePlayer = null)
    {
        ulong callerCrossId = CrossRoleKey.ForHomeRole(zoneId, accountId);
        long nowMs = now.ToUnixTimeMilliseconds();
        var season = window.IsActiveWeek
            ? cross.PeakArena!.Seasons.GetValueOrDefault(window.SeasonIndex)
            : cross.PeakArena!.Seasons.Values.OrderByDescending(s => s.SeasonIndex).FirstOrDefault();

        var frozenPlayers = new Dictionary<ulong, ArenaPlayer>();
        ArenaPlayer FrozenPlayer(PeakArenaRegistrant player)
        {
            if (!frozenPlayers.TryGetValue(player.CrossPlayerId, out var parsed))
            {
                parsed = ArenaPlayer.Parser.ParseFrom(player.FrozenSnapshot.ArenaPlayerBytes);
                frozenPlayers.Add(player.CrossPlayerId, parsed);
            }
            return parsed;
        }

        var myReg = season?.Registrants.GetValueOrDefault(callerCrossId);
        var selfPlayer = myReg is null ? livePlayer?.Invoke() : FrozenPlayer(myReg).Clone();
        if (myReg is not null)
            selfPlayer!.PeakArenaPoints = checked((int)myReg.AuditionPoints);

        uint revealCount = ComputeBattleRevealCount(season, window, nowMs);

        var proto = new PeakArenaState
        {
            ActivityState = "active",
            ActivityRemainingSeconds = window.RemainingSeconds,
            ServerTimeMs = checked((ulong)Math.Max(1L, nowMs)),
            Phase = window.Phase,
            Player = selfPlayer,
            Registered = myReg is not null,
            ParticipantsCount = checked((uint)(season?.Registrants.Count ?? 0)),
            SeaSelectScore = myReg?.AuditionPoints ?? 0u,
            SeaSelectCutoff = season?.SeaSelectCutoff ?? 0u,
            FinalRank = myReg is not null && myReg.FinalRankBand != 9999u ? myReg.FinalRankBand : 0u,
            RewardState = season is null ? 0u : ComputeRewardState(season, window, callerCrossId),
            CheerCost = checked((uint)PeakArenaCatalog.CheerCostDiamonds),
            CheerPool = checked((uint)Math.Min(season?.CheerPool ?? 0UL, uint.MaxValue)),
            BattleRevealCount = revealCount
        };

        proto.RankRewards.Add(PeakArenaCatalog.BuildProtocolRankRewards());
        foreach (var ch in cross.PeakArena!.Champions.OrderBy(c => c.SeasonIndex))
            proto.Champions.Add(ArenaPlayer.Parser.ParseFrom(ch.ArenaPlayerBytes));

        uint scopeZoneCount = checked((uint)_host.Zones.Count);
        uint registrationRankLimit = _host.Zones.Any(z => z.ZoneId == zoneId)
            ? PeakArenaCatalog.MaxArenaSignupRank
            : 0u;
        LocalEdition.PlayerActions.PeakArenaWire.AttachRegistrationMeta(proto, registrationRankLimit, scopeZoneCount);

        if (season is not null)
        {
            var auditionOrdered = season.Registrants.Values
                .OrderByDescending(r => r.AuditionPoints)
                .ThenBy(r => r.RegisteredAtMs)
                .ThenBy(r => r.CrossPlayerId)
                .Take(64)
                .ToArray();
            for (int i = 0; i < auditionOrdered.Length; i++)
            {
                var p = FrozenPlayer(auditionOrdered[i]).Clone();
                p.Rank = checked((uint)(i + 1));
                p.PeakArenaPoints = checked((int)auditionOrdered[i].AuditionPoints);
                proto.AuditionRankings.Add(p);
            }

            var myCheers = new Dictionary<string, ulong>(StringComparer.Ordinal);
            foreach (var cheer in season.Cheers)
                if (cheer.CheererCrossId == callerCrossId)
                    myCheers.TryAdd(cheer.MatchId, cheer.TargetCrossId);
            var revealedWinners = new Dictionary<string, ulong>(season.Matches.Count, StringComparer.Ordinal);
            foreach (var m in season.Matches)
            {
                var p1 = FrozenPlayer(season.Registrants[m.PlayerOneCrossId]).Clone();
                ArenaPlayer? p2 = m.PlayerTwoCrossId == 0
                    ? null
                    : FrozenPlayer(season.Registrants[m.PlayerTwoCrossId]).Clone();

                bool revealed = IsMatchRevealed(m, window, revealCount);
                string matchState = m.PlayerTwoCrossId == 0
                    ? (window.Phase >= m.BattlePhase || !window.IsActiveWeek ? "bye" : "upcoming")
                    : (revealed ? "finished" : (window.Phase == m.BattlePhase ? "fighting" : "cheering"));

                revealedWinners.Add(m.MatchId, revealed ? m.WinnerCrossId : 0UL);

                var pm = new PeakArenaMatch
                {
                    MatchId = m.MatchId,
                    Round = m.Round,
                    State = matchState,
                    BracketIndex = m.BracketIndex,
                    PlayerOne = p1,
                    WinnerPlayerId = revealed ? m.WinnerCrossId : 0UL,
                    PlayerOneCheerCount = m.PlayerOneCheerCount,
                    PlayerTwoCheerCount = m.PlayerTwoCheerCount,
                    MyCheerTargetPlayerId = myCheers.GetValueOrDefault(m.MatchId)
                };
                if (p2 is not null) pm.PlayerTwo = p2;
                proto.Matches.Add(pm);
            }

            (proto.CheerScore, proto.TotalCheerScore) = ComputeCheerScores(season, callerCrossId, revealedWinners);
        }

        int finalBattleCount = season?.SimulatedBattlePhases.Contains(13u) == true ? CountFinalBattles(season) : 2;
        foreach (var slot in PeakArenaCatalog.ActiveWeekSlots(window.CycleMondayMs, finalBattleCount))
        {
            string st = !window.IsActiveWeek
                ? "done"
                : (window.Phase > slot.Phase ? "done" : (window.Phase == slot.Phase ? "active" : "pending"));
            proto.Schedule.Add(new PeakArenaSchedule
            {
                Phase = slot.Phase,
                Name = slot.Name,
                State = st
            });
        }

        return proto;
    }

    private static PeakArenaWindowInfo ResolveWindow(CrossSaveData cross, DateTimeOffset now)
    {
        long anchor = cross.PeakArenaActivation!.ActivatedAtMs;
        var window = PeakArenaCatalog.ResolveWindow(anchor, now);
        if (window.IsActiveWeek && cross.PeakArena!.Seasons.TryGetValue(window.SeasonIndex, out var season) &&
            season.SimulatedBattlePhases.Contains(13u))
            return PeakArenaCatalog.ResolveWindow(anchor, now, CountFinalBattles(season));
        return window;
    }

    private static int CountFinalBattles(PeakArenaSeasonRecord season) =>
        season.Matches.Count(m => m.BattlePhase == 17u && m.PlayerTwoCrossId != 0);

    private static uint ComputeBattleRevealCount(PeakArenaSeasonRecord? season, PeakArenaWindowInfo window, long nowMs)
    {
        if (season is null) return 0u;
        if (!window.IsActiveWeek)
            return checked((uint)season.Matches.Count(m => m.PlayerTwoCrossId != 0));
        if (window.Phase is not (5u or 7u or 9u or 11u or 13u or 17u))
            return checked((uint)season.Matches.Count(m => m.PlayerTwoCrossId != 0 && m.BattlePhase < window.Phase));
        int twoPlayerInRound = season.Matches.Count(m => m.BattlePhase == window.Phase && m.PlayerTwoCrossId != 0);
        if (twoPlayerInRound == 0) return 0u;
        long elapsedSec = Math.Max(0L, (nowMs - window.PhaseStartsAtMs) / 1000L);
        return (uint)Math.Min(twoPlayerInRound, elapsedSec / PeakArenaCatalog.BattleRevealSeconds + 1L);
    }

    private static bool IsMatchRevealed(PeakArenaMatchRecord match, PeakArenaWindowInfo window, uint revealCount)
    {
        if (!window.IsActiveWeek) return match.WinnerCrossId != 0;
        if (window.Phase > match.BattlePhase) return match.WinnerCrossId != 0;
        if (window.Phase < match.BattlePhase) return false;
        if (match.PlayerTwoCrossId == 0) return true; // Bye reveals immediately at battle phase start
        return match.RevealOrderIndex >= 0 && match.RevealOrderIndex < revealCount;
    }

    private static uint ComputeRewardState(PeakArenaSeasonRecord season, PeakArenaWindowInfo window, ulong callerCrossId)
    {
        if (!window.IsActiveWeek || window.Phase != 19u) return 0u;
        bool hasUnclaimedRank = season.Registrants.TryGetValue(callerCrossId, out var r) &&
                                r.FinalRankBand != 9999u &&
                                !season.RankMailDeliveredPlayers.Contains(callerCrossId);
        var (cheerDiamonds, _) = ComputeCheerPayoutForPlayer(season, callerCrossId);
        bool hasUnclaimedCheer = cheerDiamonds > 0 && !season.CheerDividendDeliveredPlayers.Contains(callerCrossId);
        if (hasUnclaimedRank || hasUnclaimedCheer) return 1u;
        if (season.SettledCommandPlayers.Contains(callerCrossId) ||
            season.RankMailDeliveredPlayers.Contains(callerCrossId) ||
            season.CheerDividendDeliveredPlayers.Contains(callerCrossId))
            return 2u;
        return 0u;
    }

    private static PeakArenaSeasonRecord EnsureSeason(PeakArenaCrossState peak, PeakArenaWindowInfo window)
    {
        if (!peak.Seasons.TryGetValue(window.SeasonIndex, out var s))
        {
            s = new PeakArenaSeasonRecord
            {
                SeasonIndex = window.SeasonIndex,
                SeasonId = window.SeasonId,
                CycleMondayMs = window.CycleMondayMs
            };
            peak.Seasons[window.SeasonIndex] = s;
        }
        return s;
    }

    private static PeakArenaSeasonRecord? FindSeasonForMatch(PeakArenaCrossState peak, PeakArenaWindowInfo window, string matchId)
    {
        if (window.IsActiveWeek && peak.Seasons.TryGetValue(window.SeasonIndex, out var cur) && cur.Matches.Any(m => m.MatchId == matchId))
            return cur;
        return peak.Seasons.Values.OrderByDescending(s => s.SeasonIndex).FirstOrDefault(s => s.Matches.Any(m => m.MatchId == matchId));
    }

    private sealed class FrozenPvpReplay
    {
        private readonly Dictionary<DungeonBattleActorSnapshot[], BattleCombatant[]> _attackers = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<DungeonBattleActorSnapshot[], BattleCombatant[]> _defenders = new(ReferenceEqualityComparer.Instance);

        internal DungeonBattleRun Simulate(byte[] seedKey,
            DungeonBattleActorSnapshot[] playerOneActors, DungeonBattleActorSnapshot[] playerTwoActors)
        {
            // These inputs belong to one frozen season. The engine creates fresh Fighters and clones their Hero for every run.
            if (!_attackers.TryGetValue(playerOneActors, out var attackers))
                _attackers.Add(playerOneActors, attackers = playerOneActors.Select(P3cActorSnapshotCodec.Restore).ToArray());
            if (!_defenders.TryGetValue(playerTwoActors, out var defenders))
                _defenders.Add(playerTwoActors, defenders = P3cActorSnapshotCodec.AsDefenderArmy(playerTwoActors));
            ulong counter = 0UL;

            int Draw(int upper)
            {
                if (upper <= 1) return 0;
                Span<byte> msg = stackalloc byte[8];
                Span<byte> hash = stackalloc byte[HMACSHA256.HashSizeInBytes];
                BinaryPrimitives.WriteUInt64LittleEndian(msg, counter++);
                HMACSHA256.HashData(seedKey, msg, hash);
                return (int)(BinaryPrimitives.ReadUInt64LittleEndian(hash) % (uint)upper);
            }

            return DungeonBattleSimulation.Simulate(
                BattleId(seedKey),
                new BattleScenario(PeakArenaCatalog.StageId, PeakArenaCatalog.Version) { BattleType = PeakArenaCatalog.BattleType },
                attackers.Concat(defenders).ToArray(),
                Draw);
        }
    }

    private static byte[] KnockoutSeed(string seasonId, string matchId) =>
        SHA256.HashData(Encoding.UTF8.GetBytes($"PA-knockout-local-v1/{seasonId}/{matchId}"));

    private static ulong BattleId(ReadOnlySpan<byte> seed) =>
        Math.Max(1UL, BinaryPrimitives.ReadUInt64LittleEndian(seed));

    private static void RecordHomeTx(
        SaveData zoneData,
        string homeKey,
        string requestSha256,
        byte[] responseBytes,
        long committedAtMs,
        PeakArenaHomeTxReceipt fact)
    {
        var record = new OperationRecord
        {
            ReceiptFormat = fact.RuleVersion,
            RequestSha256 = requestSha256,
            Response = responseBytes,
            CommittedAtMs = committedAtMs,
            PeakArenaHomeTx = fact
        };
        zoneData.Operations.Add(homeKey, record);
        if (zoneData.FormationReceiptAudit is not null)
            FormationReceiptPolicy.AddCurrent(zoneData, homeKey, record);
    }

    private static void RequireActivated(CrossSaveData cross)
    {
        if (cross.PeakArenaActivation is null || cross.PeakArena is null)
            throw new CommandRejectedException(ResultCode.ActivityUnavailable, "巅峰斗魂场尚未启用（需执行 --activate-peak-arena）。");
    }

    private static void RequireOpId(ByteString opId)
    {
        if (opId is null || opId.Length != 16)
            throw new CommandRejectedException(ResultCode.BadPayload, "巅峰斗魂场操作需要16字节UUID操作号。");
    }

    internal static void ValidateHomeAction(ulong owner, ushort command, string key, OperationRecord record)
    {
        string? expectedAction = command switch { 213 => "register", 214 => "cheer", 232 => "settle", _ => null };
        if (expectedAction is null || record.ReceiptFormat != PeakArenaCatalog.Version || record.PeakArenaHomeTx is not { } tx ||
            tx.Command != command || tx.Action != expectedAction || tx.RuleVersion != PeakArenaCatalog.Version ||
            tx.SourceSha256 != PeakArenaCatalog.SourceSha256 || string.IsNullOrEmpty(tx.SeasonId) || tx.BeforeAccount is not { Length: > 0 } ||
            record.CommittedAtMs <= 0)
            throw new InvalidDataException("Invalid PeakArena home action receipt: " + key);

        var before = JsonSerializer.Deserialize<AccountRecord>(tx.BeforeAccount);
        if (before?.AccountId != owner)
            throw new InvalidDataException("PeakArena action receipt owner mismatch: " + key);
        var world = WorldService.ReadSavedWorld(before);
        var commit = command switch
        {
            213 => RegisterPeakArenaResponse.Parser.ParseFrom(record.Response).Commit,
            214 => CheerPeakArenaResponse.Parser.ParseFrom(record.Response).Commit,
            232 => SettlePeakArenaResponse.Parser.ParseFrom(record.Response).Commit,
            _ => null
        };
        if (commit?.State is null)
            throw new InvalidDataException("PeakArena action receipt lacks its state projection: " + key);

        if (command == 214)
        {
            var diamonds = world.Wallet.Baseline.Currencies.SingleOrDefault(c => c.CurrencyId == 3u);
            if (tx.DiamondSpent != PeakArenaCatalog.CheerCostDiamonds || diamonds is null || diamonds.Balance < tx.DiamondSpent ||
                string.IsNullOrWhiteSpace(tx.MatchId) || tx.TargetCrossId is null or 0UL ||
                commit.CurrencyBalances.Count != 1 || commit.CurrencyBalances[0].CurrencyId != 3u ||
                commit.CurrencyBalances[0].Balance != diamonds.Balance - tx.DiamondSpent)
                throw new InvalidDataException("PeakArena cheer receipt has an invalid target or diamond delta: " + key);
            diamonds.Balance -= tx.DiamondSpent;
            before.World = world.ToByteArray();
        }
        else if (tx.DiamondSpent != 0 || tx.MatchId is not null || tx.TargetCrossId is not null)
        {
            throw new InvalidDataException("Non-cheer PeakArena receipt carries unexpected spending or match fields: " + key);
        }

        if (FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(before)) != tx.AfterAccountSha256)
            throw new InvalidDataException("PeakArena home action account replay hash mismatch: " + key);
    }

    public void ValidateSourceReceipts() => ValidateSourceReceipts(_host.ReadCross(static cross => cross), zone => zone.Store.Read());

    internal VerifiedBattleSources? ValidateSourceReceipts(CrossSaveData cross, Func<P3cZoneEntry, SaveData> readHome,
        VerifiedBattleSources? prior = null, Action<CrossSaveData>? requireAuthenticatedSnapshot = null)
    {
        VerifiedBattleSources? proof = null;
        if (cross.PeakArenaActivation is null)
        {
            if (cross.PeakArena is not null || cross.Operations.Values.Any(o => o.Feature == "peakarena"))
                throw new InvalidDataException("PeakArena cross state exists without activation.");
        }
        else
        {
            if (cross.PeakArenaActivation.RuleVersion != PeakArenaCatalog.Version ||
                cross.PeakArenaActivation.SourceSha256 != PeakArenaCatalog.SourceSha256)
                throw new InvalidDataException("PeakArena activation metadata mismatch.");

            proof = VerifiedBattleSources.Validate(cross, prior, requireAuthenticatedSnapshot);
        }

        foreach (var zone in _host.Zones)
        {
            var data = readHome(zone);
            foreach (var (key, rec) in data.Operations)
            {
                if (rec.PeakArenaHomeTx is { } tx)
                    ValidateHomeAction(ulong.Parse(key.AsSpan(0, key.IndexOf('/')), CultureInfo.InvariantCulture), tx.Command, key, rec);
            }
        }
        return proof;
    }

    // The automatic roster and battles are proved for this shared root only, never for the rotating homes.
    internal sealed class VerifiedBattleSources
    {
        private readonly string _storeIdentity;
        private readonly string _rootSignature;

        private VerifiedBattleSources(CrossSaveData verified) => (_storeIdentity, _rootSignature) = (verified.CrossStoreIdentity, verified.Signature);

        internal static VerifiedBattleSources? Validate(CrossSaveData cross, VerifiedBattleSources? prior,
            Action<CrossSaveData>? requireAuthenticatedSnapshot)
        {
            if (prior is not null && prior._storeIdentity == cross.CrossStoreIdentity && prior._rootSignature == cross.Signature)
            {
                (requireAuthenticatedSnapshot ?? throw new InvalidOperationException("Reusing a PeakArena audit proof requires its independent authority."))(cross);
                return prior;
            }
            foreach (var (key, operation) in cross.Operations)
                if (key.StartsWith(AutomaticSignupKeyPrefix, StringComparison.Ordinal))
                    ValidateAutomaticSignup(cross, key, operation);
            foreach (var season in cross.PeakArena!.Seasons.Values)
                ValidateSeasonBattles(season);
            if (requireAuthenticatedSnapshot is null) return null;
            requireAuthenticatedSnapshot(cross);
            return new VerifiedBattleSources(cross);
        }
    }

    private static void ValidateAutomaticSignup(CrossSaveData cross, string key, CrossOperationRecord operation)
    {
        StoreCommitEvents.Log.Write("PeakArenaAutomaticSignupAudit", new EventSourceOptions { Level = EventLevel.Verbose });
        var batch = JsonSerializer.Deserialize<AutomaticSignupBatch>(operation.Payload);
        if (batch is null || batch.Source != AutomaticSignupSource || batch.ObservedAtMs != operation.CommittedAtMs ||
            key != AutomaticSignupKeyPrefix + batch.SeasonId || operation.Feature != "peakarena" ||
            operation.RuleVersion != PeakArenaCatalog.Version || operation.TourneyAudit is not { HomeDeliveries.Length: 0 } audit ||
            audit.SourceSha256 != PeakArenaCatalog.SourceSha256 || batch.Entrants is null)
            throw new InvalidDataException("Invalid PeakArena automatic signup source: " + key);

        var window = ResolveWindow(cross, DateTimeOffset.FromUnixTimeMilliseconds(batch.ObservedAtMs));
        if (batch.ObservedAtMs < cross.PeakArenaActivation!.ActivatedAtMs || window.Phase != 2u || window.SeasonId != batch.SeasonId ||
            !cross.PeakArena!.Seasons.TryGetValue(window.SeasonIndex, out var season))
            throw new InvalidDataException("PeakArena automatic signup occurred outside its season signup window: " + key);

        var enrolled = new HashSet<ulong>();
        var seats = new HashSet<(uint ZoneId, uint Rank)>();
        foreach (var row in batch.Entrants)
        {
            if (!enrolled.Add(row.CrossPlayerId) || !seats.Add((row.ZoneId, row.Rank)) ||
                !season.Registrants.TryGetValue(row.CrossPlayerId, out var player) ||
                player.CrossPlayerId != row.CrossPlayerId || player.ZoneId != row.ZoneId ||
                row.Rank is < 1 or > PeakArenaCatalog.MaxArenaSignupRank || player.ArenaRankAtSignup != row.Rank ||
                player.RegisteredAtMs != batch.ObservedAtMs || player.FrozenSnapshot is not { } snapshot ||
                snapshot.ZoneId != row.ZoneId || snapshot.RoleAccountId != player.RoleAccountId ||
                snapshot.CrossPlayerId != row.CrossPlayerId ||
                CrossRoleKey.ForHomeRole(row.ZoneId, player.RoleAccountId) != row.CrossPlayerId ||
                snapshot.Level < PeakArenaCatalog.OpenLevel || snapshot.BattleActors is not { Length: > 0 } ||
                SnapshotSha256(snapshot) != row.SnapshotSha256)
                throw new InvalidDataException("PeakArena automatic signup differs from its frozen rank and actor source: " + key);

            var wire = ArenaPlayer.Parser.ParseFrom(snapshot.ArenaPlayerBytes);
            if (wire.Robot || wire.PlayerId != row.CrossPlayerId || wire.ZoneId != row.ZoneId || wire.Level != snapshot.Level)
                throw new InvalidDataException("PeakArena automatic signup actor is not the original real role: " + key);
        }

        foreach (ulong crossId in season.Registrants.Keys.Where(id => !enrolled.Contains(id)))
        {
            var legacyPrefix = FormattableString.Invariant($"peakarena/register/{season.SeasonId}/{crossId}/");
            if (!cross.Operations.Keys.Any(operationKey => operationKey.StartsWith(legacyPrefix, StringComparison.Ordinal)))
                throw new InvalidDataException("PeakArena participant lacks a signed automatic or historical signup: " + key);
        }
    }

    private static void ValidateSeasonBattles(PeakArenaSeasonRecord season)
    {
        if (season.CompletedAuditionRounds is < 0 or > 8)
            throw new InvalidDataException($"PeakArena season {season.SeasonId} has invalid audition round count.");
        var audition = new PeakArenaSeasonRecord
        {
            SeasonId = season.SeasonId,
            Registrants = season.Registrants.ToDictionary(row => row.Key, row => new PeakArenaRegistrant
            {
                CrossPlayerId = row.Value.CrossPlayerId,
                RegisteredAtMs = row.Value.RegisteredAtMs,
                FrozenSnapshot = row.Value.FrozenSnapshot
            })
        };
        var battles = new FrozenPvpReplay();
        for (int round = 1; round <= season.CompletedAuditionRounds; round++)
            RunAuditionRound(audition, round, battles);
        if (!(audition.AuditionBattles ?? []).SequenceEqual(season.AuditionBattles ?? []) ||
            season.Registrants.Any(row =>
            {
                var actual = row.Value;
                var replay = audition.Registrants[row.Key];
                return actual.AuditionPoints != replay.AuditionPoints || actual.AuditionWins != replay.AuditionWins ||
                    actual.HadAuditionBye != replay.HadAuditionBye ||
                    !actual.AuditionOpponentHistory.SequenceEqual(replay.AuditionOpponentHistory);
            }))
            throw new InvalidDataException($"PeakArena season {season.SeasonId} audition differs from its frozen battle sources.");
        if (season.AuditionCutFinalized && !season.SeededCrossPlayerIds.SequenceEqual(audition.Registrants.Values
                .OrderByDescending(r => r.AuditionPoints).ThenBy(r => r.RegisteredAtMs).ThenBy(r => r.CrossPlayerId)
                .Take(64).Select(r => r.CrossPlayerId)))
            throw new InvalidDataException($"PeakArena season {season.SeasonId} cutoff differs from its real audition ranking.");

        foreach (var match in season.Matches)
        {
            if (match.CheerPhase is not (4u or 6u or 8u or 10u or 12u or 16u) || match.BattlePhase != match.CheerPhase + 1u ||
                match.PlayerOneCrossId == 0 || match.PlayerOneCrossId == match.PlayerTwoCrossId)
                throw new InvalidDataException($"PeakArena match {match.MatchId} has an invalid phase or participant pair.");
            bool simulated = season.SimulatedBattlePhases.Contains(match.BattlePhase);
            if (!simulated || match.PlayerTwoCrossId == 0)
            {
                if (match.FrozenBattleResultBytes is not null || match.WinnerCrossId != (simulated ? match.PlayerOneCrossId : 0UL))
                    throw new InvalidDataException($"PeakArena match {match.MatchId} has a fabricated battle or premature winner.");
                continue;
            }

            var first = season.Registrants[match.PlayerOneCrossId].FrozenSnapshot;
            var second = season.Registrants[match.PlayerTwoCrossId].FrozenSnapshot;
            var run = battles.Simulate(KnockoutSeed(season.SeasonId, match.MatchId), first.BattleActors, second.BattleActors);
            bool firstWon = PlayerOneWins(run.Script.Completion);
            ulong expectedWinner = firstWon ? match.PlayerOneCrossId : match.PlayerTwoCrossId;
            var expectedWithStateOps = BuildPeakReplayEnvelope(
                season.SeasonId, match.MatchId, expectedWinner, firstWon, first, second, run).ToByteArray();
            var expectedLegacy = ArenaService.BuildStandaloneBattleEnvelope(run).ToByteArray();
            if (match.FrozenBattleResultBytes is null ||
                (!expectedWithStateOps.AsSpan().SequenceEqual(match.FrozenBattleResultBytes) &&
                 !expectedLegacy.AsSpan().SequenceEqual(match.FrozenBattleResultBytes)) ||
                match.PlayerOneWon != firstWon || match.WinnerCrossId != expectedWinner)
                throw new InvalidDataException($"PeakArena match {match.MatchId} does not replay from its frozen battle sources.");
        }
    }
}
