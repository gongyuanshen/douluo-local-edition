using System.Security.Cryptography;
using System.Text.Json.Serialization;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class LuckyCarnivalState
{
    public Dictionary<ulong, LuckyCarnivalAccountState> Accounts { get; set; } = new();
}

public sealed class LuckyCarnivalAccountState
{
    public uint WindowId { get; set; }
    public uint VariantId { get; set; }
    public uint LuckyValue { get; set; }
    public ulong DrawCount { get; set; }
    public LuckyCarnivalSlotState[] Slots { get; set; } = [];
}

public sealed class LuckyCarnivalSlotState
{
    public uint Number { get; set; }
    public bool Opened { get; set; }
    public uint RewardType { get; set; }
    public uint DefinitionId { get; set; }
    public uint CurrencyId { get; set; }
    public ulong Quantity { get; set; }
}

public sealed record LuckyCarnivalHitReceipt(
    string SourceSha256,
    uint WindowId,
    uint VariantId,
    uint[] HitSlots,
    int[] Rolls,
    int[] WeightBounds,
    bool[] TriggeredSpecial,
    ulong DiamondCost,
    ulong DiamondsBefore,
    uint LuckyValueBefore,
    uint LuckyValueAfter,
    ulong DrawCountBefore,
    ulong DrawCountAfter,
    bool BoardRefreshed,
    bool IsSelectionExtension = false);

public sealed record LuckyCarnivalBatchExecutionResult(
    ExecuteActivityActionResponse Response,
    bool[] LuckyHitSpecial);

public sealed partial class OperationRecord
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LuckyCarnivalHitReceipt? LuckyCarnivalHit { get; set; }
}

public sealed class LuckyCarnivalService(
    LocalStore store,
    TimeProvider clock,
    string catalogRoot,
    Func<int, int>? draw = null)
{
    public const string Version = LuckyCarnivalCatalog.Version;
    public const uint DefinitionId = LuckyCarnivalCatalog.ActivityDefinitionId;
    public const ulong ActivityId = LuckyCarnivalCatalog.ActivityId;
    public const ActivityActionKind HitActionKind = LuckyCarnivalCatalog.HitActionKind;
    public const string HitRuleId = LuckyCarnivalCatalog.HitRuleId;
    public const ulong DiamondCostPerHit = LuckyCarnivalCatalog.DiamondCostPerHit;
    public const uint MaximumLucky = LuckyCarnivalCatalog.MaximumLucky;
    public const ulong DrawLimit = LuckyCarnivalCatalog.DrawLimit;

    private static LuckyCarnivalCatalog Catalog => LuckyCarnivalCatalog.Shared;
    private readonly Lazy<AcquisitionRewards> _rewards = new(() => CreateRewards(catalogRoot));
    private readonly Func<int, int> _draw = draw ?? RandomNumberGenerator.GetInt32;

    public GetHomeActivityDetailResponse GetDetail(ulong accountId, GetHomeActivityDetailRequest request)
    {
        if (request.ActivityId != ActivityId || request.WindowId == 0 ||
            !request.Equals(new GetHomeActivityDetailRequest { ActivityId = ActivityId, WindowId = request.WindowId }))
            throw Reject(ResultCode.BadPayload, "幸运狂欢详情请求参数无效。");

        return store.ReadActivityProjection(data =>
        {
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            var now = clock.GetUtcNow();
            var window = Catalog.EvaluateWindow(now);
            if (request.WindowId != window.WindowId)
                throw Reject(ResultCode.RequestConflict, "幸运狂欢活动期次已更新，请重新打开页面。");

            var state = ProjectAccountState(data, accountId, window);
            var remaining = DrawLimit > state.DrawCount ? DrawLimit - state.DrawCount : 0UL;
            var detail = new LuckyCarnivalDetail
            {
                ActivityId = ActivityId,
                WindowId = window.WindowId,
                StartsAtMs = window.StartsAtMs,
                EndsAtMs = window.EndsAtMs,
                ServerTimeMs = checked((ulong)now.ToUnixTimeMilliseconds()),
                VariantId = window.Period.VariantId,
                Art = window.Period.Art,
                Special = window.Period.Special,
                DiamondCost = DiamondCostPerHit,
                DiamondBalance = WalletBalance(world, 3u),
                MaximumLucky = window.Period.MaximumLucky,
                LuckyValue = state.LuckyValue,
                DrawLimit = DrawLimit,
                DrawCount = state.DrawCount,
                RemainingDraws = remaining
            };
            detail.Slots.Add(state.Slots.Select(ToProtoSlot));
            detail.Pool.Add(window.Period.Pool.Select(e => e.Preview()));
            detail.LuckyRewards.Add(window.Period.LuckyRewards.Select(e => e.Preview()));
            return new GetHomeActivityDetailResponse { LuckyCarnival = detail };
        });
    }

    public ExecuteActivityActionResponse Execute(ulong accountId, ExecuteActivityActionRequest request)
    {
        ValidateCanonicalRequest(request);
        var hash = FormationReceiptPolicy.Hash(request.ToByteArray());
        var result = ExecuteCore(accountId, request, hash, selectionPlans: null);
        return result.Response;
    }

    // 6.0 multi-slot batch selection extension (mirrors ExecuteActivityActionRequest.LuckyHits / LuckyCarnivalHitSelection).
    public LuckyCarnivalBatchExecutionResult ExecuteSelections(
        ulong accountId,
        ByteString opId,
        uint windowId,
        IReadOnlyList<LuckyCarnivalHitSelectionPlan> selections)
    {
        if (opId is null || opId.Length != 16 || windowId == 0 || selections is null || selections.Count == 0)
            throw Reject(ResultCode.BadPayload, "幸运狂欢批量选槽参数无效。");

        var totalHits = 0u;
        foreach (var selection in selections)
        {
            if (selection?.Slots is not { Length: >= 1 and <= LuckyCarnivalCatalog.SlotCount })
                throw Reject(ResultCode.BadPayload, "幸运狂欢单次选槽数量必须在 1 到 4 之间。");
            var seen = new HashSet<uint>();
            foreach (var slot in selection.Slots)
            {
                if (slot is < 1 or > LuckyCarnivalCatalog.SlotCount || !seen.Add(slot))
                    throw Reject(ResultCode.BadPayload, "幸运狂欢选槽编号无效或重复。");
            }
            totalHits = checked(totalHits + (uint)selection.Slots.Length);
        }
        if (totalHits > DrawLimit)
            throw Reject(ResultCode.ActivityUnavailable, "单批砸蛋次数超过本期上限。");

        var envelope = new ExecuteActivityActionRequest
        {
            OpId = opId,
            ActivityId = ActivityId,
            WindowId = windowId,
            ActionKind = HitActionKind,
            ActionId = 0,
            Quantity = totalHits,
            RuleId = HitRuleId
        };
        var hash = ComputeSelectionRequestHash(envelope, selections);
        return ExecuteCore(accountId, envelope, hash, selections);
    }

    private LuckyCarnivalBatchExecutionResult ExecuteCore(
        ulong accountId,
        ExecuteActivityActionRequest request,
        string requestHash,
        IReadOnlyList<LuckyCarnivalHitSelectionPlan>? selectionPlans)
    {
        var key = $"{accountId}/{(uint)CommandId.ExecuteActivityAction}/{Convert.ToHexString(request.OpId.Span)}";
        return store.Commit(data =>
        {
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            var now = clock.GetUtcNow();
            ResourceRecovery.Settle(world, now);

            if (data.Operations.TryGetValue(key, out var saved))
            {
                if (saved.RequestSha256 != requestHash)
                    throw Reject(ResultCode.RequestConflict, "操作编号已用于其他活动参数。");
                if (saved.ReceiptFormat != Version || saved.LuckyCarnivalHit is null)
                    throw new InvalidDataException("LuckyCarnival replay lacks its signed hit receipt.");
                var replay = ExecuteActivityActionResponse.Parser.ParseFrom(saved.Response);
                _rewards.Value.Reconcile(replay.Grant, world);
                replay.Replayed = true;
                RefreshHome(data, world, now);
                account.World = world.ToByteArray();
                return new LuckyCarnivalBatchExecutionResult(
                    replay,
                    ComputeSelectionSpecialFlags(saved.LuckyCarnivalHit.TriggeredSpecial, selectionPlans));
            }

            var window = Catalog.EvaluateWindow(now);
            if (request.WindowId != window.WindowId)
                throw Reject(ResultCode.RequestConflict, "幸运狂欢活动期次已更新，请重新打开页面。");

            var period = window.Period;
            var current = ProjectAccountState(data, accountId, window);
            var slots = CloneSlots(current.Slots);

            // Resolve and validate targets against current board before mutating any state.
            IReadOnlyList<uint[]> plans;
            if (selectionPlans is null)
            {
                if (request.ActionId is >= 1 and <= LuckyCarnivalCatalog.SlotCount)
                {
                    if (slots[request.ActionId - 1].Opened)
                        throw Reject(ResultCode.ActivityUnavailable, "该金蛋已经砸过了。");
                    plans = [[request.ActionId]];
                }
                else
                {
                    var unopened = slots.Where(s => !s.Opened).Select(s => s.Number).ToArray();
                    if (unopened.Length == 0)
                        throw Reject(ResultCode.ActivityUnavailable, "当前盘面暂无可砸金蛋。");
                    if ((uint)unopened.Length != request.Quantity)
                        throw Reject(ResultCode.RequestConflict, "盘面状态已变更，请刷新后重试。");
                    plans = [unopened];
                }
            }
            else
            {
                // Validate each selection sequentially against simulated board refreshes.
                var simOpened = slots.Select(s => s.Opened).ToArray();
                var list = new List<uint[]>(selectionPlans.Count);
                foreach (var selection in selectionPlans)
                {
                    foreach (var slotNumber in selection.Slots)
                    {
                        if (simOpened[slotNumber - 1])
                            throw Reject(ResultCode.ActivityUnavailable, $"槽位 {slotNumber} 的金蛋已经砸过了。");
                        simOpened[slotNumber - 1] = true;
                    }
                    if (simOpened.All(o => o))
                        Array.Fill(simOpened, false);
                    list.Add(selection.Slots.ToArray());
                }
                plans = list;
            }

            var hitCount = checked((ulong)plans.Sum(p => p.Length));
            if (current.DrawCount >= DrawLimit)
                throw Reject(ResultCode.ActivityUnavailable, "本期砸蛋次数已用完。");
            if (checked(current.DrawCount + hitCount) > DrawLimit)
                throw Reject(ResultCode.ActivityUnavailable, "剩余砸蛋次数不足，请单次砸蛋。");

            var totalCost = checked(hitCount * DiamondCostPerHit);
            var diamondCurrency = world.Wallet.Baseline.Currencies.SingleOrDefault(c => c.CurrencyId == 3u);
            var diamondsBefore = diamondCurrency?.Balance ?? 0UL;
            if (diamondsBefore < totalCost)
                throw Reject(ResultCode.ActivityResourceNotEnough, "钻石不足，无法砸蛋。");

            var luckyBefore = current.LuckyValue;
            var drawCountBefore = current.DrawCount;
            var luckyValue = luckyBefore;
            var drawCount = drawCountBefore;

            var hitSlots = new List<uint>(checked((int)hitCount));
            var rolls = new List<int>(checked((int)hitCount));
            var weightBounds = new List<int>(checked((int)hitCount));
            var triggeredSpecial = new List<bool>(checked((int)hitCount));
            var selectionSpecial = new bool[plans.Count];
            var drawnEntries = new List<LuckyCarnivalRewardEntry>(checked((int)hitCount));
            var lastBoardRefreshed = false;

            for (var planIndex = 0; planIndex < plans.Count; planIndex++)
            {
                var planSlots = plans[planIndex];
                var planHitSpecial = false;
                foreach (var slotNumber in planSlots)
                {
                    var isSpecial = luckyValue >= period.MaximumLucky;
                    var weightBound = isSpecial ? period.LuckyTotalWeight : period.PoolTotalWeight;
                    var roll = _draw(weightBound);
                    var entry = isSpecial ? period.SelectLuckyReward(roll) : period.SelectPool(roll);

                    var slotState = slots[slotNumber - 1];
                    slotState.Opened = true;
                    slotState.RewardType = entry.GrantRewardType;
                    slotState.DefinitionId = entry.DefinitionId;
                    slotState.CurrencyId = entry.CurrencyId;
                    slotState.Quantity = entry.Quantity;

                    luckyValue = isSpecial
                        ? 0u
                        : Math.Min(period.MaximumLucky, checked(luckyValue + period.SingleLuckyGain));
                    drawCount = checked(drawCount + 1UL);

                    if (isSpecial) planHitSpecial = true;
                    hitSlots.Add(slotNumber);
                    rolls.Add(roll);
                    weightBounds.Add(weightBound);
                    triggeredSpecial.Add(isSpecial);
                    drawnEntries.Add(entry);
                }

                selectionSpecial[planIndex] = planHitSpecial;
                var cleared = slots.All(s => s.Opened);
                if (cleared) slots = CreateFreshSlots();
                lastBoardRefreshed = cleared;
            }

            // Atomic debit + grant.
            diamondCurrency!.Balance = checked(diamondsBefore - totalCost);
            var grant = _rewards.Value.Grant(account, world, now, drawnEntries.Select(e => e.Summary()));

            data.LuckyCarnival ??= new LuckyCarnivalState();
            data.LuckyCarnival.Accounts[accountId] = new LuckyCarnivalAccountState
            {
                WindowId = window.WindowId,
                VariantId = period.VariantId,
                LuckyValue = luckyValue,
                DrawCount = drawCount,
                Slots = slots
            };

            var response = new ExecuteActivityActionResponse
            {
                OpId = request.OpId,
                ActivityId = ActivityId,
                WindowId = window.WindowId,
                ActionKind = HitActionKind,
                ActionId = request.ActionId,
                ActionCount = checked((uint)hitSlots.Count),
                TargetType = 0,
                RuleId = HitRuleId,
                Grant = grant,
                LuckyValue = luckyValue,
                LuckyDrawCount = drawCount,
                Replayed = false
            };
            response.LuckyDrawSlots.Add(hitSlots);
            response.LuckyDrawResults.Add(drawnEntries.Select(e => e.Configured()));
            response.LuckySlots.Add(slots.Select(ToProtoSlot));

            var receipt = new LuckyCarnivalHitReceipt(
                LuckyCarnivalCatalog.SourceSha256,
                window.WindowId,
                period.VariantId,
                hitSlots.ToArray(),
                rolls.ToArray(),
                weightBounds.ToArray(),
                triggeredSpecial.ToArray(),
                totalCost,
                diamondsBefore,
                luckyBefore,
                luckyValue,
                drawCountBefore,
                drawCount,
                lastBoardRefreshed,
                IsSelectionExtension: selectionPlans is not null);

            var operation = new OperationRecord
            {
                RequestSha256 = requestHash,
                Response = response.ToByteArray(),
                CommittedAtMs = now.ToUnixTimeMilliseconds(),
                ReceiptFormat = Version,
                ResourceRuleVersion = BanxiaResourceCatalog.Version,
                ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256,
                LuckyCarnivalHit = receipt
            };
            ValidateOperation(operation, key, (ushort)CommandId.ExecuteActivityAction);
            data.Operations.Add(key, operation);
            if (data.FormationReceiptAudit is not null)
                store.RegisterFinalReceipt(data, key, operation);

            RefreshHome(data, world, now);
            account.World = world.ToByteArray();
            return new LuckyCarnivalBatchExecutionResult(response, selectionSpecial);
        });
    }

    internal static void RefreshHome(SaveData data, EnterWorldResponse world, DateTimeOffset now)
    {
        var entries = world.Home.Baseline.Activities;
        var existing = entries.SingleOrDefault(row => row.DefinitionId == DefinitionId);
        if (existing is not null && existing.ActivityId != ActivityId)
            throw new InvalidDataException("Original Home definition 28 is owned by another activity.");

        var window = Catalog.EvaluateWindow(now);
        if (existing is null)
        {
            existing = new ActivityEntry { DefinitionId = DefinitionId, ActivityId = ActivityId };
            entries.Add(existing);
        }

        existing.WindowId = window.WindowId;
        var owner = world.Profile.Baseline.Role.PlayerId;
        var saved = data.LuckyCarnival?.Accounts.GetValueOrDefault(owner);
        var sameWindow = saved is not null && saved.WindowId == window.WindowId;
        var luckyValue = sameWindow ? saved!.LuckyValue : 0u;
        var drawCount = sameWindow ? saved!.DrawCount : 0UL;
        existing.RedDot = luckyValue >= window.Period.MaximumLucky &&
                          drawCount < DrawLimit &&
                          WalletBalance(world, 3u) >= DiamondCostPerHit;

        var nowMs = checked((ulong)now.ToUnixTimeMilliseconds());
        var nextBoundary = window.EndsAtMs;
        if (world.Home.Baseline.NextBoundaryMs <= nowMs || world.Home.Baseline.NextBoundaryMs > nextBoundary)
            world.Home.Baseline.NextBoundaryMs = nextBoundary;
    }

    internal static void ValidateDetailWire(GetHomeActivityDetailRequest request, ReadOnlySpan<byte> wire)
    {
        if (request.ActivityId != ActivityId) return;
        var canonical = new GetHomeActivityDetailRequest
        {
            ActivityId = ActivityId,
            WindowId = request.WindowId
        };
        if (request.WindowId == 0 || !wire.SequenceEqual(canonical.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "幸运狂欢详情 154 请求参数不符合规范。");
    }

    internal static void ValidateWire(ExecuteActivityActionRequest request, ReadOnlySpan<byte> wire)
    {
        if (request.ActivityId != ActivityId) return;
        ValidateCanonicalRequest(request);
        var canonical = new ExecuteActivityActionRequest
        {
            OpId = request.OpId,
            ActivityId = ActivityId,
            WindowId = request.WindowId,
            ActionKind = HitActionKind,
            ActionId = request.ActionId,
            Quantity = request.Quantity,
            RuleId = HitRuleId
        };
        if (!wire.SequenceEqual(canonical.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "幸运狂欢砸蛋 179 请求参数不符合规范。");
    }

    internal static bool IsReceipt(OperationRecord operation) =>
        operation.ReceiptFormat == Version || operation.LuckyCarnivalHit is not null;

    internal static void ValidateOperation(OperationRecord operation, string key, ushort command)
    {
        if (!IsReceipt(operation)) return;
        if (operation.ReceiptFormat != Version ||
            command != (ushort)CommandId.ExecuteActivityAction ||
            operation.LuckyCarnivalHit is not { } fact ||
            fact.SourceSha256 != LuckyCarnivalCatalog.SourceSha256 ||
            fact.WindowId == 0 ||
            fact.HitSlots is not { Length: >= 1 } ||
            fact.Rolls is null || fact.Rolls.Length != fact.HitSlots.Length ||
            fact.WeightBounds is null || fact.WeightBounds.Length != fact.HitSlots.Length ||
            fact.TriggeredSpecial is null || fact.TriggeredSpecial.Length != fact.HitSlots.Length ||
            fact.DiamondCost != checked((ulong)fact.HitSlots.Length * DiamondCostPerHit) ||
            fact.DiamondsBefore < fact.DiamondCost ||
            fact.DrawCountAfter != checked(fact.DrawCountBefore + (ulong)fact.HitSlots.Length) ||
            fact.DrawCountAfter > DrawLimit ||
            fact.LuckyValueBefore > MaximumLucky ||
            fact.LuckyValueAfter > MaximumLucky ||
            operation.ResourceRuleVersion != BanxiaResourceCatalog.Version ||
            operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
            throw new InvalidDataException("LuckyCarnival receipt has invalid format, cost, draw count or provenance.");

        var period = Catalog.RequireVariant(fact.VariantId);
        var at = DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs);
        var window = Catalog.EvaluateWindow(at);
        if (fact.WindowId != window.WindowId || fact.VariantId != window.Period.VariantId)
            throw new InvalidDataException("LuckyCarnival receipt disagrees with its UTC+8 2-day cycle window or rotated variant.");

        ExecuteActivityActionResponse response;
        try { response = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response); }
        catch (InvalidProtocolBufferException error)
        {
            throw new InvalidDataException("LuckyCarnival receipt has invalid 179 response protobuf.", error);
        }

        if (response.OpId.Length != 16 ||
            !key.EndsWith("/" + Convert.ToHexString(response.OpId.Span), StringComparison.Ordinal) ||
            response.ActivityId != ActivityId ||
            response.WindowId != fact.WindowId ||
            response.ActionKind != HitActionKind ||
            response.TargetType != 0 ||
            response.RuleId != HitRuleId ||
            response.ActionCount != (uint)fact.HitSlots.Length ||
            response.Replayed ||
            response.Grant is null ||
            response.Grant.Rewards.Count != fact.HitSlots.Length ||
            response.LuckyDrawSlots.Count != fact.HitSlots.Length ||
            response.LuckyDrawResults.Count != fact.HitSlots.Length ||
            response.LuckySlots.Count != LuckyCarnivalCatalog.SlotCount ||
            response.LuckyValue != fact.LuckyValueAfter ||
            response.LuckyDrawCount != fact.DrawCountAfter)
            throw new InvalidDataException("LuckyCarnival receipt differs from its canonical 179 response payload.");

        if (!fact.IsSelectionExtension)
        {
            var canonicalReq = new ExecuteActivityActionRequest
            {
                OpId = response.OpId,
                ActivityId = ActivityId,
                WindowId = fact.WindowId,
                ActionKind = HitActionKind,
                ActionId = response.ActionId,
                Quantity = response.ActionCount,
                RuleId = HitRuleId
            };
            if (operation.RequestSha256 != FormationReceiptPolicy.Hash(canonicalReq.ToByteArray()))
                throw new InvalidDataException("LuckyCarnival receipt request SHA-256 differs from its canonical 179 request.");
        }

        var simLucky = fact.LuckyValueBefore;
        var diamondPrizeTotal = 0UL;
        for (var i = 0; i < fact.HitSlots.Length; i++)
        {
            var slotNum = fact.HitSlots[i];
            if (slotNum is < 1 or > LuckyCarnivalCatalog.SlotCount || response.LuckyDrawSlots[i] != slotNum)
                throw new InvalidDataException("LuckyCarnival receipt slot index is invalid or disagrees with response.");

            var expectedSpecial = simLucky >= period.MaximumLucky;
            if (fact.TriggeredSpecial[i] != expectedSpecial)
                throw new InvalidDataException("LuckyCarnival receipt special-egg trigger disagrees with lucky value state.");

            var expectedBound = expectedSpecial ? period.LuckyTotalWeight : period.PoolTotalWeight;
            if (fact.WeightBounds[i] != expectedBound)
                throw new InvalidDataException("LuckyCarnival receipt weight bound disagrees with period pool.");

            var expectedEntry = expectedSpecial
                ? period.SelectLuckyReward(fact.Rolls[i])
                : period.SelectPool(fact.Rolls[i]);

            if (!response.LuckyDrawResults[i].Equals(expectedEntry.Configured()) ||
                !response.Grant.Rewards[i].Equals(expectedEntry.Summary()))
                throw new InvalidDataException("LuckyCarnival receipt drawn reward disagrees with sampled source roll.");

            if (expectedEntry.CurrencyId == 3u)
                diamondPrizeTotal = checked(diamondPrizeTotal + expectedEntry.Quantity);

            simLucky = expectedSpecial
                ? 0u
                : Math.Min(period.MaximumLucky, checked(simLucky + period.SingleLuckyGain));
        }

        if (simLucky != fact.LuckyValueAfter)
            throw new InvalidDataException("LuckyCarnival receipt final lucky value disagrees with deterministic progression.");

        for (var s = 0; s < LuckyCarnivalCatalog.SlotCount; s++)
        {
            if (response.LuckySlots[s].Number != (uint)(s + 1))
                throw new InvalidDataException("LuckyCarnival response slots must be ordered 1..4.");
            if (fact.BoardRefreshed && (response.LuckySlots[s].Opened || response.LuckySlots[s].Reward is not null))
                throw new InvalidDataException("LuckyCarnival refreshed board must have 4 unopened slots with null rewards.");
        }

        var diamondBalanceAfter = response.Grant.CurrencyBalances.Single(c => c.CurrencyId == 3u).Balance;
        if (diamondBalanceAfter != checked(fact.DiamondsBefore - fact.DiamondCost + diamondPrizeTotal))
            throw new InvalidDataException("LuckyCarnival receipt post-hit diamond balance disagrees with gross debit and diamond rewards.");
    }

    public void ValidateSourceReceipts(SaveData data)
    {
        Catalog.ValidateAgainstRewards(_rewards.Value);
        if (data.LuckyCarnival is { } state)
        {
            foreach (var (_, accountState) in state.Accounts)
            {
                if (accountState.WindowId == 0 ||
                    accountState.LuckyValue > MaximumLucky ||
                    accountState.DrawCount > DrawLimit ||
                    accountState.Slots is not { Length: LuckyCarnivalCatalog.SlotCount })
                    throw new InvalidDataException("Persisted LuckyCarnival account state is invalid.");
                _ = Catalog.RequireVariant(accountState.VariantId);
                ValidateSlots(accountState.Slots);
            }
        }
        foreach (var (key, operation) in data.Operations)
        {
            if (IsReceipt(operation))
                ValidateOperation(operation, key, (ushort)CommandId.ExecuteActivityAction);
        }
    }

    private static void ValidateCanonicalRequest(ExecuteActivityActionRequest request)
    {
        if (request.OpId.Length != 16 ||
            request.ActivityId != ActivityId ||
            request.WindowId == 0 ||
            request.ActionKind != HitActionKind ||
            request.TargetType != 0 ||
            request.Choice != 0 ||
            request.RuleId != HitRuleId)
            throw Reject(ResultCode.BadPayload, "幸运狂欢砸蛋请求参数无效。");

        var validSingle = request.ActionId is >= 1 and <= LuckyCarnivalCatalog.SlotCount && request.Quantity == 1;
        var validAll = request.ActionId == 0 && request.Quantity is >= 1 and <= LuckyCarnivalCatalog.SlotCount;
        if (!validSingle && !validAll)
            throw Reject(ResultCode.BadPayload, "幸运狂欢砸蛋槽位或数量无效。");
    }

    private static LuckyCarnivalAccountState ProjectAccountState(SaveData data, ulong accountId, LuckyCarnivalWindow window)
    {
        if (data.LuckyCarnival is { } state &&
            state.Accounts.TryGetValue(accountId, out var existing) &&
            existing.WindowId == window.WindowId)
        {
            if (existing.VariantId != window.Period.VariantId ||
                existing.LuckyValue > window.Period.MaximumLucky ||
                existing.DrawCount > DrawLimit ||
                existing.Slots is not { Length: LuckyCarnivalCatalog.SlotCount })
                throw new InvalidDataException("Persisted LuckyCarnival state for current window is corrupted.");
            ValidateSlots(existing.Slots);
            return existing;
        }

        return new LuckyCarnivalAccountState
        {
            WindowId = window.WindowId,
            VariantId = window.Period.VariantId,
            LuckyValue = 0u,
            DrawCount = 0UL,
            Slots = CreateFreshSlots()
        };
    }

    private static LuckyCarnivalSlotState[] CreateFreshSlots() =>
        Enumerable.Range(1, LuckyCarnivalCatalog.SlotCount)
            .Select(n => new LuckyCarnivalSlotState { Number = (uint)n, Opened = false })
            .ToArray();

    private static LuckyCarnivalSlotState[] CloneSlots(LuckyCarnivalSlotState[] source) =>
        source.Select(s => new LuckyCarnivalSlotState
        {
            Number = s.Number,
            Opened = s.Opened,
            RewardType = s.RewardType,
            DefinitionId = s.DefinitionId,
            CurrencyId = s.CurrencyId,
            Quantity = s.Quantity
        }).ToArray();

    private static void ValidateSlots(LuckyCarnivalSlotState[] slots)
    {
        for (var i = 0; i < LuckyCarnivalCatalog.SlotCount; i++)
        {
            var slot = slots[i];
            if (slot is null || slot.Number != (uint)(i + 1))
                throw new InvalidDataException("LuckyCarnival slots must be numbered 1..4 in order.");
            if (slot.Opened && (slot.Quantity == 0 || slot.RewardType == 0))
                throw new InvalidDataException("Opened LuckyCarnival slot is missing its reward.");
            if (!slot.Opened && (slot.Quantity != 0 || slot.RewardType != 0 || slot.DefinitionId != 0 || slot.CurrencyId != 0))
                throw new InvalidDataException("Unopened LuckyCarnival slot cannot carry a reward.");
        }
    }

    private static LuckyCarnivalSlot ToProtoSlot(LuckyCarnivalSlotState slot)
    {
        var proto = new LuckyCarnivalSlot
        {
            Number = slot.Number,
            Opened = slot.Opened
        };
        if (slot.Opened)
        {
            proto.Reward = slot.RewardType == 4u
                ? new ActivityConfiguredReward
                {
                    Kind = ActivityConfiguredReward.Types.Kind.Item,
                    RewardType = 4u,
                    DefinitionId = slot.DefinitionId,
                    Quantity = slot.Quantity
                }
                : new ActivityConfiguredReward
                {
                    Kind = ActivityConfiguredReward.Types.Kind.Currency,
                    RewardType = 0u,
                    DefinitionId = slot.CurrencyId,
                    Quantity = slot.Quantity
                };
        }
        return proto;
    }

    private static string ComputeSelectionRequestHash(
        ExecuteActivityActionRequest envelope,
        IReadOnlyList<LuckyCarnivalHitSelectionPlan> selections)
    {
        using var ms = new MemoryStream();
        var envBytes = envelope.ToByteArray();
        ms.Write(envBytes);
        ms.WriteByte(0x7C);
        foreach (var sel in selections)
        {
            ms.WriteByte((byte)sel.Slots.Length);
            foreach (var slot in sel.Slots) ms.WriteByte((byte)slot);
        }
        return FormationReceiptPolicy.Hash(ms.ToArray());
    }

    private static bool[] ComputeSelectionSpecialFlags(
        bool[] perHitSpecial,
        IReadOnlyList<LuckyCarnivalHitSelectionPlan>? selectionPlans)
    {
        if (selectionPlans is null) return [perHitSpecial.Any(v => v)];
        var flags = new bool[selectionPlans.Count];
        var cursor = 0;
        for (var i = 0; i < selectionPlans.Count; i++)
        {
            var len = selectionPlans[i].Slots.Length;
            var any = false;
            for (var j = 0; j < len && cursor < perHitSpecial.Length; j++, cursor++)
                if (perHitSpecial[cursor]) any = true;
            flags[i] = any;
        }
        return flags;
    }

    private static ulong WalletBalance(EnterWorldResponse world, uint currencyId) =>
        world.Wallet.Baseline.Currencies.SingleOrDefault(c => c.CurrencyId == currencyId)?.Balance ?? 0UL;

    private static AcquisitionRewards CreateRewards(string catalogRoot)
    {
        var rewards = new AcquisitionRewards(catalogRoot);
        Catalog.ValidateAgainstRewards(rewards);
        return rewards;
    }

    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
