using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class CrossServerHegemonyService
{
    private readonly P3cMultiZoneHost _host;
    private readonly CrossChampionNoticeService _notices;
    private readonly AcquisitionRewards _rewards;
    private readonly ConditionalWeakTable<object, SelfViews> _selfViews = new();
    private readonly ConditionalWeakTable<SaveData, ReplaySelf> _replaySelfViews = new();
    private static readonly ConditionalWeakTable<HegemonyCycleArenaRecord, CommittedLadderRows> LadderRows = new();
    public CrossServerHegemonyCatalog Catalog { get; }

    public CrossServerHegemonyService(P3cMultiZoneHost host, CrossChampionNoticeService notices)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _notices = notices ?? throw new ArgumentNullException(nameof(notices));
        Catalog = new CrossServerHegemonyCatalog(host.CatalogRoot);
        _rewards = new AcquisitionRewards(host.CatalogRoot);
    }

    public static bool IsHomeReceipt(OperationRecord record) =>
        record.ReceiptFormat == CrossServerHegemonyCatalog.Version ||
        record.ReceiptFormat == CrossServerHegemonyCatalog.ShopVersion ||
        record.HegemonyHomeAction is not null;

    public static bool IsProtectedMail(MailEntry mail) =>
        mail.Category == MailCategory.Battle &&
        mail.Action == MailAction.Arena &&
        (mail.Title.StartsWith("大陆预选赛", StringComparison.Ordinal) || mail.Title.StartsWith("神界争霸赛", StringComparison.Ordinal));

    public static void RequireProtectedMail(SaveData data, ulong accountId, MailEntry mail) =>
        P3cMultiZoneHost.ValidateProtectedMail(data, accountId, mail, "hegemony");

    public bool IsActivated() => _host.ProjectCross(static c => c.CrossHegemonyActivation is not null);

    public void Activate(DateTimeOffset now)
    {
        var anchorZone = _host.RequireZone(1u);
        var anchorBytes = anchorZone.Store.ExportSnapshot();
        var anchorData = anchorZone.Store.Read();
        if (TemporaryVipService.HasDue(anchorData, now) || DressService.HasTimedDue(anchorData, now))
            throw new InvalidDataException("Settle due temporary VIP and timed dresses before activating CS-hegemony-4w-local-v1.");

        _host.CommitCross(Array.Empty<uint>(), (cross, _) =>
        {
            if (cross.CrossHegemonyActivation is not null)
                throw new InvalidDataException("CS-hegemony-4w-local-v1 is already activated.");
            var atMs = now.ToUnixTimeMilliseconds();
            cross.CrossHegemonyActivation = new P3cFeatureActivation(
                CrossServerHegemonyCatalog.Version,
                CrossServerHegemonyCatalog.SourceSha256,
                atMs,
                1u,
                FormationReceiptPolicy.Hash(anchorBytes));
            cross.CrossHegemony ??= new CrossHegemonyWorldState();
            _host.AppendCrossOperation(
                cross,
                $"hegemony/activate/{atMs}",
                "hegemony",
                CrossServerHegemonyCatalog.Version,
                CrossServerHegemonyCatalog.SourceSha256,
                atMs,
                new { action = "activate", atMs },
                []);
            return true;
        });
    }

    // 258 GetFeatureView (feature = "cross-server")
    public GetFeatureViewResponse GetView(uint callerZoneId, ulong callerRoleAccountId, GetFeatureViewRequest request)
    {
        if (request.Feature != CrossServerHegemonyCatalog.FeatureName)
            throw new CommandRejectedException(ResultCode.BadPayload, "跨服争霸视图标识不匹配。");

        string view = string.IsNullOrWhiteSpace(request.View) ? "entry" : request.View;
        if (!IsSupportedView(view))
            throw new CommandRejectedException(ResultCode.BadPayload, "未知的跨服争霸视图：" + view);

        var now = _host.Clock.GetUtcNow();
        AdvanceTimeline(now);

        var zone = _host.RequireZone(callerZoneId);
        var (views, cached, flight) = zone.Store.ReadUnsettledProjection((_, version) =>
        {
            var committedViews = _selfViews.GetValue(version, static _ => new());
            var (ready, pending) = committedViews.Acquire(callerRoleAccountId, now, key =>
            {
                var snapshot = zone.Store.Read();
                return new SelfFlight(key, () => ReadSelfSource(snapshot, callerRoleAccountId),
                    source => CaptureSelfView(zone, snapshot, source.Account, source.World, now));
            });
            return (committedViews, ready, pending);
        });

        try
        {
            var inputs = cached?.Inputs ?? views.Read(flight!, flight!.Source).Inputs;
            var projection = _host.ProjectCross(cross =>
            {
                RequireActivated(cross);
                var window = CrossServerHegemonyCatalog.ResolveWindow(cross.CrossHegemonyActivation!.ActivatedAtMs, now);
                return BuildProjection(cross, window, view, zone.ZoneId, callerRoleAccountId, inputs, now, fromPublishedRoot: true);
            });

            // Each request still authorizes and builds its own cross projection before awaiting display work.
            var self = cached ?? views.Publish(flight!, views.Read(flight!, flight!.Display));
            var json = PublishSelf(projection, self.Player, self.TitleId);
            AttachLiveRankingTitles(json, projection.TitleTargets, now);
            return new GetFeatureViewResponse { ProjectionJson = ByteString.CopyFromUtf8(json.ToJsonString()) };
        }
        finally
        {
            if (flight is not null) views.Release(flight);
        }
    }

    // 259 ExecuteFeatureAction (feature = "cross-server")
    public ExecuteFeatureActionResponse ExecuteAction(uint callerZoneId, ulong callerRoleAccountId, ExecuteFeatureActionRequest request)
    {
        if (request.Feature != CrossServerHegemonyCatalog.FeatureName ||
            request.OperationId is null || request.OperationId.Length != 16 ||
            string.IsNullOrWhiteSpace(request.Action))
            throw new CommandRejectedException(ResultCode.BadPayload, "跨服争霸动作请求参数不完整。");

        var now = _host.Clock.GetUtcNow();
        AdvanceTimeline(now);

        string opHex = Convert.ToHexString(request.OperationId.Span);
        string homeKey = $"{callerRoleAccountId}/259/{opHex}";
        string reqSha = FormationReceiptPolicy.Hash(request.ToByteArray());
        ulong callerCrossId = CrossRoleKey.ForHomeRole(callerZoneId, callerRoleAccountId);

        using var payloadDoc = ParseActionPayload(request.PayloadJson);
        var payloadRoot = payloadDoc.RootElement;

        var (resp, actionTitleTargets) = _host.CommitCross([callerZoneId], (cross, zones) =>
        {
            RequireActivated(cross);
            var zData = zones[callerZoneId];
            var zone = _host.RequireZone(callerZoneId);
            var account = WorldService.RequireAccount(zData, callerRoleAccountId);
            if (account.World is null)
                throw new CommandRejectedException(ResultCode.RoleRequired, "角色尚未创建。");
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.Settle(world, now);
            if (world.Profile.Baseline.Role.Level < CrossServerHegemonyCatalog.OpenLevel)
                throw new CommandRejectedException(ResultCode.ActivityUnavailable, "跨服争霸需角色达到60级开启。");

            if (zData.Operations.TryGetValue(homeKey, out var prior))
            {
                if (prior.RequestSha256 != reqSha || prior.HegemonyHomeAction is null)
                    throw new CommandRejectedException(ResultCode.RequestConflict, "跨服争霸操作号已绑定不同参数。");
                var replayResp = ExecuteFeatureActionResponse.Parser.ParseFrom(prior.Response);
                var replayBody = JsonNode.Parse(replayResp.ResultJson.Span)!.AsObject();
                replayBody["replayed"] = true;
                var winNow = CrossServerHegemonyCatalog.ResolveWindow(cross.CrossHegemonyActivation!.ActivatedAtMs, now);
                var ownerHash = HashReplayOwner(account);
                string? auditSignature = zData.FormationReceiptAudit?.Signature;
                var self = ReadPublishedActionDisplay(zone, zData, ownerHash, now, homeKey)
                    ?? CaptureSelfView(zone, zData, account, world, now);
                var projection = BuildProjection(cross, winNow, ActionDefaultView(request.Action), zone.ZoneId, account.AccountId, SelfInputs.From(world), now);
                replayBody["projection"] = PublishSelf(projection, self.Player, self.TitleId);
                replayResp.ResultJson = ByteString.CopyFrom(Encoding.UTF8.GetBytes(replayBody.ToJsonString()));
                if (replayResp.Grant is not null)
                    _rewards.Reconcile(replayResp.Grant, world);
                byte[] settled = world.ToByteArray();
                bool sameOwner = settled.AsSpan().SequenceEqual(account.World);
                account.World = settled;
                // The weak entry becomes eligible only if this very draft is adopted by the durable batch.
                _replaySelfViews.Add(zData, new(homeKey, sameOwner ? ownerHash : HashReplayOwner(account),
                    zData.Operations.Count, auditSignature, self));
                return (replayResp, projection.TitleTargets);
            }

            var window = CrossServerHegemonyCatalog.ResolveWindow(cross.CrossHegemonyActivation!.ActivatedAtMs, now);
            var weekRec = EnsureWeek(cross.CrossHegemony!, window);
            var arenaRec = EnsureCycleArena(cross.CrossHegemony!, window);
            string dayKey = CrossServerHegemonyCatalog.DayKeyUtc8(now);
            long nowMs = now.ToUnixTimeMilliseconds();

            // Count purchases debit only diamonds; the accepted clock and other home state still run through the real draft.
            var purchaseDisplayOwner = request.Action is "buy-qualifier-count" or "buy-arena-count" ? HashReplayOwner(account) : null;
            account.World = world.ToByteArray();
            var beforeAcc = JsonSerializer.SerializeToUtf8Bytes(account);
            ulong diamondsSpent = 0UL;
            ulong points65Granted = 0UL;
            ResourceGrantCommit? grantCommit = null;
            string? outcome = null;
            string? battleResultBase64 = null;
            P3cParticipantSnapshot? selfSnapshot = null;
            P3cParticipantSnapshot CaptureSelf(IReadOnlyList<string>? equipmentKeys = null) =>
                P3cMultiZoneHost.CaptureParticipantFromWorld(zone, zData, account, world.Clone(), now, equipmentKeys);

            switch (request.Action)
            {
                case "select-camp":
                {
                    if (window.Phase is not ("qualifier_prepare" or "qualifier_battle"))
                        throw new CommandRejectedException(ResultCode.RequestConflict, "当前不在大陆预选赛选阵营或比赛阶段。");
                    int camp = ReadInt(payloadRoot, "selection");
                    if (camp is < 1 or > 4)
                        throw new CommandRejectedException(ResultCode.BadPayload, "阵营编号必须为1~4。");
                    if (weekRec.Participants.TryGetValue(callerCrossId, out var existing) && existing.CampId != 0)
                        throw new CommandRejectedException(ResultCode.RequestConflict, "本周阵营已选定，不可更换。");
                    if (!EliteRankPowerGate.IsInHallOfFameTop50(zData, callerRoleAccountId))
                        throw new CommandRejectedException(ResultCode.RequestConflict, EliteRankPowerGate.RejectMessage);

                    selfSnapshot = CaptureSelf();
                    var qp = new HegemonyQualifierPlayer
                    {
                        CrossPlayerId = callerCrossId,
                        ZoneId = callerZoneId,
                        RoleAccountId = callerRoleAccountId,
                        ZoneName = zone.ZoneName,
                        CampId = camp,
                        Score = 1000u,
                        ScoreReachedSequence = weekRec.NextScoreSequence++,
                        Snapshot = selfSnapshot
                    };
                    weekRec.Participants[callerCrossId] = qp;
                    RefreshTargetsForPlayer(weekRec, qp, $"init/{window.WeekKey}/{callerCrossId}/{opHex}");
                    break;
                }

                case "refresh":
                {
                    if (window.Phase != "qualifier_battle")
                        throw new CommandRejectedException(ResultCode.RequestConflict, "当前不在大陆预选赛比赛阶段。");
                    var qp = RequireCampParticipant(weekRec, callerCrossId);
                    qp.Snapshot = selfSnapshot = CaptureSelf();
                    var quota = EnsureQuota(qp, dayKey);
                    if (quota.FreeRefreshesUsed < CrossServerHegemonyCatalog.QualifierDailyFreeRefreshes)
                    {
                        quota.FreeRefreshesUsed++;
                    }
                    else
                    {
                        DebitDiamonds(world, CrossServerHegemonyCatalog.QualifierRefreshDiamondCost);
                        diamondsSpent = CrossServerHegemonyCatalog.QualifierRefreshDiamondCost;
                    }
                    RefreshTargetsForPlayer(weekRec, qp, $"refresh/{window.WeekKey}/{callerCrossId}/{opHex}");
                    break;
                }

                case "buy-qualifier-count":
                {
                    if (window.Phase != "qualifier_battle")
                        throw new CommandRejectedException(ResultCode.RequestConflict, "当前不在大陆预选赛比赛阶段。");
                    var qp = RequireCampParticipant(weekRec, callerCrossId);
                    var quota = EnsureQuota(qp, dayKey);
                    uint countReq = ReadPositiveCount(payloadRoot);
                    uint buyCap = CrossServerHegemonyCatalog.QualifierBuyLimit(world.Profile.Baseline.VipLevel);
                    if (checked(quota.BoughtChallenges + countReq) > buyCap)
                        throw new CommandRejectedException(ResultCode.ShopPurchaseLimit, "购买次数超过当前VIP等级每日上限。");
                    ulong cost = CrossServerHegemonyCatalog.SumPurchaseCost(quota.BoughtChallenges, countReq);
                    DebitDiamonds(world, cost);
                    diamondsSpent = cost;
                    quota.BoughtChallenges = checked(quota.BoughtChallenges + countReq);
                    break;
                }

                case "buy-arena-count":
                {
                    if (window.Phase != "arena_battle")
                        throw new CommandRejectedException(ResultCode.RequestConflict, "当前不在神界争霸赛比赛阶段。");
                    if (!arenaRec.Finalists.TryGetValue(callerCrossId, out var fin))
                        throw new CommandRejectedException(ResultCode.ActivityUnavailable, "您未获得本届神界争霸赛参赛资格。");
                    uint countReq = ReadPositiveCount(payloadRoot);
                    uint buyCap = CrossServerHegemonyCatalog.ArenaBuyLimit(world.Profile.Baseline.VipLevel);
                    if (checked(fin.BoughtChallenges + countReq) > buyCap)
                        throw new CommandRejectedException(ResultCode.ShopPurchaseLimit, "购买次数超过当前VIP等级上限。");
                    ulong cost = CrossServerHegemonyCatalog.SumPurchaseCost(fin.BoughtChallenges, countReq);
                    DebitDiamonds(world, cost);
                    diamondsSpent = cost;
                    fin.BoughtChallenges = checked(fin.BoughtChallenges + countReq);
                    break;
                }

                case "qualifier-challenge":
                {
                    if (window.Phase != "qualifier_battle")
                        throw new CommandRejectedException(ResultCode.RequestConflict, "当前不在大陆预选赛比赛阶段。");
                    var qp = RequireCampParticipant(weekRec, callerCrossId);
                    var quota = EnsureQuota(qp, dayKey);
                    uint available = checked(CrossServerHegemonyCatalog.QualifierDailyFreeChallenges + quota.BoughtChallenges - quota.ChallengesUsed);
                    if (available == 0)
                        throw new CommandRejectedException(ResultCode.ShopPurchaseLimit, "今日预选赛挑战次数已用完。");

                    if (qp.CurrentTargets.Count == 0)
                        RefreshTargetsForPlayer(weekRec, qp, $"lazy/{window.WeekKey}/{callerCrossId}");

                    ulong targetCrossId = ResolveTargetCrossId(payloadRoot);
                    var slot = qp.CurrentTargets.SingleOrDefault(t => t.TargetCrossPlayerId == targetCrossId)
                        ?? throw new CommandRejectedException(ResultCode.BadPayload, "目标不在当前可挑战列表中，请刷新重试。");
                    if (slot.Defeated)
                        throw new CommandRejectedException(ResultCode.RequestConflict, "该对手已击败，不可重复挑战。");
                    if (!weekRec.Participants.TryGetValue(targetCrossId, out var defPlayer))
                        throw new CommandRejectedException(ResultCode.RequestConflict, "对手数据不存在，请刷新。");

                    qp.Snapshot = selfSnapshot = CaptureSelf(zone.Store.ReadBattleEquipmentKeysInDraft(zData, account.AccountId));
                    uint raw = CrossServerHegemonyCatalog.CalcZhengbadianRaw(defPlayer.Snapshot.CombatPower);
                    slot.RewardPoints = raw;

                    var run = SimulateHegemonyPvp(
                        $"CS-qualifier-v1/{window.WeekKey}/{callerCrossId}/{targetCrossId}/{opHex}",
                        CrossServerHegemonyCatalog.QualifierStageId,
                        CrossServerHegemonyCatalog.QualifierBattleType,
                        (uint)qp.CampId,
                        (uint)defPlayer.CampId,
                        qp.Snapshot.BattleActors,
                        defPlayer.Snapshot.BattleActors);

                    bool won = run.Script.Completion == BattleCompletionReason.Victory;
                    outcome = won ? "win" : "lose";
                    var battleEnvelope = ArenaService.BuildStandaloneBattleEnvelope(run);
                    battleResultBase64 = Convert.ToBase64String(battleEnvelope.ToByteArray());

                    quota.ChallengesUsed++;
                    uint gained = won ? raw : raw / 2u;
                    qp.Score = checked(qp.Score + gained);
                    qp.ScoreReachedSequence = weekRec.NextScoreSequence++;

                    if (won)
                    {
                        quota.Wins++;
                        slot.Defeated = true;
                        // All 3 targets defeated -> auto-refresh for free per help.lua:676!
                        if (qp.CurrentTargets.All(t => t.Defeated))
                            RefreshTargetsForPlayer(weekRec, qp, $"auto3win/{window.WeekKey}/{callerCrossId}/{opHex}");
                    }

                    points65Granted = gained;
                    grantCommit = _rewards.Grant(account, world, now,
                        [new ResourceRewardSummary { RewardType = 65u, DefinitionId = 0u, Quantity = points65Granted }]);
                    break;
                }

                case "arena-challenge":
                {
                    if (window.Phase != "arena_battle")
                        throw new CommandRejectedException(ResultCode.RequestConflict, "当前不在神界争霸赛比赛阶段（第4周周六10:00-22:00）。");
                    if (!arenaRec.Finalists.TryGetValue(callerCrossId, out var attacker))
                        throw new CommandRejectedException(ResultCode.ActivityUnavailable, "您未获得本届神界争霸赛参赛资格。");

                    uint available = checked(CrossServerHegemonyCatalog.ArenaFreeChallenges + attacker.BoughtChallenges - attacker.ChallengesUsed);
                    if (available == 0)
                        throw new CommandRejectedException(ResultCode.ShopPurchaseLimit, "神界争霸赛挑战次数已用完。");

                    ulong targetCrossId = ResolveTargetCrossId(payloadRoot);
                    if (targetCrossId == callerCrossId || !arenaRec.Finalists.TryGetValue(targetCrossId, out var defender))
                        throw new CommandRejectedException(ResultCode.BadPayload, "挑战目标无效。");
                    int myIdx = arenaRec.LadderOrder.IndexOf(callerCrossId);
                    int defIdx = arenaRec.LadderOrder.IndexOf(targetCrossId);
                    RequireArenaChallengeRank(myIdx + 1, defIdx + 1);

                    attacker.Snapshot = selfSnapshot = CaptureSelf(zone.Store.ReadBattleEquipmentKeysInDraft(zData, account.AccountId));
                    var run = SimulateHegemonyPvp(
                        $"CS-arena-v1/{window.CycleId}/{callerCrossId}/{targetCrossId}/{opHex}",
                        CrossServerHegemonyCatalog.ArenaStageId,
                        CrossServerHegemonyCatalog.ArenaBattleType,
                        null,
                        null,
                        attacker.Snapshot.BattleActors,
                        defender.Snapshot.BattleActors);

                    bool won = run.Script.Completion == BattleCompletionReason.Victory;
                    outcome = won ? "win" : "lose";
                    var battleEnvelope = ArenaService.BuildStandaloneBattleEnvelope(run);
                    battleResultBase64 = Convert.ToBase64String(battleEnvelope.ToByteArray());

                    attacker.ChallengesUsed++;
                    if (won)
                    {
                        attacker.Wins++;
                        if (myIdx > defIdx)
                        {
                            (arenaRec.LadderOrder[myIdx], arenaRec.LadderOrder[defIdx]) =
                                (arenaRec.LadderOrder[defIdx], arenaRec.LadderOrder[myIdx]);
                        }
                    }

                    // Fix #7: Every completed arena challenge grants +200 争霸点 regardless of win or loss!
                    points65Granted = CrossServerHegemonyCatalog.ArenaChallengeFixedPoints;
                    grantCommit = _rewards.Grant(account, world, now,
                        [new ResourceRewardSummary { RewardType = 65u, DefinitionId = 0u, Quantity = points65Granted }]);
                    break;
                }

                case "claim-win-reward":
                {
                    var qp = weekRec.Participants.GetValueOrDefault(callerCrossId);
                    var quota = qp?.DailyQuotas.GetValueOrDefault(dayKey);
                    int sel = ReadInt(payloadRoot, "selection");

                    if (sel == 0)
                    {
                        // Fix #5: Button_close02 batch claims all currently claimable daily win milestones (idempotent no-op if none!)
                        ulong batchTotal = 0UL;
                        if (quota is not null)
                        {
                            foreach (var m in CrossServerHegemonyCatalog.DailyWinMilestones)
                            {
                                if (quota.Wins >= (uint)m.Wins && quota.ClaimedWinThresholds.Add(m.Wins))
                                    batchTotal = checked(batchTotal + m.Points65);
                            }
                        }
                        if (batchTotal > 0)
                        {
                            points65Granted = batchTotal;
                            grantCommit = _rewards.Grant(account, world, now,
                                [new ResourceRewardSummary { RewardType = 65u, DefinitionId = 0u, Quantity = batchTotal }]);
                        }
                    }
                    else
                    {
                        var milestone = CrossServerHegemonyCatalog.DailyWinMilestones.FirstOrDefault(m => m.Wins == sel);
                        if (milestone.Wins == 0)
                            throw new CommandRejectedException(ResultCode.BadPayload, "未知的每日胜场奖励档位：" + sel);
                        if (quota is null || quota.Wins < (uint)milestone.Wins)
                            throw new CommandRejectedException(ResultCode.RequestConflict, "今日胜场数尚未达到该奖励要求。");
                        if (!quota.ClaimedWinThresholds.Add(milestone.Wins))
                            throw new CommandRejectedException(ResultCode.RequestConflict, "该档每日胜场奖励已领取。");

                        points65Granted = milestone.Points65;
                        grantCommit = _rewards.Grant(account, world, now,
                            [new ResourceRewardSummary { RewardType = 65u, DefinitionId = 0u, Quantity = milestone.Points65 }]);
                    }
                    break;
                }

                case "claim-server-reward":
                {
                    // Fix #8: Same-home-zone Top-10 celebration box (40210..40219) during arena_settlement
                    if (window.Phase != "arena_settlement" || !arenaRec.SaturdaySettled)
                        throw new CommandRejectedException(ResultCode.RequestConflict, "神界争霸赛全服奖励仅在争霸赛结算展示阶段开放领取。");
                    int slotRank = ReadInt(payloadRoot, "selection");
                    if (slotRank is < 1 or > 10 || slotRank > arenaRec.LadderOrder.Count)
                        throw new CommandRejectedException(ResultCode.BadPayload, "指定的全服奖励名次席位无效。");

                    ulong finalistId = arenaRec.LadderOrder[slotRank - 1];
                    var finalist = arenaRec.Finalists[finalistId];
                    if (finalist.ZoneId != callerZoneId || world.Profile.Baseline.Role.Level < CrossServerHegemonyCatalog.OpenLevel)
                        throw new CommandRejectedException(ResultCode.ActivityUnavailable, "需本服玩家进入前10名且角色达到60级方可领取该档全服奖励。");

                    string claimKey = $"{callerCrossId}:{slotRank}";
                    if (!arenaRec.ClaimedServerRewards.Add(claimKey))
                        throw new CommandRejectedException(ResultCode.RequestConflict, "该档全服奖励已领取。");

                    uint boxId = checked((uint)(40209 + slotRank)); // 40210..40219
                    grantCommit = _rewards.Grant(account, world, now,
                        [new ResourceRewardSummary { RewardType = 4u, DefinitionId = boxId, Quantity = 1UL }]);
                    break;
                }

                default:
                    throw new CommandRejectedException(ResultCode.BadPayload, "未知的跨服争霸操作：" + request.Action);
            }

            account.World = world.ToByteArray();
            // These four actions only change cross data or wallet balances after capturing the current party.
            var projectionNode = BuildActionProjection(cross, window, ActionDefaultView(request.Action), zone, zData, account, world, now,
                selfSnapshot, purchaseDisplayOwner, out var purchaseDisplay, out var titleTargets);

            var resultObj = new JsonObject
            {
                ["activity_state"] = "active",
                ["mode"] = "cross-server",
                ["action"] = request.Action,
                ["server_time"] = nowMs / 1000L,
                ["projection"] = projectionNode
            };
            if (outcome is not null) resultObj["outcome"] = outcome;
            if (battleResultBase64 is not null) resultObj["battle_result_base64"] = battleResultBase64;
            if (grantCommit is not null)
            {
                var claimedArr = new JsonArray();
                foreach (var rw in grantCommit.Rewards)
                {
                    claimedArr.Add(new JsonObject
                    {
                        ["reward_type"] = (int)rw.RewardType,
                        ["definition_id"] = (int)rw.DefinitionId,
                        ["quantity"] = (int)Math.Min(rw.Quantity, int.MaxValue)
                    });
                }
                resultObj["claimed_rewards"] = claimedArr;
            }

            var resp = new ExecuteFeatureActionResponse
            {
                ResultJson = ByteString.CopyFrom(Encoding.UTF8.GetBytes(resultObj.ToJsonString()))
            };
            if (grantCommit is not null)
                resp.Grant = grantCommit;

            var afterAccountSha = FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(account));
            var homeFact = new HegemonyHomeActionReceipt(
                CrossServerHegemonyCatalog.Version,
                CrossServerHegemonyCatalog.SourceSha256,
                request.Action,
                window.CycleId,
                window.CycleWeek,
                diamondsSpent,
                points65Granted,
                beforeAcc,
                afterAccountSha);

            var homeRecord = new OperationRecord
            {
                ReceiptFormat = CrossServerHegemonyCatalog.Version,
                RequestSha256 = reqSha,
                Response = resp.ToByteArray(),
                CommittedAtMs = nowMs,
                HegemonyHomeAction = homeFact
            };
            zData.Operations.Add(homeKey, homeRecord);
            if (zData.FormationReceiptAudit is not null)
                FormationReceiptPolicy.AddCurrent(zData, homeKey, homeRecord);

            _host.AppendCrossOperation(
                cross,
                $"hegemony/action/{window.WeekKey}/{request.Action}/{callerCrossId}/{opHex}",
                "hegemony",
                CrossServerHegemonyCatalog.Version,
                CrossServerHegemonyCatalog.SourceSha256,
                nowMs,
                new { request.Action, window.WeekKey, callerCrossId, diamondsSpent, points65Granted, outcome },
                []);

            // A rejected batch never adopts this draft. On success the proof covers the exact final receipt registry and owner.
            if (purchaseDisplay is not null)
                _replaySelfViews.Add(zData, new(homeKey, Convert.FromHexString(afterAccountSha),
                    zData.Operations.Count, zData.FormationReceiptAudit?.Signature, purchaseDisplay));
            return (resp, titleTargets);
        });
        if (actionTitleTargets.Count > 0)
        {
            var body = JsonNode.Parse(resp.ResultJson.Span)!.AsObject();
            if (body["projection"] is JsonObject projObj)
            {
                AttachLiveRankingTitles(projObj, actionTitleTargets, now);
                resp.ResultJson = ByteString.CopyFrom(Encoding.UTF8.GetBytes(body.ToJsonString()));
            }
        }
        return resp;
    }

    public void AdvanceTimeline(DateTimeOffset now)
    {
        List<(uint ZoneId, ulong RoleAccountId)>? mailNotifications = null;
        IReadOnlyList<DLHH.Protocol.Chat.V1.SystemBarrageMessage> podiumBarrages = [];

        // Decide and publish under the same cross gate so simultaneous views cannot settle the same phase twice.
        _host.AdvanceCross(cross => NeedsTimelineAdvance(cross, now) ? _host.Zones.Select(z => z.ZoneId).ToArray() : null,
            (cross, zones) =>
        {
            var state = cross.CrossHegemony!;
            var mails = mailNotifications = new List<(uint ZoneId, ulong RoleAccountId)>();
            long nowMs = now.ToUnixTimeMilliseconds();
            cross.LastObservedAtMs = nowMs;

            const long H = 3_600_000L;
            const long D = 24L * H;

            // 1. Settle any due Friday 22:00 qualifier leaderboards
            foreach (var wk in state.Weeks.Values.OrderBy(w => w.WeekMondayMs).ToArray())
            {
                long fri22 = wk.WeekMondayMs + 4 * D + 22 * H;
                if (nowMs >= fri22 && !wk.FridayQualifierSettled)
                {
                    SettleFridayQualifierMails(cross, wk, fri22, zones, mails);
                    wk.FridayQualifierSettled = true;

                    if (wk.CycleWeek == 4)
                    {
                        var arenaRec = EnsureCycleArenaByIndex(state, wk.CycleIndex, wk.WeekMondayMs);
                        SeedWeek4DualQualification(cross, wk, arenaRec, zones, now);
                    }
                }
            }

            // Also ensure Week 4 dual qualification is seeded if entering arena_prepare/battle directly without prior Week 4 qualifier ops
            var curWin = CrossServerHegemonyCatalog.ResolveWindow(cross.CrossHegemonyActivation!.ActivatedAtMs, now);
            if (curWin.CycleWeek == 4 && curWin.Phase.StartsWith("arena_", StringComparison.Ordinal))
            {
                var wk4 = EnsureWeek(state, curWin);
                if (!wk4.FridayQualifierSettled)
                    wk4.FridayQualifierSettled = true;
                var arenaRec = EnsureCycleArena(state, curWin);
                if (!arenaRec.QualifiedSeeded)
                    SeedWeek4DualQualification(cross, wk4, arenaRec, zones, now);
            }

            // 2. Settle any due Week-4 Saturday 22:00 Hegemony Arena finals
            foreach (var ar in state.CycleArenas.Values.OrderBy(a => a.CycleIndex).ToArray())
            {
                long sat22 = ar.Week4MondayMs + 5 * D + 22 * H;
                if (nowMs >= sat22 && ar.QualifiedSeeded && !ar.SaturdaySettled)
                {
                    SettleSaturdayHegemonyArena(cross, ar, sat22, zones, mails, ref podiumBarrages);
                    ar.SaturdaySettled = true;
                }
            }
        });

        if (mailNotifications is null) return;
        foreach (var (zId, rId) in mailNotifications.Distinct())
            _host.NotifyMailboxChanged(zId, rId, _host.RequireZone(zId));
        if (podiumBarrages.Count > 0) _notices.PublishSettlements(now.ToUnixTimeMilliseconds());
    }

    private static bool NeedsTimelineAdvance(CrossSaveData cross, DateTimeOffset now)
    {
        if (cross.CrossHegemonyActivation is not { } active || cross.CrossHegemony is not { } data ||
            now.ToUnixTimeMilliseconds() < cross.LastObservedAtMs)
            return false;
        const long H = 3_600_000L;
        const long D = 24L * H;
        var at = now.ToUnixTimeMilliseconds();
        if (data.Weeks.Values.Any(w => !w.FridayQualifierSettled && at >= w.WeekMondayMs + 4 * D + 22 * H) ||
            data.CycleArenas.Values.Any(a => a.QualifiedSeeded && !a.SaturdaySettled && at >= a.Week4MondayMs + 5 * D + 22 * H))
            return true;
        var window = CrossServerHegemonyCatalog.ResolveWindow(active.ActivatedAtMs, now);
        return window.CycleWeek == 4 && window.Phase.StartsWith("arena_", StringComparison.Ordinal) &&
            !data.CycleArenas.Values.Any(a => a.CycleIndex == window.CycleIndex && a.QualifiedSeeded);
    }

    private void SettleFridayQualifierMails(
        CrossSaveData cross,
        HegemonyWeekRecord weekRec,
        long fri22Ms,
        IReadOnlyDictionary<uint, SaveData> zones,
        List<(uint ZoneId, ulong RoleAccountId)> mailNotifications)
    {
        string crossOpKey = $"hegemony/qualifier-settle/{weekRec.WeekKey}";
        var opPayload = new { action = "qualifier-settle", weekRec.WeekKey };
        string payloadSha = FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(opPayload));

        var links = new List<P3cHomeMailLink>();
        for (int camp = 1; camp <= 4; camp++)
        {
            var ranked = CampRanked(weekRec, camp).Take(100).ToArray();
            for (int i = 0; i < ranked.Length; i++)
            {
                uint rank = checked((uint)(i + 1));
                var p = ranked[i];
                if (weekRec.QualifierRankMailDelivered.Contains(p.CrossPlayerId)) continue;
                var tier = CrossServerHegemonyCatalog.MatchQualifierTier(rank);
                if (tier is null) continue;

                string eventHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{crossOpKey}/{p.CrossPlayerId}")).AsSpan(0, 16));
                string campName = CrossServerHegemonyCatalog.CampName(camp);

                var link = _host.DeliverProtectedCrossMail(
                    zones[p.ZoneId],
                    p.ZoneId,
                    p.RoleAccountId,
                    "hegemony",
                    eventHex,
                    CrossServerHegemonyCatalog.Version,
                    crossOpKey,
                    payloadSha,
                    fri22Ms,
                    mailId => BuildHegemonyRankMail(
                        mailId,
                        $"大陆预选赛({campName}阵营)排名奖励",
                        $"恭喜您在{weekRec.WeekKey}跨服大陆预选赛【{campName}阵营】中获得第{rank}名，请查收排名礼盒与称号奖励！",
                        tier,
                        fri22Ms));

                links.Add(link);
                weekRec.QualifierRankMailDelivered.Add(p.CrossPlayerId);
                mailNotifications.Add((p.ZoneId, p.RoleAccountId));
            }
        }

        if (links.Count > 0)
        {
            _host.AppendCrossOperation(
                cross,
                crossOpKey,
                "hegemony",
                CrossServerHegemonyCatalog.Version,
                CrossServerHegemonyCatalog.SourceSha256,
                fri22Ms,
                opPayload,
                links.ToArray());
        }
    }

    // Fix #8 Dual Qualification: Qualifier Top 25 per camp + Per-Zone Arena Top 50 real players (Robot == false)
    private void SeedWeek4DualQualification(
        CrossSaveData cross,
        HegemonyWeekRecord week4,
        HegemonyCycleArenaRecord arenaRec,
        IReadOnlyDictionary<uint, SaveData> zones,
        DateTimeOffset now)
    {
        if (arenaRec.QualifiedSeeded) return;

        var candidates = new List<(ulong CrossId, bool ViaQualifier, uint QualScore, int InviteRank, int CampId, P3cParticipantSnapshot Snap)>();
        var seen = new HashSet<ulong>();

        // 1. Qualifier Top 25 per camp (priority source = "qualifier")
        for (int camp = 1; camp <= 4; camp++)
        {
            var top25 = CampRanked(week4, camp).Take(25).ToArray();
            for (int i = 0; i < top25.Length; i++)
            {
                var p = top25[i];
                if (seen.Add(p.CrossPlayerId))
                {
                    candidates.Add((p.CrossPlayerId, true, p.Score, i + 1, camp, p.Snapshot));
                }
            }
        }

        // The cutoff freezes the invitation rank, not a reconstructed combat loadout.
        var cutoffMs = DateTimeOffset.FromUnixTimeMilliseconds(week4.WeekMondayMs).AddDays(4).AddHours(22).ToUnixTimeMilliseconds();
        // 2. Per-zone same-server Arena Top 50 real players (Robot == false, Lv >= 60)
        foreach (var zone in _host.Zones)
        {
            var zData = zones[zone.ZoneId];
            foreach (var (acc, inviteRank) in ArenaService.HegemonyInvitationsAt(zData, cutoffMs))
            {
                var world = WorldService.ReadSavedWorld(acc);
                if (world.Profile.Baseline.Role.Level < CrossServerHegemonyCatalog.OpenLevel) continue;
                ulong crossId = CrossRoleKey.ForHomeRole(zone.ZoneId, acc.AccountId);
                if (!seen.Add(crossId)) continue;

                var snap = P3cMultiZoneHost.CaptureParticipantFromWorld(zone, zData, acc, world, now);
                candidates.Add((crossId, false, 0u, (int)inviteRank, 0, snap));
            }
        }

        var seeded = candidates
            .OrderByDescending(c => c.ViaQualifier)
            .ThenByDescending(c => c.QualScore)
            .ThenByDescending(c => c.Snap.CombatPower)
            .ThenBy(c => c.CrossId)
            .ToArray();

        arenaRec.LadderOrder.Clear();
        arenaRec.Finalists.Clear();
        foreach (var c in seeded)
        {
            arenaRec.LadderOrder.Add(c.CrossId);
            arenaRec.Finalists[c.CrossId] = new HegemonyFinalistEntry
            {
                CrossPlayerId = c.CrossId,
                ZoneId = c.Snap.ZoneId,
                RoleAccountId = c.Snap.RoleAccountId,
                ZoneName = c.Snap.ZoneName,
                InvitationSource = c.ViaQualifier ? "qualifier" : "arena",
                InvitationRank = c.InviteRank,
                CampId = c.CampId,
                Snapshot = c.Snap
            };
        }
        arenaRec.QualifiedSeeded = true;
    }

    private void SettleSaturdayHegemonyArena(
        CrossSaveData cross,
        HegemonyCycleArenaRecord arenaRec,
        long sat22Ms,
        IReadOnlyDictionary<uint, SaveData> zones,
        List<(uint ZoneId, ulong RoleAccountId)> mailNotifications,
        ref IReadOnlyList<DLHH.Protocol.Chat.V1.SystemBarrageMessage> podiumBarrages)
    {
        string crossOpKey = $"hegemony/arena-settle/{arenaRec.CycleId}";
        var opPayload = new { action = "arena-settle", arenaRec.CycleId };
        string payloadSha = FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(opPayload));

        var links = new List<P3cHomeMailLink>();
        for (int i = 0; i < arenaRec.LadderOrder.Count; i++)
        {
            uint rank = checked((uint)(i + 1));
            ulong crossId = arenaRec.LadderOrder[i];
            if (arenaRec.ArenaRankMailDelivered.Contains(crossId)) continue;
            var fin = arenaRec.Finalists[crossId];
            var tier = CrossServerHegemonyCatalog.MatchArenaTier(rank);
            if (tier is null) continue;

            string eventHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{crossOpKey}/{crossId}")).AsSpan(0, 16));

            var link = _host.DeliverProtectedCrossMail(
                zones[fin.ZoneId],
                fin.ZoneId,
                fin.RoleAccountId,
                "hegemony",
                eventHex,
                CrossServerHegemonyCatalog.Version,
                crossOpKey,
                payloadSha,
                sat22Ms,
                mailId => BuildHegemonyRankMail(
                    mailId,
                    "神界争霸赛排名奖励",
                    $"恭喜您在第{arenaRec.CycleIndex}届四周神界争霸赛中荣登第{rank}名，请查收排名大奖！",
                    tier,
                    sat22Ms));

            links.Add(link);
            arenaRec.ArenaRankMailDelivered.Add(crossId);
            mailNotifications.Add((fin.ZoneId, fin.RoleAccountId));
        }

        // Emit F22 Top 1..3 Podium for god_realm_hegemony_4w (valid 28 days until next Week-4 Sat 22:00)
        var podiumCandidates = new List<CrossPodiumCandidate>();
        for (int i = 0; i < Math.Min(3, arenaRec.LadderOrder.Count); i++)
        {
            var fin = arenaRec.Finalists[arenaRec.LadderOrder[i]];
            podiumCandidates.Add(new CrossPodiumCandidate(
                checked((uint)(i + 1)),
                fin.ZoneId,
                fin.RoleAccountId,
                fin.CrossPlayerId,
                fin.ZoneName,
                fin.Snapshot.RoleName,
                fin.Snapshot.Quality));
        }
        if (podiumCandidates.Count > 0)
        {
            long validUntilMs = sat22Ms + 28L * 86_400_000L;
            podiumBarrages = _notices.RecordPodiumSettlementInTransaction(
                cross,
                CrossChampionNoticeService.ModeGodRealmHegemony,
                arenaRec.CycleId,
                podiumCandidates,
                sat22Ms,
                validUntilMs);
        }

        if (links.Count > 0)
        {
            _host.AppendCrossOperation(
                cross,
                crossOpKey,
                "hegemony",
                CrossServerHegemonyCatalog.Version,
                CrossServerHegemonyCatalog.SourceSha256,
                sat22Ms,
                opPayload,
                links.ToArray());
        }
    }

    private JsonObject BuildActionProjection(CrossSaveData cross, HegemonyWindowInfo window, string view, P3cZoneEntry zone,
        SaveData zoneData, AccountRecord account, EnterWorldResponse world, DateTimeOffset now, P3cParticipantSnapshot? selfSnapshot,
        byte[]? purchaseDisplayOwner, out SelfView? purchaseDisplay, out Dictionary<ulong, (uint ZoneId, ulong RoleAccountId)> titleTargets)
    {
        purchaseDisplay = null;
        var projection = BuildProjection(cross, window, view, zone.ZoneId, account.AccountId, SelfInputs.From(world), now);
        titleTargets = projection.TitleTargets;
        if (selfSnapshot is null)
        {
            if (purchaseDisplayOwner is null)
                return PublishSelf(projection, _host.CaptureParticipantDisplay(zone, zoneData, account, world, now), TitleService.RankingTitleId(zoneData, account, now));
            purchaseDisplay = ReadPublishedActionDisplay(zone, zoneData, purchaseDisplayOwner, now)
                ?? CaptureSelfView(zone, zoneData, account, world, now);
            return PublishSelf(projection, purchaseDisplay.Player, purchaseDisplay.TitleId);
        }
        projection.Json["player"] = BuildPlayerJson(selfSnapshot, projection.Rank, projection.Camp, projection.Score, 0, false,
            TitleService.RankingTitleId(zoneData, account, now));
        return projection.Json;
    }

    private static SelfSource ReadSelfSource(SaveData snapshot, ulong owner)
    {
        var account = WorldService.RequireAccount(snapshot, owner);
        if (account.World is null)
            throw new CommandRejectedException(ResultCode.RoleRequired, "角色尚未创建。");
        var world = WorldService.ReadSavedWorld(account);
        if (world.Profile.Baseline.Role.Level < CrossServerHegemonyCatalog.OpenLevel)
            throw new CommandRejectedException(ResultCode.ActivityUnavailable, "跨服争霸需角色达到60级开启。");
        return new(account, world, SelfInputs.From(world));
    }

    private sealed record SelfSource(AccountRecord Account, EnterWorldResponse World, SelfInputs Inputs);
    private readonly record struct SelfFlightKey(ulong Owner, long UtcTicks);

    private sealed class SelfFlight
    {
        internal readonly SelfFlightKey Key;
        internal readonly Lazy<SelfSource> Source;
        internal readonly Lazy<SelfView> Display;
        internal int Users = 1;

        internal SelfFlight(SelfFlightKey key, Func<SelfSource> read, Func<SelfSource, SelfView> capture)
        {
            Key = key;
            Source = new(read);
            Display = new(() => capture(Source.Value));
        }
    }

    private sealed class SelfViews
    {
        private readonly object _gate = new();
        private readonly Dictionary<ulong, SelfView> _ready = [];
        private readonly Dictionary<SelfFlightKey, SelfFlight> _pending = [];

        internal (SelfView?, SelfFlight?) Acquire(ulong owner, DateTimeOffset now, Func<SelfFlightKey, SelfFlight> create)
        {
            var key = new SelfFlightKey(owner, now.UtcTicks);
            lock (_gate)
            {
                if (_ready.TryGetValue(owner, out var cached) && cached.Covers(now.ToUnixTimeMilliseconds()))
                    return (cached, null);
                if (_pending.TryGetValue(key, out var pending))
                {
                    pending.Users++;
                    return (null, pending);
                }
            }

            // Concurrent lock-free home reads can miss on the same tick simultaneously. Do not hold
            // the bookkeeping gate while constructing the flight; re-check _ready and _pending before inserting.
            var flight = create(key);
            lock (_gate)
            {
                if (_ready.TryGetValue(owner, out var cached) && cached.Covers(now.ToUnixTimeMilliseconds()))
                    return (cached, null);
                if (_pending.TryGetValue(key, out var existing))
                {
                    existing.Users++;
                    return (null, existing);
                }
                _pending.Add(key, flight);
                return (null, flight);
            }
        }

        internal T Read<T>(SelfFlight flight, Lazy<T> value)
        {
            try { return value.Value; }
            catch
            {
                // Existing callers observe this exception, but an independent retry gets a clean key.
                lock (_gate) Remove(flight);
                throw;
            }
        }

        internal SelfView Publish(SelfFlight flight, SelfView value)
        {
            lock (_gate)
                if (!_ready.TryGetValue(flight.Key.Owner, out var current) || current.AtMs < value.AtMs)
                    _ready[flight.Key.Owner] = value;
            return value;
        }

        internal void Release(SelfFlight flight)
        {
            lock (_gate)
                if (--flight.Users == 0) Remove(flight);
        }

        private void Remove(SelfFlight flight)
        {
            if (_pending.TryGetValue(flight.Key, out var current) && ReferenceEquals(current, flight))
                _pending.Remove(flight.Key);
        }
    }

    private sealed record SelfView(long AtMs, long UntilMs, SelfInputs Inputs, ArenaPlayer Player, uint TitleId)
    {
        public bool Covers(long at) => at >= AtMs && at < UntilMs;
    }

    private sealed record ReplaySelf(string HomeKey, byte[] OwnerHash, int OperationCount, string? AuditSignature, SelfView View);

    private SelfView? ReadPublishedActionDisplay(P3cZoneEntry zone, SaveData draft, byte[] ownerHash, DateTimeOffset now, string? homeKey = null)
    {
        var prior = zone.Store.ReadUnsettledProjection(published => _replaySelfViews.TryGetValue(published, out var cached) ? cached : null);
        // The real draft starts at this root. Compare the original owner and signed ledger after its normal preludes.
        return prior is not null && (homeKey is null || prior.HomeKey == homeKey) &&
            prior.OperationCount == draft.Operations.Count && prior.AuditSignature == draft.FormationReceiptAudit?.Signature &&
            ownerHash.AsSpan().SequenceEqual(prior.OwnerHash) && prior.View.Covers(now.ToUnixTimeMilliseconds())
            ? prior.View : null;
    }

    private static byte[] HashReplayOwner(AccountRecord owner)
    {
        // The exact source includes the saved world and private account fields; don't retain a serialized credential copy.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        return CanonicalJsonHash.Finish(hash, owner);
    }

    private readonly record struct SelfInputs(uint Level, uint Vip, ulong Points, ulong Diamonds)
    {
        internal static SelfInputs From(EnterWorldResponse world) => new(world.Profile.Baseline.Role.Level,
            world.Profile.Baseline.VipLevel, world.Wallet.Baseline.Currencies.SingleOrDefault(c => c.CurrencyId == 65u)?.Balance ?? 0UL,
            world.Wallet.Baseline.Currencies.SingleOrDefault(c => c.CurrencyId == 3u)?.Balance ?? 0UL);
    }

    private SelfView CaptureSelfView(P3cZoneEntry zone, SaveData data, AccountRecord account,
        EnterWorldResponse world, DateTimeOffset now)
    {
        long at = now.ToUnixTimeMilliseconds();
        // The arena display reads formation power at these exact effect boundaries; countdown fields remain live.
        long until = long.MaxValue;
        void EndAt(long boundary)
        {
            if (boundary > at && boundary < until) until = boundary;
        }
        if (account.Titles is { } titles)
        {
            var raw = DLHH.Protocol.Title.V1.TitleBaseline.Parser.ParseFrom(titles.RawBaseline);
            var active = raw.Titles.SingleOrDefault(row => row.TitleId == raw.ActiveTitleId);
            if (active is not null && active.UseExpiresAtMs <= long.MaxValue) EndAt((long)active.UseExpiresAtMs);
        }
        if (account.HeartMethods is { } heart)
            foreach (var privilege in DLHH.Protocol.Growth.V1.GrowthState.Parser.ParseFrom(heart.State).Privileges)
                if (privilege.ActiveUntil <= long.MaxValue / 1000L)
                    EndAt(checked(privilege.ActiveUntil * 1000L));
        if (NightMarketBuffEffects.Read(world) is { } buffs)
            foreach (var buff in buffs.Buffs) EndAt(buff.ExpiresAtMs);

        var inputs = SelfInputs.From(world);
        var player = _host.CaptureParticipantDisplay(zone, data, account, world, now);
        var titleId = TitleService.RankingTitleId(data, account, now);
        return new SelfView(at, until, inputs, player, titleId);
    }

    private readonly record struct HegemonyProjection(JsonObject Json, int Rank, int Camp, int Score,
        Dictionary<ulong, (uint ZoneId, ulong RoleAccountId)> TitleTargets);

    private void AttachLiveRankingTitles(JsonObject projectionJson, Dictionary<ulong, (uint ZoneId, ulong RoleAccountId)> targets, DateTimeOffset now)
    {
        if (targets.Count == 0) return;
        var titlesByCrossId = new Dictionary<ulong, uint>(targets.Count);
        foreach (var group in targets.GroupBy(pair => pair.Value.ZoneId))
        {
            var zone = _host.RequireZone(group.Key);
            var resolved = zone.Store.ReadUnsettledProjection(zData =>
            {
                var lookup = zData.Accounts.ToDictionary(a => a.AccountId);
                var result = new List<(ulong CrossId, uint TitleId)>();
                foreach (var item in group)
                {
                    if (!lookup.TryGetValue(item.Value.RoleAccountId, out var acc))
                        throw new InvalidDataException($"Cross hegemony ranked role {item.Value.RoleAccountId} is absent from zone {group.Key}.");
                    result.Add((item.Key, TitleService.RankingTitleId(zData, acc, now)));
                }
                return result;
            });
            foreach (var (crossId, titleId) in resolved)
                titlesByCrossId[crossId] = titleId;
        }
        if (projectionJson["rankings"] is JsonArray rankingRows)
            ApplyTitlesToRows(rankingRows, titlesByCrossId);
        if (projectionJson["cross_server"]?["champions"] is JsonArray championRows)
            ApplyTitlesToRows(championRows, titlesByCrossId);
    }

    private static void ApplyTitlesToRows(JsonArray rows, Dictionary<ulong, uint> titlesByCrossId)
    {
        foreach (var node in rows)
        {
            if (node is not JsonObject row || row["id"]?.GetValue<string>() is not { } idText ||
                !ulong.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out var crossId))
                continue;
            if (titlesByCrossId.TryGetValue(crossId, out var titleId))
                row["title_id"] = checked((int)titleId);
        }
    }

    private sealed class CommittedLadderRows
    {
        private JsonElement? _full;
        private JsonElement? _ranking;

        internal JsonElement Read(HegemonyCycleArenaRecord arena, bool full) => full
            ? _full ??= JsonSerializer.SerializeToElement(ProjectArenaRows(arena, full: true))
            : _ranking ??= JsonSerializer.SerializeToElement(ProjectArenaRows(arena, full: false));
    }

    private static JsonArray ProjectArenaRows(HegemonyCycleArenaRecord arena, bool full)
    {
        var rows = new JsonArray();
        int limit = full ? arena.LadderOrder.Count : Math.Min(100, arena.LadderOrder.Count);
        for (int index = 0; index < limit; index++)
        {
            var finalist = arena.Finalists[arena.LadderOrder[index]];
            rows.Add(BuildPlayerJson(finalist.Snapshot, index + 1, finalist.CampId, 0, 200, false));
        }
        return rows;
    }

    private static JsonObject PublishSelf(HegemonyProjection projection, ArenaPlayer self, uint titleId)
    {
        projection.Json["player"] = BuildPlayerJson(self.PlayerId, self.Name, self.Level, self.AvatarId, self.CombatPower,
            self.ModelId, self.Quality, self.Sex, self.ZoneId, self.ZoneName, projection.Rank, projection.Camp, projection.Score, 0, false, titleId);
        return projection.Json;
    }

    private static HegemonyProjection BuildProjection(
        CrossSaveData cross,
        HegemonyWindowInfo window,
        string view,
        uint callerZoneId,
        ulong callerRoleAccountId,
        SelfInputs self,
        DateTimeOffset now,
        bool fromPublishedRoot = false)
    {
        ulong callerCrossId = CrossRoleKey.ForHomeRole(callerZoneId, callerRoleAccountId);
        string dayKey = CrossServerHegemonyCatalog.DayKeyUtc8(now);
        var weekRec = cross.CrossHegemony!.Weeks.GetValueOrDefault(window.WeekKey);
        var arenaRec = cross.CrossHegemony!.CycleArenas.GetValueOrDefault(window.CycleIndex);
        var qp = weekRec?.Participants.GetValueOrDefault(callerCrossId);
        var quota = qp?.DailyQuotas.GetValueOrDefault(dayKey);
        var finalist = arenaRec?.Finalists.GetValueOrDefault(callerCrossId);

        int myCampRank = qp is not null && qp.CampId > 0 && weekRec is not null
            ? IndexRank(CampRanked(weekRec, qp.CampId), p => p.CrossPlayerId == callerCrossId)
            : 0;
        int myArenaRank = arenaRec is not null
            ? (arenaRec.LadderOrder.IndexOf(callerCrossId) is var idx and >= 0 ? idx + 1 : 0)
            : 0;

        ulong points65 = self.Points;
        ulong diamonds = self.Diamonds;
        uint vip = self.Vip;

        bool isArenaMode = view.StartsWith("arena", StringComparison.Ordinal);
        uint alreadyBought = isArenaMode ? (finalist?.BoughtChallenges ?? 0u) : (quota?.BoughtChallenges ?? 0u);
        uint maxBuy = isArenaMode ? CrossServerHegemonyCatalog.ArenaBuyLimit(vip) : CrossServerHegemonyCatalog.QualifierBuyLimit(vip);

        int qualRemaining = (int)Math.Max(0, (long)CrossServerHegemonyCatalog.QualifierDailyFreeChallenges + (quota?.BoughtChallenges ?? 0u) - (quota?.ChallengesUsed ?? 0u));
        int freeRefreshRem = (int)Math.Max(0, (long)CrossServerHegemonyCatalog.QualifierDailyFreeRefreshes - (quota?.FreeRefreshesUsed ?? 0u));
        int arenaRemaining = finalist is null
            ? 0
            : (int)Math.Max(0, (long)CrossServerHegemonyCatalog.ArenaFreeChallenges + finalist.BoughtChallenges - finalist.ChallengesUsed);

        var winRewardsArr = new JsonArray();
        bool anyWinRewardClaimable = false;
        uint todayWins = quota?.Wins ?? 0u;
        foreach (var m in CrossServerHegemonyCatalog.DailyWinMilestones)
        {
            bool claimed = quota?.ClaimedWinThresholds.Contains(m.Wins) ?? false;
            string st = claimed ? "claimed" : (todayWins >= (uint)m.Wins ? "claimable" : "locked");
            if (st == "claimable") anyWinRewardClaimable = true;
            winRewardsArr.Add(new JsonObject
            {
                ["id"] = $"win-{m.Wins}",
                ["name"] = $"胜利{m.Wins}场",
                ["condition"] = m.Wins,
                ["state"] = st,
                ["grants"] = new JsonArray(new JsonObject
                {
                    ["reward_type"] = 65,
                    ["definition_id"] = 0,
                    ["quantity"] = (int)m.Points65
                })
            });
        }

        var serverRewardsArr = new JsonArray();
        bool anyServerRewardClaimable = false;
        for (int r = 1; r <= 10; r++)
        {
            HegemonyFinalistEntry? rFin = arenaRec is not null && r <= arenaRec.LadderOrder.Count
                ? arenaRec.Finalists[arenaRec.LadderOrder[r - 1]]
                : null;
            bool settled = window.Phase == "arena_settlement" && (arenaRec?.SaturdaySettled ?? false) && rFin is not null;
            bool claimed = arenaRec?.ClaimedServerRewards.Contains($"{callerCrossId}:{r}") ?? false;
            bool sameZoneEligible = settled && rFin!.ZoneId == callerZoneId && self.Level >= CrossServerHegemonyCatalog.OpenLevel;
            string st = claimed ? "claimed" : (sameZoneEligible ? "claimable" : "locked");
            if (st == "claimable") anyServerRewardClaimable = true;

            serverRewardsArr.Add(new JsonObject
            {
                ["id"] = $"srv-{r}",
                ["condition"] = r,
                ["name"] = rFin?.Snapshot.RoleName ?? "虚位以待",
                ["server_name"] = rFin?.ZoneName ?? "",
                ["state"] = st,
                ["grants"] = new JsonArray(new JsonObject
                {
                    ["reward_type"] = 4,
                    ["definition_id"] = 40209 + r,
                    ["quantity"] = 1
                })
            });
        }

        // 4 camp #1 champions for JiFenSaiUI top showcase
        var titleTargets = new Dictionary<ulong, (uint ZoneId, ulong RoleAccountId)>();
        var campChampionsArr = new JsonArray();
        if (weekRec is not null)
        {
            for (int c = 1; c <= 4; c++)
            {
                var top1 = CampRanked(weekRec, c).FirstOrDefault();
                if (top1 is not null)
                {
                    campChampionsArr.Add(BuildPlayerJson(top1.Snapshot, 1, c, (int)top1.Score, 0, false));
                    titleTargets[top1.CrossPlayerId] = (top1.ZoneId, top1.RoleAccountId);
                }
            }
        }

        // Opponents & targets for qualifier view
        var opponentsArr = new JsonArray();
        var targetsArr = new JsonArray();
        if (qp is not null && weekRec is not null)
        {
            foreach (var t in qp.CurrentTargets)
            {
                if (!weekRec.Participants.TryGetValue(t.TargetCrossPlayerId, out var tp)) continue;
                uint raw = CrossServerHegemonyCatalog.CalcZhengbadianRaw(tp.Snapshot.CombatPower);
                opponentsArr.Add(BuildPlayerJson(tp.Snapshot, 0, tp.CampId, (int)tp.Score, (int)raw, t.Defeated));
                targetsArr.Add(new JsonObject
                {
                    ["player_id"] = tp.CrossPlayerId.ToString(CultureInfo.InvariantCulture),
                    ["server_id"] = (long)tp.ZoneId,
                    ["rank"] = 0,
                    ["dead"] = t.Defeated,
                    ["robot"] = false
                });
            }
        }

        // Rankings for qualifier-ranking-1..4 or arena / arena-ranking
        JsonNode? rankings = null;
        var rankingRewardsArr = winRewardsArr;
        if (view.StartsWith("qualifier-ranking-", StringComparison.Ordinal))
        {
            int rankCamp = int.TryParse(view.AsSpan("qualifier-ranking-".Length), out var parsedC) && parsedC is >= 1 and <= 4 ? parsedC : 1;
            if (weekRec is not null)
            {
                var rows = CampRanked(weekRec, rankCamp).Take(100).ToArray();
                var qualification = new JsonArray();
                for (int i = 0; i < rows.Length; i++)
                {
                    qualification.Add(BuildPlayerJson(rows[i].Snapshot, i + 1, rankCamp, (int)rows[i].Score, 0, false));
                    titleTargets[rows[i].CrossPlayerId] = (rows[i].ZoneId, rows[i].RoleAccountId);
                }
                rankings = qualification;
            }
            rankingRewardsArr = BuildRankTierRewardsJson(CrossServerHegemonyCatalog.QualifierRankTiers);
        }
        else if (view is "arena" or "arena-ranking")
        {
            if (arenaRec is not null)
            {
                bool full = view == "arena";
                // Only immutable published roots may share rows. An action response must project its own mutable draft.
                rankings = fromPublishedRoot
                    ? JsonArray.Create(LadderRows.GetOrCreateValue(arenaRec).Read(arenaRec, full))
                    : ProjectArenaRows(arenaRec, full);
                int limit = full ? arenaRec.LadderOrder.Count : Math.Min(100, arenaRec.LadderOrder.Count);
                for (int i = 0; i < limit; i++)
                {
                    var fin = arenaRec.Finalists[arenaRec.LadderOrder[i]];
                    titleTargets[fin.CrossPlayerId] = (fin.ZoneId, fin.RoleAccountId);
                }
            }
            if (view == "arena-ranking")
                rankingRewardsArr = BuildRankTierRewardsJson(CrossServerHegemonyCatalog.ArenaRankTiers);
        }

        var purchasePricesArr = new JsonArray();
        foreach (var p in CrossServerHegemonyCatalog.BuyPrices)
            purchasePricesArr.Add((int)p);

        var crossDto = new JsonObject
        {
            ["cycle_id"] = window.CycleId,
            ["cycle_week"] = window.CycleWeek,
            ["phase"] = window.Phase,
            ["phase_name"] = window.PhaseName,
            ["camp_id"] = qp?.CampId ?? finalist?.CampId ?? 0,
            ["camp_name"] = CrossServerHegemonyCatalog.CampName(qp?.CampId ?? finalist?.CampId ?? 0),
            ["qualifier_score"] = (int)(qp?.Score ?? 0u),
            ["domination_points"] = (int)Math.Min(points65, int.MaxValue),
            ["qualifier_rank"] = myCampRank,
            ["arena_rank"] = myArenaRank,
            ["qualifier_challenges"] = qualRemaining,
            ["qualifier_free_refreshes"] = freeRefreshRem,
            ["qualifier_bought_challenges"] = (int)(quota?.BoughtChallenges ?? 0u),
            ["arena_challenges"] = arenaRemaining,
            ["arena_bought_challenges"] = (int)(finalist?.BoughtChallenges ?? 0u),
            ["qualifier_wins"] = (int)todayWins,
            ["arena_wins"] = (int)(finalist?.Wins ?? 0u),
            ["qualified"] = finalist is not null,
            ["invitation_rank"] = finalist?.InvitationRank ?? 0,
            ["invitation_source"] = finalist?.InvitationSource ?? "",
            ["next_purchase_cost"] = (int)CrossServerHegemonyCatalog.NextPurchaseCost(alreadyBought),
            ["maximum_purchase_count"] = (int)maxBuy,
            ["champions"] = campChampionsArr,
            ["targets"] = targetsArr,
            ["server_rewards"] = serverRewardsArr,
            ["qualifier_red_point"] = anyWinRewardClaimable || (window.Phase == "qualifier_battle" && qp is not null && qualRemaining > 0),
            ["arena_red_point"] = anyServerRewardClaimable || (window.Phase == "arena_battle" && finalist is not null && arenaRemaining > 0),
            ["arena_reward_red_point"] = anyServerRewardClaimable,
            ["refresh_cost"] = (int)CrossServerHegemonyCatalog.QualifierRefreshDiamondCost,
            ["purchase_prices"] = purchasePricesArr,
            ["diamond_balance"] = (long)Math.Min(diamonds, long.MaxValue),
            ["qualification_snapshot_state"] = (arenaRec?.QualifiedSeeded ?? false) ? "locked" : "pending",
            ["qualification_notice"] = "",
            ["server_reward_remaining_seconds"] = window.Phase == "arena_settlement" ? window.RemainingSeconds : 0
        };

        var json = new JsonObject
        {
            ["activity_state"] = "active",
            ["activity_remaining_seconds"] = window.RemainingSeconds,
            ["server_time"] = now.ToUnixTimeSeconds(),
            ["mode"] = "cross-server",
            ["view"] = view,
            ["title"] = "跨服争霸",
            ["message"] = window.CountdownMessage,
            ["player"] = null,
            ["opponents"] = opponentsArr,
            ["rankings"] = rankings ?? new JsonArray(),
            ["rewards"] = rankingRewardsArr,
            ["cross_server"] = crossDto
        };
        return new HegemonyProjection(json, isArenaMode ? myArenaRank : myCampRank, qp?.CampId ?? finalist?.CampId ?? 0, (int)(qp?.Score ?? 0u), titleTargets);
    }

    private static JsonObject BuildPlayerJson(
        P3cParticipantSnapshot snap,
        int rank,
        int campId,
        int points,
        int rewardPoints,
        bool defeated,
        uint titleId = 0) => BuildPlayerJson(snap.CrossPlayerId, snap.RoleName, snap.Level, snap.AvatarId, snap.CombatPower,
        snap.ModelId, snap.Quality, snap.Sex, snap.ZoneId, snap.ZoneName, rank, campId, points, rewardPoints, defeated, titleId);

    private static JsonObject BuildPlayerJson(ulong id, string name, uint level, uint avatarId, ulong combatPower,
        uint modelId, uint quality, uint sex, uint zoneId, string zoneName, int rank, int campId,
        int points, int rewardPoints, bool defeated, uint titleId = 0) => new()
    {
        ["id"] = id.ToString(CultureInfo.InvariantCulture),
        ["name"] = name,
        ["level"] = (int)level,
        ["rank"] = rank,
        ["avatar_id"] = (int)avatarId,
        ["battle_power"] = (long)Math.Min(combatPower, long.MaxValue),
        ["model_id"] = (int)modelId,
        ["color"] = (int)quality,
        ["sex"] = (int)sex,
        ["is_robot"] = false,
        ["points"] = points,
        ["reward_points"] = rewardPoints,
        ["defeated"] = defeated,
        ["camp_id"] = campId,
        ["server_id"] = (long)zoneId,
        ["server_name"] = zoneName,
        ["title_id"] = checked((int)titleId)
    };

    private static JsonArray BuildRankTierRewardsJson(IEnumerable<HegemonyRankRewardTier> tiers)
    {
        var arr = new JsonArray();
        foreach (var t in tiers)
        {
            var grants = new JsonArray
            {
                new JsonObject { ["reward_type"] = 4, ["definition_id"] = (int)t.BoxItemId, ["quantity"] = 1 }
            };
            if (t.TitleGiftItemId != 0)
                grants.Add(new JsonObject { ["reward_type"] = 4, ["definition_id"] = (int)t.TitleGiftItemId, ["quantity"] = 1 });

            arr.Add(new JsonObject
            {
                ["id"] = $"{t.StartRank}-{t.EndRank}",
                ["name"] = t.StartRank == t.EndRank ? $"第{t.StartRank}名" : $"第{t.StartRank}-{t.EndRank}名",
                ["condition"] = (int)t.EndRank,
                ["grants"] = grants
            });
        }
        return arr;
    }

    private static MailEntry BuildHegemonyRankMail(
        ulong mailId,
        string title,
        string content,
        HegemonyRankRewardTier tier,
        long createdAtMs)
    {
        var mail = new MailEntry
        {
            MailId = mailId,
            Category = MailCategory.Battle,
            Action = MailAction.Arena,
            Title = title,
            Content = content,
            CreatedAtMs = checked((ulong)Math.Max(1L, createdAtMs)),
            ExpiresAtMs = BeastService.PermanentRankMailExpiryMs
        };
        mail.Attachments.Add(new MailAttachment { RewardType = 4u, DefinitionId = tier.BoxItemId, Quantity = 1UL });
        if (tier.TitleGiftItemId != 0)
            mail.Attachments.Add(new MailAttachment { RewardType = 4u, DefinitionId = tier.TitleGiftItemId, Quantity = 1UL });
        return mail;
    }

    private static void RefreshTargetsForPlayer(HegemonyWeekRecord weekRec, HegemonyQualifierPlayer caller, string seedTag)
    {
        var others = weekRec.Participants.Values
            .Where(p => p.CrossPlayerId != caller.CrossPlayerId && p.CampId is >= 1 and <= 4)
            .OrderBy(p => p.CrossPlayerId)
            .ToList();

        caller.CurrentTargets.Clear();
        if (others.Count == 0) return; // Zero fake robots!

        byte[] seed = SHA256.HashData(Encoding.UTF8.GetBytes(seedTag));
        int count = Math.Min(3, others.Count);
        for (int i = 0; i < count; i++)
        {
            uint r = BinaryPrimitives.ReadUInt32LittleEndian(seed.AsSpan((i * 4) % 28, 4));
            int pickIdx = (int)(r % (uint)others.Count);
            var chosen = others[pickIdx];
            others.RemoveAt(pickIdx);
            caller.CurrentTargets.Add(new HegemonyTargetSlot
            {
                TargetCrossPlayerId = chosen.CrossPlayerId,
                TargetCampId = chosen.CampId,
                RewardPoints = CrossServerHegemonyCatalog.CalcZhengbadianRaw(chosen.Snapshot.CombatPower),
                Defeated = false
            });
        }
        caller.CurrentTargets.Sort((a, b) =>
        {
            var pa = weekRec.Participants[a.TargetCrossPlayerId].Snapshot.CombatPower;
            var pb = weekRec.Participants[b.TargetCrossPlayerId].Snapshot.CombatPower;
            return pa.CompareTo(pb);
        });
    }

    private static DungeonBattleRun SimulateHegemonyPvp(
        string rngDomainTag,
        uint stageId,
        uint battleType,
        uint? playerCamp,
        uint? enemyCamp,
        DungeonBattleActorSnapshot[] playerActors,
        DungeonBattleActorSnapshot[] enemyActors)
    {
        var attackers = playerActors.Select(P3cActorSnapshotCodec.Restore).ToArray();
        var defenders = P3cActorSnapshotCodec.AsDefenderArmy(enemyActors);
        byte[] seedKey = SHA256.HashData(Encoding.UTF8.GetBytes(rngDomainTag));
        ulong battleId = Math.Max(1UL, BinaryPrimitives.ReadUInt64LittleEndian(seedKey.AsSpan(0, 8)));
        ulong counter = 0UL;

        int Draw(int upper)
        {
            if (upper <= 1) return 0;
            Span<byte> msg = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(msg, counter++);
            byte[] h = HMACSHA256.HashData(seedKey, msg);
            ulong v = BinaryPrimitives.ReadUInt64LittleEndian(h.AsSpan(0, 8));
            return (int)(v % (uint)upper);
        }

        var scenario = new BattleScenario(stageId, CrossServerHegemonyCatalog.Version)
        {
            BattleType = battleType,
            CrossQualifierPlayerCamp = playerCamp,
            CrossQualifierEnemyCamp = enemyCamp
        };
        return DungeonBattleSimulation.Simulate(battleId, scenario, attackers.Concat(defenders).ToArray(), Draw);
    }

    private static IEnumerable<HegemonyQualifierPlayer> CampRanked(HegemonyWeekRecord weekRec, int campId) =>
        weekRec.Participants.Values
            .Where(p => p.CampId == campId)
            .OrderByDescending(p => p.Score)
            .ThenBy(p => p.ScoreReachedSequence)
            .ThenBy(p => p.CrossPlayerId);

    private static int IndexRank<T>(IEnumerable<T> source, Func<T, bool> predicate)
    {
        int i = 1;
        foreach (var item in source)
        {
            if (predicate(item)) return i;
            i++;
        }
        return 0;
    }

    private static void DebitDiamonds(EnterWorldResponse world, ulong amount)
    {
        var wallet = world.Wallet.Baseline.Currencies.SingleOrDefault(c => c.CurrencyId == 3u);
        if (wallet is null || wallet.Balance < amount)
            throw new CommandRejectedException(ResultCode.ShopCurrencyNotEnough, "钻石余额不足。");
        wallet.Balance -= amount;
    }

    private static HegemonyQualifierPlayer RequireCampParticipant(HegemonyWeekRecord weekRec, ulong callerCrossId)
    {
        if (!weekRec.Participants.TryGetValue(callerCrossId, out var qp) || qp.CampId is < 1 or > 4)
            throw new CommandRejectedException(ResultCode.RequestConflict, "请先选择本周参战阵营。");
        return qp;
    }

    private static HegemonyDailyQuota EnsureQuota(HegemonyQualifierPlayer qp, string dayKey)
    {
        if (!qp.DailyQuotas.TryGetValue(dayKey, out var q))
        {
            q = new HegemonyDailyQuota();
            qp.DailyQuotas[dayKey] = q;
        }
        return q;
    }

    private static HegemonyWeekRecord EnsureWeek(CrossHegemonyWorldState state, HegemonyWindowInfo win)
    {
        if (!state.Weeks.TryGetValue(win.WeekKey, out var wk))
        {
            wk = new HegemonyWeekRecord
            {
                WeekKey = win.WeekKey,
                CycleIndex = win.CycleIndex,
                CycleWeek = win.CycleWeek,
                WeekMondayMs = win.WeekMondayMs
            };
            state.Weeks[win.WeekKey] = wk;
        }
        return wk;
    }

    private static HegemonyCycleArenaRecord EnsureCycleArena(CrossHegemonyWorldState state, HegemonyWindowInfo win)
    {
        const long WeekMs = 7L * 86_400_000L;
        long week4Mon = win.WeekMondayMs + (4 - win.CycleWeek) * WeekMs;
        return EnsureCycleArenaByIndex(state, win.CycleIndex, week4Mon);
    }

    private static HegemonyCycleArenaRecord EnsureCycleArenaByIndex(CrossHegemonyWorldState state, uint cycleIndex, long week4MondayMs)
    {
        if (!state.CycleArenas.TryGetValue(cycleIndex, out var ar))
        {
            ar = new HegemonyCycleArenaRecord
            {
                CycleIndex = cycleIndex,
                CycleId = $"C{cycleIndex}",
                Week4MondayMs = week4MondayMs
            };
            state.CycleArenas[cycleIndex] = ar;
        }
        return ar;
    }

    private static void RequireArenaChallengeRank(int challengerRank, int targetRank)
    {
        if (challengerRank < 1 || targetRank < 1)
            throw new InvalidDataException("神界争霸赛的参赛角色缺少排名。");
        if (challengerRank > 20 && targetRank <= 10)
            throw new CommandRejectedException(ResultCode.RequestConflict, "只有排名前20的玩家才能挑战前10名。");
    }

    private static ulong ResolveTargetCrossId(JsonElement payload)
    {
        ulong parsed = 0;
        if (!payload.TryGetProperty("target_id", out var target) ||
            !(target.ValueKind == JsonValueKind.String ? ulong.TryParse(target.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out parsed) :
              target.ValueKind == JsonValueKind.Number && target.TryGetUInt64(out parsed)) || parsed == 0UL)
            throw new CommandRejectedException(ResultCode.BadPayload, "目标角色编号无效。");

        uint serverId = 0u;
        if (payload.TryGetProperty("target_server_id", out var server) &&
            (server.ValueKind != JsonValueKind.Number || !server.TryGetUInt32(out serverId)))
            throw new CommandRejectedException(ResultCode.BadPayload, "目标区服编号无效。");
        uint encodedZoneId = (uint)(parsed >> 32);
        if (encodedZoneId == 0u)
            return serverId > 1u ? CrossRoleKey.Encode(serverId, parsed) : parsed;
        if (encodedZoneId == 1u || (uint)parsed == 0u || serverId != 0u && encodedZoneId != serverId)
            throw new CommandRejectedException(ResultCode.BadPayload, "跨服角色编码与目标区服不一致。");
        return parsed;
    }

    private static JsonDocument ParseActionPayload(ByteString payload)
    {
        JsonDocument doc;
        try
        {
            doc = payload.IsEmpty ? JsonDocument.Parse("{}") : JsonDocument.Parse(payload.Memory);
        }
        catch (JsonException error)
        {
            throw new CommandRejectedException(ResultCode.BadPayload,
                $"跨服争霸动作JSON解析失败（行 {error.LineNumber}，字节 {error.BytePositionInLine}）。");
        }
        if (doc.RootElement.ValueKind == JsonValueKind.Object)
            return doc;
        doc.Dispose();
        throw new CommandRejectedException(ResultCode.BadPayload, "跨服争霸动作必须提交有效的JSON对象。");
    }

    private static int ReadInt(JsonElement payload, string propName)
    {
        if (payload.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var value))
            return value;
        throw new CommandRejectedException(ResultCode.BadPayload, $"跨服争霸动作必须提交整数参数 {propName}。");
    }

    private static uint ReadPositiveCount(JsonElement payload)
    {
        int count = ReadInt(payload, "count");
        return count > 0
            ? (uint)count
            : throw new CommandRejectedException(ResultCode.BadPayload, "购买次数必须大于零。");
    }

    private static bool IsSupportedView(string view) => view is
        "entry" or "select-camp" or "qualifier" or
        "qualifier-ranking-1" or "qualifier-ranking-2" or "qualifier-ranking-3" or "qualifier-ranking-4" or
        "qualifier-win-rewards" or "arena" or "arena-ranking" or "arena-server-rewards" or "invite";

    private static string ActionDefaultView(string action) => action switch
    {
        "select-camp" or "refresh" or "buy-qualifier-count" or "qualifier-challenge" => "qualifier",
        "claim-win-reward" => "qualifier-win-rewards",
        "buy-arena-count" or "arena-challenge" => "arena",
        "claim-server-reward" => "arena-server-rewards",
        _ => "entry"
    };

    private static void RequireActivated(CrossSaveData cross)
    {
        if (cross.CrossHegemonyActivation is null || cross.CrossHegemony is null)
            throw new CommandRejectedException(ResultCode.ActivityUnavailable, "四周神界争霸尚未启用（需执行 --activate-cross-hegemony）。");
    }

    internal static void ValidateHomeAction(ulong owner, ushort command, string key, OperationRecord record)
    {
        if (command != 259 || record.ReceiptFormat != CrossServerHegemonyCatalog.Version || record.HegemonyHomeAction is not { } tx ||
            tx.RuleVersion != CrossServerHegemonyCatalog.Version || tx.SourceSha256 != CrossServerHegemonyCatalog.SourceSha256 ||
            tx.CycleWeek is < 1 or > 4 || string.IsNullOrWhiteSpace(tx.CycleId) || tx.BeforeAccount is not { Length: > 0 } ||
            tx.AfterAccountSha256 is not { Length: 64 } || !tx.AfterAccountSha256.All(char.IsAsciiHexDigit) ||
            record.CommittedAtMs <= 0)
            throw new InvalidDataException("Invalid Hegemony home action receipt: " + key);
        if (tx.Action is not ("select-camp" or "refresh" or "buy-qualifier-count" or "buy-arena-count" or "qualifier-challenge" or "arena-challenge" or "claim-win-reward" or "claim-server-reward"))
            throw new InvalidDataException("Unknown Hegemony home action receipt: " + key);

        var before = JsonSerializer.Deserialize<AccountRecord>(tx.BeforeAccount);
        if (before?.AccountId != owner)
            throw new InvalidDataException("Hegemony action receipt owner mismatch: " + key);
        var world = WorldService.ReadSavedWorld(before);
        var diamonds = world.Wallet.Baseline.Currencies.SingleOrDefault(c => c.CurrencyId == 3u)?.Balance ?? 0UL;
        if (tx.DiamondSpent > diamonds ||
            tx.Action is not ("refresh" or "buy-qualifier-count" or "buy-arena-count") && tx.DiamondSpent != 0 ||
            tx.Action == "refresh" && tx.DiamondSpent is not (0UL or CrossServerHegemonyCatalog.QualifierRefreshDiamondCost) ||
            tx.Action is ("buy-qualifier-count" or "buy-arena-count") && tx.DiamondSpent == 0)
            throw new InvalidDataException("Hegemony action receipt has an invalid diamond debit: " + key);

        var response = ExecuteFeatureActionResponse.Parser.ParseFrom(record.Response);
        using var result = JsonDocument.Parse(response.ResultJson.Memory);
        if (result.RootElement.GetProperty("action").GetString() != tx.Action ||
            result.RootElement.GetProperty("mode").GetString() != CrossServerHegemonyCatalog.FeatureName)
            throw new InvalidDataException("Hegemony home action receipt does not match its protocol response: " + key);
        var grant = response.Grant?.Rewards.Where(r => r.RewardType == 65u).ToArray() ?? [];
        if (tx.Points65Granted == 0 ? grant.Length != 0 : grant.Length != 1 || grant[0].DefinitionId != 0 ||
            grant[0].Quantity != tx.Points65Granted)
            throw new InvalidDataException("Hegemony home action receipt differs from its Currency 65 grant: " + key);
    }

    public void ValidateSourceReceipts() => ValidateSourceReceipts(_host.ReadCross(static cross => cross), zone => zone.Store.Read());

    internal void ValidateSourceReceipts(CrossSaveData cross, Func<P3cZoneEntry, SaveData> readHome)
    {
        if (cross.CrossHegemonyActivation is null)
        {
            if (cross.CrossHegemony is not null || cross.Operations.Values.Any(o => o.Feature == "hegemony"))
                throw new InvalidDataException("CrossServerHegemony state exists without activation.");
        }
        else if (cross.CrossHegemonyActivation.RuleVersion != CrossServerHegemonyCatalog.Version ||
                 cross.CrossHegemonyActivation.SourceSha256 != CrossServerHegemonyCatalog.SourceSha256)
            throw new InvalidDataException("CrossServerHegemony activation metadata mismatch.");

        foreach (var zone in _host.Zones)
        {
            var data = readHome(zone);
            foreach (var (key, rec) in data.Operations)
            {
                if (rec.HegemonyHomeAction is not null)
                    ValidateHomeAction(ulong.Parse(key.AsSpan(0, key.IndexOf('/')), CultureInfo.InvariantCulture), 259, key, rec);
            }
        }
    }
}
