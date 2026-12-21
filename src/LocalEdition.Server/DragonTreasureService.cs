using System.Globalization;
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
    public const string Version = DragonTreasureCatalog.Version;
    public const ushort GetStateCommand = DragonTreasureWireSchema.GetStateCommand;
    public const ushort ExecuteCommand = DragonTreasureWireSchema.ExecuteCommand;

    private readonly LocalStore _store;
    private readonly TimeProvider _clock;
    private readonly DragonTreasureCatalog _catalog;
    private readonly Lazy<AcquisitionRewards> _rewards;
    private readonly Func<int, int> _random;

    public DragonTreasureService(LocalStore store, TimeProvider clock, string catalogRoot, Func<int, int>? random = null)
    {
        _store = store;
        _clock = clock;
        _catalog = DragonTreasureCatalog.Shared;
        _rewards = new Lazy<AcquisitionRewards>(() => new AcquisitionRewards(catalogRoot));
        _random = random ?? RandomNumberGenerator.GetInt32;
    }

    public static bool IsReceipt(OperationRecord record) =>
        record.ReceiptFormat == Version || record.DragonTreasureReceipt is not null;

    public GetDragonTreasureStateResponse GetState(ulong accountId)
    {
        var data = _store.ReadBusiness();
        var account = RequireRoleAccount(data, accountId);
        var world = WorldService.ReadSavedWorld(account);
        var now = _clock.GetUtcNow();
        var window = _catalog.ResolveWindow(now);
        var homeZoneId = HomeZoneId(data, accountId);
        var frozen = IsRankActivated(data) && window.SettlementOpen && account.DragonTreasure?.Current.Points > 0
            ? EnsureWindowFrozen(window, now) : null;
        var (normalClaimable, highClaimable) = ResolveClaimableFlags(data, homeZoneId, accountId, account.DragonTreasure, window, frozen);
        return new GetDragonTreasureStateResponse
        {
            State = BuildState(_catalog, account.DragonTreasure, world, now, normalClaimable, highClaimable)
        };
    }

    public ExecuteDragonTreasureResponse Execute(ulong accountId, ParsedDragonTreasureRequest request)
    {
        var key = OperationKey(accountId, request.OpId);
        var requestHash = FormationReceiptPolicy.Hash(request.CanonicalWire);

        // Pre-seal frozen settlement outside _store lock when executing View/ClaimChest during SettlementOpen
        // under DT-rank-local-v1, preserving strict CrossWorldStore -> LocalStore lock ordering.
        var (rankActivated, replayExists) = _store.ReadActivityProjection(data =>
            (IsRankActivated(data), data.Operations.ContainsKey(key)));
        var preNow = _clock.GetUtcNow();
        var preWindow = _catalog.ResolveWindow(preNow);
        DragonTreasureFrozenWindow? preFrozen = null;
        if (rankActivated)
        {
            _ = RequireOwnerWorlds();
            if (preWindow.SettlementOpen)
            {
                if (replayExists)
                    preFrozen = ReadExistingFrozenWindow(preWindow.WindowId);
                else if (request.Action is (DragonTreasureAction.View or DragonTreasureAction.ClaimChest) &&
                         string.Equals(request.WindowId, preWindow.WindowId, StringComparison.Ordinal))
                    preFrozen = EnsureWindowFrozen(preWindow, preNow);
            }
        }

        return _store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var saved)) return null;
            ValidateCommitted(saved, request.OpId, ExecuteCommand);
            if (saved.RequestSha256 != requestHash)
                throw Reject(ResultCode.RequestConflict, "龙王秘宝操作号已绑定其他动作或窗口参数。");

            var now = _clock.GetUtcNow();
            if (now.ToUnixTimeMilliseconds() <= 0)
                throw new InvalidDataException("Dragon-treasure replay clock must be positive.");
            var account = RequireRoleAccount(data, accountId);
            var currentWorld = WorldService.ReadSavedWorld(account);
            var recorded = ExecuteDragonTreasureResponse.Parser.ParseFrom(saved.Response).Mutation;
            var homeZoneId = HomeZoneId(data, accountId);
            var (normClaim, highClaim) = ResolveClaimableFlags(data, homeZoneId, accountId, account.DragonTreasure, _catalog.ResolveWindow(now), preFrozen);

            var replayed = new DragonTreasureMutation
            {
                State = BuildState(_catalog, account.DragonTreasure, currentWorld, now, normClaim, highClaim),
                Replayed = true
            };
            replayed.Rewards.AddRange(recorded.Rewards.Select(r => r.Clone()));
            replayed.Changes.AddRange(recorded.Changes.Select(c => c.Clone()));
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
            return new ExecuteDragonTreasureResponse { Mutation = replayed };
        }, data =>
        {
            var now = _clock.GetUtcNow();
            var nowMs = now.ToUnixTimeMilliseconds();
            if (nowMs <= 0)
                throw new InvalidDataException("Dragon-treasure mutation clock must be positive.");

            var account = RequireRoleAccount(data, accountId);
            if (account.DragonTreasure is { } existing && nowMs < existing.LastAcceptedAtMs)
                throw Reject(ResultCode.RequestConflict, "龙王秘宝业务时钟不能倒退。");

            var beforeBytes = SerializeAccount(account);
            var audit = data.FormationReceiptAudit
                ?? throw new InvalidDataException("Dragon-treasure mutation requires an activated formation receipt audit.");
            var beforeReceiptCount = audit.CurrentReceipts.Length;
            var beforeReceiptSha = FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts);

            var rankActive = IsRankActivated(data);
            var homeZoneId = HomeZoneId(data, accountId);
            var curWindow = _catalog.ResolveWindow(now);
            var (retNormalClaimable, retHighClaimable) = rankActive
                ? ResolveClaimableFlags(data, homeZoneId, accountId, account.DragonTreasure, curWindow, preFrozen)
                : (false, false);

            var samples = new List<DragonTreasureRngSample>();
            var beforeHighEntered = FindSavedWindow(account.DragonTreasure, curWindow.WindowId)?.HighRankEntered ?? false;
            var hallTop50 = rankActive && !beforeHighEntered && EliteRankPowerGate.IsInHallOfFameTop50(data, accountId);
            var response = Reduce(account, request, now, _catalog, _rewards.Value,
                (kind, step, upper) => Sample(_random, samples, kind, step, upper),
                out var diamondCost,
                trackRankTimestamp: rankActive,
                normalRankClaimable: retNormalClaimable,
                highRankClaimable: retHighClaimable,
                allowHighRankEntry: hallTop50);
            var latchedHighRank = !beforeHighEntered && (account.DragonTreasure?.Current.HighRankEntered ?? false);

            var afterBytes = SerializeAccount(account);
            var responseBytes = response.ToByteArray();
            var receipt = new DragonTreasureReceipt
            {
                Version = Version,
                SourceSha256 = DragonTreasureCatalog.SourceSha256,
                AccountId = accountId,
                CommittedAtMs = nowMs,
                WindowId = request.WindowId,
                DiamondCost = diamondCost,
                Request = request.CanonicalWire,
                Response = responseBytes,
                BeforeAccount = beforeBytes,
                AfterAccount = afterBytes,
                Samples = samples.ToArray(),
                BeforeReceiptCount = beforeReceiptCount,
                BeforeReceiptSha256 = beforeReceiptSha,
                RankRuleVersion = rankActive ? RankVersion : null,
                ReturnedNormalRankClaimable = retNormalClaimable,
                ReturnedHighRankClaimable = retHighClaimable,
                HighRankEntryAllowed = latchedHighRank
            };
            var record = new OperationRecord
            {
                ReceiptFormat = Version,
                RequestSha256 = requestHash,
                CommittedAtMs = nowMs,
                Response = responseBytes,
                DragonTreasureReceipt = receipt
            };
            data.Operations.Add(key, record);
            _store.RegisterFinalReceipt(data, key, record);
            return response;
        });
    }

    internal static ExecuteDragonTreasureResponse Reduce(
        AccountRecord account,
        ParsedDragonTreasureRequest request,
        DateTimeOffset now,
        DragonTreasureCatalog catalog,
        AcquisitionRewards rewards,
        Func<string, int, int, int> sample,
        out ulong diamondCost,
        bool trackRankTimestamp = false,
        bool normalRankClaimable = false,
        bool highRankClaimable = false,
        bool allowHighRankEntry = false)
    {
        var nowMs = now.ToUnixTimeMilliseconds();
        if (nowMs <= 0)
            throw new InvalidDataException("Dragon-treasure transition requires a positive timestamp.");
        if (account.DragonTreasure is { } prior && nowMs < prior.LastAcceptedAtMs)
            throw Reject(ResultCode.RequestConflict, "龙王秘宝业务时钟不能倒退。");

        var world = WorldService.ReadSavedWorld(account);
        if (world.Profile.Baseline.Role.Level < catalog.MinimumPlayerLevel ||
            world.Profile.Baseline.VipLevel < catalog.MinimumVipLevel)
            throw Reject(ResultCode.ActivityUnavailable, "角色达到100级开启龙王秘宝。");

        var window = catalog.ResolveWindow(now);
        if (window.IsBeforeAnchor || (!window.ActionOpen && !window.SettlementOpen))
            throw Reject(ResultCode.ActivityUnavailable, "龙王秘宝当前未开启。");
        if (!string.Equals(request.WindowId, window.WindowId, StringComparison.Ordinal))
            throw Reject(ResultCode.ActivityUnavailable, "龙王秘宝活动期号已变更或已关闭，请重新读取最新状态。");

        if (request.Action is DragonTreasureAction.DrawOne or DragonTreasureAction.DrawTen && !window.ActionOpen)
            throw Reject(ResultCode.ActivityUnavailable, "龙王秘宝抽取阶段已结束，结算期仅可领取已激活宝箱。");

        var state = account.DragonTreasure;
        DragonTreasureWindowState activeWindow;
        DragonTreasureArchivedWindow[] archivedWindows;
        ulong nextSequence;

        if (state is null)
        {
            activeWindow = NewWindowState(catalog, window, nowMs);
            archivedWindows = [];
            nextSequence = 1;
        }
        else
        {
            nextSequence = checked(state.Sequence + 1);
            if (string.Equals(state.Current.WindowId, window.WindowId, StringComparison.Ordinal))
            {
                activeWindow = CloneWindowState(state.Current);
                // Closed windows are read-only within this already detached account transition.
                archivedWindows = state.ArchivedWindows;
            }
            else
            {
                if (window.StartsAtMs < state.Current.ClosesAtMs)
                    throw Reject(ResultCode.RequestConflict, "龙王秘宝窗口周期不能倒退。");
                var archived = new DragonTreasureArchivedWindow(
                    state.Current.WindowId,
                    state.Current.StartsAtMs,
                    state.Current.EndsAtMs,
                    state.Current.ClosesAtMs,
                    state.Current.Points,
                    state.Current.DrawCount,
                    state.Current.ChestReady,
                    state.Current.Viewed,
                    state.Current.Slots.ToArray(),
                    state.Current.OpenedAtMs,
                    state.Current.LastUpdatedAtMs,
                    nowMs,
                    state.Current.PointsReachedAtMs,
                    state.Current.NormalRankClaimed,
                    state.Current.HighRankClaimed,
                    state.Current.RankClaimAtMs,
                    state.Current.HighRankEntered);
                archivedWindows = [.. state.ArchivedWindows, archived];
                activeWindow = NewWindowState(catalog, window, nowMs);
            }
        }

        // Pre-entropy eligibility & affordability gates: no RNG or state mutation happens before these pass.
        diamondCost = catalog.ActionDiamondCost(request.Action)
            ?? throw Reject(ResultCode.BadPayload, "Unsupported dragon-treasure action.");

        if (request.Action is DragonTreasureAction.DrawOne or DragonTreasureAction.DrawTen)
        {
            if (activeWindow.ChestReady)
                throw Reject(ResultCode.ActivityUnavailable, "斗罗，有宝箱奖励未领取。");
            if (CurrencyBalance(world, DragonTreasureCatalog.DiamondWalletId) < diamondCost)
                throw Reject(ResultCode.ShopCurrencyNotEnough, "钻石不足，无法抽取龙王秘宝。");
        }
        else if (request.Action == DragonTreasureAction.ClaimChest)
        {
            if (!activeWindow.ChestReady)
                throw Reject(ResultCode.ActivityUnavailable, "斗罗，没有可领取的宝箱。");
        }

        ResourceRecovery.Settle(world, now);
        if (diamondCost > 0)
        {
            var diamonds = world.Wallet.Baseline.Currencies.Single(c => c.CurrencyId == DragonTreasureCatalog.DiamondWalletId);
            if (diamonds.Balance < diamondCost)
                throw Reject(ResultCode.ShopCurrencyNotEnough, "钻石不足，无法抽取龙王秘宝。");
            diamonds.Balance -= diamondCost;
        }

        var grantedRewards = new List<DragonTreasureReward>();
        var slotChanges = new List<DragonTreasureChange>();
        var grantSummaries = new List<ResourceRewardSummary>();

        switch (request.Action)
        {
            case DragonTreasureAction.View:
                activeWindow.Viewed = true;
                break;

            case DragonTreasureAction.DrawOne:
            case DragonTreasureAction.DrawTen:
            {
                var drawRule = request.Action == DragonTreasureAction.DrawOne ? catalog.Draws[0] : catalog.Draws[1];
                var count = checked((int)drawRule.Quantity);
                for (var step = 0; step < count; step++)
                {
                    var slotIndex = sample("slot", step, DragonTreasureCatalog.SlotCount);
                    var position = checked((uint)(slotIndex + 1));
                    var oldSlot = activeWindow.Slots[slotIndex];
                    if (oldSlot.Position != position)
                        throw new InvalidDataException("Dragon-treasure active board slot position invariant failed.");

                    var replacementSample = sample("replacement", step, DragonTreasureCatalog.ReplacementTotalWeight);
                    var replacementEntry = catalog.PickReplacement(replacementSample);
                    var newSlot = replacementEntry.ToSavedSlot(position);
                    activeWindow.Slots[slotIndex] = newSlot;

                    var grantedProto = oldSlot.ToProtoReward();
                    var replacementProto = replacementEntry.ToProto();
                    grantedRewards.Add(grantedProto);
                    slotChanges.Add(new DragonTreasureChange
                    {
                        Position = position,
                        Granted = grantedProto.Clone(),
                        Replacement = replacementProto
                    });
                    grantSummaries.Add(oldSlot.ToSummary());
                }
                activeWindow.Points = checked(activeWindow.Points + drawRule.Points);
                activeWindow.DrawCount = checked(activeWindow.DrawCount + drawRule.Quantity);
                if (trackRankTimestamp)
                    activeWindow.PointsReachedAtMs = nowMs;
                if (allowHighRankEntry && !activeWindow.HighRankEntered && activeWindow.Points >= DragonTreasureWireSchema.HighRankThreshold)
                    activeWindow.HighRankEntered = true;
                if (drawRule.ActivatesChest)
                    activeWindow.ChestReady = true;
                break;
            }

            case DragonTreasureAction.ClaimChest:
            {
                var chestSample = sample("chest", 0, DragonTreasureCatalog.ChestTotalWeight);
                var chestEntry = catalog.PickChest(chestSample);
                activeWindow.ChestReady = false;
                grantedRewards.Add(chestEntry.ToProto());
                grantSummaries.Add(chestEntry.ToSummary());
                break;
            }
        }

        if (grantSummaries.Count > 0)
        {
            rewards.Validate(grantSummaries);
            _ = rewards.Grant(account, world, now, grantSummaries);
        }
        else
        {
            ResourceRecovery.AfterMutation(world);
        }

        activeWindow.LastUpdatedAtMs = nowMs;
        account.DragonTreasure = new DragonTreasureAccountState
        {
            RuleVersion = Version,
            SourceSha256 = DragonTreasureCatalog.SourceSha256,
            Sequence = nextSequence,
            LastAcceptedAtMs = nowMs,
            Current = activeWindow,
            ArchivedWindows = archivedWindows
        };
        account.World = world.ToByteArray();

        var mutation = new DragonTreasureMutation
        {
            State = BuildState(catalog, account.DragonTreasure, world, now, normalRankClaimable, highRankClaimable),
            Replayed = false
        };
        mutation.Rewards.AddRange(grantedRewards);
        mutation.Changes.AddRange(slotChanges);

        var currencyIds = new SortedSet<uint> { DragonTreasureCatalog.DiamondWalletId };
        if (grantSummaries.Any(s => s.RewardType == DragonTreasureCatalog.AncientDragonCoinRewardType) ||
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

        foreach (var itemId in grantSummaries.Where(s => s.RewardType == 4).Select(s => s.DefinitionId).Distinct().Order())
        {
            mutation.Items.Add(new DragonTreasureItemState
            {
                ItemId = itemId,
                Quantity = ItemQuantity(world, itemId)
            });
        }

        return new ExecuteDragonTreasureResponse { Mutation = mutation };
    }

    internal static DragonTreasureState BuildState(
        DragonTreasureCatalog catalog,
        DragonTreasureAccountState? saved,
        EnterWorldResponse world,
        DateTimeOffset now,
        bool normalRankClaimable = false,
        bool highRankClaimable = false)
    {
        var window = catalog.ResolveWindow(now);
        var role = world.Profile.Baseline;
        var levelEligible = role.Role.Level >= catalog.MinimumPlayerLevel && role.VipLevel >= catalog.MinimumVipLevel;
        var published = !window.IsBeforeAnchor && levelEligible;
        var actionOpen = published && window.ActionOpen;
        var settlementOpen = published && window.SettlementOpen;
        var effNormalClaimable = settlementOpen && normalRankClaimable;
        var effHighClaimable = settlementOpen && highRankClaimable;
        var reason = !levelEligible
            ? "角色达到100级开启龙王秘宝"
            : window.IsBeforeAnchor
                ? "龙王秘宝尚未开启"
                : settlementOpen
                    ? ((effNormalClaimable || effHighClaimable)
                        ? "活动抽取已结束，结算期内可领取宝箱及排行奖励"
                        : "活动抽取已结束，结算期内仅可领取已激活宝箱")
                    : string.Empty;

        var active = saved?.Current is { } current && string.Equals(current.WindowId, window.WindowId, StringComparison.Ordinal)
            ? current
            : null;

        var slots = active?.Slots ?? catalog.CreateInitialBoard();
        var state = new DragonTreasureState
        {
            Published = published,
            ActionOpen = actionOpen,
            SettlementOpen = settlementOpen,
            UnavailableReason = reason,
            WindowId = window.WindowId,
            StartsAtMs = window.StartsAtMs,
            EndsAtMs = window.EndsAtMs,
            ClosesAtMs = window.ClosesAtMs,
            ServerTimeMs = checked((ulong)now.ToUnixTimeMilliseconds()),
            Points = active?.Points ?? 0,
            DrawCount = active?.DrawCount ?? 0,
            ChestReady = active?.ChestReady ?? false,
            Viewed = active?.Viewed ?? false,
            NormalRankClaimable = effNormalClaimable,
            HighRankClaimable = effHighClaimable,
            HelpTitle = catalog.HelpTitle,
            HelpDescription = catalog.HelpDescription
        };
        state.Slots.AddRange(slots.Select(s => s.ToProtoSlot()));
        state.Draws.AddRange(catalog.BuildProtoDraws());
        state.RankRewards.AddRange(catalog.BuildProtoRankRewards());
        return state;
    }

    public static void ValidateUnactivated(SaveData data)
    {
        if (data.Accounts.Any(a => a.DragonTreasure is not null) ||
            data.Operations.Values.Any(IsReceipt))
            throw new InvalidDataException("Unactivated legacy save cannot contain dragon-treasure state or receipts.");
    }

    public static void ValidateShape(SaveData data)
    {
        var catalog = DragonTreasureCatalog.Shared;
        foreach (var account in data.Accounts.Where(a => a.DragonTreasure is not null))
        {
            if (account.World is null)
                throw new InvalidDataException($"Saved account {account.AccountId} has dragon-treasure state without a role.");
            var state = account.DragonTreasure!;
            if (state.RuleVersion != Version || state.SourceSha256 != DragonTreasureCatalog.SourceSha256 ||
                state.Sequence == 0 || state.LastAcceptedAtMs <= 0 || state.Current is null || state.ArchivedWindows is null)
                throw new InvalidDataException($"Saved account {account.AccountId} has invalid dragon-treasure header.");

            ValidateWindowData(catalog, state.Current.WindowId, state.Current.StartsAtMs, state.Current.EndsAtMs,
                state.Current.ClosesAtMs, state.Current.Points, state.Current.DrawCount, state.Current.Slots,
                state.Current.OpenedAtMs, state.Current.LastUpdatedAtMs);
            if (state.LastAcceptedAtMs < state.Current.LastUpdatedAtMs)
                throw new InvalidDataException($"Saved account {account.AccountId} dragon-treasure LastAcceptedAtMs predates Current.LastUpdatedAtMs.");

            ulong? prevClosesAt = null;
            var seenWindows = new HashSet<string>(StringComparer.Ordinal);
            foreach (var arch in state.ArchivedWindows)
            {
                if (arch is null || string.IsNullOrWhiteSpace(arch.WindowId) || !seenWindows.Add(arch.WindowId))
                    throw new InvalidDataException($"Saved account {account.AccountId} has null or duplicate archived dragon-treasure window.");
                ValidateWindowData(catalog, arch.WindowId, arch.StartsAtMs, arch.EndsAtMs, arch.ClosesAtMs,
                    arch.Points, arch.DrawCount, arch.FinalSlots, arch.OpenedAtMs, arch.LastUpdatedAtMs);
                if (arch.ArchivedAtMs < arch.LastUpdatedAtMs || (long)arch.ClosesAtMs > arch.ArchivedAtMs)
                    throw new InvalidDataException($"Saved account {account.AccountId} archived dragon-treasure window before its close.");
                if (prevClosesAt is { } prev && arch.StartsAtMs < prev)
                    throw new InvalidDataException($"Saved account {account.AccountId} archived dragon-treasure windows are out of order.");
                prevClosesAt = arch.ClosesAtMs;
            }
            if (!seenWindows.Add(state.Current.WindowId) || (prevClosesAt is { } lastArchClose && state.Current.StartsAtMs < lastArchClose))
                throw new InvalidDataException($"Saved account {account.AccountId} current dragon-treasure window overlaps or duplicates an archived window.");
        }
    }

    private static void ValidateWindowData(
        DragonTreasureCatalog catalog,
        string windowId,
        ulong startsAtMs,
        ulong endsAtMs,
        ulong closesAtMs,
        ulong points,
        ulong drawCount,
        DragonTreasureSavedSlot[] slots,
        long openedAtMs,
        long lastUpdatedAtMs)
    {
        var expectedWindow = catalog.ResolveWindow(DateTimeOffset.FromUnixTimeMilliseconds(checked((long)startsAtMs)));
        if (expectedWindow.IsBeforeAnchor || expectedWindow.WindowId != windowId ||
            expectedWindow.StartsAtMs != startsAtMs || expectedWindow.EndsAtMs != endsAtMs || expectedWindow.ClosesAtMs != closesAtMs)
            throw new InvalidDataException($"Dragon-treasure window {windowId} does not match the canonical UTC+8 weekly schedule.");
        if (points != checked(drawCount * 100UL))
            throw new InvalidDataException($"Dragon-treasure window {windowId} points {points} disagree with drawCount {drawCount}.");
        if (openedAtMs < (long)startsAtMs || openedAtMs >= (long)closesAtMs ||
            lastUpdatedAtMs < openedAtMs || lastUpdatedAtMs >= (long)closesAtMs)
            throw new InvalidDataException($"Dragon-treasure window {windowId} timestamps fall outside [{startsAtMs}, {closesAtMs}).");
        if (slots is not { Length: DragonTreasureCatalog.SlotCount })
            throw new InvalidDataException($"Dragon-treasure window {windowId} must contain exactly 8 slots.");
        for (var i = 0; i < slots.Length; i++)
        {
            var slot = slots[i];
            if (slot is null || slot.Position != i + 1 || slot.Quantity == 0 ||
                !DragonTreasureCatalog.IsSupportedPoolReward(slot.RewardType, slot.DefinitionId))
                throw new InvalidDataException($"Dragon-treasure window {windowId} slot #{i + 1} has invalid position or reward.");
        }
    }

    public static void ValidateOperationSource(OperationRecord operation)
    {
        var receipt = operation.DragonTreasureReceipt;
        if (receipt is null)
        {
            if (operation.ReceiptFormat == Version)
                throw new InvalidDataException("Dragon-treasure receipt format is set without its canonical receipt payload.");
            return;
        }
        if (operation.ReceiptFormat != receipt.Version ||
            receipt.Request is not { Length: > 0 } || receipt.Response is not { Length: > 0 } ||
            receipt.BeforeAccount is not { Length: > 0 } || receipt.AfterAccount is not { Length: > 0 } ||
            receipt.Samples is null || receipt.BeforeReceiptCount < 0 ||
            receipt.BeforeReceiptSha256 is not { Length: 64 })
            throw new InvalidDataException("Dragon-treasure receipt source, version, or structural fields are invalid.");
        _ = DragonTreasureCatalog.ForFrozenReceipt(receipt.Version, receipt.SourceSha256);
    }

    public static void ValidateCommitted(OperationRecord operation, ByteString operationId, uint command) =>
        ValidateCommittedPredecessor(operation,operationId,command);

    private static AccountRecord ValidateCommittedPredecessor(OperationRecord operation,ByteString operationId,uint command,
        ParsedDragonTreasureRequest? checkedRequest=null,DragonTreasureSuccessor? checkedAfter=null)
    {
        ValidateOperationSource(operation);
        var receipt = operation.DragonTreasureReceipt
            ?? throw new InvalidDataException("Dragon-treasure 195 command lacks its canonical receipt.");
        if (command != ExecuteCommand)
            throw new InvalidDataException("Dragon-treasure receipt is bound to a non-195 command.");

        ParsedDragonTreasureRequest parsed;
        try { parsed = checkedRequest ?? DragonTreasureProtocol.ReadRequest(receipt.Request); }
        catch (CommandRejectedException error)
        { throw new InvalidDataException("Committed dragon-treasure request wire is non-canonical: " + error.Message, error); }

        var response = ExecuteDragonTreasureResponse.Parser.ParseFrom(receipt.Response);
        var mutation = response.Mutation ?? throw new InvalidDataException("Committed dragon-treasure response lacks Mutation.");
        var before = DeserializeAccount(receipt.BeforeAccount);
        var after = CommittedSuccessor(receipt.AfterAccount,checkedAfter);

        var expectedCost = DragonTreasureCatalog.ForFrozenReceipt(receipt.Version, receipt.SourceSha256).ActionDiamondCost(parsed.Action)
            ?? throw new InvalidDataException("Invalid dragon-treasure committed action.");
        var expectedSamples = parsed.Action switch
        {
            DragonTreasureAction.View => 0,
            DragonTreasureAction.DrawOne => 2,
            DragonTreasureAction.DrawTen => 20,
            DragonTreasureAction.ClaimChest => 1,
            _ => -1
        };

        if (!parsed.OpId.Equals(operationId) ||
            parsed.WindowId != receipt.WindowId ||
            receipt.DiamondCost != expectedCost ||
            receipt.Samples.Length != expectedSamples ||
            operation.RequestSha256 != FormationReceiptPolicy.Hash(receipt.Request) ||
            !operation.Response.AsSpan().SequenceEqual(receipt.Response) ||
            operation.CommittedAtMs != receipt.CommittedAtMs ||
            receipt.CommittedAtMs <= 0 ||
            before.AccountId != receipt.AccountId ||
            after.AccountId != receipt.AccountId ||
            mutation.Replayed ||
            mutation.State is null ||
            (receipt.RankRuleVersion is null && (mutation.State.NormalRankClaimable || mutation.State.HighRankClaimable || receipt.ReturnedNormalRankClaimable || receipt.ReturnedHighRankClaimable || receipt.HighRankEntryAllowed)) ||
            (receipt.RankRuleVersion is not null && receipt.RankRuleVersion != RankVersion) ||
            mutation.State.NormalRankClaimable != receipt.ReturnedNormalRankClaimable ||
            mutation.State.HighRankClaimable != receipt.ReturnedHighRankClaimable ||
            after.Sequence != (before.DragonTreasure?.Sequence ?? 0) + 1)
            throw new InvalidDataException("Committed dragon-treasure receipt failed command, op_id, cost, sample-count, or sequence verification.");
        return before;
    }

    public static ulong DecodeGrossDiamondCost(string key, OperationRecord operation, AccountRecord beforeAccount)
    {
        var parts = key.Split('/');
        if (parts.Length != 3 || !ulong.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var owner) ||
            owner != beforeAccount.AccountId || parts[1] != "195")
            throw new InvalidDataException("Dragon-treasure gross-cost key mismatch: " + key);
        var opId = ByteString.CopyFrom(Convert.FromHexString(parts[2]));
        ValidateCommitted(operation, opId, ExecuteCommand);
        var receipt = operation.DragonTreasureReceipt!;
        if (receipt.AccountId != beforeAccount.AccountId)
            throw new InvalidDataException("Dragon-treasure gross-cost owner mismatch.");
        var receiptBefore = DeserializeAccount(receipt.BeforeAccount);
        var storeDiamonds = CurrencyBalance(WorldService.ReadSavedWorld(beforeAccount), DragonTreasureCatalog.DiamondWalletId);
        var receiptDiamonds = CurrencyBalance(WorldService.ReadSavedWorld(receiptBefore), DragonTreasureCatalog.DiamondWalletId);
        if (storeDiamonds != receiptDiamonds)
            throw new InvalidDataException("Dragon-treasure receipt pre-mutation diamond balance disagrees with store snapshot.");
        return receipt.DiamondCost;
    }

    public void ValidateSourceReceipts(SaveData data)
    {
        var zoneId = IsRankActivated(data) ? RequireOwnerWorlds().ZoneId : _ownerWorlds?.ZoneId ?? 1u;
        var crossData = IsRankActivated(data) ? RequireZoneRegistry().CrossStore.Read() : null;
        ValidateZoneSourceReceipts(data, zoneId, crossData);
    }

    public static string OperationKey(ulong accountId, ByteString opId) =>
        string.Create(CultureInfo.InvariantCulture, $"{accountId}/195/{Convert.ToHexString(opId.Span)}");

    private static int Sample(Func<int, int> random, List<DragonTreasureRngSample> tape, string kind, int step, int upper)
    {
        var value = random(upper);
        if (value < 0 || value >= upper)
            throw new InvalidDataException($"Dragon-treasure RNG returned {value} outside [0, {upper}).");
        tape.Add(new DragonTreasureRngSample(kind, step, upper, value));
        return value;
    }

    private static DragonTreasureWindowState NewWindowState(DragonTreasureCatalog catalog, DragonTreasureWindow window, long nowMs) => new()
    {
        WindowId = window.WindowId,
        StartsAtMs = window.StartsAtMs,
        EndsAtMs = window.EndsAtMs,
        ClosesAtMs = window.ClosesAtMs,
        Points = 0,
        DrawCount = 0,
        ChestReady = false,
        Viewed = false,
        Slots = catalog.CreateInitialBoard(),
        OpenedAtMs = nowMs,
        LastUpdatedAtMs = nowMs
    };

    private static DragonTreasureWindowState CloneWindowState(DragonTreasureWindowState source) => new()
    {
        WindowId = source.WindowId,
        StartsAtMs = source.StartsAtMs,
        EndsAtMs = source.EndsAtMs,
        ClosesAtMs = source.ClosesAtMs,
        Points = source.Points,
        DrawCount = source.DrawCount,
        ChestReady = source.ChestReady,
        Viewed = source.Viewed,
        Slots = source.Slots.ToArray(),
        OpenedAtMs = source.OpenedAtMs,
        LastUpdatedAtMs = source.LastUpdatedAtMs,
        PointsReachedAtMs = source.PointsReachedAtMs,
        NormalRankClaimed = source.NormalRankClaimed,
        HighRankClaimed = source.HighRankClaimed,
        RankClaimAtMs = source.RankClaimAtMs,
        HighRankEntered = source.HighRankEntered
    };

    private static AccountRecord RequireRoleAccount(SaveData data, ulong accountId)
    {
        var account = WorldService.RequireAccount(data, accountId);
        if (account.World is null)
            throw Reject(ResultCode.RoleRequired, "The account has not created a role.");
        return account;
    }

    private static ulong CurrencyBalance(EnterWorldResponse world, uint currencyId) =>
        world.Wallet.Baseline.Currencies.SingleOrDefault(c => c.CurrencyId == currencyId)?.Balance ?? 0;

    private static ulong ItemQuantity(EnterWorldResponse world, uint itemId) =>
        world.Inventory.Baseline.Items.SingleOrDefault(i => i.ItemId == itemId)?.Quantity ?? 0;

    private static byte[] SerializeAccount(AccountRecord account) => JsonSerializer.SerializeToUtf8Bytes(account);

    private static AccountRecord DeserializeAccount(byte[] bytes) =>
        JsonSerializer.Deserialize<AccountRecord>(bytes)
        ?? throw new InvalidDataException("Dragon-treasure serialized account snapshot is null.");

    private static bool SameJson<T>(T left, T right) =>
        JsonSerializer.SerializeToUtf8Bytes(left).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right));

    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
