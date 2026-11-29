using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Community.V1;
using DLHH.Protocol.World.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class CrossFieldFightService(ZoneRegistry registry, TimeProvider clock, Func<int, int> draw)
{
    public const string Version = "FF-cross-pvp-local-v1";
    public const string CrossEventNamespace = "field-fight-event";
    public const string CrossEventFormat = "FF-cross-pvp-event-v1";
    public const int CrossOpenDayThreshold = 15; // curDay - openDay >= 15 => Day 16+

    private static readonly Lazy<FieldFightCatalog> Rules = new(() => new FieldFightCatalog());
    private readonly object _mutations = new();
    private readonly ConditionalWeakTable<object, Dictionary<(ulong Owner, long Day), uint>> _usesBySnapshot = new();

    public sealed record CrossActionData(
        string Action,
        uint Area,
        uint Index,
        uint ExpectedOwnerZoneId,
        ulong ExpectedOwnerId,
        ulong ExpectedRevision,
        bool HasOwnerZoneId);

    private sealed record HomeProbe(bool Local, bool Young, bool Won, byte[]? BattleResult, long? ReplayAt, uint Uses);

    public bool IsActivated => registry.CrossStore.ReadProjection(data => data.FieldFight is not null);

    public static bool IsHomeReceipt(OperationRecord record) =>
        record.ReceiptFormat is Version or CrossEventFormat ||
        record.CrossFieldFightTransaction is not null ||
        record.CrossFieldFightEvent is not null;

    public static bool IsCrossClaimSource(OperationRecord record) =>
        record.ReceiptFormat == CrossEventFormat &&
        record.CrossFieldFightEvent is { } ev &&
        Units(ev.EndedSlot, ev.TerminalAtMs) > 0;

    public static FieldFightClaimSource ClaimRewardSource(string operationKey, OperationRecord record)
    {
        ValidateHomeOperation(record, operationKey, 0);
        if (!IsCrossClaimSource(record))
            throw new InvalidDataException("Cross field-fight claim source has zero accrued units.");
        var ev = record.CrossFieldFightEvent!;
        var units = Units(ev.EndedSlot, ev.TerminalAtMs);
        var reward = BuildClaimReward(ev.OwnerLocalAccountId, ev.EndedSlot, ev.TerminalAtMs, operationKey)!;
        var rewards = Rules.Value.Get(ev.EndedSlot.AreaType, ev.EndedSlot.Index).Rewards(units);
        return new FieldFightClaimSource(
            ev.OwnerLocalAccountId,
            reward,
            rewards,
            ev.BeforeAccount,
            ev.BeforeReceiptCount,
            ev.BeforeReceiptSha256);
    }

    internal GetFeatureViewResponse Get(uint callerZoneId, ulong owner, GetFeatureViewRequest request, FieldFightService local)
    {
        FieldFightService.ValidateViewWire(request, request.ToByteArray());
        lock (_mutations)
        {
            var callerZone = registry.RequireZone(callerZoneId);
            callerZone.Store.ReadUnsettledProjection(data => RequireEligibleSavedRole(data, owner));

            SettleDueAndRolloversLocked();

            var now = clock.GetUtcNow();
            var at = now.ToUnixTimeMilliseconds();
            var crossReply = registry.CrossStore.ReadProjection(cross =>
            {
                var state = cross.FieldFight ?? throw new InvalidDataException("CrossFieldFight is not activated.");
                if (!UseCrossPool(state, callerZone, at)) return null;
                uint used = callerZone.Store.ReadUnsettledProjection((data, version) => PublishedUses(data, version, owner, at));
                return new GetFeatureViewResponse { ProjectionJson = JsonBytes(BuildProjection(state, callerZone, owner, at, used)) };
            });
            if (crossReply is not null) return crossReply;
            var reply = local.GetLocal(owner, request);
            reply.ProjectionJson = JsonBytes(LocalProjection(JsonNode.Parse(reply.ProjectionJson.Span)!.AsObject(), callerZone));
            return reply;
        }
    }

    internal ExecuteFeatureActionResponse Execute(uint callerZoneId, ulong owner, ExecuteFeatureActionRequest request, FieldFightService local)
    {
        var rawWire = request.ToByteArray();
        var action = ParseAction(request, rawWire);
        var hash = FormationReceiptPolicy.Hash(rawWire);
        var homeOpKey = HomeActionKey(owner, request.OperationId);
        var crossOpKey = $"field-fight/{owner}/{Convert.ToHexString(request.OperationId.Span)}";

        lock (_mutations)
        {
            var callerZone = registry.RequireZone(callerZoneId);
            callerZone.Store.ReadUnsettledProjection(data => RequireEligibleSavedRole(data, owner));

            SettleDueAndRolloversLocked();

            var observedAt = clock.GetUtcNow().ToUnixTimeMilliseconds();
            var young = registry.CrossStore.ReadProjection(cross => !UseCrossPool(cross.FieldFight!, callerZone, observedAt));
            var home = callerZone.Store.ReadUnsettledProjection((data, version) =>
            {
                data.Operations.TryGetValue(homeOpKey, out var prior);
                if (young || prior?.ReceiptFormat == FieldFightService.Version)
                    return new HomeProbe(true, young, false, null, null, 0);
                if (!action.HasOwnerZoneId)
                    throw Reject(ResultCode.BadPayload, "跨服领域须提供预期占领者区服。");
                if (prior is null) return new(false, false, false, null, null, 0);
                if (prior.ReceiptFormat != Version || prior.RequestSha256 != hash || prior.CrossFieldFightTransaction is not { } tx)
                    throw Reject(ResultCode.RequestConflict, "领域操作编号已属于另一请求。");
                ValidateHomeOperation(prior, homeOpKey, 259);
                return new(false, false, action.Action == "occupy" || Won(tx.Battle!), tx.Battle?.Result.ToArray(), observedAt,
                    PublishedUses(data, version, owner, observedAt));
            });
            if (home.Local)
            {
                if (action.ExpectedOwnerId != 0 && action.ExpectedOwnerZoneId != callerZoneId)
                    throw Reject(ResultCode.RequestConflict, "本服阶段不可挑战其他区服目标。");
                var localRequest = new ExecuteFeatureActionRequest
                {
                    Feature = FieldFightService.Feature, Action = action.Action, OperationId = request.OperationId,
                    PayloadJson = JsonBytes(new { area_type = action.Area, index = action.Index,
                        expected_owner_id = Decimal(action.ExpectedOwnerId), expected_revision = Decimal(action.ExpectedRevision) })
                };
                var reply = local.ExecuteLocal(owner, localRequest, CrossSwitchTimestampMs(callerZone.Summary.OpensAtMs));
                if (home.Young)
                {
                    var body = JsonNode.Parse(reply.ResultJson.Span)!.AsObject();
                    body["rule_version"] = Version;
                    LocalProjection(body["view"]!.AsObject(), callerZone);
                    reply.ResultJson = JsonBytes(body);
                }
                return reply;
            }

            if (home.ReplayAt is { } replayAt)
                return registry.CrossStore.ReadProjection(cross =>
                    BuildActionResult(action.Action, replayed: true, occupied: home.Won, home.BattleResult,
                        cross.FieldFight!, callerZone, owner, replayAt, home.Uses));

            var targetNode = registry.CrossStore.ReadProjection(cross =>
            {
                var pool = cross.FieldFight!.Slots;
                var at = clock.GetUtcNow().ToUnixTimeMilliseconds();
                RequireActionValid(pool, callerZoneId, owner, action, at, () =>
                    callerZone.Store.ReadUnsettledProjection((data, version) => PublishedUses(data, version, owner, at)));
                return FindNode(pool, action.Area, action.Index); // The slot record consists only of values and immutable strings.
            });
            var targetZones = new List<(uint ZoneId, LocalStore Store)> { (callerZoneId, callerZone.Store) };
            uint defenderZoneId = 0;
            ZoneRuntime? defenderZone = null;
            if (action.Action == "challenge")
            {
                defenderZoneId = targetNode.OwnerZoneId;
                defenderZone = registry.RequireZone(defenderZoneId);
                if (defenderZoneId != callerZoneId)
                    targetZones.Add((defenderZoneId, defenderZone.Store));
            }

            ExecuteFeatureActionResponse finalReply = null!;

            registry.CrossStore.CommitWithZones(targetZones, (working, lockedZones) =>
            {
                var state = working.FieldFight!;
                var commitNow = clock.GetUtcNow();
                var at = commitNow.ToUnixTimeMilliseconds();
                DurableClockBehindException.ThrowIfBehind("Cross field-fight action", at, Math.Max(state.LastAtMs, state.ActivatedAtMs));

                var callerData = lockedZones[callerZoneId];
                if (callerData.Operations.TryGetValue(homeOpKey, out var racePrior))
                {
                    if (racePrior.ReceiptFormat != Version || racePrior.RequestSha256 != hash || racePrior.CrossFieldFightTransaction is not { } rTx)
                        throw Reject(ResultCode.RequestConflict, "领域操作编号已属于另一请求。");
                    finalReply = BuildActionResult(action.Action, true, action.Action == "occupy" || Won(rTx.Battle!), rTx.Battle?.Result, state,
                        callerZone, owner, at, callerZone.Store.ReadUnsettledProjection((data, version) =>
                            PublishedUses(data, version, owner, at)));
                    return false;
                }

                if (!IsCrossServerPhase(callerZone.Summary.OpensAtMs, at) || !state.SwitchedZones.ContainsKey(callerZoneId))
                    throw Reject(ResultCode.RequestConflict, "领域阶段已变化，请刷新。");
                var pool = state.Slots;
                var beforeUsed = RequireActionValid(pool, callerZoneId, owner, action, at, () =>
                    callerZone.Store.ReadUnsettledProjection((data, version) => PublishedUses(data, version, owner, at)));

                var node = FindNode(pool, action.Area, action.Index);
                var (attackerAcc, attackerWorld) = RequireEligibleRole(callerData, owner);
                var beforeAttackerBytes = JsonSerializer.SerializeToUtf8Bytes(attackerAcc);

                byte[]? beforeDefenderBytes = null;
                int? beforeDefenderReceiptCount = null;
                string? beforeDefenderReceiptSha256 = null;
                FieldFightBattle? battle = null;
                AccountRecord? defenderAcc = null;
                SaveData? defenderData = null;

                if (action.Action == "challenge")
                {
                    defenderData = lockedZones[node.OwnerZoneId];
                    defenderAcc = WorldService.RequireAccount(defenderData, node.OwnerLocalAccountId);
                    var defenderWorld = WorldService.ReadSavedWorld(defenderAcc);
                    beforeDefenderBytes = JsonSerializer.SerializeToUtf8Bytes(defenderAcc);
                    var defenderPrefix = defenderData.FormationReceiptAudit!.CurrentReceipts;
                    beforeDefenderReceiptCount = defenderPrefix.Length;
                    beforeDefenderReceiptSha256 = FormationReceiptPolicy.RegistryHash(defenderPrefix);
                    battle = PlayCrossBattle(
                        callerZone.Dungeon, callerData, attackerAcc, attackerWorld,
                        defenderZone!.Dungeon, defenderData, defenderAcc, defenderWorld,
                        Rules.Value.Get(action.Area, action.Index), commitNow, request.OperationId);
                }

                var beforeSlots = pool.ToArray();
                var won = action.Action == "occupy" || Won(battle!);
                var afterSlots = pool.ToArray();
                var afterUsed = beforeUsed;

                if (won)
                {
                    var slotIdx = Array.IndexOf(afterSlots, node);
                    afterSlots[slotIdx] = new CrossFieldFightSlot(
                        node.AreaType,
                        node.Index,
                        checked(node.Revision + 1),
                        callerZoneId,
                        owner,
                        attackerAcc.AccountId,
                        callerZone.Summary.Name,
                        attackerWorld.Profile.Baseline.Role.Name,
                        homeOpKey,
                        at,
                        checked(at + FieldFightCatalog.HoldMs),
                        checked(at + FieldFightCatalog.ProtectionMs));
                    afterUsed = checked(beforeUsed + 1);
                }

                state.Slots = afterSlots;
                var seq = checked(state.Sequence + 1);
                state.Sequence = seq;
                state.LastAtMs = at;

                var crossPayload = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    schema = "cross-field-fight-op-v1",
                    sequence = seq,
                    phase_mode = "cross_server",
                    caller_zone = callerZoneId,
                    owner_cross_id = owner,
                    action = action.Action,
                    area = action.Area,
                    index = action.Index,
                    won,
                    request_sha256 = hash,
                    home_operation_key = homeOpKey
                });
                var crossOp = registry.CrossStore.RecordOperation(working, crossOpKey, FieldFightService.Feature, Version, at, crossPayload);

                finalReply = BuildActionResult(action.Action, replayed: false, occupied: won, battle?.Result, state, callerZone, owner, at, afterUsed);
                var callerAudit = callerData.FormationReceiptAudit!;
                var txFact = new CrossFieldFightTransaction(
                    FieldFightCatalog.SourceSha256,
                    callerZoneId,
                    owner,
                    rawWire,
                    beforeAttackerBytes,
                    beforeDefenderBytes,
                    defenderZoneId,
                    beforeDefenderReceiptCount,
                    beforeDefenderReceiptSha256,
                    beforeSlots,
                    afterSlots,
                    beforeUsed,
                    afterUsed,
                    callerAudit.CurrentReceipts.Length,
                    FormationReceiptPolicy.RegistryHash(callerAudit.CurrentReceipts),
                    battle,
                    crossOp.Key,
                    crossOp.PayloadSha256);

                var callerRecord = new OperationRecord
                {
                    ReceiptFormat = Version,
                    RequestSha256 = hash,
                    CommittedAtMs = at,
                    Response = finalReply.ToByteArray(),
                    CrossFieldFightTransaction = txFact
                };
                callerData.Operations.Add(homeOpKey, callerRecord);
                callerZone.Store.RegisterFinalReceipt(callerData, homeOpKey, callerRecord);

                if (action.Action == "challenge" && won)
                {
                    AppendCrossSettlementToHomeZone(
                        registry.RequireZone(node.OwnerZoneId).Store, defenderData!,
                        node,
                        kind: "displaced",
                        terminalAtMs: at,
                        causeOperationKey: homeOpKey,
                        crossOp: crossOp,
                        committedAtMs: at);
                }

                return true;
            });

            return finalReply;
        }
    }

    internal void SettleDueAndRollovers()
    {
        lock (_mutations) SettleDueAndRolloversLocked();
    }

    private void SettleDueAndRolloversLocked()
    {
        var schedule = registry.CrossStore.ReadProjection(cross =>
        {
            if (cross.FieldFight is not { } field) return null;
            var now = clock.GetUtcNow();
            var at = now.ToUnixTimeMilliseconds();
            return new { Now = now, At = at, Switched = field.SwitchedZones.Keys.ToHashSet(),
                DueZones = field.Slots.Where(s => s.OwnerId != 0 && Terminal(s) <= at).Select(s => s.OwnerZoneId).ToHashSet() };
        });
        if (schedule is null) return;
        var zonesToLock = schedule.DueZones;

        // 1. Check caller zone and any zone needing Day-16 rollover or having due home FieldFight slots
        foreach (var z in registry.Zones)
        {
            if (z.Store.ReadSettlementDecision(data => FieldFightService.HasDue(data, schedule.Now)))
                zonesToLock.Add(z.Entry.ZoneId);

            var isCross = IsCrossServerPhase(z.Summary.OpensAtMs, schedule.At);
            if (isCross && !schedule.Switched.Contains(z.Entry.ZoneId))
                zonesToLock.Add(z.Entry.ZoneId);

        }

        if (zonesToLock.Count == 0) return;

        var targets = zonesToLock.Order().Select(zId => (zId, registry.RequireZone(zId).Store)).ToArray();
        registry.CrossStore.CommitWithZones(targets, (working, lockedZones) =>
        {
            var state = working.FieldFight!;
            var commitNow = clock.GetUtcNow();
            var commitAt = commitNow.ToUnixTimeMilliseconds();
            DurableClockBehindException.ThrowIfBehind("Cross field-fight settlement", commitAt, state.LastAtMs);

            // Day-16 rollover (curDay - openDay >= 15)
            foreach (var z in registry.Zones)
            {
                var zId = z.Entry.ZoneId;
                if (!lockedZones.TryGetValue(zId, out var zData)) continue;
                if (!IsCrossServerPhase(z.Summary.OpensAtMs, commitAt) || state.SwitchedZones.ContainsKey(zId))
                {
                    if (FieldFightService.HasDue(zData, commitNow)) FieldFightService.SettleDue(zData, commitNow);
                    continue;
                }

                var cutoff = Math.Max(CrossSwitchTimestampMs(z.Summary.OpensAtMs), state.ActivatedAtMs);
                FieldFightService.SettleModeSwitch(zData, commitNow, cutoff);
                state.SwitchedZones[zId] = cutoff;
            }

            // Settle due shared CrossFieldFightState.Slots
            var dueCross = state.Slots
                .Where(s => s.OwnerId != 0 && Terminal(s) <= commitAt && lockedZones.ContainsKey(s.OwnerZoneId))
                .OrderBy(Terminal).ThenBy(s => s.AreaType).ThenBy(s => s.Index)
                .ToArray();
            if (dueCross.Length > 0)
            {
                var updatedCross = state.Slots.ToArray();
                foreach (var slot in dueCross)
                {
                    var term = Terminal(slot);
                    var kind = term < slot.EndsAtMs ? "rest-day" : "expired";
                    var seq = checked(++state.Sequence);
                    var crossSettleKey = $"field-fight-settle/cross/{seq}";
                    var crossPayload = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        schema = "cross-field-fight-settle-v1",
                        sequence = seq,
                        kind,
                        zone_id = slot.OwnerZoneId,
                        slot,
                        terminal_at_ms = term
                    });
                    var crossOp = registry.CrossStore.RecordOperation(working, crossSettleKey, CrossEventNamespace, CrossEventFormat, commitAt, crossPayload);
                    AppendCrossSettlementToHomeZone(registry.RequireZone(slot.OwnerZoneId).Store, lockedZones[slot.OwnerZoneId], slot, kind, term, slot.OccupationKey, crossOp, commitAt);

                    var idx = Array.FindIndex(updatedCross, r => r.AreaType == slot.AreaType && r.Index == slot.Index);
                    updatedCross[idx] = VacantSlot(slot.AreaType, slot.Index, checked(slot.Revision + 1));
                }
                state.Slots = updatedCross;
            }

            state.LastAtMs = Math.Max(state.LastAtMs, commitAt);
            return true;
        });
    }

    private static void AppendCrossSettlementToHomeZone(
        LocalStore homeStore, SaveData homeData,
        CrossFieldFightSlot endedSlot,
        string kind,
        long terminalAtMs,
        string causeOperationKey,
        CrossOperationRecord crossOp,
        long committedAtMs)
    {
        var account = WorldService.RequireAccount(homeData, endedSlot.OwnerLocalAccountId);
        var beforeBytes = JsonSerializer.SerializeToUtf8Bytes(account);
        var key = HomeEventKey(endedSlot, kind, terminalAtMs, causeOperationKey);
        if (homeData.Operations.ContainsKey(key))
            throw new InvalidDataException($"Duplicate cross field-fight terminal event key: {key}");

        var reward = BuildClaimReward(account.AccountId, endedSlot, terminalAtMs, key);
        if (reward is not null)
            ClaimCenterService.AppendFieldFight(account, reward, key);

        var audit = homeData.FormationReceiptAudit
            ?? throw new InvalidDataException("CrossFieldFight settlement requires activated FormationReceiptAudit.");
        var afterAccountSha = FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(account));
        var ev = new CrossFieldFightEvent(
            FieldFightCatalog.SourceSha256,
            kind,
            endedSlot.OwnerZoneId,
            account.AccountId,
            endedSlot,
            terminalAtMs,
            causeOperationKey,
            crossOp.Key,
            crossOp.PayloadSha256,
            beforeBytes,
            audit.CurrentReceipts.Length,
            FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts),
            afterAccountSha);

        var record = new OperationRecord
        {
            ReceiptFormat = CrossEventFormat,
            RequestSha256 = FormationReceiptPolicy.Hash(CrossEventCauseBytes(ev)),
            CommittedAtMs = committedAtMs,
            Response = CrossEventResponseBytes(ev, key),
            CrossFieldFightEvent = ev
        };
        homeData.Operations.Add(key, record);
        homeStore.RegisterFinalReceipt(homeData, key, record);
    }

    private FieldFightBattle PlayCrossBattle(
        DungeonService attackerDungeon,
        SaveData attackerData,
        AccountRecord attacker,
        EnterWorldResponse attackerWorld,
        DungeonService defenderDungeon,
        SaveData defenderData,
        AccountRecord defender,
        EnterWorldResponse defenderWorld,
        FieldFightDefinition slot,
        DateTimeOffset now,
        ByteString operationId,
        FieldFightBattle? original = null,
        string? defenderHistoryBoundary = null)
    {
        var attackerKey = HomeActionKey(attacker.AccountId, operationId);
        var attackClone = JsonSerializer.Deserialize<AccountRecord>(JsonSerializer.SerializeToUtf8Bytes(attacker))!;
        var defendClone = JsonSerializer.Deserialize<AccountRecord>(JsonSerializer.SerializeToUtf8Bytes(defender))!;
        var sharedInputs = original is null && ReferenceEquals(attackerData, defenderData)
            ? new SoulCoreBattleRoleInputs.BeforeCurrentAction(attackerData) : null;
        var attackSource = original?.AttackerSource ?? (sharedInputs?.Capture(attackClone) ?? SoulCoreBattleRoleInputs.Capture(attackerData, attackClone));
        var defendSource = original?.DefenderSource ?? (sharedInputs?.Capture(defendClone) ?? SoulCoreBattleRoleInputs.Capture(defenderData, defendClone));
        var attackHistory = original is null ? null : attackSource.Restore(attackClone, attackerData, attackerKey);
        var defendHistory = original is null ? null : defendSource.Restore(defendClone, defenderData,
            defenderHistoryBoundary ?? throw new InvalidDataException("CrossFieldFight is missing the defender's receipt boundary."));
        var attackResearch = original is null ? GuildResearchEffects.Capture(attackerData, attacker.AccountId) : original.AttackerResearch;
        var defendResearch = original is null ? GuildResearchEffects.Capture(defenderData, defender.AccountId) : original.DefenderResearch;

        IReadOnlyList<string>? attackerEquipment = null, defenderEquipment = null;
        if (original is null)
        {
            // The live cross batch holds both home stores. Never choose the defender's keys from the attacker's home.
            var sameHome = ReferenceEquals(attackerDungeon, defenderDungeon);
            var attackKeys = attackerDungeon.ReadHomeBattleEquipmentKeys(sameHome ? [attacker.AccountId, defender.AccountId] : [attacker.AccountId]);
            var defendKeys = sameHome ? attackKeys : defenderDungeon.ReadHomeBattleEquipmentKeys([defender.AccountId]);
            attackerEquipment = attackKeys[attacker.AccountId];
            defenderEquipment = defendKeys[defender.AccountId];
        }
        var attackWorld = GuildResearchEffects.Bind(attackerWorld.Clone(), attackResearch);
        var allies = attackerEquipment is null
            ? attackerDungeon.PrepareCurrentBattlePlayers(attackerData, attackClone, attackWorld, now, attackHistory, dressPvp: true)
            : attackerDungeon.PrepareCurrentBattlePlayersWithEquipmentKeys(attackerData, attackClone, attackWorld, now, attackerEquipment, dressPvp: true);
        var defendWorld = GuildResearchEffects.Bind(defenderWorld.Clone(), defendResearch);
        var defense = defenderEquipment is null
            ? defenderDungeon.PrepareCurrentBattlePlayers(defenderData, defendClone, defendWorld, now, defendHistory, dressPvp: true)
            : defenderDungeon.PrepareCurrentBattlePlayersWithEquipmentKeys(defenderData, defendClone, defendWorld, now, defenderEquipment, dressPvp: true);
        var enemies = defense.Select(actor => actor with { Position = actor.HiddenWeapon is null ? checked(actor.Position + 6) : 14u });

        var cursor = 0;
        int ReplayDraw(int upper)
        {
            if (original is null || cursor >= original.Draws.Length || original.Draws[cursor].UpperBound != upper)
                throw new InvalidDataException("CrossFieldFight RNG source bound/order differs.");
            return original.Draws[cursor++].Value;
        }

        var battleId = ComputeBattleId(attacker.AccountId, operationId);
        var run = DungeonBattleSimulation.Simulate(
            battleId,
            new BattleScenario(slot.StageId, Version) { BattleType = 8 },
            allies.Concat(enemies).ToArray(),
            original is null ? draw : ReplayDraw);

        var raw = run.Script.ToByteArray();
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            gzip.Write(raw);
        var packed = compressed.ToArray();

        var result = new BattleResult
        {
            BattleId = run.Script.BattleId,
            Compression = BattleScriptCompression.Gzip,
            FrozenScript = ByteString.CopyFrom(packed),
            FrozenScriptUncompressedSize = checked((uint)raw.Length),
            FrozenScriptSha256 = ByteString.CopyFrom(SHA256.HashData(raw)),
            Settlement = new BattleSettlement
            {
                Completion = run.Script.Completion,
                Rounds = run.Script.Rounds,
                Damage = run.Script.Events.Last().Completed.TotalFriendDamage
            }
        };

        var fact = new FieldFightBattle(
            now.ToUnixTimeMilliseconds(),
            run.Script.BattleId,
            attackSource,
            defendSource,
            attackResearch,
            defendResearch,
            run.Actors.ToArray(),
            run.RandomDraws.ToArray(),
            raw,
            packed,
            result.ToByteArray());

        if (original is not null && (cursor != original.Draws.Length ||
            !JsonSerializer.SerializeToUtf8Bytes(fact).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(original))))
            throw new InvalidDataException("CrossFieldFight full PVP replay differs from recorded fact.");

        return fact;
    }

    // ========================================================================
    // Projection, Wire Parsing & Validation
    // ========================================================================

    private static bool UseCrossPool(CrossFieldFightState state, ZoneRuntime zone, long observedAt)
    {
        if (!state.SwitchedZones.TryGetValue(zone.Entry.ZoneId, out var switchedAt))
        {
            if (IsCrossServerPhase(zone.Summary.OpensAtMs, observedAt))
                throw Reject(ResultCode.Retry, "该区领域切换尚未提交，请稍后重试。");
            return false;
        }
        if (observedAt < switchedAt)
            throw new DurableClockBehindException($"Cross field-fight zone {zone.Entry.ZoneId} cutover", observedAt, switchedAt);
        return true;
    }

    public static bool IsCrossServerPhase(ulong zoneOpensAtMs, long currentAtMs) =>
        Day(currentAtMs) - Day(checked((long)zoneOpensAtMs)) >= CrossOpenDayThreshold;

    public static int OpenDayOrdinal(ulong zoneOpensAtMs, long currentAtMs) =>
        Math.Max(1, checked((int)(Day(currentAtMs) - Day(checked((long)zoneOpensAtMs)) + 1)));

    private static long CrossSwitchTimestampMs(ulong zoneOpensAtMs)
    {
        var openDay = Day(checked((long)zoneOpensAtMs));
        var switchDay = checked(openDay + CrossOpenDayThreshold);
        return checked(switchDay * 86_400_000L - 28_800_000L);
    }

    private static JsonObject LocalProjection(JsonObject view, ZoneRuntime zone)
    {
        view["rule_version"] = Version;
        view["phase_mode"] = "same_server";
        view["zone_id"] = zone.Entry.ZoneId;
        view["zone_name"] = zone.Summary.Name;
        view["open_day"] = OpenDayOrdinal(zone.Summary.OpensAtMs, view["server_time_ms"]!.GetValue<long>());
        foreach (var row in view["slots"]!.AsArray())
        {
            var occupied = row!["owner_id"]!.GetValue<string>() != "0";
            row["owner_zone_id"] = occupied ? zone.Entry.ZoneId : 0u;
            row["owner_zone_name"] = occupied ? zone.Summary.Name : "";
        }
        return view;
    }

    private static CrossFieldFightSlot VacantSlot(uint area, uint index, ulong revision) =>
        new(area, index, revision, 0, 0, 0, "", "", "", 0, 0, 0);

    private static object BuildProjection(CrossFieldFightState state, ZoneRuntime callerZone, ulong owner, long at, uint used)
    {
        var zoneId = callerZone.Entry.ZoneId;
        var zoneName = callerZone.Summary.Name;
        var openDay = OpenDayOrdinal(callerZone.Summary.OpensAtMs, at);

        return new
        {
            schema = "field-fight-v1",
            rule_version = Version,
            phase_mode = "cross_server",
            zone_id = zoneId,
            zone_name = zoneName,
            open_day = openDay,
            server_time_ms = at,
            closed = Closed(at),
            remaining = checked(3u - used),
            owner_id = Decimal(owner),
            slots = state.Slots.Select(node =>
            {
                var cfg = Rules.Value.Get(node.AreaType, node.Index);
                var units = Units(node, at);
                return new
                {
                    area_type = node.AreaType,
                    index = node.Index,
                    name = cfg.Name,
                    revision = Decimal(node.Revision),
                    owner_zone_id = node.OwnerZoneId,
                    owner_zone_name = node.OwnerZoneName,
                    owner_id = Decimal(node.OwnerId),
                    owner_name = node.OwnerName,
                    started_at_ms = node.StartedAtMs,
                    ends_at_ms = node.EndsAtMs,
                    protect_until_ms = node.ProtectUntilMs,
                    soul_coin_per_tick = cfg.SoulCoins,
                    diamonds_per_tick = cfg.Diamonds,
                    current_units = units,
                    total_soul_coins = checked(cfg.SoulCoins * units),
                    total_diamonds = checked(cfg.Diamonds * units)
                };
            }).ToArray()
        };
    }

    private static ExecuteFeatureActionResponse BuildActionResult(
        string action,
        bool replayed,
        bool occupied,
        byte[]? battleResult,
        CrossFieldFightState state,
        ZoneRuntime callerZone,
        ulong owner,
        long at,
        uint used) => new()
    {
        ResultJson = JsonBytes(new
        {
            schema = "field-fight-action-v1",
            rule_version = Version,
            action,
            replayed,
            occupied,
            battle_result_base64 = battleResult is null ? "" : Convert.ToBase64String(battleResult),
            view = BuildProjection(state, callerZone, owner, at, used)
        })
    };

    private static uint RequireActionValid(
        CrossFieldFightSlot[] pool,
        uint callerZoneId,
        ulong owner,
        CrossActionData action,
        long at,
        Func<uint> usedToday)
    {
        if (Closed(at)) throw Reject(ResultCode.ActivityUnavailable, "领域周二休息，周三重新开放。");
        var used = usedToday();
        if (used >= 3) throw Reject(ResultCode.ActivityUnavailable, "今日领域成功占领次数已用完。");
        if (pool.Any(r => r.OwnerId == owner && r.OwnerZoneId == callerZoneId))
            throw Reject(ResultCode.ActivityUnavailable, "当前已有领域占领。");

        var node = FindNode(pool, action.Area, action.Index);
        if (node.Revision != action.ExpectedRevision || node.OwnerId != action.ExpectedOwnerId || node.OwnerZoneId != action.ExpectedOwnerZoneId)
            throw Reject(ResultCode.RequestConflict, "领域归属或版本已变更，请刷新。");

        if (action.Action == "occupy")
        {
            if (node.OwnerId != 0)
                throw Reject(ResultCode.RequestConflict, "目标领域已被占领。");
        }
        else
        {
            if (node.OwnerId == 0 || (node.OwnerZoneId == callerZoneId && node.OwnerId == owner) ||
                Terminal(node) <= at || node.ProtectUntilMs > at)
                throw Reject(ResultCode.RequestConflict, "领域非空位、目标已到期／保护中或不是实际他人。");
        }
        return used;
    }

    public static CrossActionData ParseAction(ExecuteFeatureActionRequest request, byte[] wire)
    {
        if (request.Feature != FieldFightService.Feature || request.Action is not ("occupy" or "challenge") || request.OperationId.Length != 16)
            throw Reject(ResultCode.BadPayload, "领域身份、动作或16字节操作号无效。");
        try
        {
            using var doc = JsonDocument.Parse(request.PayloadJson.ToByteArray());
            var root = doc.RootElement;
            var area = root.GetProperty("area_type").GetUInt32();
            var index = root.GetProperty("index").GetUInt32();
            var ownerText = root.GetProperty("expected_owner_id").GetString();
            var revisionText = root.GetProperty("expected_revision").GetString();

            if (!ulong.TryParse(ownerText, NumberStyles.None, CultureInfo.InvariantCulture, out var expOwner) || ownerText != Decimal(expOwner) ||
                !ulong.TryParse(revisionText, NumberStyles.None, CultureInfo.InvariantCulture, out var expRev) || revisionText != Decimal(expRev) ||
                area is < 1 or > 3 || index < 1 || index > new uint[] { 5, 10, 15 }[area - 1] ||
                (request.Action == "occupy" ? expOwner != 0 : expOwner == 0))
                throw Reject(ResultCode.BadPayload, "领域坑位或精确归属／版本无效。");

            uint expZoneId;
            ByteString expectedCanonicalPayload;
            var hasOwnerZone = root.TryGetProperty("expected_owner_zone_id", out var zoneProp);
            if (hasOwnerZone)
            {
                expZoneId = zoneProp.GetUInt32();
                if (request.Action == "occupy" ? expZoneId != 0 : expZoneId == 0)
                    throw Reject(ResultCode.BadPayload, "领域区服归属与动作不一致。");
                expectedCanonicalPayload = JsonBytes(new
                {
                    area_type = area,
                    index,
                    expected_owner_zone_id = expZoneId,
                    expected_owner_id = ownerText,
                    expected_revision = revisionText
                });
            }
            else
            {
                expZoneId = expOwner == 0 ? 0u : CrossRoleKey.Decode(expOwner).ZoneId;
                expectedCanonicalPayload = JsonBytes(new
                {
                    area_type = area,
                    index,
                    expected_owner_id = ownerText,
                    expected_revision = revisionText
                });
            }

            var canonical = new ExecuteFeatureActionRequest
            {
                Feature = FieldFightService.Feature,
                Action = request.Action,
                OperationId = request.OperationId,
                PayloadJson = expectedCanonicalPayload
            };
            if (!wire.AsSpan().SequenceEqual(canonical.ToByteArray()))
                throw Reject(ResultCode.BadPayload, "领域请求含未知、重复或非canonical字段。");

            return new CrossActionData(request.Action, area, index, expZoneId, expOwner, expRev, hasOwnerZone);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {
            throw new CommandRejectedException(ResultCode.BadPayload, "领域Payload须完整精确JSON：" + error.Message);
        }
    }

    public static void ValidateHomeOperation(OperationRecord record, string key, ushort command)
    {
        if (!IsHomeReceipt(record)) return;
        if (record.CommittedAtMs <= 0 || record.Response is not { Length: > 0 })
            throw new InvalidDataException($"CrossFieldFight receipt {key} has invalid header.");

        if (record.ReceiptFormat == CrossEventFormat)
        {
            var ev = record.CrossFieldFightEvent ?? throw new InvalidDataException($"Missing CrossFieldFightEvent at {key}.");
            if (command != 0 || record.CrossFieldFightTransaction is not null ||
                ev.SourceSha256 != FieldFightCatalog.SourceSha256 ||
                ev.Kind is not ("displaced" or "expired" or "rest-day" or "mode-switch") ||
                ev.OwnerLocalAccountId == 0 || ev.EndedSlot.OwnerId == 0 ||
                ev.BeforeAccount is not { Length: > 0 } ||
                ev.TerminalAtMs < ev.EndedSlot.StartedAtMs || ev.TerminalAtMs > record.CommittedAtMs ||
                key != HomeEventKey(ev.EndedSlot, ev.Kind, ev.TerminalAtMs, ev.CauseOperationKey) ||
                record.RequestSha256 != FormationReceiptPolicy.Hash(CrossEventCauseBytes(ev)) ||
                !record.Response.AsSpan().SequenceEqual(CrossEventResponseBytes(ev, key)))
                throw new InvalidDataException($"CrossFieldFightEvent {key} failed structural or digest verification.");
            return;
        }

        var tx = record.CrossFieldFightTransaction ?? throw new InvalidDataException($"Missing CrossFieldFightTransaction at {key}.");
        if (record.ReceiptFormat != Version || command != 259 || record.CrossFieldFightEvent is not null ||
            tx.SourceSha256 != FieldFightCatalog.SourceSha256 || tx.OwnerCrossId == 0 ||
            tx.Request is not { Length: > 0 } || tx.BeforeAccount is not { Length: > 0 } ||
            record.RequestSha256 != FormationReceiptPolicy.Hash(tx.Request))
            throw new InvalidDataException($"CrossFieldFightTransaction {key} failed structural verification.");

        var req = ExecuteFeatureActionRequest.Parser.ParseFrom(tx.Request);
        _ = ParseAction(req, tx.Request);
        if (key != HomeActionKey(tx.OwnerCrossId, req.OperationId))
            throw new InvalidDataException($"CrossFieldFightTransaction key mismatch at {key}.");
    }

    public void ValidateCrossStore(CrossSaveData crossData, IReadOnlyDictionary<uint, SaveData> zoneDataById)
    {
        if (crossData.FieldFight is not { } state) return;
        if (state.Version != Version || state.SourceSha256 != FieldFightCatalog.SourceSha256 ||
            state.ActivatedAtMs <= 0 || state.LastAtMs < state.ActivatedAtMs || state.Slots is not { Length: 30 })
            throw new InvalidDataException("CrossFieldFightState header or 30-slot array is invalid.");
        var slots = new HashSet<(uint Area, uint Index)>();
        foreach (var slot in state.Slots)
        {
            if (slot is null)
                throw new InvalidDataException("CrossFieldFightState contains a null slot.");
            if (!slots.Add((slot.AreaType, slot.Index)))
                throw new InvalidDataException($"CrossFieldFightState contains duplicate slot {slot.AreaType}/{slot.Index}.");
        }
        if (!slots.SetEquals(Rules.Value.Slots.Select(slot => (slot.AreaType, slot.Index))))
            throw new InvalidDataException("CrossFieldFightState slot identities differ from the activated catalog.");

        foreach (var (zId, zData) in zoneDataById)
        {
            var audit = zData.FormationReceiptAudit;
            if (audit is null) continue;
            foreach (var entry in audit.CurrentReceipts)
            {
                if (!zData.Operations.TryGetValue(entry.OperationKey, out var op) || op is null)
                    throw new InvalidDataException($"CrossFieldFight audit on Zone {zId} lacks the registered operation {entry.OperationKey}.");
                if (!IsHomeReceipt(op)) continue;
                ValidateHomeOperation(op, entry.OperationKey, entry.Command);

                if (op.CrossFieldFightEvent is { } ev)
                {
                    if (!crossData.Operations.TryGetValue(ev.CrossOperationKey, out var cOp) || cOp.PayloadSha256 != ev.CrossOperationSha256)
                        throw new InvalidDataException($"CrossFieldFightEvent {entry.OperationKey} on Zone {zId} lacks matching signed CrossOperationRecord.");
                    var beforeAcc = ReadFrozenAccount(ev.BeforeAccount, "owner", entry.OperationKey);
                    var reward = BuildClaimReward(beforeAcc.AccountId, ev.EndedSlot, ev.TerminalAtMs, entry.OperationKey);
                    if (reward is not null)
                        ClaimCenterService.AppendFieldFight(beforeAcc, reward, entry.OperationKey);
                    if (FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(beforeAcc)) != ev.AfterAccountSha256)
                        throw new InvalidDataException($"CrossFieldFightEvent {entry.OperationKey} failed full ClaimCenter account replay.");
                }

                if (op.CrossFieldFightTransaction is { } tx)
                {
                    if (!crossData.Operations.TryGetValue(tx.CrossOperationKey, out var cOp) || cOp.PayloadSha256 != tx.CrossOperationSha256)
                        throw new InvalidDataException($"CrossFieldFightTransaction {entry.OperationKey} on Zone {zId} lacks matching signed CrossOperationRecord.");
                    if (tx.Battle is { } b)
                    {
                        var req = ExecuteFeatureActionRequest.Parser.ParseFrom(tx.Request);
                        var parsed = ParseAction(req, tx.Request);
                        if (tx.CallerZoneId != zId || !registry.TryGetZone(tx.CallerZoneId, out var atkZone) || atkZone is null)
                            throw new InvalidDataException($"CrossFieldFightTransaction {entry.OperationKey} has invalid caller Zone {tx.CallerZoneId} for home Zone {zId}.");
                        if (!registry.TryGetZone(tx.DefenderZoneId, out var defZone) || defZone is null ||
                            !zoneDataById.TryGetValue(tx.DefenderZoneId, out var defData) || defData?.FormationReceiptAudit?.CurrentReceipts is not { } prefix)
                            throw new InvalidDataException($"CrossFieldFightTransaction {entry.OperationKey} lacks its defender snapshot or receipt registry for Zone {tx.DefenderZoneId}.");
                        var atkAcc = ReadFrozenAccount(tx.BeforeAccount, "attacker", entry.OperationKey);
                        var defAcc = ReadFrozenAccount(tx.BeforeDefender, "defender", entry.OperationKey);
                        if (tx.BeforeDefenderReceiptCount is not int count || count < 0 || count > prefix.Length ||
                            FormationReceiptPolicy.RegistryHash(prefix[..count]) != tx.BeforeDefenderReceiptSha256)
                            throw new InvalidDataException($"CrossFieldFightTransaction {entry.OperationKey} has an invalid defender receipt prefix.");
                        // If there is no next home receipt, the foreign attack key is absent from
                        // the defender's store and selects its entire (already authenticated) history.
                        var defenderBoundary = count < prefix.Length ? prefix[count].OperationKey : entry.OperationKey;
                        _ = PlayCrossBattle(
                            atkZone.Dungeon, zData, atkAcc, WorldService.ReadSavedWorld(atkAcc),
                            defZone.Dungeon, defData, defAcc, WorldService.ReadSavedWorld(defAcc),
                            Rules.Value.Get(parsed.Area, parsed.Index),
                            DateTimeOffset.FromUnixTimeMilliseconds(b.AtMs),
                            req.OperationId,
                            b,
                            defenderBoundary);
                    }
                }
            }
        }
    }

    private static AccountRecord ReadFrozenAccount(byte[]? bytes, string side, string key)
    {
        if (bytes is not { Length: > 0 })
            throw new InvalidDataException($"CrossFieldFight receipt {key} lacks its frozen {side} account.");
        try
        {
            return JsonSerializer.Deserialize<AccountRecord>(bytes)
                ?? throw new InvalidDataException($"CrossFieldFight receipt {key} has a null frozen {side} account.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"CrossFieldFight receipt {key} has a malformed frozen {side} account.", error);
        }
    }

    private static bool RequireEligibleSavedRole(SaveData data, ulong owner)
    {
        var account = WorldService.RequireAccount(data, owner);
        var (profile, _) = WorldService.ReadSavedRoleHeader(account);
        if (data.FieldFight is null || profile.Baseline.Role.Level < 50)
            throw Reject(ResultCode.ActivityUnavailable, "领域须显式启用且主角达到50级。");
        return true;
    }

    private static (AccountRecord Account, EnterWorldResponse World) RequireEligibleRole(SaveData data, ulong owner)
    {
        var account = WorldService.RequireAccount(data, owner);
        var world = WorldService.ReadSavedWorld(account);
        if (data.FieldFight is null || world.Profile.Baseline.Role.Level < 50)
            throw Reject(ResultCode.ActivityUnavailable, "领域须显式启用且主角达到50级。");
        return (account, world);
    }

    private static CrossFieldFightSlot FindNode(CrossFieldFightSlot[] pool, uint area, uint index) =>
        pool.Single(r => r.AreaType == area && r.Index == index);

    private uint PublishedUses(SaveData data, object version, ulong owner, long at)
    {
        var cross = _usesBySnapshot.GetValue(version, _ =>
        {
            var byRoleAndDay = new Dictionary<(ulong, long), uint>();
            foreach (var operation in data.Operations.Values)
            {
                if (operation.CrossFieldFightTransaction is not { } tx) continue;
                var key = (tx.OwnerCrossId, Day(operation.CommittedAtMs));
                byRoleAndDay[key] = Math.Max(byRoleAndDay.GetValueOrDefault(key), tx.AfterDailyUsed);
            }
            return byRoleAndDay;
        });
        var day = Day(at);
        var local = data.FieldFight!.DailyUses.SingleOrDefault(u => u.Owner == owner && u.Day == day)?.Used ?? 0;
        return Math.Max(local, cross.GetValueOrDefault((owner, day)));
    }

    internal static long Day(long at) => checked(at + 28_800_000L) / 86_400_000L;
    private static bool Closed(long at) => DateTimeOffset.FromUnixTimeMilliseconds(at).ToOffset(TimeSpan.FromHours(8)).DayOfWeek == DayOfWeek.Tuesday;

    private static long TuesdayAfter(long at)
    {
        var date = DateTimeOffset.FromUnixTimeMilliseconds(at).ToOffset(TimeSpan.FromHours(8));
        var next = new DateTimeOffset(date.Date, TimeSpan.FromHours(8)).AddDays(((int)DayOfWeek.Tuesday - (int)date.DayOfWeek + 7) % 7);
        return (next.ToUnixTimeMilliseconds() <= at ? next.AddDays(7) : next).ToUnixTimeMilliseconds();
    }

    private static long Terminal(CrossFieldFightSlot node) => Math.Min(node.EndsAtMs, TuesdayAfter(node.StartedAtMs));

    internal static uint Units(CrossFieldFightSlot node, long at) =>
        node.OwnerId == 0 ? 0u : checked((uint)(Math.Min(Math.Max(0, at - node.StartedAtMs), FieldFightCatalog.HoldMs) / FieldFightCatalog.TickMs));

    private static CommunityClaimReward? BuildClaimReward(ulong ownerLocalAccountId, CrossFieldFightSlot slot, long terminal, string key)
    {
        var units = Units(slot, terminal);
        if (units == 0) return null;
        var source = Rules.Value.Get(slot.AreaType, slot.Index);
        return new CommunityClaimReward
        {
            EntryId = ClaimCenterService.FieldFightEntryId(ownerLocalAccountId, key),
            Title = "领域争夺收益",
            Description = FormattableString.Invariant($"{source.Name}：魂币 {source.SoulCoins * units}，钻石 {source.Diamonds * units}（{units}×6分钟）"),
            CreatedAtMs = checked((ulong)terminal),
            ExpiresAtMs = 0,
            Diamonds = checked(source.Diamonds * units)
        };
    }

    private static string HomeEventKey(CrossFieldFightSlot slot, string kind, long terminal, string cause)
    {
        var bytes = Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"{Version}/{slot.OwnerZoneId}/{slot.OwnerLocalAccountId}/{slot.AreaType}/{slot.Index}/{slot.OccupationKey}/{kind}/{terminal}/{cause}"));
        var hex32 = Convert.ToHexString(SHA256.HashData(bytes).AsSpan(0, 16));
        return Decimal(slot.OwnerLocalAccountId) + "/" + CrossEventNamespace + "/" + hex32;
    }

    private static byte[] CrossEventCauseBytes(CrossFieldFightEvent ev) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        source = FieldFightCatalog.SourceSha256,
        rule_version = Version,
        kind = ev.Kind,
        slot = ev.EndedSlot,
        terminal_at_ms = ev.TerminalAtMs,
        cause_operation = ev.CauseOperationKey,
        cross_operation = ev.CrossOperationKey
    });

    private static byte[] CrossEventResponseBytes(CrossFieldFightEvent ev, string key) => JsonBytes(new
    {
        schema = "field-fight-settlement-v1",
        rule_version = Version,
        kind = ev.Kind,
        owner_zone_id = ev.OwnerZoneId,
        owner_id = Decimal(ev.EndedSlot.OwnerId),
        area_type = ev.EndedSlot.AreaType,
        index = ev.EndedSlot.Index,
        terminal_at_ms = ev.TerminalAtMs,
        units = Units(ev.EndedSlot, ev.TerminalAtMs),
        reward_base64 = BuildClaimReward(ev.OwnerLocalAccountId, ev.EndedSlot, ev.TerminalAtMs, key) is { } r
            ? Convert.ToBase64String(r.ToByteArray()) : ""
    }).ToByteArray();

    private static bool Won(FieldFightBattle battle) =>
        BattleResult.Parser.ParseFrom(battle.Result).Settlement.Completion == BattleCompletionReason.Victory;

    private static ulong ComputeBattleId(ulong owner, ByteString operationId)
    {
        Span<byte> source = stackalloc byte[26];
        BinaryPrimitives.WriteUInt64LittleEndian(source, owner);
        BinaryPrimitives.WriteUInt16LittleEndian(source[8..], 259);
        operationId.Span.CopyTo(source[10..]);
        var id = BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(source));
        return id != 0 ? id : 1UL;
    }

    private static string Decimal(ulong v) => v.ToString(CultureInfo.InvariantCulture);
    private static string HomeActionKey(ulong owner, ByteString id) => Decimal(owner) + "/259/" + Convert.ToHexString(id.Span);
    private static ByteString JsonBytes(object value) => ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(value));
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
