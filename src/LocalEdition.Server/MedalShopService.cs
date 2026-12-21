using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record MedalShopCurrencyRule(
    [property: JsonPropertyName("rewardType")] uint RewardType,
    [property: JsonPropertyName("walletId")] uint WalletId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("icon")] string Icon);

public sealed record MedalShopOfferRule(
    [property: JsonPropertyName("offerId")] uint OfferId,
    [property: JsonPropertyName("sort")] uint Sort,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("rewardType")] uint RewardType,
    [property: JsonPropertyName("definitionId")] uint DefinitionId,
    [property: JsonPropertyName("quantity")] ulong Quantity,
    [property: JsonPropertyName("costRewardType")] uint CostRewardType,
    [property: JsonPropertyName("costQuantity")] ulong CostQuantity,
    [property: JsonPropertyName("resetPeriod")] string ResetPeriod,
    [property: JsonPropertyName("personalLimit")] uint PersonalLimit,
    [property: JsonPropertyName("serverLimit")] uint ServerLimit,
    [property: JsonPropertyName("globalLimit")] uint GlobalLimit);

public sealed class MedalShopState
{
    public Dictionary<string, ulong> PersonalPurchased { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, ulong> ServerPurchased { get; set; } = new(StringComparer.Ordinal);
}

public sealed record MedalShopReceipt(
    string Version,
    string SourceSha256,
    ulong AccountId,
    uint Command,
    uint OfferId,
    uint Quantity,
    string ResetPeriod,
    uint PeriodKey,
    uint CostWalletId,
    ulong TotalCost,
    ulong BalanceBefore,
    ulong BalanceAfter,
    uint RewardItemId,
    ulong RewardQuantity,
    ulong PersonalBefore,
    ulong PersonalAfter,
    ulong ServerBefore,
    ulong ServerAfter,
    byte[] Request,
    byte[] Response);

public sealed class MedalShopCatalog
{
    public const string RuleVersion = "medal-shop-v1";
    private static readonly HashSet<uint> AllowedNonCashCurrencies = [59u, 60u, 87u, 89u];
    private static readonly HashSet<uint> ForbiddenCollidingIds = [40664u, 40685u, 40687u, 50042u, 40677u];
    private static readonly HashSet<string> AllowedPeriods = new(["daily", "weekly", "monthly", "permanent"], StringComparer.Ordinal);

    private static readonly Lazy<MedalShopCatalog> Instance = new(() => new());
    public static MedalShopCatalog Shared => Instance.Value;

    public string SourceSha256 { get; }
    public IReadOnlyList<MedalShopCurrencyRule> Currencies { get; }
    public IReadOnlyList<MedalShopOfferRule> Offers { get; }
    public IReadOnlyDictionary<uint, MedalShopOfferRule> OffersById { get; }
    public IReadOnlyDictionary<uint, MedalShopCurrencyRule> CurrenciesByType { get; }

    private MedalShopCatalog()
    {
        using var stream = typeof(MedalShopCatalog).Assembly.GetManifestResourceStream("MedalShop.source.json")
            ?? throw new InvalidDataException("Missing embedded MedalShop.source.json rules.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        var bytes = copy.ToArray();
        SourceSha256 = Convert.ToHexString(SHA256.HashData(bytes));
        var doc = JsonSerializer.Deserialize<SourceDocument>(bytes, new JsonSerializerOptions
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip
        }) ?? throw new InvalidDataException("MedalShop.source.json is malformed.");

        if (doc.RuleVersion != RuleVersion || doc.Currencies is null || doc.Offers is null ||
            doc.Currencies.Length != 4 || doc.Offers.Length != 10)
            throw new InvalidDataException("MedalShop.source.json violates Option A 4-currency / 10-offer contract.");

        var curMap = new Dictionary<uint, MedalShopCurrencyRule>();
        foreach (var c in doc.Currencies)
        {
            if (!AllowedNonCashCurrencies.Contains(c.RewardType) || c.WalletId != c.RewardType ||
                string.IsNullOrWhiteSpace(c.Name) || string.IsNullOrWhiteSpace(c.Icon) || !curMap.TryAdd(c.RewardType, c))
                throw new InvalidDataException($"MedalShop currency {c.RewardType} violates permanent non-cash rule.");
        }
        if (curMap.Count != AllowedNonCashCurrencies.Count)
            throw new InvalidDataException("MedalShop must expose all 4 approved permanent non-cash currencies (59/60/87/89).");

        var offerMap = new Dictionary<uint, MedalShopOfferRule>();
        foreach (var o in doc.Offers)
        {
            if (o.OfferId is < 1900000001u or > 1900999999u || !offerMap.TryAdd(o.OfferId, o))
                throw new InvalidDataException($"MedalShop offer {o.OfferId} is duplicate or outside 1900000001..1900999999.");
            if (o.RewardType != 4u || o.DefinitionId == 0 || o.Quantity == 0 || ForbiddenCollidingIds.Contains(o.DefinitionId))
                throw new InvalidDataException($"MedalShop offer {o.OfferId} item {o.DefinitionId} violates two-version non-colliding item policy.");
            if (!curMap.ContainsKey(o.CostRewardType) || o.CostQuantity == 0)
                throw new InvalidDataException($"MedalShop offer {o.OfferId} uses unsupported or zero cost currency {o.CostRewardType}.");
            if (!AllowedPeriods.Contains(o.ResetPeriod))
                throw new InvalidDataException($"MedalShop offer {o.OfferId} has invalid resetPeriod '{o.ResetPeriod}'.");
            if (o.PersonalLimit == 0 && o.ServerLimit == 0 && o.GlobalLimit == 0)
                throw new InvalidDataException($"MedalShop offer {o.OfferId} must define at least one cycle limit.");
        }

        Currencies = Array.AsReadOnly(doc.Currencies);
        Offers = Array.AsReadOnly(doc.Offers.OrderBy(o => o.Sort).ThenBy(o => o.OfferId).ToArray());
        OffersById = offerMap;
        CurrenciesByType = curMap;
    }

    private sealed record SourceDocument(
        [property: JsonPropertyName("ruleVersion")] string RuleVersion,
        [property: JsonPropertyName("currencies")] MedalShopCurrencyRule[] Currencies,
        [property: JsonPropertyName("offers")] MedalShopOfferRule[] Offers);
}

public sealed class MedalShopService(
    LocalStore store,
    TimeProvider clock,
    string catalogRoot,
    Func<ScopedPurchaseLimitService?>? scopedLimitsResolver = null)
{
    public const string Feature = "medal-shop-v1";
    public const string ReceiptFormat = "medal-shop-v1";
    private const uint MaxSinglePurchaseQuantity = 10_000;
    private static readonly TimeSpan BusinessOffset = TimeSpan.FromHours(8);
    private static readonly JsonSerializerOptions PayloadJson = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    private readonly Lazy<AcquisitionRewards> _rewards = new(() =>
    {
        var r = new AcquisitionRewards(catalogRoot);
        r.Validate(MedalShopCatalog.Shared.Offers.Select(o => new ResourceRewardSummary
        {
            RewardType = o.RewardType,
            DefinitionId = o.DefinitionId,
            Quantity = o.Quantity
        }));
        return r;
    });

    public static uint PeriodKey(string resetPeriod, DateTimeOffset now)
    {
        if (resetPeriod == "permanent") return 1u;
        var date = now.ToOffset(BusinessOffset).Date;
        if (resetPeriod == "weekly")
            date = date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
        else if (resetPeriod == "monthly")
            date = new DateTime(date.Year, date.Month, 1);
        else if (resetPeriod != "daily")
            throw new InvalidDataException($"Unknown reset period '{resetPeriod}'.");
        return checked((uint)(date.Year * 10000 + date.Month * 100 + date.Day));
    }

    public static string PeriodLabel(string resetPeriod) => resetPeriod switch
    {
        "daily" => "每日",
        "weekly" => "每周",
        "monthly" => "每月",
        "permanent" => "永久",
        _ => "个人"
    };

    public static ulong Remaining(uint limit, ulong purchased) =>
        limit == 0 ? ulong.MaxValue : (purchased < limit ? limit - purchased : 0uL);

    public static string FormatScopedLimitsText(
        string resetPeriod,
        uint personalLimit, ulong personalPurchased,
        uint serverLimit, ulong serverPurchased,
        uint globalLimit, ulong globalPurchased)
    {
        var label = PeriodLabel(resetPeriod);
        var parts = new List<string>(3);
        if (personalLimit != 0)
            parts.Add($"{label}限购 {Remaining(personalLimit, personalPurchased)}/{personalLimit}");
        if (serverLimit != 0)
            parts.Add($"本服{label}限购 {Remaining(serverLimit, serverPurchased)}/{serverLimit}");
        if (globalLimit != 0)
            parts.Add($"全服{label}限购 {Remaining(globalLimit, globalPurchased)}/{globalLimit}");
        return string.Join("    ", parts);
    }

    public static string FormatPurchaseLimitText(
        string resetPeriod,
        uint personalLimit, ulong personalPurchased,
        uint serverLimit, ulong serverPurchased,
        uint globalLimit, ulong globalPurchased)
    {
        var label = PeriodLabel(resetPeriod);
        if (personalLimit != 0)
            return $"{label}限购 {Remaining(personalLimit, personalPurchased)}/{personalLimit}";
        if (serverLimit != 0)
            return $"本服{label}限购 {Remaining(serverLimit, serverPurchased)}/{serverLimit}";
        if (globalLimit != 0)
            return $"全服{label}限购 {Remaining(globalLimit, globalPurchased)}/{globalLimit}";
        return string.Empty;
    }

    public static string FormatLimitUnavailableReason(
        uint personalLimit, ulong personalPurchased,
        uint serverLimit, ulong serverPurchased,
        uint globalLimit, ulong globalPurchased)
    {
        if (serverLimit != 0 && serverPurchased >= serverLimit) return "本服兑换次数已用完";
        if (globalLimit != 0 && globalPurchased >= globalLimit) return "全服兑换次数已用完";
        if (personalLimit != 0 && personalPurchased >= personalLimit) return "个人兑换次数已用完";
        return "购买所需资源不足";
    }

    public void ValidateCatalog() => _ = _rewards.Value;

    public GetFeatureViewResponse GetView(ulong accountId, GetFeatureViewRequest request, ReadOnlySpan<byte> wire)
    {
        var canonical = new GetFeatureViewRequest { Feature = Feature, View = "state" };
        if (request.Feature != Feature || request.View != "state" || !wire.SequenceEqual(canonical.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "勋章商店视图只接受 canonical state 请求。");
        _ = _rewards.Value;
        var data = store.ReadBusiness();
        var account = WorldService.RequireAccount(data, accountId);
        var world = WorldService.ReadSavedWorld(account);
        var now = clock.GetUtcNow();
        var scoped = scopedLimitsResolver?.Invoke();
        return new GetFeatureViewResponse
        {
            ProjectionJson = ByteString.CopyFrom(BuildStateJson(data, accountId, world, now, scoped, ReadGlobalSnapshot(data, now, scoped)))
        };
    }

    public ExecuteFeatureActionResponse Execute(ulong accountId, ExecuteFeatureActionRequest request, ReadOnlySpan<byte> wire)
    {
        if (request.Feature != Feature || request.Action != "buy" || request.OperationId.Length != 16 ||
            !wire.SequenceEqual(new ExecuteFeatureActionRequest
            {
                OperationId = request.OperationId,
                Feature = Feature,
                Action = "buy",
                PayloadJson = request.PayloadJson
            }.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "勋章商店购买请求格式或 op_id 无效。");

        BuyPayload payload;
        try
        {
            payload = JsonSerializer.Deserialize<BuyPayload>(request.PayloadJson.Span, PayloadJson)
                ?? throw new JsonException("Null payload.");
        }
        catch (JsonException error)
        {
            throw Reject(ResultCode.BadPayload, "勋章商店购买参数格式错误：" + error.Message);
        }

        if (payload.offer_id == 0 || payload.quantity == 0 || payload.quantity > MaxSinglePurchaseQuantity)
            throw Reject(ResultCode.BadPayload, "勋章商店购买商品编号或数量无效。");

        var catalog = MedalShopCatalog.Shared;
        if (!catalog.OffersById.TryGetValue(payload.offer_id, out var offer))
            throw Reject(ResultCode.BadPayload, $"勋章商店不存在商品 {payload.offer_id}。");

        var rewards = _rewards.Value;
        var rawRequest = request.ToByteArray();
        var requestHash = Hash(rawRequest);
        var opHex = Convert.ToHexString(request.OperationId.Span);
        var opKey = FormattableString.Invariant($"{accountId}/259/{opHex}");
        var scoped = scopedLimitsResolver?.Invoke();
        var effective = ResolveLimits(offer, scoped);

        // Lock-order safe: check replay first, pre-check local server pool (本服 > 全服 > 个人) before cross-server reservation!
        var preRead = store.ReadBusiness();
        var requestNow = clock.GetUtcNow();
        var prePeriodKey = PeriodKey(effective.ResetPeriod, requestNow);
        ScopedGlobalReservation? crossReservation = null;
        if (!preRead.Operations.ContainsKey(opKey))
        {
            if (effective.ServerLimit != 0)
            {
                var preServerUsed = preRead.MedalShop?.ServerPurchased.GetValueOrDefault(ServerKey(offer.OfferId, prePeriodKey)) ?? 0uL;
                if (checked(preServerUsed + payload.quantity) > effective.ServerLimit)
                    throw Reject(ResultCode.RequestConflict, "本服兑换次数已用完");
            }
            if (effective.GlobalLimit != 0 && scoped is not null)
            {
                crossReservation = scoped.ReserveCrossGlobalIfNeeded(
                    accountId, opHex, "medal-shop", offer.OfferId, prePeriodKey, effective.GlobalLimit, payload.quantity);
            }
        }

        ExecuteFeatureActionResponse committedResponse;
        bool wasReplayed = false;
        try
        {
            committedResponse = store.Commit(data =>
            {
                var account = WorldService.RequireAccount(data, accountId);
                var world = WorldService.ReadSavedWorld(account);
                var now = requestNow;
                var atMs = now.ToUnixTimeMilliseconds();
                ResourceRecovery.Settle(world, now);

                if (data.Operations.TryGetValue(opKey, out var existing))
                {
                    if (existing.ReceiptFormat != ReceiptFormat || existing.RequestSha256 != requestHash)
                        throw Reject(ResultCode.RequestConflict, "勋章商店操作号已被不同参数使用。");
                    var prior = ReadReceipt(existing, request.OperationId, 259u);
                    wasReplayed = true;
                    return BuildResponse(data, accountId, world, now, offer, prior.Quantity, replayed: true,
                        BuildReplayedGrant(offer, prior.Quantity, world), scoped, null);
                }

                var periodKey = prePeriodKey;
                var state = data.MedalShop ?? new MedalShopState();
                var personalKey = PersonalKey(accountId, offer.OfferId, periodKey);
                var serverKey = ServerKey(offer.OfferId, periodKey);
                var personalBefore = state.PersonalPurchased.GetValueOrDefault(personalKey);
                var serverBefore = state.ServerPurchased.GetValueOrDefault(serverKey);
                var personalAfter = checked(personalBefore + payload.quantity);
                var serverAfter = checked(serverBefore + payload.quantity);

                if (effective.ServerLimit != 0 && serverAfter > effective.ServerLimit)
                    throw Reject(ResultCode.RequestConflict, "本服兑换次数已用完");
                if (effective.GlobalLimit != 0 && scoped is not null && crossReservation is not { UsedCrossStore: true })
                {
                    var localGlobalUsed = scoped.ReadGlobalPurchased(data, "medal-shop", offer.OfferId, periodKey);
                    if (checked(localGlobalUsed + payload.quantity) > effective.GlobalLimit)
                        throw Reject(ResultCode.RequestConflict, "全服兑换次数已用完");
                }
                if (effective.PersonalLimit != 0 && personalAfter > effective.PersonalLimit)
                    throw Reject(ResultCode.RequestConflict, "个人兑换次数已用完");

                var currencyRule = catalog.CurrenciesByType[offer.CostRewardType];
                var totalCost = checked(offer.CostQuantity * payload.quantity);
                var walletRow = world.Wallet.Baseline.Currencies.SingleOrDefault(c => c.CurrencyId == currencyRule.WalletId);
                var balanceBefore = walletRow?.Balance ?? 0uL;
                if (balanceBefore < totalCost)
                    throw Reject(ResultCode.ShopCurrencyNotEnough, $"斗罗，您的{currencyRule.Name}不足，无法完成兑换");

                var totalRewardQuantity = checked(offer.Quantity * payload.quantity);
                var rewardSummary = new ResourceRewardSummary
                {
                    RewardType = offer.RewardType,
                    DefinitionId = offer.DefinitionId,
                    Quantity = totalRewardQuantity
                };
                rewards.Validate([rewardSummary]);

                walletRow!.Balance = checked(balanceBefore - totalCost);
                var balanceAfter = walletRow.Balance;
                var grant = rewards.Grant(account, world, now, [rewardSummary]);

                if (effective.GlobalLimit != 0 && scoped is not null)
                {
                    _ = scoped.CommitLocalGlobalIfSingleZone(data, crossReservation, "medal-shop", offer.OfferId, periodKey, effective.GlobalLimit, payload.quantity);
                }
                state.PersonalPurchased[personalKey] = personalAfter;
                if (effective.ServerLimit != 0) state.ServerPurchased[serverKey] = serverAfter;
                data.MedalShop = state;
                account.ObservedWorldInteractionAtMs = Math.Max(account.ObservedWorldInteractionAtMs ?? 0uL, checked((ulong)atMs));
                account.World = world.ToByteArray();

                var response = BuildResponse(data, accountId, world, now, offer, payload.quantity, replayed: false, grant, scoped, null);
                var receipt = new MedalShopReceipt(
                    ReceiptFormat,
                    catalog.SourceSha256,
                    accountId,
                    259u,
                    offer.OfferId,
                    payload.quantity,
                    effective.ResetPeriod,
                    periodKey,
                    currencyRule.WalletId,
                    totalCost,
                    balanceBefore,
                    balanceAfter,
                    offer.DefinitionId,
                    totalRewardQuantity,
                    personalBefore,
                    personalAfter,
                    serverBefore,
                    effective.ServerLimit != 0 ? serverAfter : serverBefore,
                    rawRequest,
                    response.ToByteArray());

                var record = new OperationRecord
                {
                    ReceiptFormat = ReceiptFormat,
                    RequestSha256 = requestHash,
                    Response = JsonSerializer.SerializeToUtf8Bytes(receipt),
                    CommittedAtMs = atMs
                };
                _ = ReadReceipt(record, request.OperationId, 259u);
                data.Operations.Add(opKey, record);
                if (data.FormationReceiptAudit is not null)
                    store.RegisterFinalReceipt(data, opKey, record);
                return response;
            });
        }
        catch
        {
            scoped?.RollbackCrossGlobalReservation(crossReservation);
            throw;
        }

        // Refresh live state JSON with post-commit cross-server global counts (holding no home lock).
        if (scoped is not null)
        {
            var postData = store.ReadBusiness();
            var postAcc = WorldService.RequireAccount(postData, accountId);
            var postWorld = WorldService.ReadSavedWorld(postAcc);
            var postNow = clock.GetUtcNow();
            var globals = ReadGlobalSnapshot(postData, postNow, scoped);
            var refreshedState = BuildStateJson(postData, accountId, postWorld, postNow, scoped, globals);
            using var stateDoc = JsonDocument.Parse(refreshedState);
            committedResponse.ResultJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new
            {
                rule_version = ReceiptFormat,
                action = "buy",
                offer_id = offer.OfferId,
                quantity = payload.quantity,
                replayed = wasReplayed,
                state = stateDoc.RootElement
            }));
        }
        return committedResponse;
    }

    public static void ValidateCommitted(OperationRecord record, ByteString op, uint command) =>
        _ = ReadReceipt(record, op, command);

    private static MedalShopReceipt ReadReceipt(OperationRecord record, ByteString op, uint command)
    {
        MedalShopReceipt value;
        try
        {
            value = JsonSerializer.Deserialize<MedalShopReceipt>(record.Response)
                ?? throw new InvalidDataException("MedalShop receipt is null.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("MedalShop receipt JSON is invalid.", error);
        }

        var catalog = MedalShopCatalog.Shared;
        if (record.ReceiptFormat != ReceiptFormat || value.Version != ReceiptFormat ||
            value.SourceSha256 != catalog.SourceSha256 || value.Command != command || command != 259u ||
            op.Length != 16 || Hash(value.Request) != record.RequestSha256 ||
            !catalog.OffersById.TryGetValue(value.OfferId, out var offer) ||
            value.Quantity == 0 || value.Quantity > MaxSinglePurchaseQuantity ||
            value.ResetPeriod != offer.ResetPeriod ||
            value.CostWalletId != catalog.CurrenciesByType[offer.CostRewardType].WalletId ||
            value.TotalCost != checked(offer.CostQuantity * value.Quantity) ||
            value.BalanceBefore < value.TotalCost ||
            value.BalanceAfter != checked(value.BalanceBefore - value.TotalCost) ||
            value.RewardItemId != offer.DefinitionId ||
            value.RewardQuantity != checked(offer.Quantity * value.Quantity) ||
            value.PersonalAfter != checked(value.PersonalBefore + value.Quantity) ||
            (offer.PersonalLimit != 0 && value.PersonalAfter > offer.PersonalLimit) ||
            (offer.ServerLimit != 0 && (value.ServerAfter != checked(value.ServerBefore + value.Quantity) || value.ServerAfter > offer.ServerLimit)))
            throw new InvalidDataException("MedalShop receipt failed source or arithmetic integrity check.");

        var req = ExecuteFeatureActionRequest.Parser.ParseFrom(value.Request);
        if (req.OperationId != op || req.Feature != Feature || req.Action != "buy")
            throw new InvalidDataException("MedalShop receipt request identity differs.");
        return value;
    }

    private static (string ResetPeriod, uint PersonalLimit, uint ServerLimit, uint GlobalLimit) ResolveLimits(
        MedalShopOfferRule offer,
        ScopedPurchaseLimitService? scoped)
    {
        if (scoped is not null && scoped.TryGetRule("medal-shop", offer.OfferId, out var rule))
        {
            var pLim = TighterLimit(offer.PersonalLimit, rule.PersonalLimit);
            var sLim = TighterLimit(offer.ServerLimit, rule.ServerLimit);
            var gLim = TighterLimit(offer.GlobalLimit, rule.GlobalLimit);
            return (offer.ResetPeriod, pLim, sLim, gLim);
        }
        return (offer.ResetPeriod, offer.PersonalLimit, offer.ServerLimit, offer.GlobalLimit);
    }

    private static uint TighterLimit(uint baseLimit, uint overlayLimit)
    {
        if (baseLimit == 0u) return overlayLimit;
        if (overlayLimit == 0u) return baseLimit;
        return Math.Min(baseLimit, overlayLimit);
    }

    private static Dictionary<uint, ulong> ReadGlobalSnapshot(SaveData homeData, DateTimeOffset now, ScopedPurchaseLimitService? scoped)
    {
        var map = new Dictionary<uint, ulong>();
        if (scoped is null) return map;
        foreach (var o in MedalShopCatalog.Shared.Offers)
        {
            var eff = ResolveLimits(o, scoped);
            if (eff.GlobalLimit == 0) continue;
            var pk = PeriodKey(eff.ResetPeriod, now);
            map[o.OfferId] = scoped.ReadGlobalPurchased(homeData, "medal-shop", o.OfferId, pk);
        }
        return map;
    }

    private static byte[] BuildStateJson(
        SaveData data,
        ulong accountId,
        EnterWorldResponse world,
        DateTimeOffset now,
        ScopedPurchaseLimitService? scoped = null,
        Dictionary<uint, ulong>? globalSnapshot = null)
    {
        var catalog = MedalShopCatalog.Shared;
        var state = data.MedalShop;
        var balances = catalog.Currencies.Select(c => new
        {
            reward_type = c.RewardType,
            definition_id = 0u,
            wallet_id = c.WalletId,
            name = c.Name,
            icon = c.Icon,
            quantity = BalanceOf(world, c.WalletId)
        }).ToArray();

        var offers = catalog.Offers.Select(o =>
        {
            var eff = ResolveLimits(o, scoped);
            var pk = PeriodKey(eff.ResetPeriod, now);
            var personalPurchased = state?.PersonalPurchased.GetValueOrDefault(PersonalKey(accountId, o.OfferId, pk)) ?? 0uL;
            var serverPurchased = state?.ServerPurchased.GetValueOrDefault(ServerKey(o.OfferId, pk)) ?? 0uL;
            var globalPurchased = globalSnapshot is not null
                ? globalSnapshot.GetValueOrDefault(o.OfferId)
                : (data.ScopedLimits?.LocalGlobalPurchased.GetValueOrDefault(ScopedPurchaseLimitService.ScopeKey("medal-shop", o.OfferId, pk)) ?? 0uL);
            var quotaRem = Math.Min(
                Remaining(eff.PersonalLimit, personalPurchased),
                Math.Min(Remaining(eff.ServerLimit, serverPurchased), Remaining(eff.GlobalLimit, globalPurchased)));
            var walletBal = BalanceOf(world, catalog.CurrenciesByType[o.CostRewardType].WalletId);
            var affordable = o.CostQuantity > 0 ? walletBal / o.CostQuantity : 0uL;
            var maxBuy = Math.Min(Math.Min(quotaRem, affordable), MaxSinglePurchaseQuantity);
            var available = maxBuy > 0;
            var unavailableReason = available
                ? string.Empty
                : (quotaRem == 0
                    ? FormatLimitUnavailableReason(eff.PersonalLimit, personalPurchased, eff.ServerLimit, serverPurchased, eff.GlobalLimit, globalPurchased)
                    : $"斗罗，您的{catalog.CurrenciesByType[o.CostRewardType].Name}不足，无法完成兑换");

            return new
            {
                id = o.OfferId,
                sort = o.Sort,
                name = o.Name,
                item_type = o.RewardType,
                item_id = o.DefinitionId,
                quantity = o.Quantity,
                owned = ItemQuantity(world, o.DefinitionId),
                costs = new[]
                {
                    new
                    {
                        reward_type = o.CostRewardType,
                        definition_id = 0u,
                        quantity = o.CostQuantity
                    }
                },
                reset_period = eff.ResetPeriod,
                period_key = pk,
                personal_limit = eff.PersonalLimit,
                personal_purchased = personalPurchased,
                server_limit = eff.ServerLimit,
                server_purchased = serverPurchased,
                server_remaining = eff.ServerLimit == 0 ? 0uL : Remaining(eff.ServerLimit, serverPurchased),
                global_limit = eff.GlobalLimit,
                global_purchased = globalPurchased,
                global_remaining = eff.GlobalLimit == 0 ? 0uL : Remaining(eff.GlobalLimit, globalPurchased),
                max_purchase_count = checked((uint)maxBuy),
                available,
                unavailable_reason = unavailableReason,
                scoped_limits_text = FormatScopedLimitsText(eff.ResetPeriod, eff.PersonalLimit, personalPurchased, eff.ServerLimit, serverPurchased, eff.GlobalLimit, globalPurchased),
                purchase_limit_text = FormatPurchaseLimitText(eff.ResetPeriod, eff.PersonalLimit, personalPurchased, eff.ServerLimit, serverPurchased, eff.GlobalLimit, globalPurchased)
            };
        }).ToArray();

        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            rule_version = ReceiptFormat,
            source_sha256 = catalog.SourceSha256,
            server_time = now.ToUnixTimeSeconds(),
            balances,
            offers
        });
    }

    private static ExecuteFeatureActionResponse BuildResponse(
        SaveData data,
        ulong accountId,
        EnterWorldResponse world,
        DateTimeOffset now,
        MedalShopOfferRule offer,
        uint quantity,
        bool replayed,
        ResourceGrantCommit grant,
        ScopedPurchaseLimitService? scoped = null,
        Dictionary<uint, ulong>? globalSnapshot = null)
    {
        var stateBytes = BuildStateJson(data, accountId, world, now, scoped, globalSnapshot);
        using var stateDoc = JsonDocument.Parse(stateBytes);
        var resultJson = JsonSerializer.SerializeToUtf8Bytes(new
        {
            rule_version = ReceiptFormat,
            action = "buy",
            offer_id = offer.OfferId,
            quantity,
            replayed,
            state = stateDoc.RootElement
        });
        var response = new ExecuteFeatureActionResponse
        {
            ResultJson = ByteString.CopyFrom(resultJson),
            Grant = grant
        };
        var itemQty = ItemQuantity(world, offer.DefinitionId);
        response.ItemStacks.Add(new ItemStack { ItemId = offer.DefinitionId, Quantity = itemQty });
        response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(c => c.Clone()));
        return response;
    }

    private static ResourceGrantCommit BuildReplayedGrant(MedalShopOfferRule offer, uint quantity, EnterWorldResponse world)
    {
        var grant = new ResourceGrantCommit();
        grant.Rewards.Add(new ResourceRewardSummary
        {
            RewardType = offer.RewardType,
            DefinitionId = offer.DefinitionId,
            Quantity = checked(offer.Quantity * quantity)
        });
        grant.ItemStacks.Add(new ItemStack { ItemId = offer.DefinitionId, Quantity = ItemQuantity(world, offer.DefinitionId) });
        grant.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(c => new ResourceCurrencyBalanceSet
        {
            CurrencyId = c.CurrencyId,
            Balance = c.Balance
        }));
        return grant;
    }

    private static ulong BalanceOf(EnterWorldResponse world, uint walletId) =>
        world.Wallet.Baseline.Currencies.SingleOrDefault(c => c.CurrencyId == walletId)?.Balance ?? 0uL;

    private static ulong ItemQuantity(EnterWorldResponse world, uint itemId) =>
        world.Inventory.Baseline.Items.SingleOrDefault(i => i.ItemId == itemId)?.Quantity ?? 0uL;

    private static string PersonalKey(ulong accountId, uint offerId, uint periodKey) =>
        FormattableString.Invariant($"{accountId}/{offerId}/{periodKey}");

    private static string ServerKey(uint offerId, uint periodKey) =>
        FormattableString.Invariant($"{offerId}/{periodKey}");

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);

    private sealed record BuyPayload(uint offer_id, uint quantity);
}
