using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Dungeon.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
using LocalEdition.PlayerActions;

namespace LocalEdition.Server;

public sealed partial class SeaTrialTeamService
{
    public BattleResult BattleOrClaim(uint callerZoneId, ulong accountId, StartDungeonBattleRequest request)
    {
        if (request.OpId.Length != 16)
            throw Reject(ResultCode.BadPayload, "海神试炼组队战斗需要 16 字节操作标识。");
        if (!SeaTrialService.IsStage(request.StageId))
            throw Reject(ResultCode.BadPayload, "海神试炼组队战斗关卡编号无效。");
        if (!SeaTrialTeamWire.HasOnlyKnownOrTeamFields(request) ||
            !SeaTrialTeamWire.TryReadTeamBinding(request, out var roomId, out var expectedVersion))
            throw Reject(ResultCode.BadPayload, "海神试炼组队战斗缺少有效的房间与版本号扩展字段。");

        var crossPlayerId = CrossRoleKey.ForHomeRole(callerZoneId, accountId);
        var callerZone = registry.RequireZone(callerZoneId);
        var rawRequest = request.ToByteArray();
        var rawHash = FormationReceiptPolicy.Hash(rawRequest);
        var leaderHomeKey = SeaTrialService.Key(crossPlayerId, 33, request.OpId);

        lock (_mutations)
        {
            // 1) Check leader CMD 33 op_id replay/conflict in caller home zone first
            var replayBattle = callerZone.Store.ReadUnsettledProjection<BattleResult?>(homeData =>
            {
                if (!homeData.Operations.TryGetValue(leaderHomeKey, out var prior)) return null;
                if (!IsLeaderReceipt(prior))
                    throw Reject(ResultCode.RequestConflict, "海神试炼战斗操作 ID 已被其他请求占用。");
                if (prior.RequestSha256 != rawHash)
                    throw Reject(ResultCode.RequestConflict, "海神试炼组队战斗操作 ID 已被其他参数使用。");
                var parsed = BattleResult.Parser.ParseFrom(prior.Response);
                var commit = DungeonBattleCommit.Parser.ParseFrom(parsed.StateOps);
                var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(homeData, crossPlayerId));
                callerZone.Dungeon.Trials.Reconcile(commit, world, request.StageId);
                commit.Replayed = true;
                parsed.StateOps = commit.ToByteString();
                return parsed;
            });
            if (replayBattle is not null)
                return StampForCaller(callerZone.Store, crossPlayerId, replayBattle);

            var now = clock.GetUtcNow();
            var ts = now.ToUnixTimeMilliseconds();
            var preCross = registry.CrossStore.Read();
            var preState = preCross.SeaTrialTeam;
            if (preState is null || !preState.Rooms.TryGetValue(RoomKey(roomId), out var preRoom) || IsRoomExpired(preRoom, ts))
                throw Reject(ResultCode.GroupDupStateChanged, "海神试炼组队房间不存在或已过期。");

            if (!preRoom.Members.Any(m => m.PlayerId == crossPlayerId))
                throw Reject(ResultCode.GroupDupStateChanged, "您不是该海神试炼队伍的成员。");

            // 2) Settled room: teammate (or reconnecting member) claims/views their already-settled battle result
            if (preRoom.Status == "settled")
                return ClaimSettledBattle(callerZone, crossPlayerId, roomId, request.StageId, ts);

            // 3) Ready room: ONLY leader may start versioned battle with 2-3 members
            if (preRoom.LeaderPlayerId != crossPlayerId)
                throw Reject(ResultCode.GroupDupStateChanged, "只有队长可以发起海神试炼组队挑战。");
            if (preRoom.StageId != request.StageId)
                throw Reject(ResultCode.GroupDupStateChanged, "组队开战关卡与当前房间关卡不一致。");
            if (preRoom.Version != expectedVersion)
                throw Reject(ResultCode.GroupDupStateChanged, "队伍成员或布阵已变化，请刷新后再开战。");
            if (preRoom.Members.Count is < 2 or > 3)
                throw Reject(ResultCode.GroupDupStateChanged, "海神试炼组队开战需要 2 至 3 名玩家。");

            var distinctZones = preRoom.Members
                .Select(m => m.ZoneId)
                .Distinct()
                .OrderBy(z => z)
                .Select(z => (ZoneId: z, Store: registry.RequireZone(z).Store))
                .ToArray();

            var crossOpKey = CrossOpKey(crossPlayerId, request.OpId);
            BattleResult? leaderBattleResult = null;
            ulong[] notifyTeammates = [];

            registry.CrossStore.CommitWithZones(distinctZones, (working, homes) =>
            {
                var commitNow = clock.GetUtcNow();
                var commitTs = commitNow.ToUnixTimeMilliseconds();
                var state = EnsureState(working, commitTs);
                CleanupExpired(state, commitTs);

                if (working.Operations.ContainsKey(crossOpKey))
                    throw Reject(ResultCode.RequestConflict, "海神试炼组队跨服操作 ID 已使用。");

                var room = RequireOpenLeaderRoom(state, roomId, crossPlayerId, expectedVersion);
                if (room.StageId != request.StageId || room.Members.Count is < 2 or > 3)
                    throw Reject(ResultCode.GroupDupStateChanged, "海神试炼队伍人数或关卡状态已变化，请刷新。");

                var currentZoneIds = room.Members.Select(m => m.ZoneId).Distinct().OrderBy(z => z).ToArray();
                if (!currentZoneIds.SequenceEqual(distinctZones.Select(z => z.ZoneId)))
                    throw Reject(ResultCode.GroupDupStateChanged, "队伍跨服成员构成已变化，请重试。");

                var leaderHome = homes[room.LeaderZoneId];
                if (leaderHome.Operations.ContainsKey(leaderHomeKey))
                    throw Reject(ResultCode.RequestConflict, "队长本服战斗操作 ID 已被占用。");

                var stage = _catalog.Value.Stages.Single(s => s.Id == room.StageId);
                var memberRecords = new List<(CrossSeaTrialTeamMember Member, ZoneRuntime Zone, SaveData Home, AccountRecord Account, EnterWorldResponse World, byte[] BeforeAccountBytes, bool Online)>(room.Members.Count);
                var worldsByPlayer = new Dictionary<ulong, EnterWorldResponse>(room.Members.Count);

                foreach (var m in room.Members)
                {
                    var zRuntime = registry.RequireZone(m.ZoneId);
                    var home = homes[m.ZoneId];
                    FormationReceiptPolicy.RequireCurrent(home);
                    var account = WorldService.RequireAccount(home, m.PlayerId);
                    if (home.SeaTrialRuleVersion != SeaTrialCatalog.Version || account.SeaTrial is null)
                        throw Reject(ResultCode.ActivityUnavailable, "队伍中存在尚未启用海神试炼的成员。");
                    var world = WorldService.ReadSavedWorld(account);
                    if (account.ObservedWorldInteractionAtMs > (ulong)commitTs || world.Ready.ServerTimeMs > (ulong)commitTs)
                        throw new InvalidDataException($"SeaTrial team settlement clock precedes member {m.PlayerId}.");

                    var beforeAccountBytes = JsonSerializer.SerializeToUtf8Bytes(account);
                    ResourceRecovery.Settle(world, commitNow);
                    if (stage.ChapterId == SeaTrialChapter9Extension.ChapterId)
                        SeaTrialService.EnsureChapter17010(world, commitNow);

                    var cp = SeaTrialService.Checkpoint(world, stage.Id);
                    if (cp.PassedStarMask == 7)
                        throw Reject(ResultCode.DungeonStageLocked, "队伍中存在已三星通关该关卡的成员。");
                    var prevChapter = SeaTrialChapter9Extension.PreviousChapter(stage.ChapterId);
                    if ((stage.PreviousStageId is { } prevStage && SeaTrialService.Checkpoint(world, prevStage).PassedStarMask == 0) ||
                        (prevChapter is { } prevCh && !SeaTrialService.ChapterPassed(world, prevCh)))
                        throw Reject(ResultCode.DungeonStageLocked, "队伍中存在尚未解锁该关卡的成员。");

                    var stamina = world.Wallet.Baseline.Currencies.Single(c => c.CurrencyId == 5);
                    if (stamina.Balance < 10)
                        throw Reject(ResultCode.DungeonStaminaNotEnough, "队伍中有成员体力不足（需 10 体力）。");

                    worldsByPlayer[m.PlayerId] = world;
                    memberRecords.Add((m, zRuntime, home, account, world, beforeAccountBytes, registry.Sessions.IsOnline(m.PlayerId)));
                }

                // Validate chosen lineup against current member worlds
                ValidateChosenLineup(room.Chosen, room.Members, worldsByPlayer);

                // Assemble combined 2-3 player team army strictly by room.Chosen[0..6]
                var sourceActors = new Dictionary<uint, (BattleCombatant Actor, SeaTrialTeamActorOwner Owner)>();
                for (var mIdx = 0; mIdx < memberRecords.Count; mIdx++)
                {
                    var rec = memberRecords[mIdx];
                    var offset = (uint)(mIdx * 7);
                    var equipKeys = rec.Zone.Store.ReadBattleEquipmentKeysInDraft(rec.Home, rec.Account.AccountId);
                    var actors = rec.Zone.Dungeon.PrepareCurrentBattlePlayersWithEquipmentKeys(
                        rec.Home, rec.Account, rec.World.Clone(), commitNow, equipKeys);
                    var slots = MainSlots(rec.World);
                    foreach (var actor in actors)
                    {
                        uint sourceIndex;
                        if (actor.HiddenWeapon is null)
                        {
                            var slotPos = -1;
                            for (var si = 0; si < slots.Count; si++)
                            {
                                if (slots[si] == actor.Hero.HeroInstanceId) { slotPos = si; break; }
                            }
                            if (slotPos < 0) continue;
                            sourceIndex = offset + (uint)(slotPos + 1);
                        }
                        else
                        {
                            sourceIndex = offset + 7u;
                        }
                        sourceActors[sourceIndex] = (
                            actor,
                            new SeaTrialTeamActorOwner(rec.Member.PlayerId, rec.Member.ZoneId, sourceIndex, actor.Position, actor.Hero.HeroInstanceId));
                    }
                }

                var selected = new List<(BattleCombatant Actor, SeaTrialTeamActorOwner Owner)>(7);
                for (var posIdx = 0; posIdx < 7; posIdx++)
                {
                    var srcIdx = room.Chosen[posIdx];
                    if (srcIdx == 0) continue;
                    if (!sourceActors.TryGetValue(srcIdx, out var picked))
                        throw Reject(ResultCode.GroupDupStateChanged, $"海神试炼布阵来源位置 {srcIdx} 对应单位已变更，请重新布阵。");
                    var battlePos = posIdx == 6 ? 13u : (uint)(posIdx + 1);
                    selected.Add((picked.Actor with { Position = battlePos }, picked.Owner with { Position = battlePos }));
                }

                var battleId = SeaTrialService.BattleId(crossPlayerId, request.OpId);
                int SafeDraw(int upper)
                {
                    var v = draw(upper);
                    if (v < 0 || v >= upper)
                        throw new InvalidDataException("SeaTrial team RNG returned an out-of-range sample.");
                    return v;
                }

                var run = DungeonBattleSimulation.Simulate(
                    battleId,
                    new BattleScenario(stage.Id, SeaTrialCatalog.Version) { BattleType = 7 },
                    selected.Select(x => x.Actor).Concat(_catalog.Value.Enemies(stage.Id)).ToArray(),
                    SafeDraw);

                var won = run.Script.Completion == BattleCompletionReason.Victory;
                uint expectedMask;
                if (!won)
                {
                    expectedMask = 0u;
                }
                else if (SeaTrialChapter9Extension.IsStage(stage.Id))
                {
                    var friends = selected.Select(x => x.Actor).Where(a => a.Position is >= 1 and <= 6).ToArray();
                    var alive = friends.Count(a => run.FinalHealthByPosition[a.Position] > 0);
                    var totalHp = friends.Aggregate(0uL, (sum, a) => checked(sum + run.FinalHealthByPosition[a.Position]));
                    var totalMaxHp = friends.Aggregate(0uL, (sum, a) => checked(sum + a.Hero.Health));
                    var maxEnemyStun = run.EnemyStunnedRoundsByPosition.Count == 0 ? 0u : run.EnemyStunnedRoundsByPosition.Values.Max();
                    expectedMask = SeaTrialChapter9Extension.EvaluateStarMask(stage.Id, run.Script.Rounds, alive, friends.Length - alive, totalHp, totalMaxHp, maxEnemyStun);
                }
                else
                {
                    var allAlive = selected.Select(x => x.Actor).Where(a => a.Position is >= 1 and <= 6).All(a => run.FinalHealthByPosition[a.Position] > 0);
                    expectedMask = 1u | (run.Script.Rounds <= 5 ? 2u : 0u) | (allAlive ? 4u : 0u);
                }

                if (run.Script.PassedStarMask != expectedMask)
                    throw new InvalidDataException("SeaTrial team battle stars disagree with actual rounds/survivors.");

                var scriptBytes = run.Script.ToByteArray();
                var scriptGzip = CompressGzip(scriptBytes);
                var scriptSha256 = SHA256.HashData(scriptBytes);
                var totalDamage = run.Script.Events.Last().Completed.TotalFriendDamage;
                var crossSeq = checked(++state.Sequence);

                // Settle EVERY participant (online OR disconnected!) atomically inside CommitWithZones
                var settlements = new Dictionary<ulong, SeaTrialTeamParticipantSettlement>(memberRecords.Count);
                var pendingHomeMirrors = new List<(
                    CrossSeaTrialTeamMember Member,
                    SaveData Home,
                    AccountRecord Account,
                    byte[] BeforeAccountBytes,
                    byte[] BattleResultBytes,
                    uint MaskBefore,
                    uint MaskAfter,
                    bool Online,
                    bool IsLeader)>(memberRecords.Count);

                foreach (var rec in memberRecords)
                {
                    var stamina = rec.World.Wallet.Baseline.Currencies.Single(c => c.CurrencyId == 5);
                    var staminaBefore = stamina.Balance;
                    stamina.Balance = checked(staminaBefore - 10u);

                    var cp = SeaTrialService.Checkpoint(rec.World, stage.Id);
                    var oldMask = cp.PassedStarMask;
                    var newMask = expectedMask & ~oldMask;
                    cp.UsedCount = checked(cp.UsedCount + 1);
                    cp.PassedStarMask |= expectedMask;

                    var grantedRewards = stage.Targets
                        .Where((_, index) => (newMask & (1u << index)) != 0)
                        .Select(r => r.Clone())
                        .ToArray();
                    _rewards.Value.Grant(rec.Account, rec.World, commitNow, grantedRewards);

                    var exp = won ? checked((ulong)rec.World.Profile.Baseline.Role.Level * 20u) : 0uL;
                    var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(rec.Account.PartnerState!);
                    if (won)
                    {
                        PlayerProgression.AddExperience(
                            rec.World, partners, rec.Zone.Dungeon.Catalog, _rewards.Value.Growth, exp,
                            HeartMethodService.Context(rec.Account, commitNow), rec.Account);
                    }
                    rec.Account.PartnerState = partners.ToByteArray();
                    ResourceRecovery.AfterMutation(rec.World);

                    var commit = new DungeonBattleCommit
                    {
                        ChapterId = stage.ChapterId,
                        StageType = 7,
                        PassedStarMask = expectedMask,
                        FirstWin = oldMask == 0 && won,
                        BaseExperience = exp,
                        Rewards = { grantedRewards.Select(SeaTrialService.Summary) }
                    };
                    rec.Zone.Dungeon.Trials.Reconcile(commit, rec.World, stage.Id);
                    rec.Account.World = rec.World.ToByteArray();

                    var personalBattle = new BattleResult
                    {
                        BattleId = battleId,
                        Compression = BattleScriptCompression.Gzip,
                        FrozenScript = ByteString.CopyFrom(scriptGzip),
                        FrozenScriptUncompressedSize = checked((uint)scriptBytes.Length),
                        FrozenScriptSha256 = ByteString.CopyFrom(scriptSha256),
                        StateOps = commit.ToByteString(),
                        Settlement = new()
                        {
                            Completion = run.Script.Completion,
                            Rounds = run.Script.Rounds,
                            SkipAllowed = true,
                            Damage = totalDamage,
                            Rewards =
                            {
                                commit.Rewards.Select(r => new BattleSettlementReward
                                {
                                    RewardType = r.RewardType,
                                    DefinitionId = r.DefinitionId,
                                    Quantity = r.Quantity
                                })
                            }
                        }
                    };
                    var personalBytes = personalBattle.ToByteArray();
                    var isLeader = rec.Member.PlayerId == room.LeaderPlayerId;
                    if (isLeader) leaderBattleResult = personalBattle;

                    pendingHomeMirrors.Add((
                        rec.Member, rec.Home, rec.Account, rec.BeforeAccountBytes,
                        personalBytes, oldMask, cp.PassedStarMask, rec.Online, isLeader));

                    settlements[rec.Member.PlayerId] = new SeaTrialTeamParticipantSettlement(
                        rec.Member.PlayerId,
                        rec.Member.ZoneId,
                        rec.Online,
                        oldMask,
                        cp.PassedStarMask,
                        expectedMask,
                        staminaBefore,
                        stamina.Balance,
                        exp,
                        personalBytes,
                        string.Empty);
                }

                // Record cross-store operation first so its exact PayloadSha256 binds into every home receipt
                var crossOpPayload = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    schema = "sea-trial-team-battle-v1",
                    sequence = crossSeq,
                    room_id = room.RoomId,
                    room_version = room.Version,
                    stage_id = stage.Id,
                    battle_id = battleId,
                    leader = room.LeaderPlayerId,
                    leader_zone = room.LeaderZoneId,
                    won,
                    passed_star_mask = expectedMask,
                    request_sha256 = rawHash,
                    script_sha256 = Convert.ToHexString(scriptSha256),
                    participants = room.Members.Select(m => new
                    {
                        player_id = m.PlayerId,
                        zone_id = m.ZoneId,
                        online = settlements[m.PlayerId].OnlineAtSettlement,
                        mask_before = settlements[m.PlayerId].PassedStarMaskBefore,
                        mask_after = settlements[m.PlayerId].PassedStarMaskAfter
                    }).ToArray()
                });
                var crossOp = registry.CrossStore.RecordOperation(working, crossOpKey, MirrorFeature, Version, commitTs, crossOpPayload);

                // Write home-zone authoritative receipts (leader CMD 33 receipt + teammate CrossHomeMirrorReceipt)
                foreach (var p in pendingHomeMirrors)
                {
                    var receipt = new SeaTrialTeamHomeSettlementReceipt(
                        crossSeq,
                        crossOp.Key,
                        crossOp.PayloadSha256,
                        room.RoomId,
                        stage.Id,
                        battleId,
                        commitTs,
                        won,
                        expectedMask,
                        p.MaskBefore,
                        p.MaskAfter,
                        p.Online,
                        p.IsLeader ? rawRequest : null);

                    string homeOpKey;
                    if (p.IsLeader)
                    {
                        homeOpKey = leaderHomeKey;
                        var record = new OperationRecord
                        {
                            ReceiptFormat = Version,
                            RequestSha256 = rawHash,
                            CommittedAtMs = commitTs,
                            Response = p.BattleResultBytes,
                            SeaTrialTeamSettlement = receipt
                        };
                        p.Home.Operations.Add(homeOpKey, record);
                        FormationReceiptPolicy.AddCurrent(p.Home, homeOpKey, record);
                    }
                    else
                    {
                        var hex32 = Convert.ToHexString(SHA256.HashData(
                            Encoding.UTF8.GetBytes(FormattableString.Invariant($"{Version}/{crossOp.Key}/{p.Member.PlayerId}"))).AsSpan(0, 16));
                        var afterAccountBytes = JsonSerializer.SerializeToUtf8Bytes(p.Account);
                        var audit = p.Home.FormationReceiptAudit
                            ?? throw new InvalidDataException("SeaTrial team home mirror requires activated FormationReceiptAudit.");
                        homeOpKey = CrossFoundationService.MirrorOperationKey(p.Member.PlayerId, MirrorFeature, hex32);
                        var mirror = new CrossHomeMirrorReceipt(
                            CrossWorldStore.RuleVersion,
                            MirrorFeature,
                            crossOp.Key,
                            crossOp.PayloadSha256,
                            p.Member.ZoneId,
                            p.Member.PlayerId,
                            commitTs,
                            p.BeforeAccountBytes,
                            afterAccountBytes,
                            audit.CurrentReceipts.Length,
                            FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts));
                        var record = new OperationRecord
                        {
                            ReceiptFormat = CrossFoundationService.MirrorReceiptFormat,
                            RequestSha256 = crossOp.PayloadSha256,
                            CommittedAtMs = commitTs,
                            Response = p.BattleResultBytes,
                            CrossMirrorReceipt = mirror,
                            SeaTrialTeamSettlement = receipt
                        };
                        p.Home.Operations.Add(homeOpKey, record);
                        FormationReceiptPolicy.AddCurrent(p.Home, homeOpKey, record);
                    }

                    settlements[p.Member.PlayerId] = settlements[p.Member.PlayerId] with { HomeOperationKey = homeOpKey };
                }

                var battleRecord = new CrossSeaTrialTeamBattleRecord(
                    crossOp.Key,
                    crossSeq,
                    room.RoomId,
                    stage.Id,
                    battleId,
                    commitTs,
                    room.LeaderPlayerId,
                    room.LeaderZoneId,
                    won,
                    expectedMask,
                    selected.Select(x => x.Owner).OrderBy(o => o.Position).ToArray(),
                    scriptBytes,
                    settlements);
                state.Battles[crossOp.Key] = battleRecord;

                room.Status = "settled";
                room.Version = checked(room.Version + 1);
                room.BattleOperationKey = crossOp.Key;
                room.ExpiresAtMs = commitTs;
                if (!room.ClaimedPlayerIds.Contains(room.LeaderPlayerId))
                    room.ClaimedPlayerIds.Add(room.LeaderPlayerId);
                RemoveRoomInvitations(state, room.RoomId);
                state.ObservedAtMs = Math.Max(state.ObservedAtMs, commitTs);
                notifyTeammates = room.Members.Where(m => m.PlayerId != room.LeaderPlayerId).Select(m => m.PlayerId).ToArray();
                return true;
            });

            foreach (var mateId in notifyTeammates)
                registry.Sessions.EnqueuePush(mateId, SeaTrialTeamWire.PushCommandId, []);

            return StampForCaller(callerZone.Store, crossPlayerId, leaderBattleResult!);
        }
    }

    private BattleResult ClaimSettledBattle(ZoneRuntime callerZone, ulong crossPlayerId, ulong roomId, uint stageId, long ts)
    {
        byte[]? personalBytes = null;
        registry.CrossStore.Commit(working =>
        {
            var state = EnsureState(working, ts);
            CleanupExpired(state, ts);
            if (!state.Rooms.TryGetValue(RoomKey(roomId), out var room) || room.Status != "settled" ||
                room.BattleOperationKey is not { } battleKey ||
                !state.Battles.TryGetValue(battleKey, out var battle) ||
                !battle.Participants.TryGetValue(crossPlayerId, out var settlement))
                throw Reject(ResultCode.GroupDupStateChanged, "该海神试炼组队战报已不存在或已过期。");

            if (room.StageId != stageId)
                throw Reject(ResultCode.GroupDupStateChanged, "海神试炼组队战报关卡不匹配。");

            personalBytes = settlement.BattleResultBytes;
            if (!room.ClaimedPlayerIds.Contains(crossPlayerId))
                room.ClaimedPlayerIds.Add(crossPlayerId);
            if (room.Members.All(m => room.ClaimedPlayerIds.Contains(m.PlayerId)))
                state.Rooms.Remove(RoomKey(room.RoomId));
            state.ObservedAtMs = Math.Max(state.ObservedAtMs, ts);
            return true;
        });

        var result = BattleResult.Parser.ParseFrom(personalBytes!);
        var commit = DungeonBattleCommit.Parser.ParseFrom(result.StateOps);
        callerZone.Store.ReadUnsettledProjection(homeData =>
        {
            var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(homeData, crossPlayerId));
            callerZone.Dungeon.Trials.Reconcile(commit, world, stageId);
            return 0;
        });
        commit.Replayed = true;
        result.StateOps = commit.ToByteString();
        return StampForCaller(callerZone.Store, crossPlayerId, result);
    }

    private static BattleResult StampForCaller(LocalStore homeStore, ulong accountId, BattleResult battle)
    {
        var captured = homeStore.ReadPublished(accountId, (data, stamp) =>
        {
            var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, accountId));
            return SeaTrialProtocol.Stamp(battle, 33, world, stamp);
        });
        return BattleResult.Parser.ParseFrom(captured.Payload.Span);
    }

    private static byte[] CompressGzip(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var gzip = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(raw);
        return ms.ToArray();
    }

    public static void ValidateHomeOperation(OperationRecord operation, string key, ushort command)
    {
        if (operation.SeaTrialTeamSettlement is not { } s)
            throw new InvalidDataException("SeaTrial team home operation lost its settlement receipt: " + key);
        if (s.CrossSequence == 0 || string.IsNullOrWhiteSpace(s.CrossOperationKey) || s.CrossOperationSha256 is not { Length: 64 } ||
            s.RoomId == 0 || !SeaTrialService.IsStage(s.StageId) || s.BattleId == 0 || s.CommittedAtMs != operation.CommittedAtMs ||
            s.CommittedAtMs <= 0 || s.PassedStarMask is not (0 or 1 or 3 or 5 or 7) ||
            (s.PassedStarMaskAfter & s.PassedStarMaskBefore) != s.PassedStarMaskBefore ||
            s.PassedStarMaskAfter != (s.PassedStarMaskBefore | s.PassedStarMask))
            throw new InvalidDataException("SeaTrial team home settlement receipt is structurally invalid: " + key);

        if (IsLeaderReceipt(operation))
        {
            if (command != 33 || s.Request is not { Length: > 0 } || FormationReceiptPolicy.Hash(s.Request) != operation.RequestSha256)
                throw new InvalidDataException("SeaTrial team leader receipt requires command 33 and exact request digest: " + key);
            var req = StartDungeonBattleRequest.Parser.ParseFrom(s.Request);
            if (!SeaTrialTeamWire.TryReadTeamBinding(req, out var reqRoom, out _) || reqRoom != s.RoomId || req.StageId != s.StageId)
                throw new InvalidDataException("SeaTrial team leader receipt request disagrees with room/stage identity: " + key);
        }
        else if (!CrossFoundationService.IsMirrorReceipt(operation) || operation.CrossMirrorReceipt?.Feature != MirrorFeature)
        {
            throw new InvalidDataException("SeaTrial team teammate receipt must be a valid CrossHomeMirrorReceipt: " + key);
        }
    }

    public void ValidateCrossStore(CrossSaveData crossData, IReadOnlyDictionary<uint, SaveData> zoneDataById)
    {
        if (crossData.SeaTrialTeam is not { } state)
        {
            foreach (var zData in zoneDataById.Values)
            {
                if (zData.Operations.Values.Any(IsHomeReceipt))
                    throw new InvalidDataException("Home zone contains SeaTrial team settlements while CrossSaveData.SeaTrialTeam is null.");
            }
            return;
        }

        if (state.Version != Version || state.ActivatedAtMs <= 0 || state.ObservedAtMs < state.ActivatedAtMs)
            throw new InvalidDataException("CrossSeaTrialTeam state metadata is invalid.");

        foreach (var (battleKey, battle) in state.Battles)
        {
            if (!crossData.Operations.TryGetValue(battleKey, out var crossOp) ||
                crossOp.Feature != MirrorFeature || crossOp.RuleVersion != Version)
                throw new InvalidDataException($"CrossSeaTrialTeam battle {battleKey} has no matching CrossOperationRecord.");

            if (battle.Participants.Count is < 2 or > 3 || !battle.Participants.ContainsKey(battle.LeaderPlayerId))
                throw new InvalidDataException($"CrossSeaTrialTeam battle {battleKey} must have 2-3 participants including leader.");

            foreach (var (pid, p) in battle.Participants)
            {
                if (!zoneDataById.TryGetValue(p.ZoneId, out var zData) ||
                    !zData.Operations.TryGetValue(p.HomeOperationKey, out var homeOp) ||
                    homeOp.SeaTrialTeamSettlement is not { } hs ||
                    hs.CrossOperationKey != battleKey ||
                    hs.CrossSequence != battle.CrossSequence ||
                    hs.CrossOperationSha256 != crossOp.PayloadSha256 ||
                    hs.StageId != battle.StageId ||
                    hs.BattleId != battle.BattleId ||
                    hs.PassedStarMask != battle.PassedStarMask ||
                    (pid == battle.LeaderPlayerId ? !IsLeaderReceipt(homeOp) : homeOp.CrossMirrorReceipt?.Feature != MirrorFeature))
                {
                    throw new InvalidDataException($"CrossSeaTrialTeam battle {battleKey} participant {pid} lacks exact home settlement receipt.");
                }
            }
        }
    }
}
