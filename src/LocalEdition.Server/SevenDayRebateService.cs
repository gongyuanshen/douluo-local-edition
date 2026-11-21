using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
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

    internal static void ObserveProgress(SaveData prior, SaveData pending)
    {
        if (prior.SevenDayRebate is null || pending.SevenDayRebate is not { } state) return;
        var added = new List<SevenDayRebateSpend>();
        foreach (var pair in pending.Operations.Where(pair => !prior.Operations.ContainsKey(pair.Key)))
        {
            var owner = Owner(pair.Key);
            var window = state.Windows.SingleOrDefault(row => row.AccountId == owner);
            if (window is null || !ExpenseSourceKey(pair.Key)) continue;
            var before = WorldService.RequireAccount(prior, owner);
            var acceptedAt = prior.Operations.Where(row => Owner(row.Key) == owner).Select(row => row.Value.CommittedAtMs)
                .Append(window.OpeningAtMs).Max();
            if (pair.Value.CommittedAtMs < acceptedAt || before.ObservedWorldInteractionAtMs > checked((ulong)pair.Value.CommittedAtMs))
                throw new InvalidDataException($"Seven-day rebate source {pair.Key} at {pair.Value.CommittedAtMs} predates acceptedAt={acceptedAt}, roleObservedAt={before.ObservedWorldInteractionAtMs}.");
            if (pair.Value.CommittedAtMs >= Catalog.SpendEndsAtMs(window.OpeningAtMs)) continue;
            var gross = SevenDayRebateSpending.GrossCost(pair.Key, pair.Value, before, state.Rules);
            added.Add(new(pair.Key, FormationReceiptPolicy.RecordHash(pair.Value), JsonSerializer.SerializeToUtf8Bytes(before), gross));
        }
        if (added.Count > 0) pending.SevenDayRebate = Seal(pending, state with { Spends = [.. state.Spends, .. added] });
    }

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

    internal static void ValidateState(SaveData data)
    {
        if (data.SevenDayRebate is not { } state)
        {
            if (data.FormationReceiptAudit?.SevenDayRebateActivationSha256 is not null || data.Operations.Values.Any(IsReceipt))
                throw new InvalidDataException("Seven-day rebate state or receipts lost their signed activation.");
            return;
        }
        if (state.Version != Version || state.SourceSha256 != SevenDayRebateCatalog.SourceSha256 || !Hex(state.BeforeSaveSha256) ||
            state.ActivatedAtMs <= 0 || state.Rules is null || state.BaselineOperationKeys is null || state.Windows is null || state.Spends is null ||
            !Hex(state.Signature) || !CryptographicOperations.FixedTimeEquals(Sign(data, state), Convert.FromHexString(state.Signature)) ||
            state.BaselineOperationKeys.Distinct(StringComparer.Ordinal).Count() != state.BaselineOperationKeys.Length ||
            state.BaselineOperationKeys.Any(key => !data.Operations.ContainsKey(key)) ||
            state.Windows.Select(row => row.AccountId).Distinct().Count() != state.Windows.Length ||
            state.Spends.Select(row => row.OperationKey).Distinct(StringComparer.Ordinal).Count() != state.Spends.Length ||
            data.FormationReceiptAudit?.SevenDayRebateActivationSha256 != ActivationHash(state))
            throw new InvalidDataException("Seven-day rebate activation, windows or ledger fails its independent HMAC/shape.");
        foreach (var window in state.Windows)
        {
            var account = WorldService.RequireAccount(data, window.AccountId);
            if (account.World is null || window.CreationRequestHash != account.CreationRequestHash || !Hex(window.CreationRequestHash) ||
                window.OpeningAtMs < state.ActivatedAtMs || window.ExistingRole && window.OpeningAtMs != state.ActivatedAtMs)
                throw new InvalidDataException("Seven-day rebate role window is detached from explicit activation or real creation.");
            _ = Catalog.ClaimEndsAtMs(window.OpeningAtMs);
            _ = Total(state, window.AccountId);
        }
        foreach (var fact in state.Spends)
        {
            if (!data.Operations.TryGetValue(fact.OperationKey, out var record) || FormationReceiptPolicy.RecordHash(record) != fact.RecordSha256 ||
                !ExpectedSpend(data, fact.OperationKey, record) ||
                BeforeAccountOwners.Read(fact.BeforeAccount) != Owner(fact.OperationKey))
                throw new InvalidDataException("Seven-day rebate spending fact has a wrong source, before-account or eligible window.");
        }
        var claims = data.Operations.Where(pair => IsReceipt(pair.Value)).ToArray();
        if (claims.Select(pair => Owner(pair.Key)).Distinct().Count() != claims.Length)
            throw new InvalidDataException("Seven-day rebate role claimed more than once.");
        foreach (var pair in claims)
        {
            ValidateOperation(pair.Value, pair.Key, 155);
            var fact = pair.Value.SevenDayRebateClaim!;
            var owner = Owner(pair.Key);
            var window = state.Windows.Single(row => row.AccountId == owner);
            if (fact.OpeningAtMs != window.OpeningAtMs || fact.Spent != Total(state, owner) ||
                data.FormationReceiptAudit is not { } audit || fact.BeforeReceiptCount >= audit.CurrentReceipts.Length ||
                audit.CurrentReceipts[fact.BeforeReceiptCount].OperationKey != pair.Key ||
                fact.BeforeReceiptSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..fact.BeforeReceiptCount]))
                throw new InvalidDataException("Seven-day rebate claim differs from its complete frozen spending or original append prefix.");
        }
    }

    internal static void ValidateCoverage(SaveData data)
    {
        if (data.SevenDayRebate is not { } state) return;
        var expected = data.Operations.Where(pair => ExpectedSpend(data, pair.Key, pair.Value)).Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        if (!expected.SetEquals(state.Spends.Select(row => row.OperationKey)))
            throw new InvalidDataException("Seven-day rebate ledger omitted or fabricated an in-window committed operation.");
    }

    public void ValidateSourceReceipts(SaveData data)
    {
        ValidateState(data);
        ValidateCoverage(data);
        if (data.SevenDayRebate is not { } state) return;
        if (!JsonSerializer.SerializeToUtf8Bytes(SevenDayRebateSpending.CaptureRules(catalogRoot)).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(state.Rules)))
            throw new InvalidDataException("Seven-day rebate frozen spending rules differ from the actual source catalogs.");
        foreach (var fact in state.Spends)
            if (SevenDayRebateSpending.GrossCost(fact.OperationKey, data.Operations[fact.OperationKey],
                JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!, state.Rules) != fact.GrossCost)
                throw new InvalidDataException("Seven-day rebate gross cost fails independent source reconstruction.");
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
    private static readonly BeforeAccountOwnerMemo BeforeAccountOwners = new();

    private sealed class BeforeAccountOwnerMemo
    {
        private readonly object gate = new();
        private readonly Dictionary<string, ulong> owners = new(StringComparer.Ordinal);
        private readonly Queue<string> order = new();

        public ulong? Read(byte[]? beforeAccount)
        {
            var source = beforeAccount.AsSpan();
            var snapshot = ArrayPool<byte>.Shared.Rent(source.Length);
            try
            {
                source.CopyTo(snapshot);
                var bytes = snapshot.AsSpan(0, source.Length);
                var key = Convert.ToHexString(SHA256.HashData(bytes));
                lock (gate)
                    if (owners.TryGetValue(key, out var cached)) return cached;

                // Hash and the complete original typed parse consume the same stable prefix.
                var account = JsonSerializer.Deserialize<AccountRecord>(bytes);
                if (account is null) return null;
                var owner = account.AccountId;
                lock (gate)
                {
                    if (owners.TryGetValue(key, out var cached)) return cached;
                    owners.Add(key, owner);
                    order.Enqueue(key);
                    if (order.Count > 1024) owners.Remove(order.Dequeue());
                }
                return owner;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(snapshot, clearArray: true);
            }
        }
    }

    private static byte[] Sign(SaveData data, SevenDayRebateState state)
    {
        var key = (data.FormationReceiptAuthority ?? throw new InvalidDataException("Seven-day rebate requires its independent paired authority.")).SigningKey;
        var unsigned = state with { Signature = "" }; // Preserve state-clone failure before HMAC key validation.
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        using var sink = new SignatureBufferWriter(hmac);
        // Match the writer options used by the installed release JsonSerializer default path.
        using var writer = new Utf8JsonWriter(sink, new JsonWriterOptions { MaxDepth = 64, SkipValidation = true });
        JsonSerializer.Serialize(writer, unsigned);
        return hmac.GetHashAndReset();
    }

    private sealed class SignatureBufferWriter(IncrementalHash hash) : IBufferWriter<byte>, IDisposable
    {
        private byte[]? buffer;

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            if (sizeHint < 0) throw new ArgumentOutOfRangeException(nameof(sizeHint));
            int required = Math.Max(1, sizeHint); // IBufferWriter requires nonempty memory even for a zero hint.
            if (buffer is null || buffer.Length < required)
            {
                if (buffer is not null)
                {
                    ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                    buffer = null;
                }
                buffer = ArrayPool<byte>.Shared.Rent(required);
            }
            return buffer;
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public void Advance(int count)
        {
            if (buffer is null || (uint)count > (uint)buffer.Length) throw new ArgumentOutOfRangeException(nameof(count));
            hash.AppendData(buffer.AsSpan(0, count));
        }

        public void Dispose()
        {
            if (buffer is not null)
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                buffer = null;
            }
        }
    }
    private static bool ExpectedSpend(SaveData data, string key, OperationRecord record)
    {
        var state = data.SevenDayRebate!;
        if (!ExpenseSourceKey(key) || state.BaselineOperationKeys.Contains(key, StringComparer.Ordinal)) return false;
        var window = state.Windows.SingleOrDefault(row => row.AccountId == Owner(key));
        return window is not null && record.CommittedAtMs >= window.OpeningAtMs && record.CommittedAtMs < Catalog.SpendEndsAtMs(window.OpeningAtMs);
    }
    private static ulong Total(SevenDayRebateState state, ulong owner) => state.Spends.Where(row => Owner(row.OperationKey) == owner)
        .Aggregate(0UL, (sum, row) => checked(sum + row.GrossCost));
    private static bool ExpenseSourceKey(string key)
    {
        var p = key.Split('/');
        return p.Length == 3 && (ushort.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out _) || p[1] == ForbiddenService.SweepStepNamespace);
    }
    private static ulong Owner(string key)
    {
        var p = key.Split('/');
        if (p.Length != 3 || !ulong.TryParse(p[0], NumberStyles.None, CultureInfo.InvariantCulture, out var owner) || owner == 0)
            throw new InvalidDataException("Seven-day rebate source key has no exact positive account identity.");
        return owner;
    }
    private static AccountRecord Clone(AccountRecord account) => JsonSerializer.Deserialize<AccountRecord>(JsonSerializer.SerializeToUtf8Bytes(account))!;
    private static ResourceRewardSummary Reward(ulong amount) => new() { RewardType = 95, DefinitionId = 0, Quantity = amount };
    private static bool Hex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
