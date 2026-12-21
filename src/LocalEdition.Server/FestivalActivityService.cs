using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Dungeon.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.SoulBone.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
using LocalEdition.PlayerActions;

namespace LocalEdition.Server;

public sealed record FestivalExchangeTransaction(
    uint WindowId,
    int CycleIndex,
    uint SourceActivityId,
    uint OfferId,
    uint Quantity,
    uint PurchasedBefore,
    uint PurchasedAfter,
    uint CostItemId,
    ulong CostQuantity,
    ulong TokenBefore,
    ulong TokenAfter,
    uint RewardType,
    uint RewardDefinitionId,
    ulong RewardQuantity,
    ulong RewardBefore,
    ulong RewardAfter,
    byte[] BeforeWorld);

public sealed record FestivalSpecialRewardDraw(
    uint SourceIndex,
    uint DefinitionId,
    int Odds,
    int UpperBound,
    int Value);

public sealed record FestivalSpecialRewardAudit(
    uint WindowId,
    int CycleIndex,
    uint SourceActivityId,
    uint ActivityType,
    uint StageId,
    uint StageColor,
    bool Won,
    bool Eligible,
    FestivalSpecialRewardDraw[] Draws,
    NormalDropReward[] Rewards);

public sealed class FestivalActivityService(
    LocalStore store,
    TimeProvider clock,
    string catalogRoot,
    Func<ScopedPurchaseLimitService?>? scopedLimitsResolver = null)
{
    public const string Version = FestivalActivityCatalog.Version;
    public const string SourceSha256 = FestivalActivityCatalog.SourceSha256;
    public const uint DefinitionId = FestivalActivityCatalog.DefinitionId;
    public const ulong ActivityId = FestivalActivityCatalog.ActivityId;

    private readonly Lazy<AcquisitionRewards> _rewards = new(() =>
    {
        var rewards = new AcquisitionRewards(catalogRoot);
        var catalog = FestivalActivityCatalog.Shared;
        rewards.Validate(catalog.Cycles.SelectMany(c => c.Offers.Select(o => GrantSummary(o.Reward, 1)))
            .Concat(catalog.Cycles.SelectMany(c => c.SpecialRewards.SelectMany(sr => sr.Drops.Select(d =>
                new ResourceRewardSummary { RewardType = d.RewardType, DefinitionId = d.DefinitionId, Quantity = d.Quantity })))));
        return rewards;
    });

    public GetHomeActivityDetailResponse GetDetail(ulong accountId, GetHomeActivityDetailRequest request)
    {
        if (request.ActivityId != ActivityId || request.WindowId == 0 ||
            !request.Equals(new GetHomeActivityDetailRequest { ActivityId = ActivityId, WindowId = request.WindowId }))
            throw Reject(ResultCode.BadPayload, "节日兑换详情需要原活动与窗口编号。");

        var response = store.ReadActivityProjection(data =>
        {
            var now = clock.GetUtcNow();
            var activation = RequireActivation(data, now);
            var window = FestivalActivityCatalog.Shared.ActiveWindow(now);
            BanxiaRetirement.RequireCurrentClock(data, now.ToUnixTimeMilliseconds());
            if (request.WindowId != window.WindowId || BanxiaRetirement.ClosedWeek(data, now.ToUnixTimeMilliseconds(), window))
                throw Reject(ResultCode.ActivityUnavailable, "节日兑换期次已结束或已更新，请重新打开活动页面。");
            var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, accountId));
            ResourceRecovery.Settle(world, now);
            var (purchasedByOffer, _) = ExchangeHistory(data, activation, accountId, window.WindowId);
            var detail = new ValueSaleDetail
            {
                ActivityId = ActivityId,
                WindowId = window.WindowId,
                StartsAtMs = window.StartsAtMs,
                EndsAtMs = window.EndsAtMs
            };
            foreach (var offer in window.Cycle.Offers)
            {
                var used = purchasedByOffer.GetValueOrDefault(offer.OfferId);
                var row = new ValueSaleOffer
                {
                    OfferId = offer.OfferId,
                    Price = ConfiguredCost(offer.Cost),
                    PersonalLimit = offer.PersonalLimit,
                    PurchasedCount = used,
                    GlobalLimit = 0,
                    GlobalRemaining = 0,
                    Purchasable = used < offer.PersonalLimit
                };
                row.Costs.Add(row.Price.Clone());
                row.Rewards.Add(ConfiguredReward(offer.Reward));
                detail.Offers.Add(row);
            }
            return new GetHomeActivityDetailResponse { ValueSale = detail };
        });

        var scoped = scopedLimitsResolver?.Invoke();
        if (scoped is not null && response.ValueSale is { } saleDetail)
        {
            SaveData? homeSnapshot = null;
            var unixSec = clock.GetUtcNow().ToUnixTimeSeconds();
            foreach (var row in saleDetail.Offers)
            {
                if (!scoped.TryGetRule("value-sale", row.OfferId, out var rule)) continue;
                homeSnapshot ??= store.ReadBusiness();
                var pk = ScopedPurchaseLimitsCore.PeriodKey(rule.ResetPeriod, unixSec);
                var effectivePersonal = rule.PersonalLimit != 0 ? Math.Min(row.PersonalLimit, rule.PersonalLimit) : row.PersonalLimit;
                row.PersonalLimit = effectivePersonal;
                var sUsed = rule.ServerLimit != 0 ? scoped.ReadServerPurchased(homeSnapshot, "value-sale", row.OfferId, pk) : 0uL;
                var gUsed = rule.GlobalLimit != 0 ? scoped.ReadGlobalPurchased(homeSnapshot, "value-sale", row.OfferId, pk) : 0uL;
                if (rule.ServerLimit != 0)
                {
                    ScopedPurchaseLimitsWire.WriteServerLimit(row, rule.ServerLimit, ScopedPurchaseLimitsCore.Remaining(rule.ServerLimit, sUsed));
                }
                if (rule.GlobalLimit != 0)
                {
                    row.GlobalLimit = rule.GlobalLimit;
                    row.GlobalRemaining = ScopedPurchaseLimitsCore.Remaining(rule.GlobalLimit, gUsed);
                }
                row.Purchasable = ScopedPurchaseLimitsCore.HasQuota(
                    effectivePersonal, row.PurchasedCount,
                    rule.ServerLimit, sUsed,
                    rule.GlobalLimit, gUsed);
            }
        }
        return response;
    }

    public PurchaseValueSaleOfferResponse Purchase(ulong accountId, PurchaseValueSaleOfferRequest request, ReadOnlySpan<byte> wire)
    {
        if (request.ActivityId != ActivityId)
            throw Reject(ResultCode.UnsupportedCommand, "活动编号与节日兑换不符。");
        var canonical = new PurchaseValueSaleOfferRequest
        {
            OpId = request.OpId,
            ActivityId = ActivityId,
            WindowId = request.WindowId,
            OfferId = request.OfferId,
            Quantity = request.Quantity
        };
        if (request.OpId.Length != 16 || request.WindowId == 0 || request.OfferId == 0 || request.Quantity == 0 ||
            !request.Equals(canonical) || !wire.SequenceEqual(canonical.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "节日兑换请求参数不完整或包含未知字段。");

        var opHex = Convert.ToHexString(request.OpId.Span);
        var key = FormattableString.Invariant($"{accountId}/{(uint)CommandId.PurchaseValueSaleOffer}/{opHex}");
        var hash = FormationReceiptPolicy.Hash(wire.ToArray());

        var scoped = scopedLimitsResolver?.Invoke();
        ScopedPurchaseLimitRule? scopedRule = null;
        if (scoped is not null && scoped.TryGetRule("value-sale", request.OfferId, out var matchedRule))
            scopedRule = matchedRule;

        var requestNow = clock.GetUtcNow();
        var scopedPeriodKey = scopedRule is not null
            ? ScopedPurchaseLimitsCore.PeriodKey(scopedRule.ResetPeriod, requestNow.ToUnixTimeSeconds())
            : 0u;
        ScopedGlobalReservation? crossReservation = null;
        if (scopedRule is { GlobalLimit: > 0 } && scoped is not null)
        {
            var preRead = store.ReadBusiness();
            if (!preRead.Operations.ContainsKey(key))
            {
                if (scopedRule.ServerLimit != 0)
                {
                    var preServerUsed = scoped.ReadServerPurchased(preRead, "value-sale", request.OfferId, scopedPeriodKey);
                    if (checked(preServerUsed + request.Quantity) > scopedRule.ServerLimit)
                        throw Reject(ResultCode.ActivityUnavailable, "本服兑换次数已用完");
                }
                crossReservation = scoped.ReserveCrossGlobalIfNeeded(
                    accountId, opHex, "value-sale", request.OfferId, scopedPeriodKey, scopedRule.GlobalLimit, request.Quantity,
                    ResultCode.ActivityUnavailable);
            }
        }

        PurchaseValueSaleOfferResponse result;
        try
        {
            result = store.ResolveOrCommit(data =>
            {
                if (!data.Operations.TryGetValue(key, out var saved)) return null;
                var now = requestNow;
                _ = RequireActivation(data, now);
                if (saved.RequestSha256 != hash)
                    throw Reject(ResultCode.RequestConflict, "操作编号已用于其他节日兑换请求参数。");
                if (!IsReceipt(saved))
                    throw new InvalidDataException("Festival exchange replay requires its signed FE-personal-local-v1 receipt.");
                ValidateOperation(saved, key, (ushort)CommandId.PurchaseValueSaleOffer);
                var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, accountId));
                ResourceRecovery.Settle(world, now);
                var replay = PurchaseValueSaleOfferResponse.Parser.ParseFrom(saved.Response);
                ReconcileWithZeroCostStack(_rewards.Value, replay.Grant, world, saved.FestivalExchangeTransaction!.CostItemId);
                replay.Replayed = true;
                return replay;
            }, data =>
            {
                var now = requestNow;
                var activation = RequireActivation(data, now);
                var account = WorldService.RequireAccount(data, accountId);
                var world = WorldService.ReadSavedWorld(account);
                ResourceRecovery.Settle(world, now);

                var atMs = now.ToUnixTimeMilliseconds();
                var (purchased, lastAt) = ExchangeHistory(data, activation, accountId, request.WindowId);
                if (lastAt > atMs)
                    throw new InvalidDataException("Festival exchange commit clock predates the latest signed exchange.");

                var window = FestivalActivityCatalog.Shared.ActiveWindow(now);
                BanxiaRetirement.RequireCurrentClock(data, atMs);
                if (request.WindowId != window.WindowId || BanxiaRetirement.ClosedWeek(data, atMs, window))
                    throw Reject(ResultCode.ActivityUnavailable, "节日兑换期次已结束或已更新，请重新打开活动页面。");

                var offer = window.Cycle.Offers.SingleOrDefault(o => o.OfferId == request.OfferId)
                    ?? throw Reject(ResultCode.BadPayload, "当前节日兑换期次不存在该兑换项。");

                if (scopedRule is not null && scoped is not null)
                {
                    if (scopedRule.ServerLimit != 0)
                    {
                        var serverUsed = scoped.ReadServerPurchased(data, "value-sale", offer.OfferId, scopedPeriodKey);
                        if (checked(serverUsed + request.Quantity) > scopedRule.ServerLimit)
                            throw Reject(ResultCode.ActivityUnavailable, "本服兑换次数已用完");
                    }
                    if (scopedRule.GlobalLimit != 0 && crossReservation is not { UsedCrossStore: true })
                    {
                        var localGlobalUsed = scoped.ReadGlobalPurchased(data, "value-sale", offer.OfferId, scopedPeriodKey);
                        if (checked(localGlobalUsed + request.Quantity) > scopedRule.GlobalLimit)
                            throw Reject(ResultCode.ActivityUnavailable, "全服兑换次数已用完");
                    }
                }

                var purchasedBefore = purchased.GetValueOrDefault(offer.OfferId);
                var remainingPersonal = RemainingPersonalQuota(window.WindowId, offer, purchasedBefore);
                if (scopedRule is { PersonalLimit: > 0 })
                {
                    var scopedPersonalRem = ScopedPurchaseLimitsCore.Remaining(scopedRule.PersonalLimit, purchasedBefore);
                    if (scopedPersonalRem < remainingPersonal) remainingPersonal = (uint)scopedPersonalRem;
                    if (scoped is not null)
                    {
                        var scopedPersonalUsed = scoped.ReadPersonalPurchased(data, "value-sale", accountId, offer.OfferId, scopedPeriodKey);
                        var scopedPeriodRem = ScopedPurchaseLimitsCore.Remaining(scopedRule.PersonalLimit, scopedPersonalUsed);
                        if (scopedPeriodRem < remainingPersonal) remainingPersonal = (uint)scopedPeriodRem;
                    }
                }
                if (request.Quantity > remainingPersonal)
                    throw Reject(ResultCode.ActivityUnavailable, "该商品已达到限购次数。");

                var costAmount = checked(offer.Cost.Quantity * request.Quantity);
                var tokenBefore = ItemQuantity(world, offer.Cost.DefinitionId);
                if (tokenBefore < costAmount)
                    throw Reject(ResultCode.ActivityResourceNotEnough, "兑换材料不足。");

                if (scopedRule is not null && scoped is not null)
                {
                    _ = scoped.CommitLocalPersonalLimit(data, accountId, "value-sale", offer.OfferId, scopedPeriodKey, scopedRule.PersonalLimit, request.Quantity, ResultCode.ActivityUnavailable);
                    if (scopedRule.ServerLimit != 0)
                        _ = scoped.CommitLocalServerLimit(data, "value-sale", offer.OfferId, scopedPeriodKey, scopedRule.ServerLimit, request.Quantity, ResultCode.ActivityUnavailable);
                    if (scopedRule.GlobalLimit != 0)
                        _ = scoped.CommitLocalGlobalIfSingleZone(data, crossReservation, "value-sale", offer.OfferId, scopedPeriodKey, scopedRule.GlobalLimit, request.Quantity, ResultCode.ActivityUnavailable);
                }

                var beforeWorld = world.ToByteArray();
                var rewardSummary = GrantSummary(offer.Reward, request.Quantity);
                var rewardBefore = BalanceOrItem(world, rewardSummary.RewardType, rewardSummary.DefinitionId);

                SpendToken(world, offer.Cost.DefinitionId, costAmount);
                var grant = _rewards.Value.Grant(account, world, now, [rewardSummary]);
                ReconcileWithZeroCostStack(_rewards.Value, grant, world, offer.Cost.DefinitionId);

                var tokenAfter = ItemQuantity(world, offer.Cost.DefinitionId);
                var rewardAfter = BalanceOrItem(world, rewardSummary.RewardType, rewardSummary.DefinitionId);
                var purchasedAfter = checked(purchasedBefore + request.Quantity);

                var response = new PurchaseValueSaleOfferResponse
                {
                    OpId = request.OpId,
                    ActivityId = ActivityId,
                    WindowId = window.WindowId,
                    OfferId = offer.OfferId,
                    PurchasedCount = purchasedAfter,
                    GlobalRemaining = 0,
                    Grant = grant,
                    Replayed = false,
                    Quantity = request.Quantity
                };

                var fact = new FestivalExchangeTransaction(
                    window.WindowId,
                    window.CycleIndex,
                    window.Cycle.SourceActivityId,
                    offer.OfferId,
                    request.Quantity,
                    purchasedBefore,
                    purchasedAfter,
                    offer.Cost.DefinitionId,
                    costAmount,
                    tokenBefore,
                    tokenAfter,
                    rewardSummary.RewardType,
                    rewardSummary.DefinitionId,
                    rewardSummary.Quantity,
                    rewardBefore,
                    rewardAfter,
                    beforeWorld);

                var operation = new OperationRecord
                {
                    RequestSha256 = hash,
                    Response = response.ToByteArray(),
                    CommittedAtMs = atMs,
                    ReceiptFormat = Version,
                    ResourceRuleVersion = BanxiaResourceCatalog.Version,
                    ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256,
                    FestivalExchangeTransaction = fact
                };
                ValidateOperation(operation, key, (ushort)CommandId.PurchaseValueSaleOffer);
                data.Operations.Add(key, operation);
                FormationReceiptPolicy.AddCurrent(data, key, operation);
                purchased[offer.OfferId] = purchasedAfter;
                PublishHome(world, now, window, CanRedeem(window, ItemQuantity(world, window.Cycle.TokenItemId), purchased));
                account.World = world.ToByteArray();
                return response;
            });
        }
        catch
        {
            scoped?.RollbackCrossGlobalReservation(crossReservation);
            throw;
        }

        if (scopedRule is not null && scoped is not null)
        {
            var postHome = store.ReadBusiness();
            if (scopedRule.GlobalLimit != 0)
            {
                var gUsed = scoped.ReadGlobalPurchased(postHome, "value-sale", request.OfferId, scopedPeriodKey);
                result.GlobalRemaining = ScopedPurchaseLimitsCore.Remaining(scopedRule.GlobalLimit, gUsed);
            }
            if (scopedRule.ServerLimit != 0)
            {
                var sUsed = scoped.ReadServerPurchased(postHome, "value-sale", request.OfferId, scopedPeriodKey);
                ScopedPurchaseLimitsWire.WriteResponseServerRemaining(result, ScopedPurchaseLimitsCore.Remaining(scopedRule.ServerLimit, sUsed));
            }
        }
        return result;
    }

    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        FormationReceiptPolicy.Validate(data, startupAudit);
        FestivalActivityMigration.ValidateState(data);
        _ = _rewards.Value;
        var activation = data.FormationReceiptAudit?.FestivalExchange;
        if (activation is null) return;

        var signed = data.FormationReceiptAudit!.CurrentReceipts;
        var signedIndex = signed.Select((row, idx) => (row.OperationKey, idx)).ToDictionary(x => x.OperationKey, x => x.idx, StringComparer.Ordinal);

        foreach (var (key, operation) in data.Operations)
        {
            var parts = key.Split('/');
            if (!ushort.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var command))
                continue;
            var owner = ulong.Parse(parts[0], CultureInfo.InvariantCulture);
            var isPostActivation = signedIndex.TryGetValue(key, out var idx) && idx >= activation.BeforeAuditCount;
            bool RequiresF06(long at) => at >= activation.AtMs && (isPostActivation || at > activation.AtMs) &&
                !BanxiaRetirement.ClosedWeek(data, at);

            if (IsReceipt(operation))
            {
                if (!isPostActivation)
                    throw new InvalidDataException($"Festival exchange receipt {key} is outside signed post-activation CurrentReceipts.");
                ValidateOperation(operation, key, command);
                var fact = operation.FestivalExchangeTransaction!;
                var response = PurchaseValueSaleOfferResponse.Parser.ParseFrom(operation.Response);
                var world = EnterWorldResponse.Parser.ParseFrom(fact.BeforeWorld);
                SpendToken(world, fact.CostItemId, fact.CostQuantity);
                var replayAccount = JsonSerializer.Deserialize<AccountRecord>(
                    JsonSerializer.SerializeToUtf8Bytes(WorldService.RequireAccount(data, owner)))!;
                var grantSummary = new ResourceRewardSummary
                {
                    RewardType = fact.RewardType,
                    DefinitionId = fact.RewardDefinitionId,
                    Quantity = fact.RewardQuantity
                };
                var expectedGrant = _rewards.Value.Grant(replayAccount, world, DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs), [grantSummary]);
                ReconcileWithZeroCostStack(_rewards.Value, expectedGrant, world, fact.CostItemId);
                if (!expectedGrant.Equals(response.Grant))
                    throw new InvalidDataException($"Festival exchange receipt {key} cannot deterministically replay its exact debit and grant.");
            }

            if (operation.FestivalDrop is not null)
            {
                if (!isPostActivation || !RequiresF06(operation.CommittedAtMs))
                    throw new InvalidDataException($"Festival dungeon drop receipt {key} is outside signed post-activation CurrentReceipts.");
                ValidateDungeonDropOperation(operation, key, command);
            }
            else if (RequiresF06(operation.CommittedAtMs) &&
                     (command == (ushort)CommandId.StartDungeonBattle || command == (ushort)CommandId.AdvanceDungeonSweep) &&
                     operation.ReceiptFormat != DungeonService.PrivilegeSweepFormat &&
                     operation.DropRuleVersion is NormalDropCatalog.Version or EliteDungeonCatalog.Version)
            {
                throw new InvalidDataException($"Post-activation Normal/Elite dungeon receipt {key} omitted mandatory SpecialReward (2000/2001) audit.");
            }

            if (operation.PrivilegeSweepAudit is { } sweep)
            {
                foreach (var run in sweep.Runs)
                {
                    if (run.FestivalDrop is { } fd)
                    {
                        if (!isPostActivation || !RequiresF06(run.AtMs))
                            throw new InvalidDataException($"Privilege sweep {key} carries F06 audit outside an open signed window.");
                        ValidateSpecialRewardAudit(fd, 2000u, run.AtMs);
                    }
                    else if (RequiresF06(run.AtMs))
                        throw new InvalidDataException($"Privilege sweep {key} omitted mandatory SpecialReward (2000) audit in an open window.");
                }
            }

            if (operation.ArenaReceipt is { Command: 61 or 62 } arena)
            {
                if (RequiresF06(arena.AtMs))
                {
                    if (!isPostActivation || arena.FestivalWindowId is null)
                        throw new InvalidDataException($"Post-activation Arena battle {key} omitted mandatory signed SpecialReward (2002) window audit.");
                    ValidateArenaFestivalDraws(arena);
                }
                else if (arena.FestivalWindowId is not null)
                {
                    throw new InvalidDataException($"Pre-activation Arena battle {key} unexpectedly carries F06 window audit.");
                }
            }

            if (command == 48 && operation.ReceiptFormat is SoulBoneRobCatalog.Version or SoulBoneRobService.CoreContextReceiptFormat or SoulBoneRobService.PvpReceiptFormat)
            {
                var rob = JsonSerializer.Deserialize<SoulBoneRobReceipt>(operation.Response)!;
                if (rob.Battles.Length > 0 && RequiresF06(operation.CommittedAtMs))
                {
                    if (!isPostActivation || rob.FestivalWindowId is null)
                        throw new InvalidDataException($"Post-activation SoulBoneRob battle {key} omitted mandatory signed SpecialReward (2003) window audit.");
                }
                else if (rob.FestivalWindowId is not null || rob.FestivalRewards is not null)
                {
                    throw new InvalidDataException($"Pre-activation or zero-battle SoulBoneRob receipt {key} unexpectedly carries F06 audit.");
                }
            }
        }
    }

    internal static void RefreshHome(SaveData data, EnterWorldResponse world, DateTimeOffset now, string? beforeOperationKey = null) =>
        RefreshHomeCore(data, world, now, beforeOperationKey, null);

    // The reducer cannot change the signed prefix; only its detached world and clock advance.
    internal sealed class HomeReplay(SaveData data, ulong owner, string beforeOperationKey)
    {
        private ILookup<uint, FestivalExchangeTransaction>? _byWindow;
        private readonly Dictionary<uint, Dictionary<uint, uint>> _counts = [];

        internal void Refresh(EnterWorldResponse world, DateTimeOffset now)
        {
            if (world.Profile.Baseline.Role.PlayerId != owner)
                throw new InvalidDataException("Festival replay history belongs to another role.");
            RefreshHomeCore(data, world, now, beforeOperationKey, this);
        }

        internal Dictionary<uint, uint> ForWindow(FestivalExchangeActivation activation, uint windowId)
        {
            if (_counts.TryGetValue(windowId, out var counts)) return counts;
            _byWindow ??= ExchangeFacts(data, activation, owner, beforeOperationKey).ToLookup(row => row.Transaction.WindowId, row => row.Transaction);
            counts = [];
            foreach (var tx in _byWindow[windowId])
                counts[tx.OfferId] = checked(counts.GetValueOrDefault(tx.OfferId) + tx.Quantity);
            _counts.Add(windowId, counts);
            return counts;
        }
    }

    private static void RefreshHomeCore(SaveData data, EnterWorldResponse world, DateTimeOffset now, string? beforeOperationKey, HomeReplay? replay)
    {
        if (data.FormationReceiptAudit?.FestivalExchange is not { } activation) return;
        var nowMs = now.ToUnixTimeMilliseconds();
        if (nowMs < activation.AtMs)
            throw new InvalidDataException("Festival exchange clock predates explicit activation.");
        if (beforeOperationKey is null) BanxiaRetirement.RequireCurrentClock(data, nowMs);
        var window = FestivalActivityCatalog.Shared.ActiveWindow(now);
        if (BanxiaRetirement.ClosedWeek(data, nowMs, window))
        {
            var home = world.Home.Baseline;
            var entry = home.Activities.SingleOrDefault(row => row.DefinitionId == DefinitionId);
            if (entry is not null)
            {
                if (entry.ActivityId != ActivityId) throw new InvalidDataException("Original Home definition 12 is owned by another activity.");
                home.Activities.Remove(entry);
            }
            if (home.NextBoundaryMs <= (ulong)nowMs || home.NextBoundaryMs > window.EndsAtMs)
                home.NextBoundaryMs = window.EndsAtMs;
            return;
        }
        var tokens = ItemQuantity(world, window.Cycle.TokenItemId);
        var canRedeem = false;
        if (window.Cycle.Offers.Any(offer => tokens >= offer.Cost.Quantity))
        {
            var owner = world.Profile.Baseline.Role.PlayerId;
            if (replay is null && beforeOperationKey is null && ActivityReceiptReadIndex.Festival(data) is { } verified)
                canRedeem = window.Cycle.Offers.Any(offer => tokens >= offer.Cost.Quantity &&
                    verified.GetValueOrDefault((owner, window.WindowId, offer.OfferId)) < offer.PersonalLimit);
            else
            {
                var purchased = replay is null
                    ? ExchangeHistory(data, activation, owner, window.WindowId, beforeOperationKey).Purchased
                    : replay.ForWindow(activation, window.WindowId);
                canRedeem = CanRedeem(window, tokens, purchased);
            }
        }
        PublishHome(world, now, window, canRedeem);
    }

    private static uint RemainingPersonalQuota(uint windowId, FestivalOfferRule offer, uint purchased)
    {
        if (purchased > offer.PersonalLimit)
            throw new InvalidDataException($"Festival exchange window {windowId}, offer {offer.OfferId}: signed purchased quantity {purchased} exceeds the personal limit {offer.PersonalLimit}.");
        return offer.PersonalLimit - purchased;
    }

    private static bool CanRedeem(FestivalWindow window, ulong tokens, Dictionary<uint, uint> purchased) =>
        window.Cycle.Offers.Any(offer =>
            purchased.GetValueOrDefault(offer.OfferId) < offer.PersonalLimit && tokens >= offer.Cost.Quantity);

    private static void PublishHome(EnterWorldResponse world, DateTimeOffset now, FestivalWindow window, bool canRedeem)
    {
        var home = world.Home.Baseline;
        var entry = home.Activities.SingleOrDefault(row => row.DefinitionId == DefinitionId);
        if (entry is not null && entry.ActivityId != ActivityId)
            throw new InvalidDataException("Original Home definition 12 is owned by another activity.");
        if (entry is null)
        {
            entry = new ActivityEntry { DefinitionId = DefinitionId, ActivityId = ActivityId };
            home.Activities.Add(entry);
        }
        entry.WindowId = window.WindowId;
        entry.RedDot = canRedeem;
        var nowMs = checked((ulong)now.ToUnixTimeMilliseconds());
        if (home.NextBoundaryMs <= nowMs || home.NextBoundaryMs > window.EndsAtMs)
            home.NextBoundaryMs = window.EndsAtMs;
    }

    internal static void ValidateDetailWire(GetHomeActivityDetailRequest request, ReadOnlySpan<byte> wire)
    {
        if (request.ActivityId == ActivityId &&
            !wire.SequenceEqual(new GetHomeActivityDetailRequest { ActivityId = ActivityId, WindowId = request.WindowId }.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "节日兑换154详情需要原始规范编码。");
    }

    internal static FestivalSpecialRewardAudit? RollDungeonDrop(
        SaveData data,
        ClientStageDefinition stage,
        bool won,
        DateTimeOffset now,
        Func<int, int> draw,
        bool historical = false)
    {
        if (data.FormationReceiptAudit?.FestivalExchange is not { } activation) return null;
        var nowMs = now.ToUnixTimeMilliseconds();
        if (nowMs < activation.AtMs)
            throw new InvalidDataException("Dungeon battle/sweep clock predates explicit F06 activation.");
        if (!historical) BanxiaRetirement.RequireCurrentClock(data, nowMs);
        if (stage.StageType is not (1 or 2)) return null;

        var catalog = FestivalActivityCatalog.Shared;
        var window = catalog.ActiveWindow(now);
        if (BanxiaRetirement.ClosedWeek(data, nowMs, window)) return null;
        var activityType = stage.StageType == 2 ? 2001u : 2000u;
        var table = window.Cycle.SpecialReward(activityType);
        var color = catalog.StageColor(stage.StageType, stage.StageId, stage.Quality);
        var eligible = won && color > 1;
        var draws = new List<FestivalSpecialRewardDraw>();
        var rewards = new List<NormalDropReward>();
        if (eligible)
        {
            foreach (var drop in table.Drops)
            {
                var sample = draw(10000);
                if (sample is < 0 or >= 10000)
                    throw new InvalidDataException("Festival SpecialReward CSPRNG sample is outside [0, 10000).");
                draws.Add(new FestivalSpecialRewardDraw(drop.SourceIndex, drop.DefinitionId, drop.Odds, 10000, sample));
                if (sample < drop.Odds)
                    rewards.Add(new NormalDropReward(drop.RewardType, drop.DefinitionId, drop.Quantity));
            }
        }
        return new FestivalSpecialRewardAudit(
            window.WindowId,
            window.CycleIndex,
            table.SourceActivityId,
            activityType,
            stage.StageId,
            color,
            won,
            eligible,
            draws.ToArray(),
            AggregateRewards(rewards));
    }

    internal static DungeonRewardSummary[] CombineDungeonRewards(
        IReadOnlyList<NormalDropReward> baseNetRewards,
        FestivalSpecialRewardAudit? festivalDrop,
        LuckyDrawStageDropAudit? luckyDrawDrop = null)
    {
        IEnumerable<DungeonRewardSummary> combined = NormalDropCatalog.Summaries(baseNetRewards);
        if (luckyDrawDrop is { Granted: true })
            combined = combined.Concat(DungeonService.LuckyDrawStageDropSummaries(luckyDrawDrop));
        if (festivalDrop is { Rewards.Length: > 0 })
            combined = combined.Concat(NormalDropCatalog.Summaries(festivalDrop.Rewards));
        return combined.ToArray();
    }

    internal static uint? ActiveWindowForBattle(SaveData data, long atMs, out FestivalSpecialRewardTable? table, uint activityType)
    {
        if (data.FormationReceiptAudit?.FestivalExchange is not { } activation)
        {
            table = null;
            return null;
        }
        if (atMs < activation.AtMs)
            throw new InvalidDataException("Battle commit clock predates explicit F06 activation.");
        BanxiaRetirement.RequireCurrentClock(data, atMs);
        var window = FestivalActivityCatalog.Shared.ActiveWindow(DateTimeOffset.FromUnixTimeMilliseconds(atMs));
        if (BanxiaRetirement.ClosedWeek(data, atMs, window))
        {
            table = null;
            return null;
        }
        table = window.Cycle.SpecialReward(activityType);
        return window.WindowId;
    }

    internal static FestivalSpecialRewardTable RequireWindowTableAt(uint windowId, long atMs, uint activityType)
    {
        var window = FestivalActivityCatalog.Shared.ActiveWindow(DateTimeOffset.FromUnixTimeMilliseconds(atMs));
        if (window.WindowId != windowId)
            throw new InvalidDataException($"Recorded F06 window {windowId} disagrees with commit timestamp {atMs} (expected {window.WindowId}).");
        return window.Cycle.SpecialReward(activityType);
    }

    internal static bool IsReceipt(OperationRecord operation) =>
        operation.ReceiptFormat == Version || operation.FestivalExchangeTransaction is not null;

    internal static bool HasSoulBoneRobDrop(OperationRecord operation)
    {
        if (operation.ReceiptFormat is not (SoulBoneRobCatalog.Version or SoulBoneRobService.CoreContextReceiptFormat or SoulBoneRobService.PvpReceiptFormat))
            return false;
        using var doc = JsonDocument.Parse(operation.Response);
        return doc.RootElement.TryGetProperty("FestivalWindowId", out var prop) && prop.ValueKind != JsonValueKind.Null;
    }

    internal static bool HasAnyFestivalEvidence(OperationRecord operation) =>
        IsReceipt(operation) ||
        operation.FestivalDrop is not null ||
        operation.PrivilegeSweepAudit?.Runs.Any(r => r.FestivalDrop is not null) == true ||
        operation.ArenaReceipt?.FestivalWindowId is not null ||
        HasSoulBoneRobDrop(operation);

    internal static bool IsCurrentReceipt(OperationRecord operation) =>
        IsReceipt(operation) ||
        operation.FestivalDrop is not null ||
        operation.ArenaReceipt?.FestivalWindowId is not null ||
        HasSoulBoneRobDrop(operation);

    internal static void ValidateOperation(OperationRecord operation, string key, ushort command)
    {
        if (!IsReceipt(operation)) return;
        if (operation.ReceiptFormat != Version || command != (ushort)CommandId.PurchaseValueSaleOffer ||
            operation.FestivalExchangeTransaction is not { Quantity: > 0 } fact ||
            operation.ResourceRuleVersion != BanxiaResourceCatalog.Version ||
            operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
            throw new InvalidDataException($"Festival exchange receipt {key} has an invalid format, command or resource provenance.");

        var window = FestivalActivityCatalog.Shared.ActiveWindow(DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs));
        var offer = window.Cycle.Offers.SingleOrDefault(o => o.OfferId == fact.OfferId)
            ?? throw new InvalidDataException($"Festival exchange receipt {key} references an unknown offer for window {window.WindowId}.");
        if (fact.WindowId != window.WindowId || fact.CycleIndex != window.CycleIndex ||
            fact.SourceActivityId != window.Cycle.SourceActivityId ||
            fact.Quantity > RemainingPersonalQuota(window.WindowId, offer, fact.PurchasedBefore) ||
            fact.PurchasedAfter != fact.PurchasedBefore + fact.Quantity)
            throw new InvalidDataException($"Festival exchange receipt {key} violates its signed window or personal quota.");

        var expectedGrant = GrantSummary(offer.Reward, fact.Quantity);
        var expectedCost = checked(offer.Cost.Quantity * fact.Quantity);

        if (fact.CostItemId != offer.Cost.DefinitionId || fact.CostQuantity != expectedCost ||
            fact.TokenBefore < expectedCost || fact.TokenAfter != fact.TokenBefore - expectedCost ||
            fact.RewardType != expectedGrant.RewardType || fact.RewardDefinitionId != expectedGrant.DefinitionId ||
            fact.RewardQuantity != expectedGrant.Quantity ||
            fact.RewardAfter != checked(fact.RewardBefore + (fact.RewardType == 4 && fact.RewardDefinitionId == fact.CostItemId ? 0UL : expectedGrant.Quantity)) ||
            fact.BeforeWorld is not { Length: > 0 })
            throw new InvalidDataException($"Festival exchange receipt {key} violates window, quota or exact debit/grant invariants.");

        var response = PurchaseValueSaleOfferResponse.Parser.ParseFrom(operation.Response);
        var canonicalRequest = new PurchaseValueSaleOfferRequest
        {
            OpId = response.OpId,
            ActivityId = ActivityId,
            WindowId = fact.WindowId,
            OfferId = fact.OfferId,
            Quantity = fact.Quantity
        };
        if (response.OpId.Length != 16 || !key.EndsWith("/" + Convert.ToHexString(response.OpId.Span), StringComparison.Ordinal) ||
            operation.RequestSha256 != FormationReceiptPolicy.Hash(canonicalRequest.ToByteArray()) ||
            response.ActivityId != ActivityId || response.WindowId != fact.WindowId || response.OfferId != fact.OfferId ||
            response.Quantity != fact.Quantity || response.PurchasedCount != fact.PurchasedAfter ||
            response.GlobalRemaining != 0 || response.Replayed ||
            response.Grant is not { Rewards.Count: 1 } grant || !grant.Rewards[0].Equals(expectedGrant))
            throw new InvalidDataException($"Festival exchange receipt {key} response or request hash differs from its signed transaction.");

        var costStack = grant.ItemStacks.SingleOrDefault(s => s.ItemId == fact.CostItemId)
            ?? throw new InvalidDataException($"Festival exchange receipt {key} omitted cost item {fact.CostItemId} stack on wire (zero-stack invariant).");
        if (costStack.Quantity != fact.TokenAfter)
            throw new InvalidDataException($"Festival exchange receipt {key} wire cost item stack {costStack.Quantity} != {fact.TokenAfter}.");

        if (fact.RewardType == 52)
        {
            var coin = grant.CurrencyBalances.SingleOrDefault(c => c.CurrencyId == 2);
            if (coin is null || coin.Balance != fact.RewardAfter)
                throw new InvalidDataException($"Festival exchange receipt {key} soul-coin wallet balance differs from frozen audit.");
        }
        else
        {
            var rewardStack = grant.ItemStacks.SingleOrDefault(s => s.ItemId == fact.RewardDefinitionId);
            if (rewardStack is null || rewardStack.Quantity != fact.RewardAfter)
                throw new InvalidDataException($"Festival exchange receipt {key} reward item stack differs from frozen audit.");
        }
    }

    internal static void ValidateDungeonDropOperation(OperationRecord operation, string key, ushort command)
    {
        if (operation.FestivalDrop is not { } audit) return;
        if (command != (ushort)CommandId.StartDungeonBattle && command != (ushort)CommandId.AdvanceDungeonSweep)
            throw new InvalidDataException($"Festival dungeon drop {key} is attached to unsupported command {command}.");
        if (operation.ReceiptFormat == DungeonService.PrivilegeSweepFormat)
            throw new InvalidDataException($"Privilege sweep {key} must store per-run FestivalDrop inside PrivilegeSweepAudit.");

        ValidateSpecialRewardAudit(audit, audit.ActivityType, operation.CommittedAtMs);
        using var doc = JsonDocument.Parse(operation.Response);
        var wireBytes = doc.RootElement.GetProperty("Response").GetBytesFromBase64();
        var baseDrop = JsonSerializer.Deserialize<NormalDropAudit>(operation.DropAudit ?? throw new InvalidDataException($"Dungeon drop audit missing on {key}."))!;
        var expectedRewards = CombineDungeonRewards(baseDrop.NetRewards, audit, operation.LuckyDrawStageDrop);

        if (command == (ushort)CommandId.StartDungeonBattle)
        {
            var battle = BattleResult.Parser.ParseFrom(wireBytes);
            var commit = DungeonBattleCommit.Parser.ParseFrom(battle.StateOps);
            var won = battle.Settlement.Completion == BattleCompletionReason.Victory;
            if (audit.StageId != baseDrop.StageId || audit.Won != won || !commit.Rewards.SequenceEqual(expectedRewards))
                throw new InvalidDataException($"Festival battle drop {key} disagrees with battle outcome or wire rewards.");
        }
        else
        {
            var sweep = AdvanceDungeonSweepResponse.Parser.ParseFrom(wireBytes);
            if (sweep.Runs.Count != 1 || audit.StageId != baseDrop.StageId || !audit.Won ||
                !sweep.Commit.Rewards.SequenceEqual(expectedRewards) ||
                !sweep.Runs[0].Rewards.SequenceEqual(expectedRewards) ||
                !sweep.CumulativeRewards.SequenceEqual(expectedRewards))
                throw new InvalidDataException($"Festival single-sweep drop {key} disagrees with sweep wire rewards.");
        }
    }

    internal static void ValidateSpecialRewardAudit(FestivalSpecialRewardAudit audit, uint expectedActivityType, long atMs)
    {
        if (expectedActivityType is not (2000 or 2001) || audit.ActivityType != expectedActivityType ||
            audit.Draws is null || audit.Rewards is null)
            throw new InvalidDataException("Festival dungeon SpecialReward audit has an invalid activity type or null arrays.");

        var catalog = FestivalActivityCatalog.Shared;
        var window = catalog.ActiveWindow(DateTimeOffset.FromUnixTimeMilliseconds(atMs));
        var table = window.Cycle.SpecialReward(expectedActivityType);
        var stageType = expectedActivityType == 2001 ? 2u : 1u;
        var expectedColor = catalog.StageColor(stageType, audit.StageId, audit.StageColor);
        var expectedEligible = audit.Won && expectedColor > 1;

        if (audit.WindowId != window.WindowId || audit.CycleIndex != window.CycleIndex ||
            audit.SourceActivityId != table.SourceActivityId || audit.StageColor != expectedColor ||
            audit.Eligible != expectedEligible)
            throw new InvalidDataException("Festival SpecialReward audit disagrees with active window or stage Color > 1 gate.");

        if (!audit.Eligible)
        {
            if (audit.Draws.Length != 0 || audit.Rewards.Length != 0)
                throw new InvalidDataException("Ineligible dungeon stage or defeated battle cannot carry F06 SpecialReward draws or drops.");
            return;
        }

        if (audit.Draws.Length != table.Drops.Length)
            throw new InvalidDataException("Festival SpecialReward audit lacks draws for every configured drop entry.");

        var expectedRewards = new List<NormalDropReward>();
        for (var i = 0; i < table.Drops.Length; i++)
        {
            var rule = table.Drops[i];
            var draw = audit.Draws[i];
            if (draw.SourceIndex != rule.SourceIndex || draw.DefinitionId != rule.DefinitionId ||
                draw.Odds != rule.Odds || draw.UpperBound != 10000 || draw.Value is < 0 or >= 10000)
                throw new InvalidDataException("Festival SpecialReward draw interval or rule metadata differs from pinned source.");
            if (draw.Value < rule.Odds)
                expectedRewards.Add(new NormalDropReward(rule.RewardType, rule.DefinitionId, rule.Quantity));
        }

        if (!audit.Rewards.SequenceEqual(AggregateRewards(expectedRewards)))
            throw new InvalidDataException("Festival SpecialReward audit rewards differ from recorded CSPRNG draws.");
    }

    private static void ValidateArenaFestivalDraws(ArenaReceipt receipt)
    {
        var table = RequireWindowTableAt(receipt.FestivalWindowId!.Value, receipt.AtMs, 2002u);
        var parsed = BattleResult.Parser.ParseFrom(receipt.Response);
        var commit = DLHH.Protocol.Arena.V1.ArenaCommit.Parser.ParseFrom(parsed.StateOps);
        foreach (var row in commit.SeriesResults)
        {
            var fDraws = receipt.RandomDraws.Where(d => d.Run == row.Index && d.Kind.StartsWith("festival-2002-", StringComparison.Ordinal)).ToArray();
            if (!row.Won)
            {
                if (fDraws.Length != 0)
                    throw new InvalidDataException("Defeated Arena run cannot carry SpecialReward (2002) draws.");
                continue;
            }
            if (fDraws.Length != table.Drops.Length)
                throw new InvalidDataException("Victorious post-F06 Arena run lacks exact SpecialReward (2002) draws.");
            foreach (var rule in table.Drops)
            {
                var d = fDraws.SingleOrDefault(x => x.Kind == $"festival-2002-{rule.SourceIndex}");
                if (d is null || d.UpperBound != 10000 || d.Value is < 0 or >= 10000)
                    throw new InvalidDataException("Arena SpecialReward (2002) draw interval is invalid.");
            }
        }
    }

    internal static NormalDropReward[] AggregateRewards(IEnumerable<NormalDropReward> rewards) =>
        rewards.GroupBy(row => (row.RewardType, row.DefinitionId))
            .OrderBy(group => group.Key.RewardType)
            .ThenBy(group => group.Key.DefinitionId)
            .Select(group => new NormalDropReward(group.Key.RewardType, group.Key.DefinitionId,
                group.Aggregate(0uL, (sum, row) => checked(sum + row.Quantity))))
            .ToArray();

    private static void ReconcileWithZeroCostStack(AcquisitionRewards rewards, ResourceGrantCommit grant, EnterWorldResponse world, uint costItemId)
    {
        grant.ItemStacks.Add(new ItemStack { ItemId = costItemId, Quantity = 0 });
        rewards.Reconcile(grant, world);
    }

    private static (Dictionary<uint, uint> Purchased, long LastAt) ExchangeHistory(
        SaveData data,
        FestivalExchangeActivation activation,
        ulong owner,
        uint windowId,
        string? beforeOperationKey = null)
    {
        var result = new Dictionary<uint, uint>();
        var lastAt = 0L;
        foreach (var (tx, at) in ExchangeFacts(data, activation, owner, beforeOperationKey))
        {
            lastAt = Math.Max(lastAt, at);
            if (tx.WindowId == windowId)
                result[tx.OfferId] = checked(result.GetValueOrDefault(tx.OfferId) + tx.Quantity);
        }
        return (result, lastAt);
    }

    private static IEnumerable<(FestivalExchangeTransaction Transaction, long At)> ExchangeFacts(
        SaveData data, FestivalExchangeActivation activation, ulong owner, string? beforeOperationKey)
    {
        var signed = data.FormationReceiptAudit!.CurrentReceipts;
        for (var index = activation.BeforeAuditCount; index < signed.Length; index++)
        {
            var entry = signed[index];
            if (beforeOperationKey is not null && entry.OperationKey == beforeOperationKey)
                break;
            if (entry.AccountId != owner || entry.Command != (ushort)CommandId.PurchaseValueSaleOffer)
                continue;
            var op = data.Operations[entry.OperationKey];
            if (op.FestivalExchangeTransaction is { } tx)
                yield return (tx, op.CommittedAtMs);
        }
    }

    private static FestivalExchangeActivation RequireActivation(SaveData data, DateTimeOffset now)
    {
        var activation = data.FormationReceiptAudit?.FestivalExchange
            ?? throw Reject(ResultCode.ActivityUnavailable, "节日兑换尚未启用。");
        if (now.ToUnixTimeMilliseconds() < activation.AtMs)
            throw new InvalidDataException("Festival exchange clock predates explicit activation.");
        return activation;
    }

    private static ActivityConfiguredReward ConfiguredCost(FestivalOfferCost cost) => new()
    {
        Kind = ActivityConfiguredReward.Types.Kind.Item,
        DefinitionId = cost.DefinitionId,
        Quantity = cost.Quantity,
        RewardType = cost.RewardType
    };

    private static ActivityConfiguredReward ConfiguredReward(FestivalOfferReward reward) => new()
    {
        Kind = (ActivityConfiguredReward.Types.Kind)reward.WireKind,
        DefinitionId = reward.WireDefinitionId,
        Quantity = reward.Quantity,
        RewardType = reward.RewardType
    };

    private static ResourceRewardSummary GrantSummary(FestivalOfferReward reward, uint quantity) => new()
    {
        RewardType = reward.RewardType,
        DefinitionId = reward.DefinitionId,
        Quantity = checked(reward.Quantity * quantity)
    };

    private static ulong ItemQuantity(EnterWorldResponse world, uint itemId) =>
        world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == itemId)?.Quantity ?? 0UL;

    private static ulong BalanceOrItem(EnterWorldResponse world, uint rewardType, uint definitionId) =>
        rewardType == 4
            ? ItemQuantity(world, definitionId)
            : world.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == (rewardType == 52 ? 2u : rewardType))?.Balance ?? 0UL;

    private static void SpendToken(EnterWorldResponse world, uint itemId, ulong amount)
    {
        var stack = world.Inventory.Baseline.Items.Single(row => row.ItemId == itemId);
        stack.Quantity = checked(stack.Quantity - amount);
        if (stack.Quantity == 0)
            world.Inventory.Baseline.Items.Remove(stack);
    }

    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
