using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.DragonTreasure.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class DragonTreasureService
{
    public const string RankVersion = DragonTreasureWireSchema.RankVersion;
    public const ushort ListRankCommand = DragonTreasureWireSchema.ListRankCommand;
    public const ushort ClaimRankCommand = DragonTreasureWireSchema.ClaimRankCommand;

    private WorldService? _ownerWorlds;

    internal void BindOwnerWorlds(WorldService ownerWorlds)
    {
        if (Interlocked.CompareExchange(ref _ownerWorlds, ownerWorlds, null) is { } prior && !ReferenceEquals(prior, ownerWorlds))
            throw new InvalidOperationException("Dragon-treasure service already belongs to another home world.");
    }

    public static bool IsRankReceipt(OperationRecord record) =>
        record.ReceiptFormat == RankVersion || record.DragonTreasureRankReceipt is not null;

    public static bool IsRankActivated(SaveData data) =>
        data.FormationReceiptAudit?.DragonTreasureRank is not null;

    public ListDragonTreasureRankResponse ListRank(ulong accountId, ParsedDragonTreasureRankListRequest request)
    {
        var (world, now, window, callerPoints) = _store.ReadActivityProjection(data =>
        {
            if (!IsRankActivated(data))
                throw Reject(ResultCode.UnsupportedCommand, "Dragon-treasure multiplayer ranking and rank rewards (F15) are not activated.");

            var account = RequireRoleAccount(data, accountId);
            var callerWorld = WorldService.ReadSavedWorld(account);
            if (callerWorld.Profile.Baseline.Role.Level < _catalog.MinimumPlayerLevel ||
                callerWorld.Profile.Baseline.VipLevel < _catalog.MinimumVipLevel)
                throw Reject(ResultCode.ActivityUnavailable, "角色达到100级开启龙王秘宝。");

            var at = _clock.GetUtcNow();
            var activeWindow = _catalog.ResolveWindow(at);
            if (activeWindow.IsBeforeAnchor || (!activeWindow.ActionOpen && !activeWindow.SettlementOpen))
                throw Reject(ResultCode.ActivityUnavailable, "龙王秘宝当前未开启。");
            return (callerWorld, at, activeWindow, FindSavedWindow(account.DragonTreasure, activeWindow.WindowId)?.Points ?? 0UL);
        });

        var homeZoneId = RequireOwnerWorlds().ZoneId;
        DragonTreasureFrozenRow[] rows;
        if (window.SettlementOpen && !window.ActionOpen)
        {
            var frozen = EnsureWindowFrozen(window, now);
            rows = request.Scope == DragonTreasureRankScope.High
                ? frozen.HighRows
                : frozen.GetNormalRows(homeZoneId);
        }
        else
        {
            rows = ComputeLiveRows(homeZoneId, window.WindowId, request.Scope);
        }

        var titleLookup = ResolveLiveRankingTitles(rows, homeZoneId, accountId, callerPoints > 0, now);

        var response = new ListDragonTreasureRankResponse { Scope = request.Scope };
        foreach (var row in rows)
            response.Rows.Add(ToProtoRankRow(row, request.Scope, titleLookup.GetValueOrDefault(row.CrossPlayerId)));

        if (callerPoints > 0)
        {
            var rankedSelf = rows.SingleOrDefault(r => r.CrossPlayerId == accountId);
            if (rankedSelf is not null)
            {
                response.Mine = ToProtoRankRow(rankedSelf, request.Scope, titleLookup.GetValueOrDefault(rankedSelf.CrossPlayerId));
            }
            else
            {
                var profile = world.Profile.Baseline;
                response.Mine = new DragonTreasureRankRow
                {
                    Rank = 0,
                    PlayerId = accountId,
                    ZoneId = homeZoneId,
                    PlayerName = profile.Role.Name,
                    Level = profile.Role.Level,
                    AvatarId = profile.Role.AvatarId,
                    AvatarFrameId = profile.VipLevel,
                    CombatPower = world.Formation.Baseline.CombatPower,
                    Score = callerPoints
                };
                RankingTitleProtocol.Bind(response.Mine, titleLookup.GetValueOrDefault(accountId));
            }
        }

        return response;
    }

    private Dictionary<ulong, uint> ResolveLiveRankingTitles(
        DragonTreasureFrozenRow[] rows,
        uint homeZoneId,
        ulong callerAccountId,
        bool includeCaller,
        DateTimeOffset now)
    {
        var byZone = new Dictionary<uint, HashSet<ulong>>();
        void AddTarget(uint zoneId, ulong playerId)
        {
            if (!byZone.TryGetValue(zoneId, out var ids))
                byZone[zoneId] = ids = [];
            ids.Add(playerId);
        }
        foreach (var row in rows)
            AddTarget(row.ZoneId, row.CrossPlayerId);
        if (includeCaller)
            AddTarget(homeZoneId, callerAccountId);

        var result = new Dictionary<ulong, uint>();
        if (byZone.Count == 0) return result;
        var registry = RequireZoneRegistry();
        foreach (var (zoneId, ids) in byZone)
        {
            var zone = registry.RequireZone(zoneId);
            var resolved = zone.Store.ReadUnsettledProjection(zData =>
            {
                var accounts = zData.Accounts.ToDictionary(a => a.AccountId);
                var pairs = new List<(ulong PlayerId, uint TitleId)>(ids.Count);
                foreach (var playerId in ids)
                {
                    if (!accounts.TryGetValue(playerId, out var acc))
                        throw new InvalidDataException($"Dragon-treasure ranked role {playerId} is absent from zone {zoneId}.");
                    pairs.Add((playerId, TitleService.RankingTitleId(zData, acc, now)));
                }
                return pairs;
            });
            foreach (var (playerId, titleId) in resolved)
                result[playerId] = titleId;
        }
        return result;
    }

    public ClaimDragonTreasureRankResponse ClaimRank(ulong accountId, ParsedDragonTreasureRankClaimRequest request)
    {
        var key = RankOperationKey(accountId, request.OpId);
        var priorClaimExists = _store.ReadActivityProjection(data =>
        {
            if (!IsRankActivated(data))
                throw Reject(ResultCode.UnsupportedCommand, "Dragon-treasure multiplayer ranking and rank rewards (F15) are not activated.");
            return data.Operations.ContainsKey(key);
        });
        _ = RequireOwnerWorlds();
        var requestHash = FormationReceiptPolicy.Hash(request.CanonicalWire);

        // Pre-seal frozen settlement outside _store lock if currently in settlement window,
        // preserving strict CrossWorldStore -> LocalStore lock ordering.
        var initialNow = _clock.GetUtcNow();
        var initialWindow = _catalog.ResolveWindow(initialNow);
        DragonTreasureFrozenWindow? preFrozen = null;
        if (initialWindow.SettlementOpen)
        {
            if (priorClaimExists)
                preFrozen = ReadExistingFrozenWindow(initialWindow.WindowId);
            else if (string.Equals(request.WindowId, initialWindow.WindowId, StringComparison.Ordinal))
                preFrozen = EnsureWindowFrozen(initialWindow, initialNow);
        }

        return _store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var saved)) return null;
            ValidateRankCommitted(saved, request.OpId, ClaimRankCommand);
            if (saved.RequestSha256 != requestHash)
                throw Reject(ResultCode.RequestConflict, "龙王秘宝排行领奖操作号已绑定其他窗口参数。");

            var now = _clock.GetUtcNow();
            if (now.ToUnixTimeMilliseconds() <= 0)
                throw new InvalidDataException("Dragon-treasure rank replay clock must be positive.");
            var account = RequireRoleAccount(data, accountId);
            var currentWorld = WorldService.ReadSavedWorld(account);
            var recorded = ClaimDragonTreasureRankResponse.Parser.ParseFrom(saved.Response).Mutation;
            var homeZoneId = RequireOwnerWorlds().ZoneId;
            var (normClaimable, highClaimable) = ResolveClaimableFlags(data, homeZoneId, accountId, account.DragonTreasure, _catalog.ResolveWindow(now), preFrozen);

            var replayed = new DragonTreasureMutation
            {
                State = BuildState(_catalog, account.DragonTreasure, currentWorld, now, normClaimable, highClaimable),
                Replayed = true
            };
            replayed.Rewards.AddRange(recorded.Rewards.Select(r => r.Clone()));
            foreach (var currencyId in recorded.Currencies.Select(c => c.CurrencyId).Distinct().Order())
            {
                replayed.Currencies.Add(new DragonTreasureCurrencyState
                {
                    CurrencyId = currencyId,
                    Balance = CurrencyBalance(currentWorld, currencyId)
                });
            }
            foreach (var itemId in recorded.Items.Select(i => i.ItemId).Distinct().Order())
            {
                replayed.Items.Add(new DragonTreasureItemState
                {
                    ItemId = itemId,
                    Quantity = ItemQuantity(currentWorld, itemId)
                });
            }
            return new ClaimDragonTreasureRankResponse { Mutation = replayed };
        }, data =>
        {
            var now = _clock.GetUtcNow();
            var nowMs = now.ToUnixTimeMilliseconds();
            if (nowMs <= 0)
                throw new InvalidDataException("Dragon-treasure rank claim clock must be positive.");

            var account = RequireRoleAccount(data, accountId);
            if (account.DragonTreasure is { } existing && nowMs < existing.LastAcceptedAtMs)
                throw Reject(ResultCode.RequestConflict, "龙王秘宝业务时钟不能倒退。");

            var window = _catalog.ResolveWindow(now);
            if (window.IsBeforeAnchor || !window.SettlementOpen || window.ActionOpen)
                throw Reject(ResultCode.ActivityUnavailable, "龙王秘宝当前不在排行结算领奖期。");
            if (!string.Equals(request.WindowId, window.WindowId, StringComparison.Ordinal))
                throw Reject(ResultCode.RequestConflict, "龙王秘宝活动期号已变更，请重新刷新状态。");

            var frozen = preFrozen is not null && preFrozen.WindowId == window.WindowId
                ? preFrozen
                : throw Reject(ResultCode.RequestConflict, "龙王秘宝结算快照正在生成，请重试。");

            var homeZoneId = RequireOwnerWorlds().ZoneId;
            var beforeBytes = SerializeAccount(account);
            var audit = data.FormationReceiptAudit
                ?? throw new InvalidDataException("Dragon-treasure rank claim requires an activated formation receipt audit.");
            var beforeReceiptCount = audit.CurrentReceipts.Length;
            var beforeReceiptSha = FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts);

            var response = ReduceRankClaim(
                account,
                homeZoneId,
                request,
                window,
                frozen,
                now,
                _catalog,
                _rewards.Value,
                out var claimedNormalRank,
                out var claimedHighRank);

            var afterBytes = SerializeAccount(account);
            var responseBytes = response.ToByteArray();
            var receipt = new DragonTreasureRankClaimReceipt
            {
                Version = RankVersion,
                SourceSha256 = DragonTreasureCatalog.SourceSha256,
                AccountId = accountId,
                ZoneId = homeZoneId,
                CommittedAtMs = nowMs,
                WindowId = request.WindowId,
                FrozenWindowSha256 = frozen.SnapshotSha256,
                NormalRank = claimedNormalRank,
                HighRank = claimedHighRank,
                Request = request.CanonicalWire,
                Response = responseBytes,
                BeforeAccount = beforeBytes,
                AfterAccount = afterBytes,
                BeforeReceiptCount = beforeReceiptCount,
                BeforeReceiptSha256 = beforeReceiptSha
            };
            var record = new OperationRecord
            {
                ReceiptFormat = RankVersion,
                RequestSha256 = requestHash,
                CommittedAtMs = nowMs,
                Response = responseBytes,
                DragonTreasureRankReceipt = receipt
            };
            data.Operations.Add(key, record);
            _store.RegisterFinalReceipt(data, key, record);
            return response;
        });
    }

    internal static ClaimDragonTreasureRankResponse ReduceRankClaim(
        AccountRecord account,
        uint homeZoneId,
        ParsedDragonTreasureRankClaimRequest request,
        DragonTreasureWindow window,
        DragonTreasureFrozenWindow frozen,
        DateTimeOffset now,
        DragonTreasureCatalog catalog,
        AcquisitionRewards rewards,
        out uint claimedNormalRank,
        out uint claimedHighRank)
    {
        var nowMs = now.ToUnixTimeMilliseconds();
        if (nowMs <= 0)
            throw new InvalidDataException("Dragon-treasure rank claim transition requires a positive timestamp.");
        if (account.DragonTreasure is not { } prior || !string.Equals(prior.Current.WindowId, window.WindowId, StringComparison.Ordinal))
            throw Reject(ResultCode.RequestConflict, "当前账号在本期龙王秘宝无有效参与记录。");
        if (nowMs < prior.LastAcceptedAtMs)
            throw Reject(ResultCode.RequestConflict, "龙王秘宝业务时钟不能倒退。");
        if (!window.SettlementOpen || window.ActionOpen || !string.Equals(request.WindowId, window.WindowId, StringComparison.Ordinal))
            throw Reject(ResultCode.ActivityUnavailable, "龙王秘宝当前不在排行结算领奖期。");

        var world = WorldService.ReadSavedWorld(account);
        if (world.Profile.Baseline.Role.Level < catalog.MinimumPlayerLevel ||
            world.Profile.Baseline.VipLevel < catalog.MinimumVipLevel)
            throw Reject(ResultCode.ActivityUnavailable, "角色达到100级开启龙王秘宝。");

        var activeWindow = CloneWindowState(prior.Current);
        var normalRow = frozen.GetNormalRows(homeZoneId).SingleOrDefault(r => r.CrossPlayerId == account.AccountId);
        var highRow = frozen.HighRows.SingleOrDefault(r => r.CrossPlayerId == account.AccountId);

        var normalClaimable = !activeWindow.NormalRankClaimed && normalRow is { Rank: >= 1 and <= 100 };
        var highClaimable = !activeWindow.HighRankClaimed && highRow is { Rank: >= 1 and <= 100 };
        if (!normalClaimable && !highClaimable)
            throw Reject(ResultCode.RequestConflict, "当前没有可领取的龙王秘宝排行奖励。");

        claimedNormalRank = normalClaimable ? normalRow!.Rank : 0u;
        claimedHighRank = highClaimable ? highRow!.Rank : 0u;

        var grantedRewards = new List<DragonTreasureReward>();
        if (normalClaimable)
        {
            var tier = RequireRankTier(catalog, claimedNormalRank);
            grantedRewards.AddRange(tier.NormalRewards.Select(r => r.Clone()));
        }
        if (highClaimable)
        {
            var tier = RequireRankTier(catalog, claimedHighRank);
            grantedRewards.AddRange(tier.HighRewards.Select(r => r.Clone()));
        }

        var mergedSummaries = MergeSummaries(grantedRewards);
        ResourceRecovery.Settle(world, now);
        rewards.Validate(mergedSummaries);
        _ = rewards.Grant(account, world, now, mergedSummaries);

        if (normalClaimable) activeWindow.NormalRankClaimed = true;
        if (highClaimable) activeWindow.HighRankClaimed = true;
        activeWindow.RankClaimAtMs = nowMs;
        activeWindow.LastUpdatedAtMs = nowMs;

        account.DragonTreasure = new DragonTreasureAccountState
        {
            RuleVersion = Version,
            SourceSha256 = DragonTreasureCatalog.SourceSha256,
            Sequence = checked(prior.Sequence + 1),
            LastAcceptedAtMs = nowMs,
            Current = activeWindow,
            ArchivedWindows = prior.ArchivedWindows
        };
        account.World = world.ToByteArray();

        var mutation = new DragonTreasureMutation
        {
            State = BuildState(catalog, account.DragonTreasure, world, now, normalRankClaimable: false, highRankClaimable: false),
            Replayed = false
        };
        mutation.Rewards.AddRange(grantedRewards);

        var currencyIds = new SortedSet<uint> { DragonTreasureCatalog.DiamondWalletId };
        if (mergedSummaries.Any(s => s.RewardType == DragonTreasureCatalog.AncientDragonCoinRewardType) ||
            world.Wallet.Baseline.Currencies.Any(c => c.CurrencyId == DragonTreasureCatalog.AncientDragonCoinWalletId))
        {
            currencyIds.Add(DragonTreasureCatalog.AncientDragonCoinWalletId);
        }
        foreach (var currencyId in currencyIds)
        {
            mutation.Currencies.Add(new DragonTreasureCurrencyState
            {
                CurrencyId = currencyId,
                Balance = CurrencyBalance(world, currencyId)
            });
        }
        foreach (var itemId in mergedSummaries.Where(s => s.RewardType == 4).Select(s => s.DefinitionId).Distinct().Order())
        {
            mutation.Items.Add(new DragonTreasureItemState
            {
                ItemId = itemId,
                Quantity = ItemQuantity(world, itemId)
            });
        }

        return new ClaimDragonTreasureRankResponse { Mutation = mutation };
    }

    private static (bool NormalRankClaimable, bool HighRankClaimable) ResolveClaimableFlags(
        SaveData homeData,
        uint homeZoneId,
        ulong roleAccountId,
        DragonTreasureAccountState? saved,
        DragonTreasureWindow window,
        DragonTreasureFrozenWindow? frozen)
    {
        if (!IsRankActivated(homeData) || window.IsBeforeAnchor || !window.SettlementOpen || window.ActionOpen)
            return (false, false);
        if (saved?.Current is not { } current || !string.Equals(current.WindowId, window.WindowId, StringComparison.Ordinal) || current.Points == 0)
            return (false, false);

        if (frozen?.WindowId != window.WindowId)
            return (false, false);

        var normalClaimable = !current.NormalRankClaimed &&
            frozen.GetNormalRows(homeZoneId).Any(r => r.CrossPlayerId == roleAccountId && r.Rank is >= 1 and <= 100);
        var highClaimable = !current.HighRankClaimed &&
            frozen.HighRows.Any(r => r.CrossPlayerId == roleAccountId && r.Rank is >= 1 and <= 100);
        return (normalClaimable, highClaimable);
    }

    private DragonTreasureFrozenWindow EnsureWindowFrozen(DragonTreasureWindow window, DateTimeOffset now)
    {
        var registry = RequireZoneRegistry();
        var existing = registry.CrossStore.ReadSection(cross => cross.DragonTreasureFrozenWindows?.GetValueOrDefault(window.WindowId));
        if (existing is not null) return existing;

        var nowMs = Math.Max((long)window.EndsAtMs, now.ToUnixTimeMilliseconds());
        return registry.CrossStore.Commit(crossData =>
        {
            crossData.DragonTreasureFrozenWindows ??= new Dictionary<string, DragonTreasureFrozenWindow>(StringComparer.Ordinal);
            if (crossData.DragonTreasureFrozenWindows.TryGetValue(window.WindowId, out var already))
                return already;

            var normalByZone = new Dictionary<string, DragonTreasureFrozenRow[]>(StringComparer.Ordinal);
            var allHighCandidates = new List<RankCandidate>();

            foreach (var zone in registry.Zones.OrderBy(z => z.Entry.ZoneId))
            {
                var zCandidates = zone.Store.ReadUnsettledProjection(data => CollectZoneCandidates(data, zone.Entry.ZoneId, zone.Summary.Name, window.WindowId));
                normalByZone[zone.Entry.ZoneId.ToString(CultureInfo.InvariantCulture)] = RankTop100(zCandidates);
                allHighCandidates.AddRange(zCandidates.Where(c => c.HighRankEligible));
            }

            var highRows = RankTop100(allHighCandidates);
            var unsignedPayload = JsonSerializer.SerializeToUtf8Bytes(new
            {
                RuleVersion = RankVersion,
                SourceSha256 = DragonTreasureCatalog.SourceSha256,
                window.WindowId,
                window.StartsAtMs,
                window.EndsAtMs,
                window.ClosesAtMs,
                FrozenAtMs = nowMs,
                HighRows = highRows,
                NormalRowsByZone = normalByZone
            });
            var sha = FormationReceiptPolicy.Hash(unsignedPayload);
            var sig = registry.CrossStore.SignPayload("dt-frozen-window-v1", unsignedPayload);
            var frozen = new DragonTreasureFrozenWindow
            {
                RuleVersion = RankVersion,
                SourceSha256 = DragonTreasureCatalog.SourceSha256,
                WindowId = window.WindowId,
                StartsAtMs = window.StartsAtMs,
                EndsAtMs = window.EndsAtMs,
                ClosesAtMs = window.ClosesAtMs,
                FrozenAtMs = nowMs,
                HighRows = highRows,
                NormalRowsByZone = normalByZone,
                SnapshotSha256 = sha,
                Signature = sig
            };
            crossData.DragonTreasureFrozenWindows[window.WindowId] = frozen;
            if (nowMs > crossData.LastUpdatedAtMs)
                crossData.LastUpdatedAtMs = nowMs;
            return frozen;
        });
    }

    private DragonTreasureFrozenWindow? ReadExistingFrozenWindow(string windowId) =>
        RequireZoneRegistry().CrossStore.ReadSection(cross => cross.DragonTreasureFrozenWindows?.GetValueOrDefault(windowId));

    private DragonTreasureFrozenRow[] ComputeLiveRows(uint callerZoneId, string windowId, DragonTreasureRankScope scope)
    {
        var registry = RequireZoneRegistry();
        if (scope == DragonTreasureRankScope.Normal)
        {
            var z = registry.RequireZone(callerZoneId);
            var candidates = z.Store.ReadUnsettledProjection(data => CollectZoneCandidates(data, z.Entry.ZoneId, z.Summary.Name, windowId));
            return RankTop100(candidates);
        }

        var highCandidates = new List<RankCandidate>();
        foreach (var z in registry.Zones.OrderBy(x => x.Entry.ZoneId))
        {
            var candidates = z.Store.ReadUnsettledProjection(data => CollectZoneCandidates(data, z.Entry.ZoneId, z.Summary.Name, windowId));
            highCandidates.AddRange(candidates.Where(c => c.HighRankEligible));
        }
        return RankTop100(highCandidates);
    }

    private WorldService RequireOwnerWorlds() => _ownerWorlds
        ?? throw new InvalidDataException("Dragon-treasure ranking requires the service bound to its home WorldService.");

    private uint HomeZoneId(SaveData data, ulong accountId) => IsRankActivated(data)
        ? RequireOwnerWorlds().ZoneId : _ownerWorlds?.ZoneId ?? CrossRoleKey.Decode(accountId).ZoneId;

    private ZoneRegistry RequireZoneRegistry() => RequireOwnerWorlds().TryResolveZoneRegistry()
        ?? throw new InvalidDataException("Dragon-treasure ranking requires the home world's activated ZoneRegistry.");

    private sealed record RankCandidate(
        ulong CrossPlayerId,
        uint ZoneId,
        string ZoneName,
        string PlayerName,
        uint Level,
        uint AvatarId,
        uint AvatarFrameId,
        ulong CombatPower,
        ulong Score,
        long PointsReachedAtMs,
        bool HighRankEligible);

    private List<RankCandidate> CollectZoneCandidates(SaveData zoneData, uint zoneId, string zoneName, string windowId)
    {
        var list = new List<RankCandidate>();
        var hallTop50 = EliteRankPowerGate.TopPowerAccounts(zoneData);
        ILookup<ulong, DragonTreasureReceipt>? legacyDraws = null;
        foreach (var account in zoneData.Accounts)
        {
            if (account.World is null || account.DragonTreasure is null) continue;
            var wState = FindSavedWindow(account.DragonTreasure, windowId);
            if (wState is null || wState.Points == 0) continue;

            var world = WorldService.ReadSavedWorld(account);
            var profile = world.Profile.Baseline;
            if (profile.Role.Level < _catalog.MinimumPlayerLevel || profile.VipLevel < _catalog.MinimumVipLevel)
                continue;

            var reachedAt = wState.PointsReachedAtMs ?? LegacyDrawTimestamp(account.AccountId) ?? wState.LastUpdatedAtMs;
            var highEligible = wState.Points >= DragonTreasureWireSchema.HighRankThreshold &&
                (wState.HighRankEntered || hallTop50.Contains(account.AccountId));

            list.Add(new RankCandidate(
                account.AccountId,
                zoneId,
                zoneName,
                profile.Role.Name,
                profile.Role.Level,
                profile.Role.AvatarId,
                profile.VipLevel,
                world.Formation.Baseline.CombatPower,
                wState.Points,
                reachedAt,
                highEligible));
        }
        return list;

        long? LegacyDrawTimestamp(ulong accountId)
        {
            legacyDraws ??= zoneData.Operations.Values.Select(op => op.DragonTreasureReceipt).OfType<DragonTreasureReceipt>()
                .Where(receipt => receipt.WindowId == windowId).ToLookup(receipt => receipt.AccountId);
            return ResolveLegacyLastDrawTimestamp(legacyDraws[accountId]);
        }
    }

    private static DragonTreasureFrozenRow[] RankTop100(IEnumerable<RankCandidate> candidates) =>
        candidates
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.PointsReachedAtMs)
            .ThenBy(c => c.ZoneId)
            .ThenBy(c => c.CrossPlayerId)
            .Take(DragonTreasureWireSchema.MaxRankRows)
            .Select((c, idx) => new DragonTreasureFrozenRow(
                checked((uint)(idx + 1)),
                c.CrossPlayerId,
                c.ZoneId,
                c.ZoneName,
                c.PlayerName,
                c.Level,
                c.AvatarId,
                c.AvatarFrameId,
                c.CombatPower,
                c.Score,
                c.PointsReachedAtMs))
            .ToArray();

    private DragonTreasureRankRow ToProtoRankRow(DragonTreasureFrozenRow row, DragonTreasureRankScope scope, uint titleId)
    {
        var proto = new DragonTreasureRankRow
        {
            Rank = row.Rank,
            PlayerId = row.CrossPlayerId,
            ZoneId = row.ZoneId,
            PlayerName = row.PlayerName,
            Level = row.Level,
            AvatarId = row.AvatarId,
            AvatarFrameId = row.AvatarFrameId,
            CombatPower = row.CombatPower,
            Score = row.Score
        };
        if (row.Rank is >= 1 and <= 100)
        {
            var tier = RequireRankTier(_catalog, row.Rank);
            var rewards = scope == DragonTreasureRankScope.High ? tier.HighRewards : tier.NormalRewards;
            proto.Rewards.AddRange(rewards.Select(r => r.Clone()));
        }
        RankingTitleProtocol.Bind(proto, titleId);
        return proto;
    }

    private static DragonTreasureRankTierConfig RequireRankTier(DragonTreasureCatalog catalog, uint rank) =>
        catalog.RankRewards.Single(t => rank >= t.MinimumRank && rank <= t.MaximumRank);

    private static ResourceRewardSummary[] MergeSummaries(IEnumerable<DragonTreasureReward> rewards)
    {
        var order = new List<(uint Type, uint DefId)>();
        var totals = new Dictionary<(uint Type, uint DefId), ulong>();
        foreach (var r in rewards)
        {
            var k = (r.RewardType, r.DefinitionId);
            if (!totals.TryGetValue(k, out var existing))
            {
                order.Add(k);
                totals[k] = r.Quantity;
            }
            else
            {
                totals[k] = checked(existing + r.Quantity);
            }
        }
        return order.Select(k => new ResourceRewardSummary
        {
            RewardType = k.Type,
            DefinitionId = k.DefId,
            Quantity = totals[k]
        }).ToArray();
    }

    private sealed record SavedWindowView(ulong Points, long? PointsReachedAtMs, long LastUpdatedAtMs, bool HighRankEntered);

    private static SavedWindowView? FindSavedWindow(DragonTreasureAccountState? state, string windowId)
    {
        if (state is null) return null;
        if (string.Equals(state.Current.WindowId, windowId, StringComparison.Ordinal))
            return new SavedWindowView(state.Current.Points, state.Current.PointsReachedAtMs, state.Current.LastUpdatedAtMs, state.Current.HighRankEntered);
        var arch = state.ArchivedWindows.SingleOrDefault(a => string.Equals(a.WindowId, windowId, StringComparison.Ordinal));
        return arch is null ? null : new SavedWindowView(arch.Points, arch.PointsReachedAtMs, arch.LastUpdatedAtMs, arch.HighRankEntered);
    }

    private static long? ResolveLegacyLastDrawTimestamp(IEnumerable<DragonTreasureReceipt> receipts)
    {
        long? maxAt = null;
        foreach (var r in receipts)
        {
            var parsed = DragonTreasureProtocol.ReadRequest(r.Request);
            if (parsed.Action is DragonTreasureAction.DrawOne or DragonTreasureAction.DrawTen)
                maxAt = maxAt is null ? r.CommittedAtMs : Math.Max(maxAt.Value, r.CommittedAtMs);
        }
        return maxAt;
    }

    public static string RankOperationKey(ulong accountId, ByteString opId) =>
        string.Create(CultureInfo.InvariantCulture, $"{accountId}/197/{Convert.ToHexString(opId.Span)}");

    public static void ValidateRankOperationSource(OperationRecord operation)
    {
        var receipt = operation.DragonTreasureRankReceipt;
        if (receipt is null)
        {
            if (operation.ReceiptFormat == RankVersion)
                throw new InvalidDataException("Dragon-treasure 197 receipt format is set without its canonical receipt payload.");
            return;
        }
        if (operation.ReceiptFormat != RankVersion || receipt.Version != RankVersion ||
            receipt.SourceSha256 != DragonTreasureCatalog.SourceSha256 ||
            receipt.ZoneId == 0 ||
            receipt.FrozenWindowSha256 is not { Length: 64 } ||
            (receipt.NormalRank == 0 && receipt.HighRank == 0) ||
            receipt.NormalRank > 100 || receipt.HighRank > 100 ||
            receipt.Request is not { Length: > 0 } || receipt.Response is not { Length: > 0 } ||
            receipt.BeforeAccount is not { Length: > 0 } || receipt.AfterAccount is not { Length: > 0 } ||
            receipt.BeforeReceiptCount < 0 || receipt.BeforeReceiptSha256 is not { Length: 64 })
            throw new InvalidDataException("Dragon-treasure 197 rank receipt source, version, or structural fields are invalid.");
    }

    public static void ValidateRankCommitted(OperationRecord operation, ByteString operationId, uint command) =>
        ValidateRankCommittedPredecessor(operation,operationId,command);

    private static AccountRecord ValidateRankCommittedPredecessor(OperationRecord operation,ByteString operationId,uint command,
        ParsedDragonTreasureRankClaimRequest? checkedRequest=null,DragonTreasureSuccessor? checkedAfter=null)
    {
        ValidateRankOperationSource(operation);
        var receipt = operation.DragonTreasureRankReceipt
            ?? throw new InvalidDataException("Dragon-treasure 197 command lacks its canonical receipt.");
        if (command != ClaimRankCommand)
            throw new InvalidDataException("Dragon-treasure rank receipt is bound to a non-197 command.");

        ParsedDragonTreasureRankClaimRequest parsed;
        try { parsed = checkedRequest ?? DragonTreasureProtocol.ReadClaimRankRequest(receipt.Request); }
        catch (CommandRejectedException error)
        { throw new InvalidDataException("Committed dragon-treasure 197 request wire is non-canonical: " + error.Message, error); }

        var response = ClaimDragonTreasureRankResponse.Parser.ParseFrom(receipt.Response);
        var mutation = response.Mutation ?? throw new InvalidDataException("Committed dragon-treasure 197 response lacks Mutation.");
        var before = DeserializeAccount(receipt.BeforeAccount);
        var after = CommittedSuccessor(receipt.AfterAccount,checkedAfter);

        if (!parsed.OpId.Equals(operationId) ||
            parsed.WindowId != receipt.WindowId ||
            operation.RequestSha256 != FormationReceiptPolicy.Hash(receipt.Request) ||
            !operation.Response.AsSpan().SequenceEqual(receipt.Response) ||
            operation.CommittedAtMs != receipt.CommittedAtMs ||
            receipt.CommittedAtMs <= 0 ||
            before.AccountId != receipt.AccountId ||
            after.AccountId != receipt.AccountId ||
            mutation.Replayed ||
            mutation.State is null ||
            mutation.State.NormalRankClaimable ||
            mutation.State.HighRankClaimable ||
            after.Sequence != (before.DragonTreasure?.Sequence ?? 0) + 1)
            throw new InvalidDataException("Committed dragon-treasure 197 receipt failed op_id, window_id, state, or sequence verification.");
        return before;
    }

    private sealed class DragonAuditPrefixes(FormationReceiptAuthority? authority, LegacyFormationReceipt[] rows)
    {
        private sealed record Proof(LegacyFormationReceipt[] OrderedRows, FrozenDictionary<int, string> ExactHashes);
        private sealed class Slot { internal Proof? Value; }
        private static readonly ConditionalWeakTable<FormationReceiptAuthority, Slot> VerifiedAuthorities = new();

        // Large archives still use the existing digest path rather than retaining an unbounded encoded copy.
        private const int ByteBudget = 1024 * 1024;
        private readonly ArrayBufferWriter<byte> bytes = new();
        private readonly List<int> ends = [];
        private readonly Dictionary<int, string> checkedHashes = [];
        private readonly Proof? prior = PriorProof(authority);
        private int shared = -1;
        private int largestChecked;
        private bool computed;
        private bool capped;

        private static Proof? PriorProof(FormationReceiptAuthority? authority) =>
            authority is not null && VerifiedAuthorities.TryGetValue(authority, out var slot)
                ? Volatile.Read(ref slot.Value) : null;

        public string GetHash(int count)
        {
            if (checkedHashes.TryGetValue(count, out var cached)) return cached;
            largestChecked = Math.Max(largestChecked, count);
            // Equal counts alone prove nothing. A post-audit hash is reusable only under the same
            // authority object and when every row of the ordered input for that exact count agrees.
            if (prior is not null)
            {
                if (shared < 0)
                {
                    shared = 0;
                    var end = Math.Min(prior.OrderedRows.Length, rows.Length);
                    while (shared < end && prior.OrderedRows[shared] == rows[shared]) shared++;
                }
                if (count <= shared && prior.ExactHashes.TryGetValue(count, out var verified))
                {
                    checkedHashes.Add(count, verified);
                    return verified;
                }
            }
            computed = true;
            var digest = ComputeHash(count);
            checkedHashes.Add(count, digest);
            return digest;
        }

        public void RememberSuccessfulReplay()
        {
            if (authority is null || !computed) return;
            var slot = VerifiedAuthorities.GetValue(authority, static _ => new Slot());
            Volatile.Write(ref slot.Value, new Proof(rows[..largestChecked], checkedHashes.ToFrozenDictionary()));
        }

        private string ComputeHash(int count)
        {
            if (ends.Count == 0) { bytes.Write("["u8); ends.Add(bytes.WrittenCount); }
            while (ends.Count <= count && !capped)
            {
                var index = ends.Count - 1;
                var row = JsonSerializer.SerializeToUtf8Bytes(rows[index]);
                if (row.Length > ByteBudget - bytes.WrittenCount - 1) { capped = true; break; }
                if (index != 0) bytes.Write(","u8);
                bytes.Write(row);
                ends.Add(bytes.WrittenCount);
            }
            if (ends.Count <= count) return FormationReceiptPolicy.RegistryHash(rows[..count]);
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            digest.AppendData(bytes.WrittenSpan[..ends[count]]);
            digest.AppendData("]"u8);
            return Convert.ToHexString(digest.GetHashAndReset());
        }
    }

    private sealed record DragonTreasureSuccessor(ulong AccountId, DragonTreasureSequence? DragonTreasure);
    private sealed record DragonTreasureSequence(ulong Sequence);

    private static (ulong AccountId,ulong? Sequence) CommittedSuccessor(byte[] bytes,DragonTreasureSuccessor? probed)
    {
        // Only a source replay may supply the header it used for sorting: the reducer still closes against every original byte.
        if(probed is not null)return (probed.AccountId,probed.DragonTreasure?.Sequence);
        var account=DeserializeAccount(bytes);
        return (account.AccountId,account.DragonTreasure?.Sequence);
    }

    private static IEnumerable<(ulong Owner, KeyValuePair<string, OperationRecord> Operation)> DragonTreasureOperations(SaveData data)
    {
        foreach (var pair in data.Operations)
        {
            var personal = pair.Value.DragonTreasureReceipt?.AccountId;
            if (personal is { } owner) yield return (owner, pair);
            if (pair.Value.DragonTreasureRankReceipt?.AccountId is { } rankOwner && rankOwner != personal)
                yield return (rankOwner, pair);
        }
    }

    internal void ValidateZoneSourceReceipts(SaveData data, uint zoneId, CrossSaveData? crossData)
    {
        ValidateShape(data);
        DragonTreasureRankMigration.ValidateState(data);
        var audit = data.FormationReceiptAudit;
        var prefixes = audit is null ? null : new DragonAuditPrefixes(data.FormationReceiptAuthority, audit.CurrentReceipts);
        var operationsByOwner = DragonTreasureOperations(data).ToLookup(row => row.Owner, row => row.Operation);

        foreach (var account in data.Accounts)
        {
            DragonTreasureAccountState? previousState = null;

            var chain = operationsByOwner[account.AccountId]
                .Select(pair =>
                {
                    var afterBytes = pair.Value.DragonTreasureReceipt?.AfterAccount ?? pair.Value.DragonTreasureRankReceipt!.AfterAccount;
                    var cursor = JsonSerializer.Deserialize<DragonTreasureSuccessor>(afterBytes)
                        ?? throw new InvalidDataException("Dragon-treasure serialized account snapshot is null.");
                    return (pair.Key, Operation: pair.Value, Successor: cursor, Sequence: cursor.DragonTreasure?.Sequence ??
                        throw new InvalidDataException("Dragon-treasure serialized successor has no actual sequence."));
                })
                .OrderBy(row => row.Sequence)
                .ToArray();

            foreach (var row in chain)
            {
                if (row.Operation.DragonTreasureReceipt is { } r195)
                {
                    var parsed = DragonTreasureProtocol.ReadRequest(r195.Request);
                    var beforeClone=ValidateCommittedPredecessor(row.Operation,parsed.OpId,ExecuteCommand,parsed,row.Successor);
                    if (row.Key != OperationKey(account.AccountId, parsed.OpId))
                        throw new InvalidDataException("Dragon-treasure operation key does not match receipt account/op_id.");

                    if (audit is not null &&
                        (r195.BeforeReceiptCount >= audit.CurrentReceipts.Length ||
                         audit.CurrentReceipts[r195.BeforeReceiptCount].OperationKey != row.Key ||
                         prefixes!.GetHash(r195.BeforeReceiptCount) != r195.BeforeReceiptSha256))
                        throw new InvalidDataException("Dragon-treasure receipt prefix hash or append position in FormationReceiptAudit was altered.");

                    if (!SameJson(previousState, beforeClone.DragonTreasure))
                        throw new InvalidDataException("Dragon-treasure per-account receipt chain has a gap, reorder, or modified state.");

                    var tapeIndex = 0;
                    int ReplaySample(string kind, int step, int upper)
                    {
                        if (tapeIndex >= r195.Samples.Length)
                            throw new InvalidDataException("Dragon-treasure source replay exhausted recorded RNG samples.");
                        var item = r195.Samples[tapeIndex++];
                        if (item.Kind != kind || item.Step != step || item.UpperBound != upper || item.Value < 0 || item.Value >= upper)
                            throw new InvalidDataException("Dragon-treasure recorded RNG sample disagrees with expected kind, step, or upper bound.");
                        return item.Value;
                    }

                    var rankStamped = r195.RankRuleVersion == RankVersion;
                    var replayedResponse = Reduce(
                        beforeClone,
                        parsed,
                        DateTimeOffset.FromUnixTimeMilliseconds(r195.CommittedAtMs),
                        DragonTreasureCatalog.ForFrozenReceipt(r195.Version, r195.SourceSha256),
                        _rewards.Value,
                        ReplaySample,
                        out var replayedCost,
                        trackRankTimestamp: rankStamped,
                        normalRankClaimable: r195.ReturnedNormalRankClaimable,
                        highRankClaimable: r195.ReturnedHighRankClaimable,
                        allowHighRankEntry: r195.HighRankEntryAllowed);

                    if (tapeIndex != r195.Samples.Length ||
                        replayedCost != r195.DiamondCost ||
                        !replayedResponse.ToByteArray().AsSpan().SequenceEqual(r195.Response) ||
                        !SerializeAccount(beforeClone).AsSpan().SequenceEqual(r195.AfterAccount))
                        throw new InvalidDataException("Dragon-treasure source replay did not reproduce exact response, cost, currency 91, or post-account bytes.");

                    previousState = beforeClone.DragonTreasure;
                }
                else
                {
                    var r197 = row.Operation.DragonTreasureRankReceipt!;
                    var parsed = DragonTreasureProtocol.ReadClaimRankRequest(r197.Request);
                    var beforeClone=ValidateRankCommittedPredecessor(row.Operation,parsed.OpId,ClaimRankCommand,parsed,row.Successor);
                    if (row.Key != RankOperationKey(account.AccountId, parsed.OpId) || r197.ZoneId != zoneId)
                        throw new InvalidDataException("Dragon-treasure 197 operation key or zoneId mismatch.");

                    if (audit is not null &&
                        (r197.BeforeReceiptCount >= audit.CurrentReceipts.Length ||
                         audit.CurrentReceipts[r197.BeforeReceiptCount].OperationKey != row.Key ||
                         prefixes!.GetHash(r197.BeforeReceiptCount) != r197.BeforeReceiptSha256))
                        throw new InvalidDataException("Dragon-treasure 197 receipt prefix hash or append position was altered.");

                    if (crossData?.DragonTreasureFrozenWindows is null ||
                        !crossData.DragonTreasureFrozenWindows.TryGetValue(r197.WindowId, out var frozen) ||
                        frozen.SnapshotSha256 != r197.FrozenWindowSha256)
                        throw new InvalidDataException($"Dragon-treasure 197 receipt {row.Key} references missing or altered frozen settlement snapshot.");

                    if (!SameJson(previousState, beforeClone.DragonTreasure))
                        throw new InvalidDataException("Dragon-treasure per-account 197 receipt chain has a gap, reorder, or modified state.");

                    var claimTime = DateTimeOffset.FromUnixTimeMilliseconds(r197.CommittedAtMs);
                    var claimWindow = _catalog.ResolveWindow(claimTime);
                    var replayedResponse = ReduceRankClaim(
                        beforeClone,
                        zoneId,
                        parsed,
                        claimWindow,
                        frozen,
                        claimTime,
                        _catalog,
                        _rewards.Value,
                        out var replayedNormalRank,
                        out var replayedHighRank);

                    if (replayedNormalRank != r197.NormalRank ||
                        replayedHighRank != r197.HighRank ||
                        !replayedResponse.ToByteArray().AsSpan().SequenceEqual(r197.Response) ||
                        !SerializeAccount(beforeClone).AsSpan().SequenceEqual(r197.AfterAccount))
                        throw new InvalidDataException("Dragon-treasure 197 source replay did not reproduce exact ranks, rewards, wallet 91, or post-account bytes.");

                    previousState = beforeClone.DragonTreasure;
                }
            }

            if (!SameJson(previousState, account.DragonTreasure))
                throw new InvalidDataException($"Account {account.AccountId} current dragon-treasure state is not backed by its complete signed 195/197 receipt chain.");
        }
        prefixes?.RememberSuccessfulReplay();
    }
}
