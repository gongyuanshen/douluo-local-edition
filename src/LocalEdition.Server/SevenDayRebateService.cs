using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Profile.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class SevenDayRebateService(LocalStore store, TimeProvider clock, string catalogRoot)
{
    public const string Version = SevenDayRebateCatalog.Version;
    public const ulong ActivityId = 8000000000000019;
    public const uint WindowId = 1;
    private static SevenDayRebateCatalog Catalog => SevenDayRebateCatalog.Shared;
    private readonly Lazy<AcquisitionRewards> rewards = new(() => new(catalogRoot));

    public GetHomeActivityDetailResponse GetDetail(ulong owner, GetHomeActivityDetailRequest request)
    {
        if (!request.Equals(new GetHomeActivityDetailRequest { ActivityId = ActivityId, WindowId = WindowId }))
            throw Reject(ResultCode.BadPayload, "七日返钻详情参数无效。");
        return store.ReadActivityProjection(data => new GetHomeActivityDetailResponse { SpendRefund = Project(data, owner, clock.GetUtcNow()) });
    }

    public ClaimCumulativeSpendTierResponse Claim(ulong owner, ClaimCumulativeSpendTierRequest request)
    {
        ValidateWire(request, request.ToByteArray());
        var wire = request.ToByteArray();
        var key = $"{owner}/155/{Convert.ToHexString(request.OpId.Span)}";
        var hash = FormationReceiptPolicy.Hash(wire);
        return store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var saved)) return null;
            if (saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "操作编号已用于其他参数。");
            ValidateOperation(saved, key, 155);
            var result = ClaimCumulativeSpendTierResponse.Parser.ParseFrom(saved.Response);
            var account = WorldService.RequireAccount(data, owner);
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.Settle(world, clock.GetUtcNow());
            rewards.Value.Reconcile(result.Grant, world);
            result.Replayed = true;
            return result;
        }, data =>
        {
            var now = clock.GetUtcNow();
            var detail = Project(data, owner, now);
            if (!detail.Claimable) throw Reject(ResultCode.ActivityUnavailable, "返钻未成熟、已领取、金额为零或已过领取期。");
            var account = WorldService.RequireAccount(data, owner);
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.Settle(world, now);
            var before = Clone(account);
            before.World = world.ToByteArray();
            var audit = data.FormationReceiptAudit!;
            var fact = new SevenDayRebateClaim(SevenDayRebateCatalog.SourceSha256, checked((long)detail.StartsAtMs), detail.Spent,
                JsonSerializer.SerializeToUtf8Bytes(before), wire, audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts));
            var grant = rewards.Value.Grant(account, world, now, [Reward(detail.Refund)]);
            var response = new ClaimCumulativeSpendTierResponse { OpId = request.OpId, ActivityId = ActivityId, WindowId = WindowId,
                TierId = 1, Progress = detail.Spent, ClaimedMask = 1, Grant = grant };
            var record = new OperationRecord { ReceiptFormat = Version, SevenDayRebateClaim = fact,
                RequestSha256 = hash, CommittedAtMs = now.ToUnixTimeMilliseconds(), Response = response.ToByteArray(),
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256 };
            ValidateOperation(record, key, 155);
            account.World = world.ToByteArray();
            data.Operations.Add(key, record);
            FormationReceiptPolicy.AddCurrent(data, key, record);
            RefreshHome(data, world, now);
            account.World = world.ToByteArray();
            return response;
        });
    }

    public static void ValidateWire(ClaimCumulativeSpendTierRequest request, byte[] wire)
    {
        if (request.OpId.Length != 16 || !request.Equals(new ClaimCumulativeSpendTierRequest
            { OpId = request.OpId, ActivityId = ActivityId, WindowId = WindowId, TierId = 1 }) || !wire.AsSpan().SequenceEqual(request.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "七日返钻领取参数无效。");
    }

    private static SpendRefundDetail Project(SaveData data, ulong owner, DateTimeOffset now)
    {
        var state = data.SevenDayRebate ?? throw Reject(ResultCode.ActivityUnavailable, "七日返钻尚未显式启用。");
        _ = WorldService.RequireAccount(data, owner);
        var window = state.Windows.SingleOrDefault(row => row.AccountId == owner)
            ?? throw Reject(ResultCode.ActivityUnavailable, "该角色没有七日返钻窗口。");
        var at = now.ToUnixTimeMilliseconds();
        if (at < window.OpeningAtMs) throw new InvalidDataException("Seven-day rebate clock predates the role opening.");
        var spent = Total(state, owner);
        var refund = Catalog.Refund(spent);
        var end = Catalog.SpendEndsAtMs(window.OpeningAtMs);
        var claimEnd = Catalog.ClaimEndsAtMs(window.OpeningAtMs);
        var claimed = data.Operations.Any(pair => Owner(pair.Key) == owner && IsReceipt(pair.Value));
        return new SpendRefundDetail { ActivityId = ActivityId, WindowId = WindowId, StartsAtMs = checked((ulong)window.OpeningAtMs),
            SpendEndsAtMs = checked((ulong)end), ClaimEndsAtMs = checked((ulong)claimEnd), Spent = spent, Refund = refund,
            // The existing native detail mapper uses wallet ID3; actual grants retain source reward95/0.
            Reward = new ActivityConfiguredReward { Kind = ActivityConfiguredReward.Types.Kind.Currency, DefinitionId = 3, Quantity = refund }, Claimed = claimed,
            Claimable = at >= end && at < claimEnd && refund > 0 && !claimed };
    }

    public static void RefreshHome(SaveData data, EnterWorldResponse world, DateTimeOffset now)
    {
        if (data.SevenDayRebate is null) return;
        var detail = Project(data, world.Profile.Baseline.Role.PlayerId, now);
        var home = world.Home.Baseline;
        var entry = home.Activities.SingleOrDefault(row => row.DefinitionId == 19);
        if (entry is not null && entry.ActivityId != ActivityId) throw new InvalidDataException("Home definition19 belongs to another activity.");
        var at = checked((ulong)now.ToUnixTimeMilliseconds());
        if (at >= detail.ClaimEndsAtMs)
        {
            if (entry is not null) home.Activities.Remove(entry);
            return;
        }
        if (entry is null) { entry = new ActivityEntry { ActivityId = ActivityId, DefinitionId = 19 }; home.Activities.Add(entry); }
        entry.WindowId = WindowId;
        entry.RedDot = detail.Claimable;
        var next = at < detail.SpendEndsAtMs ? detail.SpendEndsAtMs : detail.ClaimEndsAtMs;
        if (home.NextBoundaryMs <= at || home.NextBoundaryMs > next) home.NextBoundaryMs = next;
    }

    internal static void InitializeNewRole(SaveData data, AccountRecord account, CreateRoleRequest request, DateTimeOffset now)
    {
        if (data.SevenDayRebate is not { } state) return;
        var at = now.ToUnixTimeMilliseconds();
        if (at < state.ActivatedAtMs || account.CreationRequestHash != FormationReceiptPolicy.Hash(request.ToByteArray()) ||
            state.Windows.Any(row => row.AccountId == account.AccountId))
            throw new InvalidDataException("Seven-day rebate opening is not a fresh real CreateRole transaction.");
        data.SevenDayRebate = Seal(data, state with { Windows = [.. state.Windows,
            new(account.AccountId, at, false, account.CreationRequestHash)] });
    }

    internal static void ObserveProgress(SaveData prior, SaveData pending) =>
        ReviewCoverage(pending, prior.SevenDayRebate is not null ? prior : null);

    public static bool IsReceipt(OperationRecord record) => record.ReceiptFormat == Version || record.SevenDayRebateClaim is not null;

    public static void ValidateOperation(OperationRecord record, string key, uint command)
    {
        var fact = record.SevenDayRebateClaim ?? throw new InvalidDataException("Seven-day rebate receipt is missing its source fact.");
        var response = ClaimCumulativeSpendTierResponse.Parser.ParseFrom(record.Response);
        var request = ClaimCumulativeSpendTierRequest.Parser.ParseFrom(fact.Request);
        try { ValidateWire(request, fact.Request); }
        catch (CommandRejectedException e) { throw new InvalidDataException("Seven-day rebate saved request is noncanonical.", e); }
        var account = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount) ?? throw new InvalidDataException("Rebate before-account is null.");
        var amount = Catalog.Refund(fact.Spent);
        if (command != 155 || key != $"{account.AccountId}/155/{Convert.ToHexString(request.OpId.Span)}" ||
            record.ReceiptFormat != Version || fact.SourceSha256 != SevenDayRebateCatalog.SourceSha256 ||
            record.RequestSha256 != FormationReceiptPolicy.Hash(fact.Request) || amount == 0 ||
            record.CommittedAtMs < Catalog.SpendEndsAtMs(fact.OpeningAtMs) || record.CommittedAtMs >= Catalog.ClaimEndsAtMs(fact.OpeningAtMs) ||
            response.OpId != request.OpId || response.ActivityId != ActivityId || response.WindowId != WindowId || response.TierId != 1 ||
            response.Progress != fact.Spent || response.ClaimedMask != 1 || response.Replayed || response.Grant is null ||
            response.Grant.Rewards.Count != 1 || !response.Grant.Rewards[0].Equals(Reward(amount)) || fact.BeforeReceiptCount < 0 || !Hex(fact.BeforeReceiptSha256))
            throw new InvalidDataException("Seven-day rebate claim contradicts its exact request, window, source or reward.");
    }

    internal static void ValidateState(SaveData data, Func<OperationRecord, string>? hashRecord = null)
    {
        if (data.SevenDayRebate is not { } state)
        {
            if (data.FormationReceiptAudit?.SevenDayRebateActivationSha256 is not null || data.Operations.Values.Any(IsReceipt))
                throw new InvalidDataException("Seven-day rebate state or receipts lost their signed activation.");
            return;
        }
        if (state.Version != Version || state.SourceSha256 != SevenDayRebateCatalog.SourceSha256 || !Hex(state.BeforeSaveSha256) ||
            state.ActivatedAtMs <= 0 || state.Rules is null || state.BaselineOperationKeys is null || state.Windows is null || state.Spends is null ||
            !Hex(state.Signature))
            throw new InvalidDataException("Seven-day rebate activation, windows or ledger fails its independent HMAC/shape.");
        var authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("Seven-day rebate requires its independent paired authority.");
        var memo = BeforeAccountOwners.GetValue(authority, static _ => new BeforeAccountOwnerMemo());
        using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, authority.SigningKey);
        var fingerprint = CanonicalJsonHash.Finish(hash, state, FingerprintJson);
        var verifiedLedger = memo.Matches(fingerprint);
        if ((!verifiedLedger && !CryptographicOperations.FixedTimeEquals(Sign(data, state), Convert.FromHexString(state.Signature))) ||
            state.BaselineOperationKeys.Distinct(StringComparer.Ordinal).Count() != state.BaselineOperationKeys.Length ||
            state.BaselineOperationKeys.Any(key => !data.Operations.ContainsKey(key)) ||
            state.Windows.Select(row => row.AccountId).Distinct().Count() != state.Windows.Length ||
            state.Spends.Select(row => row.OperationKey).Distinct(StringComparer.Ordinal).Count() != state.Spends.Length ||
            data.FormationReceiptAudit?.SevenDayRebateActivationSha256 != ActivationHash(state))
            throw new InvalidDataException("Seven-day rebate activation, windows or ledger fails its independent HMAC/shape.");
        var windows = state.Windows.ToDictionary(window => window.AccountId);
        var baseline = state.BaselineOperationKeys.ToHashSet(StringComparer.Ordinal);
        var totals = new Dictionary<ulong, ulong>();
        foreach (var window in state.Windows)
        {
            var account = WorldService.RequireAccount(data, window.AccountId);
            if (account.World is null || window.CreationRequestHash != account.CreationRequestHash || !Hex(window.CreationRequestHash) ||
                window.OpeningAtMs < state.ActivatedAtMs || window.ExistingRole && window.OpeningAtMs != state.ActivatedAtMs)
                throw new InvalidDataException("Seven-day rebate role window is detached from explicit activation or real creation.");
            _ = Catalog.ClaimEndsAtMs(window.OpeningAtMs);
        }
        var ownerScan = verifiedLedger ? null : memo.Begin();
        foreach (var fact in state.Spends)
        {
            if (!data.Operations.TryGetValue(fact.OperationKey, out var record) || (hashRecord is null ? FormationReceiptPolicy.RecordHash(record) : hashRecord(record)) != fact.RecordSha256 ||
                !ExpectedSpend(windows, baseline, fact.OperationKey, record, out var owner) ||
                ownerScan is not null && ownerScan.Read(fact.BeforeAccount) != owner)
                throw new InvalidDataException("Seven-day rebate spending fact has a wrong source, before-account or eligible window.");
            totals[owner] = checked(totals.GetValueOrDefault(owner) + fact.GrossCost);
        }
        var claims = data.Operations.Where(pair => IsReceipt(pair.Value)).ToArray();
        if (claims.Select(pair => Owner(pair.Key)).Distinct().Count() != claims.Length)
            throw new InvalidDataException("Seven-day rebate role claimed more than once.");
        foreach (var pair in claims)
        {
            ValidateOperation(pair.Value, pair.Key, 155);
            var fact = pair.Value.SevenDayRebateClaim!;
            var owner = Owner(pair.Key);
            var window = windows[owner];
            if (fact.OpeningAtMs != window.OpeningAtMs || fact.Spent != totals.GetValueOrDefault(owner) ||
                data.FormationReceiptAudit is not { } audit || fact.BeforeReceiptCount >= audit.CurrentReceipts.Length ||
                audit.CurrentReceipts[fact.BeforeReceiptCount].OperationKey != pair.Key ||
                fact.BeforeReceiptSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..fact.BeforeReceiptCount]))
                throw new InvalidDataException("Seven-day rebate claim differs from its complete frozen spending or original append prefix.");
        }
        if (ownerScan is not null)
        {
            ownerScan.Complete();
            memo.Accept(fingerprint);
        }
    }

    internal static void ValidateCoverage(SaveData data) => ReviewCoverage(data, null);

    private static void ReviewCoverage(SaveData data, SaveData? prior)
    {
        if (data.SevenDayRebate is not { } state) return;
        var windows = state.Windows.ToDictionary(window => window.AccountId);
        var baseline = state.BaselineOperationKeys.ToHashSet(StringComparer.Ordinal);
        var remaining = state.Spends.Select(row => row.OperationKey).ToHashSet(StringComparer.Ordinal);
        var nextClock = new Dictionary<ulong, long>();
        var priorClock = prior is null ? null : ActivityReceiptReadIndex.RebateClock(prior);
        var added = new List<SevenDayRebateSpend>();
        var invalidCoverage = false;
        foreach (var (key, record) in data.Operations)
        {
            var appended = prior is not null && !prior.Operations.ContainsKey(key);
            var parsed = TrySplitKey(key, out var account, out var operation);
            var expense = parsed && ExpenseSource(operation);
            var inBaseline = baseline.Contains(key);
            if (!ulong.TryParse(account, NumberStyles.None, CultureInfo.InvariantCulture, out var owner) || owner == 0)
            {
                if (appended || expense && !inBaseline) _ = Owner(key);
                continue;
            }

            var at = record.CommittedAtMs;
            if (at > nextClock.GetValueOrDefault(owner)) nextClock[owner] = at;
            if (!expense || !windows.TryGetValue(owner, out var window)) continue;
            var end = Catalog.SpendEndsAtMs(window.OpeningAtMs);
            var expected = !inBaseline && at >= window.OpeningAtMs && at < end;
            var recorded = false;
            if (appended)
            {
                var before = WorldService.RequireAccount(prior!, owner);
                priorClock ??= LatestOperationByOwner(prior!);
                var acceptedAt = Math.Max(window.OpeningAtMs, priorClock.GetValueOrDefault(owner));
                if (at < acceptedAt || before.ObservedWorldInteractionAtMs > checked((ulong)at))
                    throw new InvalidDataException($"Seven-day rebate source {key} at {at} predates acceptedAt={acceptedAt}, roleObservedAt={before.ObservedWorldInteractionAtMs}.");
                if (at < end)
                {
                    if (added.Count == 0) SevenDayRebateSpending.ValidateRules(state.Rules);
                    var gross = SevenDayRebateSpending.DecodeGrossCost(key, record, before, state.Rules);
                    added.Add(new(key, FormationReceiptPolicy.RecordHash(record), JsonSerializer.SerializeToUtf8Bytes(before), gross,
                        ActualGuildDungeonDebit: SevenDayRebateSpending.GuildDungeonPurchase(record) is not null));
                    recorded = true;
                }
            }

            if (expected)
            {
                if (!remaining.Remove(key) && !recorded) invalidCoverage = true;
            }
            else if (recorded) invalidCoverage = true;
        }
        if (invalidCoverage || remaining.Count > 0)
            throw new InvalidDataException("Seven-day rebate ledger omitted or fabricated an in-window committed operation.");
        if (added.Count > 0) data.SevenDayRebate = Seal(data, state with { Spends = [.. state.Spends, .. added] });
        ActivityReceiptReadIndex.RecordRebateClock(data, nextClock);
    }

    public void ValidateSourceReceipts(SaveData data)
    {
        ValidateState(data);
        ValidateCoverage(data);
        if (data.SevenDayRebate is not { } state) return;
        if (!JsonSerializer.SerializeToUtf8Bytes(SevenDayRebateSpending.CaptureRules(catalogRoot)).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(state.Rules)))
            throw new InvalidDataException("Seven-day rebate frozen spending rules differ from the actual source catalogs.");
        if (state.Spends.Length > 0) SevenDayRebateSpending.ValidateRules(state.Rules);
        foreach (var fact in state.Spends)
        {
            var record = data.Operations[fact.OperationKey];
            var purchase = SevenDayRebateSpending.GuildDungeonPurchase(record);
            if (fact.ActualGuildDungeonDebit && purchase is null)
                throw new InvalidDataException("Seven-day actual guild-dungeon debit is attached to another receipt.");
            var gross = SevenDayRebateSpending.DecodeGrossCost(fact.OperationKey, record,
                JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!, state.Rules);
            // A published legacy debit is frozen, including any claim already granted from it.
            if (purchase is not null && !fact.ActualGuildDungeonDebit)
                gross = 50UL * GuildFeatureActionRequest.Parser.ParseFrom(purchase.Request).Quantity;
            if (gross != fact.GrossCost)
                throw new InvalidDataException("Seven-day rebate gross cost fails independent source reconstruction.");
        }
        foreach (var pair in data.Operations.Where(pair => IsReceipt(pair.Value)))
        {
            var record = pair.Value;
            var fact = record.SevenDayRebateClaim!;
            var account = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!;
            var world = WorldService.ReadSavedWorld(account);
            var grant = rewards.Value.Grant(account, world, DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs), [Reward(Catalog.Refund(fact.Spent))]);
            if (!grant.Equals(ClaimCumulativeSpendTierResponse.Parser.ParseFrom(record.Response).Grant))
                throw new InvalidDataException("Seven-day rebate actual Grant differs from its source before-account.");
        }
    }

    internal static SevenDayRebateState Seal(SaveData data, SevenDayRebateState state) => state with { Signature = Convert.ToHexString(Sign(data, state)) };
    internal static string ActivationHash(SevenDayRebateState state) => FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(new
    {
        state.Version, state.SourceSha256, state.BeforeSaveSha256, state.ActivatedAtMs, state.BaselineOperationKeys, state.Rules,
        Windows = state.Windows.Where(row => row.ExistingRole).ToArray()
    }));
    private static readonly ConditionalWeakTable<FormationReceiptAuthority, BeforeAccountOwnerMemo> BeforeAccountOwners = new();

    // The stored HMAC is unchanged. This second, private keyed digest binds the complete current state (including its signature)
    // and hashes raw mutable bytes rather than re-encoding every historical account as base64.
    private static readonly JsonSerializerOptions FingerprintJson = new() { Converters = { new RawDigestConverter() } };
    private sealed class RawDigestConverter : JsonConverter<byte[]>
    {
        public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options)
        {
            Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(value, digest);
            writer.WriteBase64StringValue(digest);
        }
        public override byte[] Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            throw new NotSupportedException("A validation fingerprint is not a save format.");
    }

    private sealed class BeforeAccountOwnerMemo
    {
        private Dictionary<string, ulong> _validated = new(StringComparer.Ordinal);
        private byte[]? _lastFingerprint;
        internal bool Matches(byte[] fingerprint) => Volatile.Read(ref _lastFingerprint) is { } previous &&
            CryptographicOperations.FixedTimeEquals(previous, fingerprint);
        internal void Accept(byte[] fingerprint) => Volatile.Write(ref _lastFingerprint, fingerprint);

        // Retain only decoded owners from the latest successful, fully checked ledger for this authority.
        // A fixed FIFO smaller than the ledger makes adjacent complete scans miss on every row.
        internal Scan Begin() => new(this, Volatile.Read(ref _validated));

        internal sealed class Scan(BeforeAccountOwnerMemo owner, Dictionary<string, ulong> prior)
        {
            private readonly Dictionary<string, ulong> _seen = new(StringComparer.Ordinal);

            internal ulong Read(byte[]? beforeAccount)
            {
                var source = beforeAccount.AsSpan();
                var snapshot = ArrayPool<byte>.Shared.Rent(source.Length);
                try
                {
                    source.CopyTo(snapshot);
                    var bytes = snapshot.AsSpan(0, source.Length);
                    var key = Convert.ToHexString(SHA256.HashData(bytes));
                    if (_seen.TryGetValue(key, out var accountId)) return accountId;
                    if (!prior.TryGetValue(key, out accountId))
                        accountId = (JsonSerializer.Deserialize<AccountRecord>(bytes) ??
                            throw new InvalidDataException("Seven-day rebate before-account is null.")).AccountId;
                    _seen.Add(key, accountId);
                    return accountId;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(snapshot, clearArray: true);
                }
            }

            internal void Complete() => Volatile.Write(ref owner._validated, _seen);
        }
    }

    private static byte[] Sign(SaveData data, SevenDayRebateState state)
    {
        var key = (data.FormationReceiptAuthority ?? throw new InvalidDataException("Seven-day rebate requires its independent paired authority.")).SigningKey;
        var unsigned = state with { Signature = "" }; // Preserve state-clone failure before HMAC key validation.
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        return CanonicalJsonHash.Finish(hmac, unsigned);
    }

    private static bool ExpectedSpend(Dictionary<ulong, SevenDayRebateWindow> windows, HashSet<string> baseline,
        string key, OperationRecord record, out ulong owner)
    {
        owner = 0;
        if (baseline.Contains(key) || !TrySplitKey(key, out var account, out var operation) || !ExpenseSource(operation)) return false;
        owner = ReadOwner(account);
        return windows.TryGetValue(owner, out var window) && record.CommittedAtMs >= window.OpeningAtMs &&
            record.CommittedAtMs < Catalog.SpendEndsAtMs(window.OpeningAtMs);
    }

    private static Dictionary<ulong, long> LatestOperationByOwner(SaveData data)
    {
        var result = new Dictionary<ulong, long>();
        foreach (var (key, record) in data.Operations)
        {
            var owner = Owner(key);
            if (!result.TryGetValue(owner, out var latest) || record.CommittedAtMs > latest)
                result[owner] = record.CommittedAtMs;
        }
        return result;
    }
    private static ulong Total(SevenDayRebateState state, ulong owner) => state.Spends.Where(row => Owner(row.OperationKey) == owner)
        .Aggregate(0UL, (sum, row) => checked(sum + row.GrossCost));
    private static bool ExpenseSource(ReadOnlySpan<char> operation) =>
        ushort.TryParse(operation, NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
        operation.SequenceEqual(ForbiddenService.SweepStepNamespace);
    private static ulong Owner(string key) => Owner(key, out _);
    private static ulong Owner(string key, out ReadOnlySpan<char> operation)
    {
        if (!TrySplitKey(key, out var account, out operation))
            throw new InvalidDataException("Seven-day rebate source key has no exact positive account identity.");
        return ReadOwner(account);
    }
    private static ulong ReadOwner(ReadOnlySpan<char> account) =>
        ulong.TryParse(account, NumberStyles.None, CultureInfo.InvariantCulture, out var owner) && owner != 0
        ? owner : throw new InvalidDataException("Seven-day rebate source key has no exact positive account identity.");
    private static bool TrySplitKey(string key, out ReadOnlySpan<char> account, out ReadOnlySpan<char> operation)
    {
        var text = key.AsSpan();
        var first = text.IndexOf('/');
        var last = text.LastIndexOf('/');
        if (first < 0 || first == last || text[(first + 1)..last].Contains('/'))
        {
            account = operation = default;
            return false;
        }
        account = text[..first];
        operation = text[(first + 1)..last];
        return true;
    }
    private static AccountRecord Clone(AccountRecord account) => JsonSerializer.Deserialize<AccountRecord>(JsonSerializer.SerializeToUtf8Bytes(account))!;
    private static ResourceRewardSummary Reward(ulong amount) => new() { RewardType = 95, DefinitionId = 0, Quantity = amount };
    private static bool Hex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
