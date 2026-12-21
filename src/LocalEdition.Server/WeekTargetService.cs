using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Profile.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class WeekTargetService
{
    public const string Version = WeekTargetCatalog.Version;
    public const uint DefinitionId = WeekTargetCatalog.ActivityDefinitionId;
    public const ulong ActivityId = WeekTargetCatalog.ActivityId;
    public const string MailTitlePrefix = "七日目标·";
    public const string MailTitleSuffix = "奖励";

    private readonly LocalStore _store;
    private readonly TimeProvider _clock;
    private readonly string _catalogRoot;
    private readonly WeekTargetCatalog _catalog;
    private readonly WeekTargetScoreCalculator _calculator;
    private readonly Lazy<AcquisitionRewards> _rewards;
    private readonly Lazy<HeroGrowth> _growth;
    private readonly object _settlementGate = new();
    private WorldService? _ownerWorlds;

    public WeekTargetCatalog Catalog => _catalog;
    public WeekTargetScoreCalculator Calculator => _calculator;

    public WeekTargetService(LocalStore store, TimeProvider clock, string catalogRoot, WeekTargetCatalog? catalogOverride = null)
    {
        _store = store;
        _clock = clock;
        _catalogRoot = catalogRoot;
        _catalog = catalogOverride ?? WeekTargetCatalog.LoadFromDirectory(catalogRoot);
        _calculator = new WeekTargetScoreCalculator(_catalog, catalogRoot);
        _rewards = new Lazy<AcquisitionRewards>(() => new AcquisitionRewards(catalogRoot));
        _growth = new Lazy<HeroGrowth>(() => new HeroGrowth(
            Path.Combine(catalogRoot, "formation-catalog.json"),
            Path.Combine(catalogRoot, "partner-development-catalog.json")));
    }

    internal void BindOwnerWorlds(WorldService ownerWorlds)
    {
        if (Interlocked.CompareExchange(ref _ownerWorlds, ownerWorlds, null) is { } prior && !ReferenceEquals(prior, ownerWorlds))
            throw new InvalidOperationException("WeekTarget service already belongs to another home world.");
    }

    public static bool IsReceipt(OperationRecord operation) =>
        operation.WeekTargetRuleVersion is not null ||
        operation.WeekTargetSourceSha256 is not null ||
        operation.WeekTargetBoxClaim is not null;

    public static bool IsBoxClaimed(uint mask, uint boxId) =>
        boxId is >= 1 and <= WeekTargetCatalog.BoxesPerTheme && (mask & (1u << checked((int)boxId - 1))) != 0;

    public static string MailTitleForTheme(WeekTargetThemeRule theme) =>
        $"{MailTitlePrefix}{theme.Name}{MailTitleSuffix}";

    public static bool IsWeekTargetMailTitle(string? title) =>
        !string.IsNullOrWhiteSpace(title) &&
        title.StartsWith(MailTitlePrefix, StringComparison.Ordinal) &&
        title.EndsWith(MailTitleSuffix, StringComparison.Ordinal);

    public static void ValidateDetailWire(GetHomeActivityDetailRequest request, ReadOnlySpan<byte> wire)
    {
        if (request.ActivityId != ActivityId) return;
        var canonical = new GetHomeActivityDetailRequest { ActivityId = ActivityId, WindowId = request.WindowId }.ToByteArray();
        if (!wire.SequenceEqual(canonical))
            throw Reject(ResultCode.BadPayload, "七日目标 154 请求不符合原生规范参数。");
    }

    public static void ValidateActionWire(ExecuteActivityActionRequest request, ReadOnlySpan<byte> wire)
    {
        if (request.ActivityId != ActivityId) return;
        if (request.ActionKind != ActivityActionKind.ClaimWeekTargetBox)
            throw Reject(ResultCode.UnsupportedCommand, "七日目标仅支持领取保底宝箱动作。");
        var canonical = CanonicalClaimRequest(request.OpId, request.WindowId, request.ActionId, request.TargetType).ToByteArray();
        if (!wire.SequenceEqual(canonical))
            throw Reject(ResultCode.BadPayload, "七日目标 179 领箱请求不符合原生规范参数。");
    }

    internal static ExecuteActivityActionRequest CanonicalClaimRequest(ByteString opId, uint windowId, uint boxId, uint typeId) => new()
    {
        OpId = opId,
        ActivityId = ActivityId,
        WindowId = windowId,
        ActionKind = ActivityActionKind.ClaimWeekTargetBox,
        ActionId = boxId,
        TargetType = typeId,
        Quantity = 1u
    };

    public void RefreshHome(AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        var window = _catalog.ResolveWindow(now);
        var partners = account.PartnerState is { Length: > 0 }
            ? GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState)
            : null;
        var score = _calculator.Calculate(world, partners, window.TypeId).Score;
        var claimedMask = account.WeekTarget?.GetClaimedMask(window.WindowId) ?? 0u;
        var redDot = _catalog.Boxes(window.TypeId).Any(box => !IsBoxClaimed(claimedMask, box.BoxId) && score >= box.Threshold);

        var home = world.Home.Baseline;
        var entry = home.Activities.SingleOrDefault(row => row.DefinitionId == DefinitionId);
        if (entry is not null && entry.ActivityId != ActivityId)
            throw new InvalidDataException("Original Home definition 5 is owned by another activity.");
        if (entry is null)
        {
            entry = new ActivityEntry { DefinitionId = DefinitionId, ActivityId = ActivityId };
            home.Activities.Add(entry);
        }
        entry.WindowId = window.WindowId;
        entry.RedDot = redDot;

        var nowMs = checked((ulong)now.ToUnixTimeMilliseconds());
        if (home.NextBoundaryMs <= nowMs || home.NextBoundaryMs > window.EndsAtMs)
            home.NextBoundaryMs = window.EndsAtMs;
    }

    public GetHomeActivityDetailResponse GetDetail(ulong accountId, GetHomeActivityDetailRequest request)
    {
        if (request.ActivityId != ActivityId)
            throw Reject(ResultCode.ActivityUnavailable, "七日目标活动标识不匹配。");

        SettleIfDue();

        var now = _clock.GetUtcNow();
        var currentWindow = _catalog.ResolveWindow(now);
        var registry = _catalog.Policy.Scope == WeekTargetScope.CrossZone ? _ownerWorlds?.TryResolveZoneRegistry() : null;
        var callerZoneId = _ownerWorlds?.ZoneId ?? 1u;

        if (request.WindowId != 0 && request.WindowId != currentWindow.WindowId)
        {
            var frozen = TryReadFrozenWindow(request.WindowId, registry);
            if (frozen is null)
                throw Reject(ResultCode.ActivityUnavailable, "请求的七日目标期号无效或尚未开启。");
            return BuildFrozenDetailResponse(accountId, callerZoneId, frozen);
        }

        var candidates = CollectLiveCandidates(registry, callerZoneId, currentWindow.WindowId, currentWindow.TypeId, accountId, out var callerCandidate, out var callerClaimedMask);
        if (callerCandidate is null)
            throw Reject(ResultCode.RoleRequired, "七日目标需要先创建角色。");

        var minVip = _catalog.Policy.MinimumVipLevel;
        var ranked = RankCandidates(candidates, minVip);
        var rankedSelf = ranked.SingleOrDefault(row => row.ZoneId == callerZoneId && row.PlayerId == accountId);
        var theme = _catalog.Theme(currentWindow.TypeId);

        var typeDetail = new WeekTargetTypeDetail
        {
            TypeId = currentWindow.TypeId,
            Name = theme.Name,
            Score = callerCandidate.Score,
            MyRank = rankedSelf?.Rank ?? 0u,
            MinimumVipLevel = minVip,
            Eligible = callerCandidate.VipLevel >= minVip
        };

        foreach (var box in _catalog.Boxes(currentWindow.TypeId))
        {
            var claimed = IsBoxClaimed(callerClaimedMask, box.BoxId);
            var boxRow = new WeekTargetBoxRow
            {
                BoxId = box.BoxId,
                Threshold = box.Threshold,
                Claimed = claimed,
                Claimable = !claimed && callerCandidate.Score >= box.Threshold
            };
            boxRow.Rewards.AddRange(box.Rewards.Select(r => r.ToConfigured()));
            typeDetail.Boxes.Add(boxRow);
        }

        foreach (var tier in _catalog.RankTiers(currentWindow.TypeId))
        {
            var tierRow = new WeekTargetRankTierRow
            {
                TierId = tier.TierId,
                MinRank = tier.MinRank,
                MaxRank = tier.MaxRank
            };
            tierRow.Rewards.AddRange(tier.Rewards.Select(r => r.ToConfigured()));
            typeDetail.RankRewards.Add(tierRow);
        }

        foreach (var row in ranked)
            typeDetail.Players.Add(ToProtoPlayer(row));

        var detail = new WeekTargetDetail
        {
            ActivityId = ActivityId,
            WindowId = currentWindow.WindowId,
            StartsAtMs = currentWindow.StartsAtMs,
            EndsAtMs = currentWindow.EndsAtMs,
            RefreshAtMs = currentWindow.EndsAtMs
        };
        detail.Types_.Add(typeDetail);
        return new GetHomeActivityDetailResponse { WeekTarget = detail };
    }

    public ExecuteActivityActionResponse Execute(ulong accountId, ExecuteActivityActionRequest request)
    {
        if (request.ActivityId != ActivityId || request.ActionKind != ActivityActionKind.ClaimWeekTargetBox)
            throw Reject(ResultCode.UnsupportedCommand, "活动动作与七日目标不符。");
        if (request.OpId.Length != 16 ||
            request.WindowId == 0 ||
            request.ActionId is < 1 or > WeekTargetCatalog.BoxesPerTheme ||
            request.TargetType is < 1 or > WeekTargetCatalog.ThemeCount ||
            request.Quantity != 1 ||
            request.Choice != 0 ||
            request.RuleId.Length != 0)
            throw Reject(ResultCode.BadPayload, "七日目标领取宝箱参数无效。");

        SettleIfDue();

        var key = FormattableString.Invariant($"{accountId}/{(uint)CommandId.ExecuteActivityAction}/{Convert.ToHexString(request.OpId.Span)}");
        var requestHash = FormationReceiptPolicy.Hash(request.ToByteArray());

        return _store.Commit(data =>
        {
            var now = _clock.GetUtcNow();
            var nowMs = now.ToUnixTimeMilliseconds();
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.Settle(world, now);

            if (data.Operations.TryGetValue(key, out var saved))
            {
                if (saved.RequestSha256 != requestHash)
                    throw Reject(ResultCode.RequestConflict, "操作编号已用于其他活动参数。");
                ValidateOperationSource(saved, key, (ushort)CommandId.ExecuteActivityAction);
                var replay = ExecuteActivityActionResponse.Parser.ParseFrom(saved.Response);
                _rewards.Value.Reconcile(replay.Grant, world);
                RefreshHome(account, world, now);
                account.World = world.ToByteArray();
                replay.Replayed = true;
                return replay;
            }

            var currentWindow = _catalog.ResolveWindow(now);
            if (request.WindowId != currentWindow.WindowId)
                throw Reject(ResultCode.ActivityUnavailable, "七日目标活动期号已变更，请重新打开页面刷新。");
            if (request.TargetType != currentWindow.TypeId)
                throw Reject(ResultCode.ActivityUnavailable, "请求的七日目标主题不是本期激活主题。");

            if (data.WeekTarget is null)
            {
                data.WeekTarget = NewWorldState(currentWindow, nowMs);
            }
            else if (data.WeekTarget.TrackedWindowId == currentWindow.WindowId && nowMs > data.WeekTarget.LastObservedAtMs)
            {
                data.WeekTarget.LastObservedAtMs = nowMs;
            }

            var partners = account.PartnerState is { Length: > 0 }
                ? GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState)
                : null;
            var score = _calculator.Calculate(world, partners, currentWindow.TypeId).Score;
            var box = _catalog.Boxes(currentWindow.TypeId).Single(b => b.BoxId == request.ActionId);
            var claimedBefore = account.WeekTarget?.GetClaimedMask(currentWindow.WindowId) ?? 0u;
            if (IsBoxClaimed(claimedBefore, box.BoxId))
                throw Reject(ResultCode.ActivityUnavailable, "该保底宝箱已领取，不能重复领取。");
            if (score < box.Threshold)
                throw Reject(ResultCode.ActivityUnavailable, $"当前评分 {score} 未达到保底宝箱要求 {box.Threshold}，不可越档领取。");

            var rewards = box.Rewards.Select(r => r.ToSummary()).ToArray();
            _rewards.Value.Validate(rewards);
            var grant = _rewards.Value.Grant(account, world, now, rewards);

            var claimedAfter = claimedBefore | (1u << checked((int)box.BoxId - 1));
            account.WeekTarget ??= new WeekTargetAccountState();
            account.WeekTarget.ClaimedBoxMasksByWindow[currentWindow.WindowId] = claimedAfter;

            RefreshHome(account, world, now);
            account.World = world.ToByteArray();

            var response = new ExecuteActivityActionResponse
            {
                OpId = request.OpId,
                ActivityId = ActivityId,
                WindowId = currentWindow.WindowId,
                ActionKind = ActivityActionKind.ClaimWeekTargetBox,
                ActionId = box.BoxId,
                TargetType = currentWindow.TypeId,
                ActionCount = 1u,
                Grant = grant
            };

            var fact = new WeekTargetBoxClaimFact(
                currentWindow.WindowId,
                currentWindow.TypeId,
                box.BoxId,
                box.Threshold,
                score,
                claimedBefore,
                claimedAfter);

            var operation = new OperationRecord
            {
                RequestSha256 = requestHash,
                Response = response.ToByteArray(),
                CommittedAtMs = nowMs,
                ResourceRuleVersion = BanxiaResourceCatalog.Version,
                ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256,
                WeekTargetRuleVersion = Version,
                WeekTargetSourceSha256 = WeekTargetCatalog.SourceSha256,
                WeekTargetBoxClaim = fact
            };
            ValidateOperationSource(operation, key, (ushort)CommandId.ExecuteActivityAction);
            data.Operations.Add(key, operation);
            return response;
        });
    }

    public void SettleIfDue()
    {
        if (_catalog.Policy.Scope == WeekTargetScope.CrossZone && _ownerWorlds?.TryResolveZoneRegistry() is { } registry)
        {
            SettleCrossNow(registry);
            return;
        }
        SettleNow();
    }

    public bool SettleNow()
    {
        lock (_settlementGate)
        {
            if (!_store.ReadSettlementDecision(data => NeedsLocalInitOrSettlement(data, _clock.GetUtcNow())))
                return false;

            return _store.Commit(data =>
            {
                var now = _clock.GetUtcNow();
                var nowMs = now.ToUnixTimeMilliseconds();
                var currentWindow = _catalog.ResolveWindow(now);

                if (data.WeekTarget is null)
                {
                    if (!data.Accounts.Any(a => a.World is not null)) return false;
                    data.WeekTarget = NewWorldState(currentWindow, nowMs);
                    return true;
                }

                var state = data.WeekTarget;
                DurableClockBehindException.ThrowIfBehind("WeekTarget settlement", nowMs, state.LastObservedAtMs);
                if (nowMs < checked((long)state.TrackedEndsAtMs))
                    return false;

                var settlingWindowId = state.TrackedWindowId;
                var settlingTypeId = state.TrackedTypeId;
                var zoneId = _ownerWorlds?.ZoneId ?? 1u;

                if (!state.SettledWindows.ContainsKey(settlingWindowId))
                {
                    var candidates = CollectZoneCandidates(data, zoneId, settlingTypeId);
                    var ranked = RankCandidates(candidates, _catalog.Policy.MinimumVipLevel);
                    var frozen = BuildFrozenWindow(
                        settlingWindowId,
                        settlingTypeId,
                        WeekTargetScope.SameZone,
                        state.TrackedStartsAtMs,
                        state.TrackedEndsAtMs,
                        nowMs,
                        ranked,
                        out var mails);

                    if (_catalog.Policy.SettlementMailEnabled)
                    {
                        foreach (var (_, roleId, mail) in mails)
                            DeliverRankMailIdempotent(data, roleId, settlingWindowId, mail);
                    }

                    state.SettledWindows[settlingWindowId] = frozen;
                }

                state.TrackedWindowId = currentWindow.WindowId;
                state.TrackedTypeId = currentWindow.TypeId;
                state.TrackedStartsAtMs = currentWindow.StartsAtMs;
                state.TrackedEndsAtMs = currentWindow.EndsAtMs;
                state.LastObservedAtMs = nowMs;
                return true;
            });
        }
    }

    public bool SettleCrossNow(ZoneRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        lock (_settlementGate)
        {
            var probeNow = _clock.GetUtcNow();
            var probeNowMs = probeNow.ToUnixTimeMilliseconds();
            var probeCross = registry.CrossStore.ReadProjection(static cross => cross.WeekTarget is null
                ? (Initialized: false, LastObservedAtMs: 0L, TrackedEndsAtMs: 0UL)
                : (Initialized: true, cross.WeekTarget.LastObservedAtMs, cross.WeekTarget.TrackedEndsAtMs));

            if (probeCross.Initialized)
            {
                DurableClockBehindException.ThrowIfBehind("Cross WeekTarget settlement", probeNowMs, probeCross.LastObservedAtMs);
                if (probeNowMs < checked((long)probeCross.TrackedEndsAtMs))
                    return false;
            }
            else
            {
                var hasAnyRole = registry.Zones.Any(z => z.Store.ReadUnsettledProjection(static d => d.Accounts.Any(a => a.World is not null)));
                if (!hasAnyRole) return false;
            }

            var allZones = registry.Zones.OrderBy(z => z.Entry.ZoneId).Select(z => (z.Entry.ZoneId, z.Store)).ToArray();
            return registry.CrossStore.CommitWithZones(allZones, (workingCross, zoneDataById) =>
            {
                var now = _clock.GetUtcNow();
                var nowMs = now.ToUnixTimeMilliseconds();
                var currentWindow = _catalog.ResolveWindow(now);

                if (workingCross.WeekTarget is null)
                {
                    if (!zoneDataById.Values.Any(d => d.Accounts.Any(a => a.World is not null))) return false;
                    workingCross.WeekTarget = NewCrossState(_catalog.Policy.PolicyVersion, currentWindow, nowMs);
                    foreach (var zoneData in zoneDataById.Values)
                        SyncHomeCursor(zoneData, currentWindow, nowMs, frozenToMirror: null);
                    return true;
                }

                var state = workingCross.WeekTarget;
                DurableClockBehindException.ThrowIfBehind("Cross WeekTarget settlement", nowMs, state.LastObservedAtMs);
                if (nowMs < checked((long)state.TrackedEndsAtMs))
                    return false;

                var settlingWindowId = state.TrackedWindowId;
                var settlingTypeId = state.TrackedTypeId;
                WeekTargetFrozenWindow? newlyFrozen = null;

                if (!state.SettledWindows.TryGetValue(settlingWindowId, out var existingFrozen))
                {
                    var allCandidates = new List<CandidateRow>();
                    foreach (var (zoneId, zoneData) in zoneDataById.OrderBy(kv => kv.Key))
                        allCandidates.AddRange(CollectZoneCandidates(zoneData, zoneId, settlingTypeId));

                    var ranked = RankCandidates(allCandidates, _catalog.Policy.MinimumVipLevel);
                    newlyFrozen = BuildFrozenWindow(
                        settlingWindowId,
                        settlingTypeId,
                        WeekTargetScope.CrossZone,
                        state.TrackedStartsAtMs,
                        state.TrackedEndsAtMs,
                        nowMs,
                        ranked,
                        out var mails);

                    if (_catalog.Policy.SettlementMailEnabled)
                    {
                        foreach (var (zoneId, roleId, mail) in mails)
                        {
                            if (!zoneDataById.TryGetValue(zoneId, out var targetZoneData))
                                throw new InvalidDataException($"Cross WeekTarget settlement missing home zone {zoneId} for role {roleId}.");
                            DeliverRankMailIdempotent(targetZoneData, roleId, settlingWindowId, mail);
                        }
                    }

                    state.SettledWindows[settlingWindowId] = newlyFrozen;
                }
                else
                {
                    newlyFrozen = existingFrozen;
                }

                state.TrackedWindowId = currentWindow.WindowId;
                state.TrackedTypeId = currentWindow.TypeId;
                state.TrackedStartsAtMs = currentWindow.StartsAtMs;
                state.TrackedEndsAtMs = currentWindow.EndsAtMs;
                state.LastObservedAtMs = nowMs;

                foreach (var zoneData in zoneDataById.Values)
                    SyncHomeCursor(zoneData, currentWindow, nowMs, newlyFrozen);

                return true;
            });
        }
    }

    public static void ValidateState(SaveData data)
    {
        foreach (var account in data.Accounts)
        {
            if (account.WeekTarget is null) continue;
            if (account.World is null)
                throw new InvalidDataException($"Account {account.AccountId} carries WeekTarget state without a role.");
            var accState = account.WeekTarget;
            if (accState.Version != Version || accState.ClaimedBoxMasksByWindow is null || accState.SettledMailWindows is null)
                throw new InvalidDataException($"Account {account.AccountId} WeekTarget state has invalid header.");
            foreach (var (windowId, mask) in accState.ClaimedBoxMasksByWindow)
            {
                if (windowId == 0 || mask > 0b111u)
                    throw new InvalidDataException($"Account {account.AccountId} WeekTarget box mask {mask} for window {windowId} is out of range.");
            }
            if (accState.SettledMailWindows.Distinct().Count() != accState.SettledMailWindows.Count ||
                accState.SettledMailWindows.Any(w => w == 0))
                throw new InvalidDataException($"Account {account.AccountId} WeekTarget settled mail list has duplicate or zero window IDs.");
        }

        if (data.WeekTarget is not { } worldState) return;
        if (worldState.Version != Version ||
            worldState.SourceSha256 != WeekTargetCatalog.SourceSha256 ||
            worldState.TrackedWindowId == 0 ||
            worldState.TrackedTypeId is < 1 or > WeekTargetCatalog.ThemeCount ||
            worldState.TrackedStartsAtMs == 0 ||
            worldState.TrackedEndsAtMs <= worldState.TrackedStartsAtMs ||
            worldState.LastObservedAtMs <= 0 ||
            worldState.SettledWindows is null)
            throw new InvalidDataException("Saved WeekTarget world state header is invalid.");

        foreach (var (windowId, frozen) in worldState.SettledWindows)
            ValidateFrozenWindow(windowId, frozen);
    }

    public static void ValidateCrossState(CrossSaveData cross)
    {
        if (cross.WeekTarget is not { } state) return;
        if (state.Version != Version ||
            state.SourceSha256 != WeekTargetCatalog.SourceSha256 ||
            string.IsNullOrWhiteSpace(state.PolicyVersion) ||
            state.TrackedWindowId == 0 ||
            state.TrackedTypeId is < 1 or > WeekTargetCatalog.ThemeCount ||
            state.TrackedStartsAtMs == 0 ||
            state.TrackedEndsAtMs <= state.TrackedStartsAtMs ||
            state.LastObservedAtMs <= 0 ||
            state.SettledWindows is null)
            throw new InvalidDataException("CrossSaveData WeekTarget state header is invalid.");

        foreach (var (windowId, frozen) in state.SettledWindows)
            ValidateFrozenWindow(windowId, frozen);
    }

    public static void ValidateOperationSource(OperationRecord operation, string key, ushort command)
    {
        if (!IsReceipt(operation)) return;
        if (command != (ushort)CommandId.ExecuteActivityAction ||
            operation.ReceiptFormat is not null ||
            operation.WeekTargetRuleVersion != Version ||
            operation.WeekTargetSourceSha256 != WeekTargetCatalog.SourceSha256 ||
            operation.ResourceRuleVersion != BanxiaResourceCatalog.Version ||
            operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256 ||
            operation.WeekTargetBoxClaim is not { } fact)
            throw new InvalidDataException($"WeekTarget box claim receipt {key} has invalid header or source proof.");

        if (fact.WindowId == 0 ||
            fact.TypeId is < 1 or > WeekTargetCatalog.ThemeCount ||
            fact.BoxId is < 1 or > WeekTargetCatalog.BoxesPerTheme ||
            fact.Score < fact.Threshold ||
            fact.ClaimedMaskBefore > 0b111u ||
            fact.ClaimedMaskAfter != (fact.ClaimedMaskBefore | (1u << checked((int)fact.BoxId - 1))) ||
            (fact.ClaimedMaskBefore & (1u << checked((int)fact.BoxId - 1))) != 0)
            throw new InvalidDataException($"WeekTarget box claim receipt {key} violates box threshold or bitmask transition.");

        var response = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
        var expectedRequest = CanonicalClaimRequest(response.OpId, fact.WindowId, fact.BoxId, fact.TypeId);
        if (response.OpId.Length != 16 ||
            !key.EndsWith("/" + Convert.ToHexString(response.OpId.Span), StringComparison.Ordinal) ||
            response.ActivityId != ActivityId ||
            response.WindowId != fact.WindowId ||
            response.ActionKind != ActivityActionKind.ClaimWeekTargetBox ||
            response.ActionId != fact.BoxId ||
            response.TargetType != fact.TypeId ||
            response.ActionCount != 1u ||
            response.Replayed ||
            response.Grant is null ||
            response.Grant.Rewards.Count == 0 ||
            operation.RequestSha256 != FormationReceiptPolicy.Hash(expectedRequest.ToByteArray()))
            throw new InvalidDataException($"WeekTarget box claim receipt {key} response disagrees with canonical request.");
    }

    internal static Action<ulong, MailEntry> CreateMailVerifier(SaveData data) =>
        MailService.IndexedVerifier<(ulong Owner, ulong MailId), byte[]>(
            () => data.WeekTarget?.SettledWindows.Values
                .SelectMany(w => w.Awards)
                .ToLookup(a => (a.RoleAccountId, a.MailId), a => a.MailBytes),
            (owner, mail) => (owner, mail.MailId),
            mail => IsWeekTargetMailTitle(mail.Title),
            () => ValidateState(data),
            VerifyProtectedMail);

    private static void VerifyProtectedMail(ulong accountId, MailEntry mail, byte[]? expectedBytes)
    {
        if (expectedBytes is null || !ImmutableMailBytes(mail).AsSpan().SequenceEqual(expectedBytes))
            throw new InvalidDataException($"WeekTarget rank mail {mail.MailId} for account {accountId} differs from frozen settlement snapshot.");
    }

    private static byte[] ImmutableMailBytes(MailEntry mail)
    {
        var clone = mail.Clone();
        clone.Read = false;
        clone.Claimed = false;
        return clone.ToByteArray();
    }

    private static void ValidateFrozenWindow(uint windowId, WeekTargetFrozenWindow frozen)
    {
        if (frozen is null ||
            frozen.WindowId != windowId ||
            frozen.RuleVersion != Version ||
            frozen.SourceSha256 != WeekTargetCatalog.SourceSha256 ||
            string.IsNullOrWhiteSpace(frozen.PolicyVersion) ||
            frozen.Scope is not (WeekTargetScope.SameZone or WeekTargetScope.CrossZone) ||
            frozen.TypeId is < 1 or > WeekTargetCatalog.ThemeCount ||
            frozen.StartsAtMs == 0 ||
            frozen.EndsAtMs <= frozen.StartsAtMs ||
            frozen.FrozenAtMs < checked((long)frozen.EndsAtMs) ||
            frozen.Rows is null ||
            frozen.Awards is null ||
            frozen.Rows.Length > WeekTargetCatalog.MaxRankEntries ||
            frozen.SnapshotSha256 is not { Length: 64 } ||
            !frozen.SnapshotSha256.All(char.IsAsciiHexDigit))
            throw new InvalidDataException($"Frozen WeekTarget window {windowId} has invalid metadata.");

        for (var i = 0; i < frozen.Rows.Length; i++)
        {
            var row = frozen.Rows[i];
            if (row is null || row.Rank != i + 1 || row.ZoneId == 0 || row.PlayerId == 0 || row.Score == 0)
                throw new InvalidDataException($"Frozen WeekTarget window {windowId} has invalid ranked row at index {i}.");
        }

        var expectedSha = ComputeFrozenSnapshotSha256(
            frozen.RuleVersion,
            frozen.SourceSha256,
            frozen.PolicyVersion,
            frozen.Scope,
            frozen.WindowId,
            frozen.TypeId,
            frozen.StartsAtMs,
            frozen.EndsAtMs,
            frozen.FrozenAtMs,
            frozen.Rows,
            frozen.Awards);
        if (!string.Equals(expectedSha, frozen.SnapshotSha256, StringComparison.Ordinal))
            throw new InvalidDataException($"Frozen WeekTarget window {windowId} snapshot digest mismatch.");
    }

    private static string ComputeFrozenSnapshotSha256(
        string ruleVersion,
        string sourceSha256,
        string policyVersion,
        WeekTargetScope scope,
        uint windowId,
        uint typeId,
        ulong startsAtMs,
        ulong endsAtMs,
        long frozenAtMs,
        WeekTargetFrozenRow[] rows,
        WeekTargetFrozenAward[] awards)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            ruleVersion,
            sourceSha256,
            policyVersion,
            scope,
            windowId,
            typeId,
            startsAtMs,
            endsAtMs,
            frozenAtMs,
            rows,
            awards
        });
        return Convert.ToHexString(SHA256.HashData(payload));
    }

    private WeekTargetFrozenWindow BuildFrozenWindow(
        uint windowId,
        uint typeId,
        WeekTargetScope scope,
        ulong startsAtMs,
        ulong endsAtMs,
        long frozenAtMs,
        WeekTargetFrozenRow[] ranked,
        out List<(uint ZoneId, ulong RoleAccountId, MailEntry Mail)> mails)
    {
        var theme = _catalog.Theme(typeId);
        var awards = new List<WeekTargetFrozenAward>(ranked.Length);
        mails = new List<(uint, ulong, MailEntry)>(ranked.Length);

        foreach (var row in ranked)
        {
            var tier = _catalog.FindRankTier(typeId, row.Rank);
            if (tier is null) continue;
            var mail = BuildRankMail(windowId, theme, row, tier, endsAtMs);
            var immutableBytes = ImmutableMailBytes(mail);
            awards.Add(new WeekTargetFrozenAward(row.PlayerId, row.ZoneId, row.Rank, mail.MailId, immutableBytes));
            mails.Add((row.ZoneId, row.PlayerId, mail));
        }

        var awardArray = awards.ToArray();
        var sha = ComputeFrozenSnapshotSha256(
            Version,
            WeekTargetCatalog.SourceSha256,
            _catalog.Policy.PolicyVersion,
            scope,
            windowId,
            typeId,
            startsAtMs,
            endsAtMs,
            frozenAtMs,
            ranked,
            awardArray);

        return new WeekTargetFrozenWindow
        {
            RuleVersion = Version,
            SourceSha256 = WeekTargetCatalog.SourceSha256,
            PolicyVersion = _catalog.Policy.PolicyVersion,
            Scope = scope,
            WindowId = windowId,
            TypeId = typeId,
            StartsAtMs = startsAtMs,
            EndsAtMs = endsAtMs,
            FrozenAtMs = frozenAtMs,
            Rows = ranked,
            Awards = awardArray,
            SnapshotSha256 = sha
        };
    }

    private static MailEntry BuildRankMail(
        uint windowId,
        WeekTargetThemeRule theme,
        WeekTargetFrozenRow row,
        WeekTargetRankTierRule tier,
        ulong createdAtMs)
    {
        var mail = new MailEntry
        {
            MailId = DeterministicMailId(windowId, theme.TypeId, row.PlayerId),
            Category = MailCategory.System,
            Title = MailTitleForTheme(theme),
            Content = FormattableString.Invariant($"七日目标第 {windowId} 期「{theme.Name}」已结榜，您获得第 {row.Rank} 名（评分 {row.Score}），请查收排名奖励。"),
            CreatedAtMs = createdAtMs,
            ExpiresAtMs = BeastService.PermanentRankMailExpiryMs
        };
        foreach (var reward in tier.Rewards)
            mail.Attachments.Add(reward.ToMailAttachment());
        MailService.ValidateAppendedMail(mail);
        return mail;
    }

    public static ulong DeterministicMailId(uint windowId, uint typeId, ulong roleAccountId)
    {
        var input = Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"{Version}/{WeekTargetCatalog.SourceSha256}/{windowId}/{typeId}/{roleAccountId}"));
        var hash = SHA256.HashData(input);
        var id = BinaryPrimitives.ReadUInt64BigEndian(hash) & (ulong)long.MaxValue;
        return id != 0 ? id : throw new InvalidDataException("WeekTarget deterministic mail ID computed to zero.");
    }

    private static void DeliverRankMailIdempotent(SaveData zoneData, ulong roleAccountId, uint windowId, MailEntry mail)
    {
        var account = zoneData.Accounts.SingleOrDefault(a => a.AccountId == roleAccountId);
        if (account?.World is null) return;

        account.WeekTarget ??= new WeekTargetAccountState();
        if (account.WeekTarget.SettledMailWindows.Contains(windowId))
            return;

        var world = WorldService.ReadSavedWorld(account);
        if (!world.Mailbox.Baseline.Mails.Any(existing => existing.MailId == mail.MailId))
        {
            MailService.ValidateAppendedMail(mail);
            world.Mailbox.Baseline.Mails.Add(mail.Clone());
            MailService.ValidateMailbox(world.Mailbox);
            account.World = world.ToByteArray();
        }

        account.WeekTarget.SettledMailWindows.Add(windowId);
        account.WeekTarget.SettledMailWindows.Sort();
    }

    private static void SyncHomeCursor(SaveData zoneData, WeekTargetWindow currentWindow, long nowMs, WeekTargetFrozenWindow? frozenToMirror)
    {
        if (zoneData.WeekTarget is null)
        {
            zoneData.WeekTarget = NewWorldState(currentWindow, nowMs);
        }
        else
        {
            zoneData.WeekTarget.TrackedWindowId = currentWindow.WindowId;
            zoneData.WeekTarget.TrackedTypeId = currentWindow.TypeId;
            zoneData.WeekTarget.TrackedStartsAtMs = currentWindow.StartsAtMs;
            zoneData.WeekTarget.TrackedEndsAtMs = currentWindow.EndsAtMs;
            zoneData.WeekTarget.LastObservedAtMs = Math.Max(zoneData.WeekTarget.LastObservedAtMs, nowMs);
        }

        if (frozenToMirror is not null && !zoneData.WeekTarget.SettledWindows.ContainsKey(frozenToMirror.WindowId))
            zoneData.WeekTarget.SettledWindows[frozenToMirror.WindowId] = frozenToMirror;
    }

    private static bool NeedsLocalInitOrSettlement(SaveData data, DateTimeOffset now)
    {
        var nowMs = now.ToUnixTimeMilliseconds();
        if (data.WeekTarget is null)
            return data.Accounts.Any(a => a.World is not null);
        DurableClockBehindException.ThrowIfBehind("WeekTarget settlement", nowMs, data.WeekTarget.LastObservedAtMs);
        return nowMs >= checked((long)data.WeekTarget.TrackedEndsAtMs);
    }

    private static WeekTargetWorldState NewWorldState(WeekTargetWindow window, long nowMs) => new()
    {
        Version = Version,
        SourceSha256 = WeekTargetCatalog.SourceSha256,
        TrackedWindowId = window.WindowId,
        TrackedTypeId = window.TypeId,
        TrackedStartsAtMs = window.StartsAtMs,
        TrackedEndsAtMs = window.EndsAtMs,
        LastObservedAtMs = nowMs,
        SettledWindows = []
    };

    private static WeekTargetCrossState NewCrossState(string policyVersion, WeekTargetWindow window, long nowMs) => new()
    {
        Version = Version,
        SourceSha256 = WeekTargetCatalog.SourceSha256,
        PolicyVersion = policyVersion,
        TrackedWindowId = window.WindowId,
        TrackedTypeId = window.TypeId,
        TrackedStartsAtMs = window.StartsAtMs,
        TrackedEndsAtMs = window.EndsAtMs,
        LastObservedAtMs = nowMs,
        SettledWindows = []
    };

    private WeekTargetFrozenWindow? TryReadFrozenWindow(uint windowId, ZoneRegistry? registry)
    {
        if (registry is not null)
        {
            var crossFrozen = registry.CrossStore.ReadSection(cross =>
                cross.WeekTarget?.SettledWindows.GetValueOrDefault(windowId));
            if (crossFrozen is not null) return crossFrozen;
        }
        return _store.ReadUnsettledProjection(data =>
            data.WeekTarget?.SettledWindows.GetValueOrDefault(windowId));
    }

    private GetHomeActivityDetailResponse BuildFrozenDetailResponse(ulong accountId, uint callerZoneId, WeekTargetFrozenWindow frozen)
    {
        var (claimedMask, callerVip) = _store.ReadUnsettledProjection(data =>
        {
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            return (account.WeekTarget?.GetClaimedMask(frozen.WindowId) ?? 0u, world.Profile.Baseline.VipLevel);
        });

        var selfRow = frozen.Rows.SingleOrDefault(r => r.ZoneId == callerZoneId && r.PlayerId == accountId);
        var theme = _catalog.Theme(frozen.TypeId);
        var minVip = _catalog.Policy.MinimumVipLevel;

        var typeDetail = new WeekTargetTypeDetail
        {
            TypeId = frozen.TypeId,
            Name = theme.Name,
            Score = selfRow?.Score ?? 0UL,
            MyRank = selfRow?.Rank ?? 0u,
            MinimumVipLevel = minVip,
            Eligible = callerVip >= minVip
        };

        foreach (var box in _catalog.Boxes(frozen.TypeId))
        {
            var boxRow = new WeekTargetBoxRow
            {
                BoxId = box.BoxId,
                Threshold = box.Threshold,
                Claimed = IsBoxClaimed(claimedMask, box.BoxId),
                Claimable = false
            };
            boxRow.Rewards.AddRange(box.Rewards.Select(r => r.ToConfigured()));
            typeDetail.Boxes.Add(boxRow);
        }

        foreach (var tier in _catalog.RankTiers(frozen.TypeId))
        {
            var tierRow = new WeekTargetRankTierRow
            {
                TierId = tier.TierId,
                MinRank = tier.MinRank,
                MaxRank = tier.MaxRank
            };
            tierRow.Rewards.AddRange(tier.Rewards.Select(r => r.ToConfigured()));
            typeDetail.RankRewards.Add(tierRow);
        }

        foreach (var row in frozen.Rows)
            typeDetail.Players.Add(ToProtoPlayer(row));

        var detail = new WeekTargetDetail
        {
            ActivityId = ActivityId,
            WindowId = frozen.WindowId,
            StartsAtMs = frozen.StartsAtMs,
            EndsAtMs = frozen.EndsAtMs,
            RefreshAtMs = frozen.EndsAtMs
        };
        detail.Types_.Add(typeDetail);
        return new GetHomeActivityDetailResponse { WeekTarget = detail };
    }

    private sealed record CandidateRow(
        uint ZoneId,
        ulong PlayerId,
        string PlayerName,
        uint PlayerLevel,
        uint VipLevel,
        uint Color,
        uint AvatarId,
        uint AvatarFrameId,
        uint ModelId,
        uint ArtifactId,
        string ArtifactName,
        ulong Score,
        ulong CombatPower);

    private List<CandidateRow> CollectLiveCandidates(
        ZoneRegistry? registry,
        uint callerZoneId,
        uint windowId,
        uint typeId,
        ulong callerAccountId,
        out CandidateRow? callerCandidate,
        out uint callerClaimedMask)
    {
        callerCandidate = null;
        callerClaimedMask = 0u;
        var all = new List<CandidateRow>();

        if (registry is not null)
        {
            foreach (var zone in registry.Zones.OrderBy(z => z.Entry.ZoneId))
            {
                var zoneId = zone.Entry.ZoneId;
                var (rows, mask) = zone.Store.ReadUnsettledProjection(data =>
                {
                    var zoneRows = CollectZoneCandidates(data, zoneId, typeId);
                    uint foundMask = 0u;
                    if (zoneId == callerZoneId)
                    {
                        var acc = data.Accounts.SingleOrDefault(a => a.AccountId == callerAccountId);
                        foundMask = acc?.WeekTarget?.GetClaimedMask(windowId) ?? 0u;
                    }
                    return (zoneRows, foundMask);
                });
                all.AddRange(rows);
                if (zoneId == callerZoneId)
                {
                    callerClaimedMask = mask;
                    callerCandidate = rows.SingleOrDefault(r => r.PlayerId == callerAccountId);
                }
            }
            return all;
        }

        var (localRows, localMask) = _store.ReadUnsettledProjection(data =>
        {
            var rows = CollectZoneCandidates(data, callerZoneId, typeId);
            var acc = data.Accounts.SingleOrDefault(a => a.AccountId == callerAccountId);
            return (rows, acc?.WeekTarget?.GetClaimedMask(windowId) ?? 0u);
        });
        all.AddRange(localRows);
        callerClaimedMask = localMask;
        callerCandidate = localRows.SingleOrDefault(r => r.PlayerId == callerAccountId);
        return all;
    }

    private List<CandidateRow> CollectZoneCandidates(SaveData zoneData, uint zoneId, uint typeId)
    {
        var result = new List<CandidateRow>();
        var growth = _growth.Value;
        foreach (var account in zoneData.Accounts)
        {
            if (account.World is null) continue;
            var world = WorldService.ReadSavedWorld(account);
            var partners = account.PartnerState is { Length: > 0 }
                ? GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState)
                : null;
            var scoreResult = _calculator.Calculate(world, partners, typeId);
            var profile = world.Profile.Baseline;
            var role = profile.Role;
            var mainHero = world.Heroes
                .Where(b => b.BaselineChunk is not null)
                .SelectMany(b => b.BaselineChunk.Heroes)
                .SingleOrDefault(h => h.HeroInstanceId == 1UL);
            var appearance = mainHero is null
                ? new BattlePartnerAppearance(role.Sex == RoleSex.Female ? 2u : 1u, 3u)
                : growth.PartnerBattle.Appearance(mainHero.HeroDefinitionId, mainHero.BreakthroughLevel, mainHero.AscensionLevel, mainHero.GoldAdvanced);

            result.Add(new CandidateRow(
                zoneId,
                account.AccountId,
                role.Name,
                role.Level,
                profile.VipLevel,
                appearance.DisplayQuality,
                role.AvatarId,
                TitleService.CurrentAvatarFrameId(account),
                appearance.ModelId,
                scoreResult.ArtifactId,
                scoreResult.ArtifactName,
                scoreResult.Score,
                world.Formation.Baseline.CombatPower));
        }
        return result;
    }

    private static WeekTargetFrozenRow[] RankCandidates(IEnumerable<CandidateRow> candidates, uint minimumVipLevel)
    {
        return candidates
            .Where(c => c.VipLevel >= minimumVipLevel && c.Score > 0UL)
            .OrderByDescending(c => c.Score)
            .ThenByDescending(c => c.PlayerLevel)
            .ThenByDescending(c => c.CombatPower)
            .ThenBy(c => c.ZoneId)
            .ThenBy(c => c.PlayerId)
            .Take(WeekTargetCatalog.MaxRankEntries)
            .Select((c, idx) => new WeekTargetFrozenRow(
                checked((uint)(idx + 1)),
                c.ZoneId,
                c.PlayerId,
                c.PlayerName,
                c.PlayerLevel,
                c.VipLevel,
                c.Color,
                c.AvatarId,
                c.AvatarFrameId,
                c.ModelId,
                c.ArtifactId,
                c.ArtifactName,
                c.Score,
                c.CombatPower))
            .ToArray();
    }

    private static WeekTargetRankPlayer ToProtoPlayer(WeekTargetFrozenRow row) => new()
    {
        Rank = row.Rank,
        PlayerId = row.PlayerId,
        PlayerName = row.PlayerName,
        Score = row.Score,
        ZoneId = row.ZoneId,
        PlayerLevel = row.PlayerLevel,
        VipLevel = row.VipLevel,
        Color = row.Color,
        AvatarId = row.AvatarId,
        AvatarFrameId = row.AvatarFrameId,
        ModelId = row.ModelId,
        ArtifactId = row.ArtifactId,
        ArtifactName = row.ArtifactName
    };

    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
