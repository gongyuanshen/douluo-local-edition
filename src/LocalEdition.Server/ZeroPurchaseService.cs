using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class ZeroPurchaseService(LocalStore store, TimeProvider clock, string catalogRoot)
{
    public const string Feature = "zero_purchase";
    public const string Version = ZeroPurchaseCatalog.Version;
    public const string EventFormat = "ZP-event-v1";
    public const string ClaimFormat = "ZP-mail-claim-v1";
    public const string EventNamespace = "zero_purchase.event";
    // Named local Home identity; 5200 is the existing target page, not a recovered Banxia backend id.
    public const uint DefinitionId = 5200;
    public const ulong ActivityId = 8000000000005200;
    public const string MailTitle = "零元购本金返还";
    private static ZeroPurchaseCatalog Catalog => ZeroPurchaseCatalog.Shared;
    private readonly Lazy<AcquisitionRewards> rewards = new(() => new(catalogRoot));

    public GetFeatureViewResponse Get(ulong owner, GetFeatureViewRequest request)
    {
        if (request.Feature != Feature || request.View != "main" || !request.ToByteArray().AsSpan().SequenceEqual(new GetFeatureViewRequest { Feature = Feature, View = "main" }.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "零元购只支持 main。");
        DateTimeOffset observedAt = default;
        return store.ResolveOrCommit<GetFeatureViewResponse>(data =>
        {
            observedAt = clock.GetUtcNow();
            RequireClock(data, observedAt);
            var account = WorldService.RequireAccount(data, owner);
            _ = WorldService.ReadSavedWorld(account);
            return Due(data, observedAt, owner).Any() ? null : new GetFeatureViewResponse { ProjectionJson = Bytes(Projection(account, WorldService.ReadSavedWorld(account), observedAt)) };
        }, data =>
        {
            // Resolve and commit share the same store lock; no second clock can cross due/window boundaries.
            SettleDue(data, observedAt, owner);
            var account = WorldService.RequireAccount(data, owner);
            return new GetFeatureViewResponse { ProjectionJson = Bytes(Projection(account, WorldService.ReadSavedWorld(account), observedAt)) };
        });
    }

    public ExecuteFeatureActionResponse Execute(ulong owner, ExecuteFeatureActionRequest request)
    {
        ValidateWire(request, request.ToByteArray());
        var tier = Tier(request);
        var wire = request.ToByteArray();
        var key = Key(owner, request.OperationId);
        var hash = FormationReceiptPolicy.Hash(wire);
        return store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var saved)) return null;
            if (saved.ReceiptFormat != Version || saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "零元购操作号已绑定其他参数。");
            RequireClock(data, clock.GetUtcNow());
            ValidateOperation(saved, key, 259);
            var result = ExecuteFeatureActionResponse.Parser.ParseFrom(saved.Response);
            rewards.Value.Reconcile(result.Grant, WorldService.ReadSavedWorld(WorldService.RequireAccount(data, owner)));
            result.ResultJson = PurchaseResult(Debt(saved), true);
            return result;
        }, data =>
        {
            var now = clock.GetUtcNow();
            RequireClock(data, now);
            var account = WorldService.RequireAccount(data, owner);
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.SettleCurrent(world, now);
            var before = Snapshot(account, world);
            var audit = data.FormationReceiptAudit!;
            var fact = new ZeroPurchaseTransaction(ZeroPurchaseCatalog.SourceSha256, before, wire, audit.CurrentReceipts.Length,
                FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts));
            var grant = Apply(account, world, tier, key, now);
            var result = new ExecuteFeatureActionResponse { ResultJson = PurchaseResult(account.ZeroPurchase!.Purchases[^1], false), Grant = grant };
            RefreshHome(data, world, now);
            account.World = world.ToByteArray();
            var record = new OperationRecord { ReceiptFormat = Version, RequestSha256 = hash, CommittedAtMs = now.ToUnixTimeMilliseconds(),
                Response = result.ToByteArray(), ZeroPurchaseTransaction = fact, ResourceRuleVersion = BanxiaResourceCatalog.Version,
                ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256 };
            data.Operations.Add(key, record);
            store.RegisterFinalReceipt(data, key, record);
            return result;
        });
    }

    private ResourceGrantCommit Apply(AccountRecord account, EnterWorldResponse world, uint tier, string key, DateTimeOffset now)
    {
        Change(account, world, tier, key, now.ToUnixTimeMilliseconds());
        var rows = Catalog.Rewards(tier);
        rewards.Value.Validate(rows);
        return rewards.Value.Grant(account, world, now, rows);
    }

    private static void Change(AccountRecord account, EnterWorldResponse world, uint tier, string key, long at)
    {
        var state = account.ZeroPurchase ?? throw new InvalidDataException("Activated role has no genuine zero-purchase window.");
        if (at < state.WindowOpenedAtMs) throw new InvalidDataException("Zero-purchase clock predates the actual role window.");
        if (at >= Catalog.WindowEndsAtMs(state.WindowOpenedAtMs)) throw Reject(ResultCode.ActivityUnavailable, "零元购购买期已结束，已购本金保留。");
        if (world.Profile.Baseline.VipLevel < Catalog.MinimumVip) throw Reject(ResultCode.ActivityUnavailable, "零元购需要VIP1。");
        if (state.Purchases.Count + 1 != tier) throw Reject(ResultCode.ActivityUnavailable, "每档终身一次，须先购买前一档。");
        ShopCostDefinition[] costs = [new() { RewardType = 95, DefinitionId = 0, Quantity = Catalog.PurchaseCost(tier).Quantity }];
        ShopService.ValidateCosts(world, costs);
        ShopService.DebitCosts(world, costs);
        state.Purchases.Add(new(tier, key, at, Catalog.RefundDueAtMs(tier, at), costs[0].Quantity));
    }

    public void SettleNow()
    {
        DateTimeOffset observedAt = default;
        store.ResolveOrCommit(data =>
        {
            if (data.FormationReceiptAudit?.ZeroPurchase is null) return new object();
            observedAt = clock.GetUtcNow();
            RequireClock(data, observedAt);
            return Due(data, observedAt, null).Any() ? null : new object();
        }, data => { SettleDue(data, observedAt, null); return new object(); });
    }

    internal static bool HasDue(SaveData data, DateTimeOffset now, ulong owner)
    {
        if (data.FormationReceiptAudit?.ZeroPurchase is null) return false;
        RequireClock(data, now);
        return Due(data, now, owner).Any();
    }

    internal static void SettleDue(SaveData data, DateTimeOffset now, ulong? owner)
    {
        if (data.FormationReceiptAudit?.ZeroPurchase is null) return;
        RequireClock(data, now);
        foreach (var (dueOwner, debt) in Due(data, now, owner).OrderBy(row => row.Debt.DueAtMs).ThenBy(row => row.Owner).ThenBy(row => row.Debt.TierId).ToArray())
        {
            var account = WorldService.RequireAccount(data, dueOwner);
            var world = WorldService.ReadSavedWorld(account);
            var mail = BuildMail(dueOwner, debt);
            if (world.Mailbox.Baseline.Mails.Any(row => row.MailId == mail.MailId)) throw new InvalidDataException("Zero-purchase principal mail identity collision.");
            var before = Snapshot(account, world);
            world.Mailbox.Baseline.Mails.Add(mail);
            MailService.ValidateMailbox(world.Mailbox);
            account.World = world.ToByteArray();
            AppendEvent(data, account, "mature", before, Encoding.UTF8.GetBytes(debt.PurchaseKey), debt.PurchaseKey, mail.ToByteArray(), now);
        }
    }

    internal static void InitializeNewRole(SaveData data, AccountRecord account, DLHH.Protocol.Profile.V1.CreateRoleRequest request, DateTimeOffset now)
    {
        if (data.FormationReceiptAudit?.ZeroPurchase is null) return;
        RequireClock(data, now);
        if (account.ZeroPurchase is not null || account.CreationId is null || !account.CreationId.AsSpan().SequenceEqual(request.CreationId.Span))
            throw new InvalidDataException("Zero-purchase new-role opening requires the real unique CreateRole transaction.");
        var world = WorldService.ReadSavedWorld(account);
        var before = Snapshot(account, world);
        account.ZeroPurchase = new(ZeroPurchaseCatalog.SourceSha256, now.ToUnixTimeMilliseconds(), []);
        RefreshHome(data, world, now);
        account.World = world.ToByteArray();
        AppendEvent(data, account, "open", before, request.ToByteArray(), "", JsonSerializer.SerializeToUtf8Bytes(account.ZeroPurchase), now);
    }

    private static void AppendEvent(SaveData data, AccountRecord account, string kind, byte[] before, byte[] cause, string purchaseKey, byte[] response, DateTimeOffset now)
    {
        var audit = data.FormationReceiptAudit!;
        var fact = new ZeroPurchaseEvent(kind, ZeroPurchaseCatalog.SourceSha256, before, cause, purchaseKey,
            audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts));
        var key = EventKey(account.AccountId, kind, cause);
        var record = new OperationRecord { ReceiptFormat = EventFormat, RequestSha256 = FormationReceiptPolicy.Hash(cause),
            CommittedAtMs = now.ToUnixTimeMilliseconds(), Response = response, ZeroPurchaseEvent = fact };
        data.Operations.Add(key, record);
        if (kind == "open") FormationReceiptPolicy.AddRoleCreationCurrent(data, key, record);
        else FormationReceiptPolicy.AddCurrent(data, key, record);
    }

    private static IEnumerable<(ulong Owner, ZeroPurchaseDebt Debt)> Due(SaveData data, DateTimeOffset now, ulong? owner)
    {
        var at = now.ToUnixTimeMilliseconds();
        return data.Accounts.Where(row => (owner is null || row.AccountId == owner) && row.ZeroPurchase is not null).SelectMany(account => account.ZeroPurchase!.Purchases
            .Where(debt => debt.DueAtMs <= at && !HasMatured(data, account.AccountId, debt)).Select(debt => (account.AccountId, debt)));
    }

    private static bool HasMatured(SaveData data, ulong owner, ZeroPurchaseDebt debt)
    {
        var cause = Encoding.UTF8.GetBytes(debt.PurchaseKey);
        if (!data.Operations.TryGetValue(EventKey(owner, "mature", cause), out var record)) return false;
        if (record.ReceiptFormat != EventFormat || record.ZeroPurchaseEvent is not { Kind: "mature" } fact ||
            fact.PurchaseKey != debt.PurchaseKey || !fact.Cause.AsSpan().SequenceEqual(cause))
            throw new InvalidDataException("Zero-purchase maturity key does not identify the exact paid debt.");
        return true;
    }

    internal static void RefreshHome(SaveData data, EnterWorldResponse world, DateTimeOffset now)
    {
        if (data.FormationReceiptAudit?.ZeroPurchase is null) return;
        var account = WorldService.RequireAccount(data, world.Profile.Baseline.Role.PlayerId);
        var state = account.ZeroPurchase ?? throw new InvalidDataException("Zero-purchase Home cannot invent a role window.");
        var entries = world.Home.Baseline.Activities;
        var entry = entries.SingleOrDefault(row => row.DefinitionId == DefinitionId);
        if (entry is not null && entry.ActivityId != ActivityId) throw new InvalidDataException("Zero-purchase local Home identity collision.");
        if (now.ToUnixTimeMilliseconds() >= Catalog.WindowEndsAtMs(state.WindowOpenedAtMs)) { if (entry is not null) entries.Remove(entry); return; }
        if (entry is null) { entry = new ActivityEntry { DefinitionId = DefinitionId, ActivityId = ActivityId }; entries.Add(entry); }
        entry.WindowId = 1;
        entry.RedDot = state.Purchases.Count < 4 && world.Profile.Baseline.VipLevel >= Catalog.MinimumVip &&
            Money(world) >= Catalog.PurchaseCost((uint)state.Purchases.Count + 1).Quantity;
    }

    private static object Projection(AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        var state = account.ZeroPurchase ?? throw new InvalidDataException("Zero-purchase role lacks its signed real opening.");
        var end = Catalog.WindowEndsAtMs(state.WindowOpenedAtMs);
        var open = now.ToUnixTimeMilliseconds() >= state.WindowOpenedAtMs && now.ToUnixTimeMilliseconds() < end;
        var vip = world.Profile.Baseline.VipLevel >= Catalog.MinimumVip;
        var rows = Catalog.Tiers.Select(tier =>
        {
            var used = state.Purchases.Any(row => row.TierId == tier.Id);
            var previous = tier.Id == 1 || state.Purchases.Any(row => row.TierId == tier.Id - 1);
            var can = open && vip && previous && !used && Money(world) >= tier.Diamonds;
            return new { id = tier.Id.ToString(CultureInfo.InvariantCulture), name = $"第{tier.Id}档礼包", day = tier.RefundDays, action = "buy",
                used = used ? 1 : 0, limit = 1, claimable = can, red_point = can, cost_balance = Money(world),
                locked_reason = used ? "已购买，本金按期由普通邮箱领取" : !open ? "购买期已结束，本金邮件保留" : !vip ? "需要VIP1" : !previous ? "须先购买前一档" : Money(world) < tier.Diamonds ? "钻石不足" : "",
                costs = new[] { Reward(Catalog.PurchaseCost(tier.Id)) }, rewards = Catalog.Rewards(tier.Id).Select(Reward).ToArray() };
        }).ToArray();
        return new { activities = new[] { new { key = Feature, name = "零元购", open, red_point = rows.Any(row => row.claimable),
            window_opened_at_ms = state.WindowOpenedAtMs, window_ends_at_ms = end,
            window = new { window_id = "1", starts_at = state.WindowOpenedAtMs / 1000, ends_at = end / 1000 },
            eligibility = new { minimum_vip = Catalog.MinimumVip },
            // The existing native visual catalog owns class/csb/hash; the bridge supplies RequirePages(Feature,5200).
            pages = new[] { new { ui_id = 5200 } }, rows } } };
    }

    private static object Reward(ResourceRewardSummary row) => new { reward_type = row.RewardType, definition_id = row.DefinitionId, quantity = row.Quantity };
    private static ByteString PurchaseResult(ZeroPurchaseDebt debt, bool replayed) => Bytes(new { activity_key = Feature, action = "buy", rule_id = debt.TierId,
        quantity = 1, purchased_at_ms = debt.PurchasedAtMs, due_at_ms = debt.DueAtMs, principal = debt.Principal, replayed });

    public static void ValidateWire(ExecuteFeatureActionRequest request, ReadOnlySpan<byte> wire)
    {
        if (request.OperationId.Length != 16 || request.Feature != Feature || request.Action != "buy") throw Reject(ResultCode.BadPayload, "零元购需要16字节操作号和 buy。");
        var tier = Tier(request);
        var canonical = new ExecuteFeatureActionRequest { OperationId = request.OperationId, Feature = Feature, Action = "buy", PayloadJson = Payload(tier) };
        if (!wire.SequenceEqual(canonical.ToByteArray())) throw Reject(ResultCode.BadPayload, "零元购请求必须使用规范字段，数量1且无自选。");
    }

    private static uint Tier(ExecuteFeatureActionRequest request)
    {
        try
        {
            using var document = JsonDocument.Parse(request.PayloadJson.Memory);
            var value = document.RootElement;
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("rule_id", out var id) || !id.TryGetUInt32(out var tier) || tier is < 1 or > 4)
                throw new JsonException("rule_id must be integer1-4.");
            return tier;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        { throw Reject(ResultCode.BadPayload, "零元购档位JSON无效：" + error.Message); }
    }
    private static ByteString Payload(uint tier) => ByteString.CopyFromUtf8(FormattableString.Invariant($"{{\"rule_id\":{tier},\"quantity\":1,\"choices\":[]}}"));
    private static ulong Money(EnterWorldResponse world) => world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3).Balance;
    internal static byte[] Snapshot(AccountRecord account, EnterWorldResponse world) { var copy = Before(JsonSerializer.SerializeToUtf8Bytes(account)); copy.World = world.ToByteArray(); return JsonSerializer.SerializeToUtf8Bytes(copy); }
    internal static AccountRecord Before(byte[] bytes)
    {
        try
        {
            var account = JsonSerializer.Deserialize<AccountRecord>(bytes) ?? throw new InvalidDataException("Zero-purchase before-account is null.");
            if (account.AccountId == 0 || account.World is not { Length: > 0 } || account.PartnerState is null ||
                EnterWorldResponse.Parser.ParseFrom(account.World).Profile.Baseline.Role.PlayerId != account.AccountId)
                throw new InvalidDataException("Zero-purchase before-account owner/real role input is invalid.");
            return account;
        }
        catch (JsonException error) { throw new InvalidDataException("Zero-purchase before-account is malformed.", error); }
    }
    private static ByteString Bytes(object value) => ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(value));
    private static string Key(ulong owner, ByteString op) => FormattableString.Invariant($"{owner}/259/{Convert.ToHexString(op.Span)}");
    private static string EventKey(ulong owner, string kind, byte[] cause) => FormattableString.Invariant($"{owner}/{EventNamespace}/{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{Version}/{owner}/{kind}/")).Concat(cause).ToArray()).AsSpan(0, 16))}");
    private static void RequireClock(SaveData data, DateTimeOffset now)
    {
        var at = now.ToUnixTimeMilliseconds();
        if (ActivityReceiptReadIndex.ZeroPurchase(data) is { } verified)
        {
            // Replay proved every current role opening and all purchase/maturity/claim clocks against this exact audit.
            DurableClockBehindException.ThrowIfBehind("Zero purchase", at, verified.LastAt);
            return;
        }
        var activation = ZeroPurchaseMigration.RequireCurrent(data);
        DurableClockBehindException.ThrowIfBehind("Zero-purchase activation", at, activation.AtMs);
        if (data.Accounts.FirstOrDefault(row => row.ZeroPurchase?.WindowOpenedAtMs > at)?.ZeroPurchase is { } opening)
            throw new DurableClockBehindException("Zero-purchase role opening", at, opening.WindowOpenedAtMs);
        if (data.Operations.Values.FirstOrDefault(row => IsReceipt(row) && row.CommittedAtMs > at) is { } ahead)
            throw new DurableClockBehindException("Zero-purchase history", at, ahead.CommittedAtMs);
    }
    private static MailEntry BuildMail(ulong owner, ZeroPurchaseDebt debt)
    {
        var id = BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{Version}/{owner}/{debt.PurchaseKey}/principal-mail")))) & (ulong)long.MaxValue;
        if (id == 0) throw new InvalidDataException("Zero-purchase principal mail has zero deterministic identity.");
        return new MailEntry { MailId = id, Category = MailCategory.System, Title = MailTitle,
            Content = FormattableString.Invariant($"零元购第{debt.TierId}档真实预存{debt.Principal}钻石到期全额退还。购买凭据：{debt.PurchaseKey}"),
            CreatedAtMs = checked((ulong)debt.DueAtMs), ExpiresAtMs = BeastService.PermanentRankMailExpiryMs,
            Attachments = { new MailAttachment { RewardType = 95, DefinitionId = 50038, Quantity = debt.Principal } } };
    }
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);

    internal static bool IsReceipt(OperationRecord record) => record.ReceiptFormat is Version or EventFormat or ClaimFormat ||
        record.ZeroPurchaseTransaction is not null || record.ZeroPurchaseEvent is not null || record.ZeroPurchaseMailClaim is not null;
    private static bool Same(ZeroPurchaseAccountState? left, ZeroPurchaseAccountState? right) => JsonSerializer.Serialize(left) == JsonSerializer.Serialize(right);
    private static ZeroPurchaseDebt Debt(OperationRecord record)
    {
        var fact = record.ZeroPurchaseTransaction ?? throw new InvalidDataException("Zero-purchase receipt lacks its real purchase.");
        var account = Before(fact.BeforeAccount);
        var request = ExecuteFeatureActionRequest.Parser.ParseFrom(fact.Request);
        var tier = Tier(request);
        return new(tier, Key(account.AccountId, request.OperationId), record.CommittedAtMs,
            Catalog.RefundDueAtMs(tier, record.CommittedAtMs), Catalog.PurchaseCost(tier).Quantity);
    }

    public static void ValidateOperation(OperationRecord record, string key, ushort command)
    {
        if (!IsReceipt(record)) return;
        try
        {
            if (record.ZeroPurchaseMailClaim is not null || record.ReceiptFormat == ClaimFormat) { MailService.ValidateZeroPurchaseOperation(record, key, command); return; }
            if (record.ZeroPurchaseTransaction is { } fact && record.ReceiptFormat == Version && record.ZeroPurchaseEvent is null && command == 259)
            {
                var request = ExecuteFeatureActionRequest.Parser.ParseFrom(fact.Request);
                ValidateWire(request, fact.Request);
                var account = Before(fact.BeforeAccount);
                var world = WorldService.ReadSavedWorld(account);
                if (fact.SourceSha256 != ZeroPurchaseCatalog.SourceSha256 || key != Key(account.AccountId, request.OperationId) ||
                    record.RequestSha256 != FormationReceiptPolicy.Hash(fact.Request) || record.ResourceRuleVersion != BanxiaResourceCatalog.Version ||
                    record.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256) throw new InvalidDataException("Zero-purchase source identity/request changed.");
                Change(account, world, Tier(request), key, record.CommittedAtMs);
                var response = ExecuteFeatureActionResponse.Parser.ParseFrom(record.Response);
                if (response.Grant is null || !response.Grant.Rewards.SequenceEqual(Catalog.Rewards(Tier(request))) ||
                    response.ResultJson != PurchaseResult(account.ZeroPurchase!.Purchases[^1], false) ||
                    response.CurrencyBalances.Count != 0 || response.ItemStacks.Count != 0)
                    throw new InvalidDataException("Zero-purchase signed result lost the exact actual three rewards/debt.");
                return;
            }
            if (record.ZeroPurchaseEvent is { } ev && record.ReceiptFormat == EventFormat && record.ZeroPurchaseTransaction is null && command == 0 &&
                ev.SourceSha256 == ZeroPurchaseCatalog.SourceSha256 && ev.Kind is "open" or "mature" &&
                key == EventKey(Before(ev.BeforeAccount).AccountId, ev.Kind, ev.Cause) && record.RequestSha256 == FormationReceiptPolicy.Hash(ev.Cause)) return;
            throw new InvalidDataException("Zero-purchase receipt format and exact transaction/event command disagree.");
        }
        catch (Exception error) when (error is CommandRejectedException or InvalidProtocolBufferException or ArgumentException)
        { throw new InvalidDataException("Zero-purchase signed receipt has invalid original input.", error); }
    }

    public static void ValidateState(SaveData data)
    {
        var activation = data.FormationReceiptAudit!.ZeroPurchase!;
        var audit = data.FormationReceiptAudit;
        var states = activation.ExistingRoleIds.ToDictionary(id => id, _ => new ZeroPurchaseAccountState(ZeroPurchaseCatalog.SourceSha256, activation.AtMs, []));
        var mailed = new Dictionary<ulong, (ulong Owner, MailEntry Mail, int Index)>();
        var claimed = new HashSet<ulong>();
        var seen = new HashSet<string>();
        var purchases = new Dictionary<string, ZeroPurchaseDebt>();
        var last = activation.AtMs;
        // Exact prefix hashing is O(new receipts * preceding registry bytes), not a count-only audit.
        for (var index = 0; index < audit.CurrentReceipts.Length; index++)
        {
            var entry = audit.CurrentReceipts[index];
            var record = data.Operations[entry.OperationKey];
            if (!IsReceipt(record)) continue;
            ValidateOperation(record, entry.OperationKey, entry.Command);
            var tx = record.ZeroPurchaseTransaction;
            var ev = record.ZeroPurchaseEvent;
            var claim = record.ZeroPurchaseMailClaim;
            var count = tx?.BeforeReceiptCount ?? ev?.BeforeReceiptCount ?? claim!.BeforeReceiptCount;
            var hash = tx?.BeforeReceiptSha256 ?? ev?.BeforeReceiptSha256 ?? claim!.BeforeReceiptSha256;
            var before = Before(tx?.BeforeAccount ?? ev?.BeforeAccount ?? claim!.BeforeAccount);
            if (index < activation.BeforeReceiptCount || !seen.Add(entry.OperationKey) || before.AccountId != entry.AccountId || record.CommittedAtMs < last ||
                count != index || hash != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..index]) || entry.RecordSha256 != FormationReceiptPolicy.RecordHash(record) ||
                !Same(before.ZeroPurchase, states.GetValueOrDefault(entry.AccountId)))
                throw new InvalidDataException("Zero-purchase owner/time/window or exact preceding registry prefix changed.");
            if (tx is not null)
            {
                Change(before, WorldService.ReadSavedWorld(before), Tier(ExecuteFeatureActionRequest.Parser.ParseFrom(tx.Request)), entry.OperationKey, record.CommittedAtMs);
                states[entry.AccountId] = before.ZeroPurchase!;
                purchases.Add(entry.OperationKey, before.ZeroPurchase!.Purchases[^1]);
            }
            else if (ev?.Kind == "open")
            {
                var request = DLHH.Protocol.Profile.V1.CreateRoleRequest.Parser.ParseFrom(ev.Cause);
                var current = data.Accounts.SingleOrDefault(row => row.AccountId == entry.AccountId)
                    ?? throw new InvalidDataException($"Zero-purchase opening receipt has no saved role {entry.AccountId}.");
                if (before.ZeroPurchase is not null || states.ContainsKey(entry.AccountId) || request.CreationId.Length != 16 || before.CreationId is null ||
                    !before.CreationId.AsSpan().SequenceEqual(request.CreationId.Span) || current.CreationRequestHash != FormationReceiptPolicy.Hash(ev.Cause) ||
                    before.CreationRequestHash != current.CreationRequestHash || !current.CreationId!.AsSpan().SequenceEqual(before.CreationId))
                    throw new InvalidDataException("Zero-purchase new-role window lost its actual unique CreateRole cause.");
                var state = new ZeroPurchaseAccountState(ZeroPurchaseCatalog.SourceSha256, record.CommittedAtMs, []);
                if (!record.Response.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(state))) throw new InvalidDataException("Zero-purchase new-role opening timestamp changed.");
                states.Add(entry.AccountId, state);
            }
            else if (ev is not null)
            {
                if (!purchases.TryGetValue(ev.PurchaseKey, out var debt) || ev.PurchaseKey.Split('/')[0] != entry.AccountId.ToString(CultureInfo.InvariantCulture) ||
                    !ev.Cause.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(ev.PurchaseKey)) || debt.DueAtMs > record.CommittedAtMs)
                    throw new InvalidDataException("Zero-purchase maturity lacks a real prior paid debt or is premature.");
                var mail = BuildMail(entry.AccountId, debt);
                if (!record.Response.AsSpan().SequenceEqual(mail.ToByteArray()) || WorldService.ReadSavedWorld(before).Mailbox.Baseline.Mails.Any(row => row.MailId == mail.MailId) ||
                    !mailed.TryAdd(mail.MailId, (entry.AccountId, mail, index))) throw new InvalidDataException("Zero-purchase maturity mail is duplicated, collided or changed.");
            }
            else
            {
                foreach (var id in claim!.ClaimedIds)
                {
                    if (!mailed.TryGetValue(id, out var source)) continue;
                    if (source.Owner != entry.AccountId || source.Index >= index || !claimed.Add(id)) throw new InvalidDataException("Zero-purchase principal claim repeats or precedes its true owner/debt.");
                }
                if (!claim.ClaimedIds.Any(mailed.ContainsKey)) throw new InvalidDataException("Principal-bearing claim context has no actual principal.");
            }
            last = record.CommittedAtMs;
        }
        // CreationId is assigned only at the real creation edge; committed LocalStore rejects a World/CreationId mismatch.
        if (seen.Count != data.Operations.Values.Count(IsReceipt) || data.Accounts.Any(account => !Same(account.ZeroPurchase, states.GetValueOrDefault(account.AccountId)) || account.World is not null && account.CreationId is not null && !states.ContainsKey(account.AccountId)))
            throw new InvalidDataException("Zero-purchase role windows/debts differ from the complete activated and signed history.");
        var outstanding = mailed.ToDictionary(row => row.Key, row => row.Value);
        foreach (var account in data.Accounts.Where(row => row.World is not null))
        foreach (var mail in WorldService.ReadSavedWorld(account).Mailbox.Baseline.Mails)
        {
            if (outstanding.Remove(mail.MailId, out var source))
            {
                if (source.Owner != account.AccountId || !Immutable(mail).AsSpan().SequenceEqual(source.Mail.ToByteArray()) || mail.Claimed != claimed.Contains(mail.MailId))
                    throw new InvalidDataException("Zero-purchase actual mailbox owner/source/claimed flag differs from signed debt and claim.");
            }
            else if (mailed.ContainsKey(mail.MailId)) throw new InvalidDataException("Zero-purchase signed principal mail appears more than once.");
        }
        if (outstanding.Count != 0) throw new InvalidDataException("Zero-purchase signed principal mail was removed.");
        ActivityReceiptReadIndex.RecordZeroPurchase(data, last,
            mailed.ToDictionary(row => row.Key, row => audit.CurrentReceipts[row.Value.Index].OperationKey));
    }

    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        FormationReceiptPolicy.Validate(data, startupAudit);
        if (data.FormationReceiptAudit?.ZeroPurchase is null) return;
        ValidateState(data);
        foreach (var entry in data.FormationReceiptAudit.CurrentReceipts)
        {
            var record = data.Operations[entry.OperationKey];
            if (record.ZeroPurchaseTransaction is not { } fact) continue;
            var account = Before(fact.BeforeAccount);
            var world = WorldService.ReadSavedWorld(account);
            var tier = Tier(ExecuteFeatureActionRequest.Parser.ParseFrom(fact.Request));
            var grant = Apply(account, world, tier, entry.OperationKey, DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs));
            var expected = new ExecuteFeatureActionResponse { Grant = grant, ResultJson = PurchaseResult(account.ZeroPurchase!.Purchases[^1], false) };
            if (!expected.ToByteArray().AsSpan().SequenceEqual(record.Response)) throw new InvalidDataException("Zero-purchase actual original full Grant cannot be reconstructed.");
        }
        new MailService(store, clock, catalogRoot).ValidateZeroPurchaseSourceReceipts(data);
    }

    internal static ILookup<ulong, KeyValuePair<string, OperationRecord>> IndexPrincipalMailSources(SaveData data)
    {
        if (ActivityReceiptReadIndex.ZeroPurchase(data) is { } verified)
            return verified.PrincipalKeys.ToLookup(row => row.Key, row => KeyValuePair.Create(row.Value, data.Operations[row.Value]));
        return data.Operations.Where(row => row.Value.ZeroPurchaseEvent?.Kind == "mature")
            .ToLookup(row => MailEntry.Parser.ParseFrom(row.Value.Response).MailId);
    }

    internal static void VerifyPrincipalMail(ulong owner, MailEntry mail, IEnumerable<KeyValuePair<string, OperationRecord>> sources)
    {
        var matches = sources.Take(2).ToArray();
        if (matches.Length != 1 || matches[0].Key.Split('/')[0] != owner.ToString(CultureInfo.InvariantCulture) || !Immutable(mail).AsSpan().SequenceEqual(matches[0].Value.Response))
            throw new InvalidDataException("Zero-purchase principal mail has no unique signed owner and immutable maturity source.");
    }
    private static byte[] Immutable(MailEntry mail) { var copy = mail.Clone(); copy.Read = false; copy.Claimed = false; return copy.ToByteArray(); }
}
