using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using Google.Protobuf;
using LocalEdition.PlayerActions;

namespace LocalEdition.Server;

public sealed record ScopedPurchaseLimitRule(
    [property: JsonPropertyName("scope")] string Scope,
    [property: JsonPropertyName("offerId")] uint OfferId,
    [property: JsonPropertyName("resetPeriod")] string ResetPeriod,
    [property: JsonPropertyName("personalLimit")] uint PersonalLimit,
    [property: JsonPropertyName("serverLimit")] uint ServerLimit,
    [property: JsonPropertyName("globalLimit")] uint GlobalLimit);

public sealed class ScopedPurchaseLocalState
{
    public Dictionary<string, ulong> PersonalPurchased { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, ulong> ServerPurchased { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, ulong> LocalGlobalPurchased { get; set; } = new(StringComparer.Ordinal);
}

public sealed class ScopedPurchaseGlobalState
{
    public Dictionary<string, ulong> GlobalPurchased { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, ScopedGlobalOpRecord> CommittedOps { get; set; } = new(StringComparer.Ordinal);
}

public sealed record ScopedGlobalOpRecord(
    string Scope,
    uint OfferId,
    uint PeriodKey,
    uint Quantity);

public sealed class ScopedPurchaseLimitCatalog
{
    public const string RuleVersion = "scoped-purchase-limits-v1";
    private static readonly HashSet<string> AllowedScopes = new(["medal-shop", "value-sale", "normal-shop"], StringComparer.Ordinal);

    private static readonly Lazy<ScopedPurchaseLimitCatalog> EmbeddedInstance = new(LoadEmbedded);
    public static ScopedPurchaseLimitCatalog Embedded => EmbeddedInstance.Value;

    public string SourceSha256 { get; }
    public IReadOnlyList<ScopedPurchaseLimitRule> Rules { get; }
    public IReadOnlyDictionary<(string Scope, uint OfferId), ScopedPurchaseLimitRule> RulesByKey { get; }

    private ScopedPurchaseLimitCatalog(string sha256, ScopedPurchaseLimitRule[] rules)
    {
        SourceSha256 = sha256;
        Rules = Array.AsReadOnly(rules);
        RulesByKey = rules.ToDictionary(r => (r.Scope, r.OfferId));
    }

    public bool TryGetRule(string scope, uint offerId, out ScopedPurchaseLimitRule rule) =>
        RulesByKey.TryGetValue((scope, offerId), out rule!);

    public static ScopedPurchaseLimitCatalog Load(string? catalogRoot)
    {
        if (!string.IsNullOrWhiteSpace(catalogRoot))
        {
            var diskPath = Path.Combine(catalogRoot, "scoped-purchase-limits-v1", "SourceRules.json");
            if (File.Exists(diskPath))
                return Parse(File.ReadAllBytes(diskPath));
        }
        return Embedded;
    }

    private static ScopedPurchaseLimitCatalog LoadEmbedded()
    {
        using var stream = typeof(ScopedPurchaseLimitCatalog).Assembly.GetManifestResourceStream("ScopedPurchaseLimits.source.json")
            ?? throw new InvalidDataException("Missing embedded ScopedPurchaseLimits.source.json rules.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return Parse(copy.ToArray());
    }

    public static ScopedPurchaseLimitCatalog Parse(byte[] bytes)
    {
        var sha = Convert.ToHexString(SHA256.HashData(bytes));
        var doc = JsonSerializer.Deserialize<SourceDoc>(bytes, new JsonSerializerOptions
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip
        }) ?? throw new InvalidDataException("ScopedPurchaseLimits rules JSON is malformed.");

        if (doc.RuleVersion != RuleVersion || doc.Rules is null)
            throw new InvalidDataException("ScopedPurchaseLimits rules missing valid ruleVersion or rules array.");

        var seen = new HashSet<(string, uint)>();
        foreach (var r in doc.Rules)
        {
            if (string.IsNullOrWhiteSpace(r.Scope) || !AllowedScopes.Contains(r.Scope) || r.OfferId == 0 ||
                !ScopedPurchaseLimitsCore.IsValidPeriod(r.ResetPeriod) ||
                (r.PersonalLimit == 0 && r.ServerLimit == 0 && r.GlobalLimit == 0) ||
                !seen.Add((r.Scope, r.OfferId)))
                throw new InvalidDataException($"Invalid or duplicate scoped limit rule ({r.Scope}/{r.OfferId}).");
        }
        return new ScopedPurchaseLimitCatalog(sha, doc.Rules);
    }

    private sealed record SourceDoc(
        [property: JsonPropertyName("ruleVersion")] string RuleVersion,
        [property: JsonPropertyName("rules")] ScopedPurchaseLimitRule[] Rules);
}

public sealed record ScopedGlobalReservation(
    bool UsedCrossStore,
    bool FreshlyReserved,
    string CrossOpKey,
    ulong GlobalBefore,
    ulong GlobalAfter);

public sealed class ScopedPurchaseLimitService(
    LocalStore store,
    TimeProvider clock,
    string catalogRoot,
    uint zoneId = 1u,
    Func<CrossWorldStore?>? crossStoreResolver = null,
    ScopedPurchaseLimitCatalog? overrideCatalog = null)
{
    public const string Feature = "scoped-limits-v1";
    private readonly ScopedPurchaseLimitCatalog _catalog = overrideCatalog ?? ScopedPurchaseLimitCatalog.Load(catalogRoot);

    public ScopedPurchaseLimitCatalog Catalog => _catalog;

    public static uint PeriodKey(string resetPeriod, long serverUnixSeconds) =>
        ScopedPurchaseLimitsCore.PeriodKey(resetPeriod, serverUnixSeconds);

    public static ulong EffectiveRemaining(uint personalLimit, ulong personalPurchased, uint serverLimit, ulong serverPurchased, uint globalLimit, ulong globalPurchased) =>
        ScopedPurchaseLimitsCore.EffectiveRemaining(personalLimit, personalPurchased, serverLimit, serverPurchased, globalLimit, globalPurchased);

    public static string UnavailableReason(uint personalLimit, ulong personalPurchased, uint serverLimit, ulong serverPurchased, uint globalLimit, ulong globalPurchased) =>
        ScopedPurchaseLimitsCore.UnavailableReason(personalLimit, personalPurchased, serverLimit, serverPurchased, globalLimit, globalPurchased);

    public static string FormatSummary(string resetPeriod, uint personalLimit, ulong personalPurchased, uint serverLimit, ulong serverPurchased, uint globalLimit, ulong globalPurchased) =>
        ScopedPurchaseLimitsCore.FormatSummary(resetPeriod, personalLimit, personalPurchased, serverLimit, serverPurchased, globalLimit, globalPurchased);

    public static void WriteServerLimit(DLHH.Protocol.Activity.V1.ValueSaleOffer offer, uint serverLimit, ulong serverRemaining) =>
        ScopedPurchaseLimitsWire.WriteServerLimit(offer, serverLimit, serverRemaining);

    public static (uint ServerLimit, ulong ServerRemaining) ReadServerLimit(DLHH.Protocol.Activity.V1.ValueSaleOffer offer) =>
        ScopedPurchaseLimitsWire.ReadServerLimit(offer);

    public static (uint ServerLimit, ulong ServerRemaining) ReadOfferExtensionFields(byte[] wire) =>
        ScopedPurchaseLimitsWire.ReadOfferExtensionFields(wire);

    public static void WriteResponseServerRemaining(DLHH.Protocol.Activity.V1.PurchaseValueSaleOfferResponse response, ulong serverRemaining) =>
        ScopedPurchaseLimitsWire.WriteResponseServerRemaining(response, serverRemaining);

    public static bool TryReadResponseServerRemaining(DLHH.Protocol.Activity.V1.PurchaseValueSaleOfferResponse response, out ulong serverRemaining) =>
        ScopedPurchaseLimitsWire.TryReadResponseServerRemaining(response, out serverRemaining);

    public static bool TryReadResponseServerRemaining(byte[] wire, out ulong serverRemaining) =>
        ScopedPurchaseLimitsWire.TryReadResponseServerRemaining(wire, out serverRemaining);

    public static string ScopeKey(string scope, uint offerId, uint periodKey) =>
        FormattableString.Invariant($"{scope}/{offerId}/{periodKey}");

    public static string PersonalScopeKey(string scope, ulong accountId, uint offerId, uint periodKey) =>
        FormattableString.Invariant($"{scope}/{accountId}/{offerId}/{periodKey}");

    public static string CrossOpKey(uint zoneId, ulong accountId, string opHex) =>
        FormattableString.Invariant($"{zoneId}/{accountId}/{opHex}");

    public bool TryGetRule(string scope, uint offerId, out ScopedPurchaseLimitRule rule) =>
        _catalog.TryGetRule(scope, offerId, out rule);

    public ulong ReadGlobalPurchased(SaveData homeData, string scope, uint offerId, uint periodKey)
    {
        var key = ScopeKey(scope, offerId, periodKey);
        var cross = crossStoreResolver?.Invoke();
        if (cross is not null)
        {
            return cross.ReadProjection(c => c.ScopedPurchaseLimits?.GlobalPurchased.GetValueOrDefault(key) ?? 0uL);
        }
        return homeData.ScopedLimits?.LocalGlobalPurchased.GetValueOrDefault(key) ?? 0uL;
    }

    public ulong ReadServerPurchased(SaveData homeData, string scope, uint offerId, uint periodKey)
    {
        var key = ScopeKey(scope, offerId, periodKey);
        if (scope == "medal-shop" && homeData.MedalShop is { } ms)
        {
            var msKey = FormattableString.Invariant($"{offerId}/{periodKey}");
            if (ms.ServerPurchased.TryGetValue(msKey, out var msCount)) return msCount;
        }
        return homeData.ScopedLimits?.ServerPurchased.GetValueOrDefault(key) ?? 0uL;
    }

    public ulong ReadPersonalPurchased(SaveData homeData, string scope, ulong accountId, uint offerId, uint periodKey)
    {
        var key = PersonalScopeKey(scope, accountId, offerId, periodKey);
        if (scope == "medal-shop" && homeData.MedalShop is { } ms)
        {
            var msKey = FormattableString.Invariant($"{accountId}/{offerId}/{periodKey}");
            if (ms.PersonalPurchased.TryGetValue(msKey, out var msCount)) return msCount;
        }
        return homeData.ScopedLimits?.PersonalPurchased.GetValueOrDefault(key) ?? 0uL;
    }

    // Lock-order safe: ALWAYS reserve cross global quota BEFORE acquiring LocalStore.Commit!
    public ScopedGlobalReservation? ReserveCrossGlobalIfNeeded(
        ulong accountId,
        string opHex,
        string scope,
        uint offerId,
        uint periodKey,
        uint globalLimit,
        uint quantity,
        ResultCode limitExhaustedCode = ResultCode.RequestConflict)
    {
        if (globalLimit == 0u) return null;
        var cross = crossStoreResolver?.Invoke();
        if (cross is null) return null;

        var key = ScopeKey(scope, offerId, periodKey);
        var opKey = CrossOpKey(zoneId, accountId, opHex);
        bool freshlyReserved = false;
        ulong globalBefore = 0uL;
        ulong globalAfter = 0uL;

        cross.Commit(c =>
        {
            var state = c.ScopedPurchaseLimits ?? new ScopedPurchaseGlobalState();
            if (state.CommittedOps.TryGetValue(opKey, out var existing))
            {
                if (existing.Scope != scope || existing.OfferId != offerId ||
                    existing.PeriodKey != periodKey || existing.Quantity != quantity)
                    throw new CommandRejectedException(ResultCode.RequestConflict, "跨服限购操作号已被其他参数占用。");
                globalAfter = state.GlobalPurchased.GetValueOrDefault(key);
                globalBefore = globalAfter >= quantity ? globalAfter - quantity : 0uL;
                return false;
            }

            globalBefore = state.GlobalPurchased.GetValueOrDefault(key);
            globalAfter = checked(globalBefore + quantity);
            if (globalAfter > globalLimit)
                throw new CommandRejectedException(limitExhaustedCode, "全服兑换次数已用完");

            state.GlobalPurchased[key] = globalAfter;
            state.CommittedOps[opKey] = new ScopedGlobalOpRecord(scope, offerId, periodKey, quantity);
            c.ScopedPurchaseLimits = state;
            freshlyReserved = true;
            return true;
        });

        return new ScopedGlobalReservation(true, freshlyReserved, opKey, globalBefore, globalAfter);
    }

    public void RollbackCrossGlobalReservation(ScopedGlobalReservation? reservation)
    {
        if (reservation is null || !reservation.UsedCrossStore || !reservation.FreshlyReserved) return;
        var cross = crossStoreResolver?.Invoke();
        if (cross is null) return;

        cross.Commit(c =>
        {
            var state = c.ScopedPurchaseLimits;
            if (state is null || !state.CommittedOps.Remove(reservation.CrossOpKey, out var rec))
                return false;
            var key = ScopeKey(rec.Scope, rec.OfferId, rec.PeriodKey);
            if (state.GlobalPurchased.TryGetValue(key, out var cur))
            {
                var updated = cur > rec.Quantity ? cur - rec.Quantity : 0uL;
                if (updated == 0uL) state.GlobalPurchased.Remove(key);
                else state.GlobalPurchased[key] = updated;
            }
            return true;
        });
    }

    public (ulong LocalGlobalBefore, ulong LocalGlobalAfter) CommitLocalGlobalIfSingleZone(
        SaveData homeData,
        ScopedGlobalReservation? crossReservation,
        string scope,
        uint offerId,
        uint periodKey,
        uint globalLimit,
        uint quantity,
        ResultCode limitExhaustedCode = ResultCode.RequestConflict)
    {
        if (globalLimit == 0u) return (0uL, 0uL);
        if (crossReservation is { UsedCrossStore: true })
            return (crossReservation.GlobalBefore, crossReservation.GlobalAfter);

        var key = ScopeKey(scope, offerId, periodKey);
        var state = homeData.ScopedLimits ?? new ScopedPurchaseLocalState();
        var before = state.LocalGlobalPurchased.GetValueOrDefault(key);
        var after = checked(before + quantity);
        if (after > globalLimit)
            throw new CommandRejectedException(limitExhaustedCode, "全服兑换次数已用完");
        state.LocalGlobalPurchased[key] = after;
        homeData.ScopedLimits = state;
        return (before, after);
    }

    public (ulong ServerBefore, ulong ServerAfter) CommitLocalServerLimit(
        SaveData homeData,
        string scope,
        uint offerId,
        uint periodKey,
        uint serverLimit,
        uint quantity,
        ResultCode limitExhaustedCode = ResultCode.RequestConflict)
    {
        if (serverLimit == 0u) return (0uL, 0uL);
        var key = ScopeKey(scope, offerId, periodKey);
        var state = homeData.ScopedLimits ?? new ScopedPurchaseLocalState();
        var before = state.ServerPurchased.GetValueOrDefault(key);
        var after = checked(before + quantity);
        if (after > serverLimit)
            throw new CommandRejectedException(limitExhaustedCode, "本服兑换次数已用完");
        state.ServerPurchased[key] = after;
        homeData.ScopedLimits = state;
        return (before, after);
    }

    public (ulong PersonalBefore, ulong PersonalAfter) CommitLocalPersonalLimit(
        SaveData homeData,
        ulong accountId,
        string scope,
        uint offerId,
        uint periodKey,
        uint personalLimit,
        uint quantity,
        ResultCode limitExhaustedCode = ResultCode.RequestConflict)
    {
        var key = PersonalScopeKey(scope, accountId, offerId, periodKey);
        var state = homeData.ScopedLimits ?? new ScopedPurchaseLocalState();
        var before = state.PersonalPurchased.GetValueOrDefault(key);
        var after = checked(before + quantity);
        if (personalLimit != 0u && after > personalLimit)
            throw new CommandRejectedException(limitExhaustedCode, "个人兑换次数已用完");
        state.PersonalPurchased[key] = after;
        homeData.ScopedLimits = state;
        return (before, after);
    }

    public GetFeatureViewResponse GetView(ulong accountId, GetFeatureViewRequest request, ReadOnlySpan<byte> wire)
    {
        var canonical = new GetFeatureViewRequest { Feature = Feature, View = "state" };
        if (request.Feature != Feature || request.View != "state" || !wire.SequenceEqual(canonical.ToByteArray()))
            throw new CommandRejectedException(ResultCode.BadPayload, "三级限购查询只接受 canonical state 请求。");

        var homeData = store.ReadBusiness();
        _ = WorldService.RequireAccount(homeData, accountId);
        var now = clock.GetUtcNow();
        var unixSec = now.ToUnixTimeSeconds();
        var hasCross = crossStoreResolver?.Invoke() is not null;

        var rows = _catalog.Rules.Select(r =>
        {
            var pk = ScopedPurchaseLimitsCore.PeriodKey(r.ResetPeriod, unixSec);
            var pUsed = ReadPersonalPurchased(homeData, r.Scope, accountId, r.OfferId, pk);
            var sUsed = ReadServerPurchased(homeData, r.Scope, r.OfferId, pk);
            var gUsed = ReadGlobalPurchased(homeData, r.Scope, r.OfferId, pk);
            var effRem = ScopedPurchaseLimitsCore.EffectiveRemaining(r.PersonalLimit, pUsed, r.ServerLimit, sUsed, r.GlobalLimit, gUsed);
            return new
            {
                scope = r.Scope,
                offer_id = r.OfferId,
                reset_period = r.ResetPeriod,
                period_key = pk,
                personal_limit = r.PersonalLimit,
                personal_purchased = pUsed,
                personal_remaining = r.PersonalLimit == 0 ? 0uL : ScopedPurchaseLimitsCore.Remaining(r.PersonalLimit, pUsed),
                server_limit = r.ServerLimit,
                server_purchased = sUsed,
                server_remaining = r.ServerLimit == 0 ? 0uL : ScopedPurchaseLimitsCore.Remaining(r.ServerLimit, sUsed),
                global_limit = r.GlobalLimit,
                global_purchased = gUsed,
                global_remaining = r.GlobalLimit == 0 ? 0uL : ScopedPurchaseLimitsCore.Remaining(r.GlobalLimit, gUsed),
                has_quota = effRem > 0uL,
                scoped_limits_text = ScopedPurchaseLimitsCore.FormatSummary(r.ResetPeriod, r.PersonalLimit, pUsed, r.ServerLimit, sUsed, r.GlobalLimit, gUsed),
                purchase_limit_text = ScopedPurchaseLimitsCore.FormatPurchaseSummary(r.ResetPeriod, r.PersonalLimit, pUsed, r.ServerLimit, sUsed, r.GlobalLimit, gUsed),
                unavailable_reason = effRem == 0uL ? ScopedPurchaseLimitsCore.UnavailableReason(r.PersonalLimit, pUsed, r.ServerLimit, sUsed, r.GlobalLimit, gUsed) : string.Empty
            };
        }).ToArray();

        return new GetFeatureViewResponse
        {
            ProjectionJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new
            {
                rule_version = ScopedPurchaseLimitCatalog.RuleVersion,
                source_sha256 = _catalog.SourceSha256,
                zone_id = zoneId,
                cross_enabled = hasCross,
                server_time = unixSec,
                offers = rows
            }))
        };
    }
}
