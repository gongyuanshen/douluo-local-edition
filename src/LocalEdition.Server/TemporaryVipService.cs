using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.ItemUse.V1;
using DLHH.Protocol.Profile.V1;
using DLHH.Protocol.Voucher.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class TemporaryVipService
{
    public const string Version = TemporaryVipCatalog.Version;
    public const string ReceiptFormat = "TV-use-v1";
    public const string EventFormat = "TV-event-v1";
    public const string EventNamespace = "temporaryvip.event";
    private const string VoucherSpend = "voucher-spend";
    // VIP0–18 cumulative thresholds from the current client's ShopCatalog; frozen for history replay.
    private static readonly ulong[] VoucherVipThresholds =
        [0, 60, 300, 980, 1980, 6480, 12000, 30000, 68000, 128000, 198000, 300000, 500000, 1000000, 1500000, 3000000, 5000000, 8000000, 10000000];
    private readonly LocalStore store;

    public TemporaryVipService(LocalStore store, TimeProvider clock)
    {
        this.store = store;
        store.BindTemporaryVipClock(clock);
    }

    public ItemUseMutation Use(ulong owner, UseDirectItemRequest request)
    {
        ValidateRequest(request);
        var key = FormattableString.Invariant($"{owner}/53/{Convert.ToHexString(request.OperationId.Span)}");
        var hash = FormationReceiptPolicy.Hash(request.ToByteArray());
        return store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var saved)) return null;
            Require(data);
            ValidateOperation(saved, key, 53);
            if (saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "Temporary-VIP operation ID has different parameters.");
            var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, owner));
            var result = ItemUseMutation.Parser.ParseFrom(saved.Response);
            Reconcile(result, world); result.Replayed = true; return result;
        }, data =>
        {
            Require(data);
            var account = WorldService.RequireAccount(data, owner);
            var before = Snapshot(account);
            var now = store.TemporaryVipMutationTime().ToUnixTimeMilliseconds();
            var result = ApplyUse(data, account, request, now);
            var receipt = AddReceipt(data, account, key, "use", before, request.ToByteArray(), result.ToByteArray(), now, 53);
            store.RegisterFinalReceipt(data, key, receipt);
            return result;
        });
    }

    public void SettleNow() => store.SettleTemporaryVipBeforeBusiness();
    public void ValidateSourceReceipts(SaveData data) => ValidateState(data, TemporaryVipPrefixAudit.SourceAuditProof(data));
    public ProfileDomainBlock? CurrentProfile(ulong owner) => store.ReadActivityProjection<ProfileDomainBlock?>(data =>
    {
        if (data.TemporaryVipActivation is null) return null;
        return WorldService.ReadSavedRoleHeader(WorldService.RequireAccount(data, owner)).Profile;
    });
    public static bool IsReceipt(OperationRecord record) => record.TemporaryVipFact is not null || record.ReceiptFormat is ReceiptFormat or EventFormat;
    internal static void ValidateBusinessTime(SaveData data, DateTimeOffset now, ConcurrentDictionary<ulong, ulong>? validatedPublishedReady = null)
    {
        foreach (var account in data.Accounts.Where(account => account.TemporaryVip is not null))
            CheckClock(data, account, now.ToUnixTimeMilliseconds(), currentClock: true, validatedPublishedReady);
    }
    internal static bool HasDue(SaveData data, DateTimeOffset now) => data.TemporaryVipActivation is not null &&
        data.Accounts.Any(account => account.TemporaryVip is { } state && state.Layers.Any(layer => layer.ExpiresAtMs <= now.ToUnixTimeMilliseconds()));

    internal static bool SettleDue(SaveData data, DateTimeOffset now)
    {
        if (data.TemporaryVipActivation is null) return false;
        var changed = false;
        var at = now.ToUnixTimeMilliseconds();
        Require(data);
        foreach (var account in data.Accounts.Where(account => account.TemporaryVip is not null).OrderBy(account => account.AccountId))
        {
            CheckClock(data, account, at, currentClock: true);
            if (!account.TemporaryVip!.Layers.Any(layer => layer.ExpiresAtMs <= at)) continue;
            var before = Snapshot(account);
            var cause = Encoding.UTF8.GetBytes(account.TemporaryVip.Signature);
            var key = EventKey(account.AccountId, "expire", cause);
            ApplyExpire(data, account, at);
            Append(data, account, key, "expire", before, cause, JsonSerializer.SerializeToUtf8Bytes(account.TemporaryVip), at, 0);
            changed = true;
        }
        return changed;
    }

    internal static void InitializeNewRole(SaveData data, AccountRecord account, CreateRoleRequest request, DateTimeOffset now)
    {
        if (data.TemporaryVipActivation is null) return;
        if (account.TemporaryVip is not null || account.CreationId is not { Length: 16 } || !account.CreationId.AsSpan().SequenceEqual(request.CreationId.Span))
            throw new InvalidDataException("Temporary-VIP initialization requires the actual unique CreateRole transaction.");
        var before = Snapshot(account);
        ApplyOpen(data, account, request, now.ToUnixTimeMilliseconds());
        var cause = request.ToByteArray(); var key = EventKey(account.AccountId, "open", cause);
        Append(data, account, key, "open", before, cause, JsonSerializer.SerializeToUtf8Bytes(account.TemporaryVip), now.ToUnixTimeMilliseconds(), 0);
    }

    private static ItemUseMutation ApplyUse(SaveData data, AccountRecord account, UseDirectItemRequest request, long at)
    {
        ValidateRequest(request); CheckClock(data, account, at, currentClock: false);
        var state = account.TemporaryVip ?? throw new InvalidDataException("Temporary-VIP role has no explicitly initialized baseline.");
        if (state.Layers.Any(layer => layer.ExpiresAtMs <= at)) throw new InvalidDataException("Temporary-VIP use reached business logic before due expiry settlement.");
        var world = WorldService.ReadSavedWorld(account);
        AssertProfile(state, world);
        ResourceRecovery.Settle(world, DateTimeOffset.FromUnixTimeMilliseconds(at));
        var stack = world.Inventory.Baseline.Items.SingleOrDefault(item => item.ItemId == request.ItemId);
        if (stack is null || stack.Quantity == 0) throw Reject(ResultCode.ItemNotEnough, "Temporary-VIP card is absent from the actual inventory.");
        var rule = TemporaryVipCatalog.Shared.Items[request.ItemId];
        var next = state with { Layers = TemporaryVipCatalog.Renew(state.Layers, rule.Level, checked(rule.Seconds * 1000), at), LastAtMs = at,
            Sequence = checked(state.Sequence + 1), Signature = "" };
        account.TemporaryVip = Seal(data, next);
        stack.Quantity--; if (stack.Quantity == 0) world.Inventory.Baseline.Items.Remove(stack);
        if (rule.Diamonds != 0)
        {
            var diamonds = world.Wallet.Baseline.Currencies.Single(currency => currency.CurrencyId == 3);
            diamonds.Balance = checked(diamonds.Balance + rule.Diamonds);
        }
        world.Profile.Baseline.VipLevel = TemporaryVipCatalog.Effective(state.PermanentLevel, next.Layers, at);
        ResourceRecovery.AfterMutation(world);
        account.World = world.ToByteArray();
        var result = new ItemUseMutation { ConsumedQuantity = 1 };
        result.Rewards.Add(new ItemUseRewardSummary { RewardType = 31, DefinitionId = rule.Level, Quantity = checked((ulong)rule.Seconds) });
        if (rule.Diamonds != 0) result.Rewards.Add(new ItemUseRewardSummary { RewardType = 95, Quantity = rule.Diamonds });
        Reconcile(result, world); return result;
    }

    private static void ApplyExpire(SaveData data, AccountRecord account, long at)
    {
        CheckClock(data, account, at, currentClock: false);
        var state = account.TemporaryVip ?? throw new InvalidDataException("Temporary-VIP expiry lost its role state.");
        var world = WorldService.ReadSavedWorld(account); AssertProfile(state, world);
        if (!state.Layers.Any(layer => layer.ExpiresAtMs <= at)) throw new InvalidDataException("Temporary-VIP expiry has no actually due layer.");
        var next = state with { Layers = state.Layers.Where(layer => at < layer.ExpiresAtMs).ToArray(), LastAtMs = at, Sequence = checked(state.Sequence + 1), Signature = "" };
        account.TemporaryVip = Seal(data, next);
        world.Profile.Baseline.VipLevel = TemporaryVipCatalog.Effective(state.PermanentLevel, next.Layers, at);
        account.World = world.ToByteArray();
    }

    private static void ApplyOpen(SaveData data, AccountRecord account, CreateRoleRequest request, long at)
    {
        if (account.TemporaryVip is not null || account.CreationRequestHash != FormationReceiptPolicy.Hash(request.ToByteArray()) ||
            account.CreationId is null || !account.CreationId.AsSpan().SequenceEqual(request.CreationId.Span))
            throw new InvalidDataException("Temporary-VIP opening is not the actual role creation.");
        account.TemporaryVip = Initial(data, account, at);
    }

    internal static TemporaryVipAccountState Initial(SaveData data, AccountRecord account, long at)
    {
        var profile = WorldService.ReadSavedWorld(account).Profile.Baseline;
        if (profile.VipLevel > 20 || at <= 0) throw new InvalidDataException("Temporary-VIP baseline has an invalid permanent level or activation time.");
        return Seal(data, new(account.AccountId, profile.VipLevel, profile.VipExperience, [], at, 0, ""));
    }

    internal static void CreditVoucherPurchase(LocalStore store, SaveData data, AccountRecord account, EnterWorldResponse world,
        string purchaseKey, DateTimeOffset now, VoucherMutation mutation)
    {
        var at = now.ToUnixTimeMilliseconds();
        var before = Snapshot(account);
        var cause = Encoding.UTF8.GetBytes(purchaseKey);
        var key = EventKey(account.AccountId, VoucherSpend, cause);
        ApplyVoucherSpend(data, account, world, at, purchaseKey, data.FormationReceiptAudit!.CurrentReceipts[^1]);
        var receipt = AddReceipt(data, account, key, VoucherSpend, before, cause,
            JsonSerializer.SerializeToUtf8Bytes(account.TemporaryVip), at, 0);
        store.RegisterFinalReceipt(data, key, receipt);
        mutation.VipExperience = world.Profile.Baseline.VipExperience;
        mutation.VipLevel = world.Profile.Baseline.VipLevel;
    }

    private static void ApplyVoucherSpend(SaveData data, AccountRecord account, EnterWorldResponse world, long at,
        string purchaseKey, LegacyFormationReceipt paid)
    {
        CheckClock(data, account, at, currentClock: false);
        var state = account.TemporaryVip ?? throw new InvalidDataException("A voucher spend requires an initialized permanent VIP baseline.");
        AssertProfile(state, world);
        if (state.Layers.Any(layer => layer.ExpiresAtMs <= at) || paid.OperationKey != purchaseKey ||
            paid.AccountId != account.AccountId || paid.Command != VoucherCommerceService.Command ||
            !data.Operations.TryGetValue(purchaseKey, out var operation) || operation.CommittedAtMs != at ||
            PurchaseWithVouchersResponse.Parser.ParseFrom(operation.Response).Mutation.VoucherBalance != account.VoucherBalance)
            throw new InvalidDataException("VIP credit requires the immediately preceding authenticated debit for this account.");
        var amount = operation.ReceiptFormat switch
        {
            VoucherCommerceService.Version when operation.VoucherCommerce is { ChargedVouchers: > 0 } commerce => commerce.ChargedVouchers,
            MonthCardService.PurchaseVersion => MonthCardService.VoucherPrice,
            _ => throw new InvalidDataException("VIP credit source is not a voucher wallet debit.")
        };
        var experience = checked(state.PermanentExperience + amount);
        var level = Math.Max(state.PermanentLevel, (uint)Array.FindLastIndex(VoucherVipThresholds, threshold => threshold <= experience));
        var next = state with { PermanentExperience = experience, PermanentLevel = level, LastAtMs = at,
            Sequence = checked(state.Sequence + 1), Signature = "" };
        account.TemporaryVip = Seal(data, next);
        world.Profile.Baseline.VipExperience = experience;
        world.Profile.Baseline.VipLevel = TemporaryVipCatalog.Effective(level, next.Layers, at);
        account.World = world.ToByteArray();
    }

    private static void Append(SaveData data, AccountRecord account, string key, string kind, byte[] before, byte[] request, byte[] response, long at, ushort command)
    {
        var receipt = AddReceipt(data, account, key, kind, before, request, response, at, command);
        if (kind == "open") FormationReceiptPolicy.AddRoleCreationCurrent(data, key, receipt);
        else FormationReceiptPolicy.AddCurrent(data, key, receipt);
    }

    private static OperationRecord AddReceipt(SaveData data, AccountRecord account, string key, string kind, byte[] before,
        byte[] request, byte[] response, long at, ushort command)
    {
        var rows = (data.FormationReceiptAudit ?? throw new InvalidDataException("Temporary-VIP requires the original protected receipt registry.")).CurrentReceipts;
        var beforeHash = ActivityReceiptReadIndex.TemporaryVipPrefixes(data)?.ExactHash(rows) ?? FormationReceiptPolicy.RegistryHash(rows);
        var record = new OperationRecord { ReceiptFormat = command == 53 ? ReceiptFormat : EventFormat, RequestSha256 = FormationReceiptPolicy.Hash(request),
            CommittedAtMs = at, Response = response, TemporaryVipFact = new(TemporaryVipCatalog.SourceSha256, kind, before, request,
                rows.Length, beforeHash, FormationReceiptPolicy.Hash(Snapshot(account))) };
        data.Operations.Add(key, record);
        return record;
    }

    public static void ValidateOperation(OperationRecord record, string key, ushort command)
    {
        if (!IsReceipt(record))
        {
            if (key.Split('/') is [_, EventNamespace, _]) throw new InvalidDataException("Temporary-VIP event namespace has no matching protected receipt body.");
            return;
        }
        var fact = record.TemporaryVipFact ?? throw new InvalidDataException("Temporary-VIP receipt body is absent.");
        var before = Before(fact.BeforeAccount); var parts = key.Split('/');
        if (parts.Length != 3 || parts[0] != before.AccountId.ToString(CultureInfo.InvariantCulture) || fact.SourceSha256 != TemporaryVipCatalog.SourceSha256 ||
            record.RequestSha256 != FormationReceiptPolicy.Hash(fact.Request) || fact.BeforeReceiptCount < 0 || !Hex(fact.BeforeReceiptSha256) || !Hex(fact.AfterAccountSha256) ||
            record.CommittedAtMs <= 0 || record.Response.Length == 0)
            throw new InvalidDataException("Temporary-VIP receipt owner, source, request, prefix or timestamp differs.");
        if (fact.Kind == "use")
        {
            var request = UseDirectItemRequest.Parser.ParseFrom(fact.Request); ValidateRequest(request);
            if (!fact.Request.AsSpan().SequenceEqual(request.ToByteArray()) || command != 53 || record.ReceiptFormat != ReceiptFormat ||
                key != FormattableString.Invariant($"{before.AccountId}/53/{Convert.ToHexString(request.OperationId.Span)}"))
                throw new InvalidDataException("Temporary-VIP use requires canonical53 identity and its exact format.");
        }
        else if (fact.Kind is "expire" or "open" or VoucherSpend)
        {
            if (command != 0 || record.ReceiptFormat != EventFormat || parts[1] != EventNamespace || key != EventKey(before.AccountId, fact.Kind, fact.Request))
                throw new InvalidDataException("Temporary-VIP system namespace, format and deterministic key disagree.");
            if (fact.Kind == "expire" && (before.TemporaryVip is null || !fact.Request.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(before.TemporaryVip.Signature))))
                throw new InvalidDataException("Temporary-VIP expiry lost its exact previous signed state.");
        }
        else throw new InvalidDataException("Unknown temporary-VIP receipt kind.");
    }

    public static void ValidateState(SaveData data) => ValidateState(data, null);

    private static void ValidateState(SaveData data, TemporaryVipPrefixAudit.Proof? sourceProof)
    {
        if (data.TemporaryVipActivation is not { } activation)
        {
            if (data.Accounts.Any(account => account.TemporaryVip is not null) || data.Operations.Values.Any(IsReceipt) || data.FormationReceiptAudit?.TemporaryVipActivationSha256 is not null)
                throw new InvalidDataException("Temporary-VIP state exists without its explicit signed activation.");
            return;
        }
        var registry = data.FormationReceiptAudit!.CurrentReceipts;
        using var prefixes = new TemporaryVipPrefixAudit(registry, ActivityReceiptReadIndex.TemporaryVipPrefixes(data) ?? sourceProof);
        ValidateActivation(data, activation, prefixes);
        var states = activation.Baselines.ToDictionary(state => state.AccountId);
        foreach (var state in states.Values) ValidateSigned(data, state);
        for (var index = 0; index < registry.Length; index++)
        {
            var entry = registry[index]; var record = data.Operations[entry.OperationKey];
            if (!IsReceipt(record)) continue;
            ValidateOperation(record, entry.OperationKey, entry.Command);
            var fact = record.TemporaryVipFact!; var account = Before(fact.BeforeAccount);
            if (index < activation.BeforeReceiptCount || fact.BeforeReceiptCount != index || fact.BeforeReceiptSha256 != prefixes.HashAt(index) ||
                record.CommittedAtMs < activation.AtMs || !Same(account.TemporaryVip, states.GetValueOrDefault(account.AccountId)))
                throw new InvalidDataException("Temporary-VIP receipt is disconnected from its original activation/state/registry prefix.");
            if (account.TemporaryVip is not null) ValidateSigned(data, account.TemporaryVip);
            byte[] expected;
            if (fact.Kind == "use") expected = ApplyUse(data, account, UseDirectItemRequest.Parser.ParseFrom(fact.Request), record.CommittedAtMs).ToByteArray();
            else
            {
                if (fact.Kind == "open") ApplyOpen(data, account, CreateRoleRequest.Parser.ParseFrom(fact.Request), record.CommittedAtMs);
                else if (fact.Kind == "expire") ApplyExpire(data, account, record.CommittedAtMs);
                else
                {
                    if (index == 0) throw new InvalidDataException("VIP credit has no preceding debit.");
                    ApplyVoucherSpend(data, account, WorldService.ReadSavedWorld(account), record.CommittedAtMs,
                        Encoding.UTF8.GetString(fact.Request), registry[index - 1]);
                }
                expected = JsonSerializer.SerializeToUtf8Bytes(account.TemporaryVip);
            }
            if (!expected.AsSpan().SequenceEqual(record.Response) || FormationReceiptPolicy.Hash(Snapshot(account)) != fact.AfterAccountSha256)
                throw new InvalidDataException("Temporary-VIP original action cannot reconstruct its exact response/account.");
            states[account.AccountId] = account.TemporaryVip!;
        }
        foreach (var account in data.Accounts.Where(account => account.World is not null))
        {
            if (!states.TryGetValue(account.AccountId, out var expected) || !Same(expected, account.TemporaryVip))
                throw new InvalidDataException("Temporary-VIP saved role state differs from its exact authenticated history.");
            ValidateSigned(data, expected); AssertProfile(expected, WorldService.ReadSavedWorld(account));
        }
        var proof = prefixes.Verified();
        ActivityReceiptReadIndex.RecordTemporaryVipPrefixes(data, proof);
        TemporaryVipPrefixAudit.RememberSourceAudit(data, proof);
    }

    private static void ValidateActivation(SaveData data, TemporaryVipActivation activation, TemporaryVipPrefixAudit prefixes)
    {
        _ = TemporaryVipCatalog.Shared;
        if (activation.Version != Version || activation.SourceSha256 != TemporaryVipCatalog.SourceSha256 || activation.AtMs <= 0 || !Hex(activation.BeforeSaveSha256) ||
            activation.BeforeReceiptCount < 0 || activation.BeforeReceiptCount > data.FormationReceiptAudit!.CurrentReceipts.Length ||
            activation.BeforeReceiptSha256 != prefixes.HashAt(activation.BeforeReceiptCount) ||
            activation.Baselines is null || !activation.Baselines.Select(state => state.AccountId).SequenceEqual(activation.Baselines.Select(state => state.AccountId).Distinct().Order()) ||
            activation.Baselines.Any(state => state.LastAtMs != activation.AtMs || state.Sequence != 0 || state.Layers.Length != 0) ||
            !Same(activation, SealActivation(data, activation)) || data.FormationReceiptAudit.TemporaryVipActivationSha256 != FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(activation)))
            throw new InvalidDataException("Temporary-VIP activation source, original baselines, registry prefix or signature differs.");
    }
    internal static TemporaryVipActivation SealActivation(SaveData data, TemporaryVipActivation value) =>
        value with { Signature = Sign(data, JsonSerializer.SerializeToUtf8Bytes(value with { Signature = "" })) };
    private static TemporaryVipAccountState Seal(SaveData data, TemporaryVipAccountState value) =>
        value with { Signature = Sign(data, JsonSerializer.SerializeToUtf8Bytes(value with { Signature = "" })) };
    private static string Sign(SaveData data, byte[] value) => Convert.ToHexString(HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("Temporary-VIP signing requires the original independent authority.")).SigningKey, value));
    private static void ValidateSigned(SaveData data, TemporaryVipAccountState state)
    {
        if (state.AccountId == 0 || state.PermanentLevel > 20 || state.LastAtMs <= 0 || state.Layers is null ||
            !state.Layers.Select(layer => layer.Level).SequenceEqual(state.Layers.Select(layer => layer.Level).Distinct().Order()) ||
            state.Layers.Any(layer => layer.Level is < 3 or > 12 || layer.ExpiresAtMs <= state.LastAtMs) || !Same(state, Seal(data, state)))
            throw new InvalidDataException("Temporary-VIP tier state shape, clock or signature differs.");
    }
    private static void CheckClock(SaveData data, AccountRecord account, long at, bool currentClock, ConcurrentDictionary<ulong, ulong>? validatedPublishedReady = null)
    {
        var activation = Require(data);
        ulong readyAt;
        if (validatedPublishedReady is null)
            readyAt = ReadSavedClock(account);
        else if (!validatedPublishedReady.TryGetValue(account.AccountId, out readyAt))
        {
            readyAt = ReadSavedClock(account);
            validatedPublishedReady.TryAdd(account.AccountId, readyAt);
        }
        if (at < activation.AtMs || account.TemporaryVip is { } state && at < state.LastAtMs || account.ObservedWorldInteractionAtMs > (ulong)at || readyAt > (ulong)at)
        {
            // Use/expire replay must still reject an inconsistent receipt, not request a retry.
            var readyOrInteraction = Math.Max(readyAt, account.ObservedWorldInteractionAtMs.GetValueOrDefault());
            if (currentClock && readyOrInteraction <= long.MaxValue)
            {
                var floor = Math.Max(Math.Max(activation.AtMs, account.TemporaryVip?.LastAtMs ?? activation.AtMs), (long)readyOrInteraction);
                throw new DurableClockBehindException($"Temporary VIP role {account.AccountId}", at, floor);
            }
            throw new InvalidDataException("Temporary-VIP business clock precedes an authenticated observation.");
        }
    }
    private static ulong ReadSavedClock(AccountRecord account)
    {
        if (account.World is null)
            throw new CommandRejectedException(ResultCode.RoleRequired, "The account has not created a role.");
        // The owning Open/final Commit validate every world domain; clock checks only need these detached fields.
        ProfileDomainBlock? profile = null; WorldReadyBarrier? ready = null;
        using var input = new CodedInputStream(account.World);
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if (tag == WireFormat.MakeTag(EnterWorldResponse.ProfileFieldNumber, WireFormat.WireType.LengthDelimited))
                input.ReadMessage(profile ??= new ProfileDomainBlock());
            else if (tag == WireFormat.MakeTag(EnterWorldResponse.ReadyFieldNumber, WireFormat.WireType.LengthDelimited))
                input.ReadMessage(ready ??= new WorldReadyBarrier());
            else input.SkipLastField();
        }
        if (profile?.Baseline?.Role?.PlayerId != account.AccountId || ready is null)
            throw new InvalidDataException($"Saved world for account {account.AccountId} has invalid role identity or lacks its Ready barrier.");
        return ready.ServerTimeMs;
    }
    private static TemporaryVipActivation Require(SaveData data) => data.TemporaryVipActivation ?? throw Reject(ResultCode.ActivityUnavailable, "Temporary-VIP cards have not been explicitly activated.");
    private static void AssertProfile(TemporaryVipAccountState state, EnterWorldResponse world)
    {
        if (world.Profile.Baseline.VipExperience != state.PermanentExperience || world.Profile.Baseline.VipLevel != TemporaryVipCatalog.Effective(state.PermanentLevel, state.Layers, state.LastAtMs))
            throw new InvalidDataException("Temporary-VIP projection differs from permanent experience or the last authenticated effective level.");
    }
    private static void Reconcile(ItemUseMutation result, EnterWorldResponse world)
    {
        result.ItemStacks.Clear(); result.ItemStacks.Add(world.Inventory.Baseline.Items.Select(item => item.Clone()));
        foreach (var id in Enumerable.Range(40111, 10).Select(id => (uint)id))
            if (!result.ItemStacks.Any(item => item.ItemId == id)) result.ItemStacks.Add(new ItemStack { ItemId = id });
        result.CurrencyBalances.Clear(); result.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(currency => currency.Clone()));
        result.VipExperience = world.Profile.Baseline.VipExperience; result.VipLevel = world.Profile.Baseline.VipLevel;
    }
    private static void ValidateRequest(UseDirectItemRequest request)
    {
        if (request.OperationId.Length != 16 || !TemporaryVipCatalog.IsItem(request.ItemId) || request.Quantity != 1 ||
            !request.Equals(new UseDirectItemRequest { OperationId = request.OperationId, ItemId = request.ItemId, Quantity = 1 }))
            throw Reject(ResultCode.BadPayload, "Temporary-VIP53 requires one approved card and canonical16-byte operation ID.");
    }
    private static string EventKey(ulong owner, string kind, byte[] cause) => FormattableString.Invariant($"{owner}/{EventNamespace}/{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{Version}/{owner}/{kind}/")).Concat(cause).ToArray()).AsSpan(0,16))}");
    private static AccountRecord Before(byte[] raw) => JsonSerializer.Deserialize<AccountRecord>(raw) ?? throw new InvalidDataException("Temporary-VIP before-account is null.");
    private static byte[] Snapshot(AccountRecord account) => JsonSerializer.SerializeToUtf8Bytes(account);
    private static bool Same<T>(T left, T right) => JsonSerializer.SerializeToUtf8Bytes(left).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right));
    private static bool Hex(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    private static CommandRejectedException Reject(ResultCode code, string text) => new(code, text);
}
