using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.ItemUse.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record VoucherCampaignFact(ulong Owner, byte[] Request, byte[] BeforeAccount, int PrefixCount,
    string PrefixSha256, string AfterAccountSha256, string? SourceDebitKey, ulong DiamondCost);

public sealed partial class OperationRecord
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VoucherCampaignFact? VoucherCampaignFact { get; set; }
}

public sealed class VoucherCampaignService(LocalStore store, TimeProvider clock, string catalogRoot,
    Func<SaveData, IEnumerable<(string Key, ulong Owner, ulong Vouchers, long AtMs)>> signedCharges)
{
    public const string Format = "f25-voucher-campaign-v1";
    private const ushort Command = 179;
    private readonly Lazy<AcquisitionRewards> rewards = new(() => new(catalogRoot));
    private static readonly Lazy<VoucherVipRules> Vip = new(() =>
    {
        using var input = typeof(VoucherCampaignService).Assembly.GetManifestResourceStream("VoucherVip.half-source.json")
            ?? throw new InvalidDataException("Missing embedded source for original VIP daily/weekly rewards.");
        return new VoucherVipRules(input);
    });

    public static bool Owns(ulong id) => VoucherCampaignRules.Contains(id) || VoucherVipRules.Contains(id);
    public static bool IsReceipt(OperationRecord record) => record.ReceiptFormat == Format || record.VoucherCampaignFact is not null;

    public GetHomeActivityDetailResponse GetDetail(ulong owner, GetHomeActivityDetailRequest request)
    {
        if (!request.Equals(new GetHomeActivityDetailRequest { ActivityId = request.ActivityId, WindowId = request.WindowId }))
            throw Reject(ResultCode.BadPayload, "券活动详情含未知字段。");
        return store.ReadActivityProjection(data =>
        {
            var account = WorldService.RequireAccount(data, owner);
            var now = clock.GetUtcNow();
            var (opened, registry) = Published(data, now);
            var world = WorldService.ReadSavedWorld(account);
            var projected = Projection(data, world, registry, account, request.ActivityId, now, opened);
            var window = projected.Recharge?.WindowId ?? projected.RechargeGroup.WindowId;
            if (request.WindowId != window) throw Reject(ResultCode.VoucherStateChanged, "券活动窗口已更新。");
            return projected;
        });
    }

    public void RefreshHome(SaveData data, AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        if (data.FormationReceiptAudit?.NightMarketVouchers is null) return;
        var (opened, registry) = Published(data, now);
        var home = world.Home.Baseline;
        foreach (var id in VoucherCampaignRules.ActivityIds.Concat([VoucherVipRules.Daily, VoucherVipRules.Weekly]))
        {
            var projection = Projection(data, world, registry, account, id, now, opened);
            var entry = home.Activities.SingleOrDefault(row => row.DefinitionId == id);
            if (entry is not null && entry.ActivityId != id)
                throw new InvalidDataException("F25 home activity collides with an existing definition.");
            if (projection.Recharge is { Tiers.Count: 0 })
            {
                if (entry is not null) home.Activities.Remove(entry);
                continue;
            }
            if (entry is null)
            {
                entry = new() { ActivityId = id, DefinitionId = checked((uint)id) };
                home.Activities.Add(entry);
            }
            entry.WindowId = projection.Recharge?.WindowId ?? projection.RechargeGroup.WindowId;
            entry.RedDot = projection.Recharge?.Tiers.Any(row => row.Claimable) ??
                projection.RechargeGroup.Tiers.Any(row => row.RewardState == 2);
        }
    }

    public ExecuteActivityActionResponse Execute(ulong owner, ExecuteActivityActionRequest request, ReadOnlySpan<byte> wire)
    {
        ValidateRequest(request, wire);
        var requestBytes = request.ToByteArray();
        var key = Key(owner, request.OpId);
        var hash = FormationReceiptPolicy.Hash(requestBytes);
        return store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var record)) return null;
            if (!IsReceipt(record) || record.RequestSha256 != hash)
                throw Reject(ResultCode.RequestConflict, "券活动操作号已绑定其他请求。");
            var response = Reconstruct(data, record, key);
            rewards.Value.Reconcile(response.Grant, WorldService.ReadSavedWorld(WorldService.RequireAccount(data, owner)));
            response.Replayed = true;
            return response;
        }, data =>
        {
            var now = clock.GetUtcNow();
            var (opened, registry) = Published(data, now);
            var account = WorldService.RequireAccount(data, owner);
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.Settle(world, now);
            account.World = world.ToByteArray();
            var before = JsonSerializer.SerializeToUtf8Bytes(account);
            var (response, debit, diamonds) = Apply(data, registry, account, world, request, now, opened);
            var fact = new VoucherCampaignFact(owner, requestBytes, before, registry.Length, FormationReceiptPolicy.RegistryHash(registry),
                AccountHash(account), debit, diamonds);
            var record = new OperationRecord { ReceiptFormat = Format, RequestSha256 = hash, Response = response.ToByteArray(),
                CommittedAtMs = now.ToUnixTimeMilliseconds(), VoucherCampaignFact = fact };
            data.Operations.Add(key, record);
            store.RegisterFinalReceipt(data, key, record);
            return response;
        });
    }

    public static void ValidateOperation(OperationRecord record, string key, ushort command)
    {
        if (!IsReceipt(record)) return;
        if (record.ReceiptFormat != Format || command != Command || record.VoucherCampaignFact is not { } fact ||
            fact.Owner == 0 || fact.PrefixCount < 0 || fact.PrefixSha256 is not { Length: 64 } ||
            fact.AfterAccountSha256 is not { Length: 64 } || fact.BeforeAccount is not { Length: > 0 } ||
            fact.Request is not { Length: > 0 } || FormationReceiptPolicy.Hash(fact.Request) != record.RequestSha256)
            throw new InvalidDataException("F25 activity receipt lacks its signed source and original request.");
        var request = ExecuteActivityActionRequest.Parser.ParseFrom(fact.Request);
        try { ValidateRequest(request, fact.Request); }
        catch (CommandRejectedException error) { throw new InvalidDataException("Illegal saved F25 campaign request.", error); }
        var response = ExecuteActivityActionResponse.Parser.ParseFrom(record.Response);
        if (key != Key(fact.Owner, request.OpId) || response.Grant is null || response.Replayed || response.ActionCount == 0 ||
            !Response(request, response.ActionCount, response.Grant).ToByteArray().AsSpan().SequenceEqual(record.Response) ||
            (request.ActivityId == VoucherCampaignRules.Single) != (fact.SourceDebitKey is not null) ||
            (request.ActivityId == VoucherVipRules.Weekly) != (fact.DiamondCost != 0))
            throw new InvalidDataException("F25 campaign receipt result, owner or debit does not match the original request.");
    }

    public void ValidateSourceReceipts(SaveData data)
    {
        foreach (var (key, record) in data.Operations.Where(pair => IsReceipt(pair.Value)))
            _ = Reconstruct(data, record, key);
    }

    private ExecuteActivityActionResponse Reconstruct(SaveData data, OperationRecord record, string key)
    {
        ValidateOperation(record, key, Command);
        var fact = record.VoucherCampaignFact!;
        var at = DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs);
        var (opened, registry) = Published(data, at);
        if (fact.PrefixCount >= registry.Length || registry[fact.PrefixCount].OperationKey != key ||
            registry[fact.PrefixCount].RecordSha256 != FormationReceiptPolicy.RecordHash(record) ||
            FormationReceiptPolicy.RegistryHash(registry[..fact.PrefixCount]) != fact.PrefixSha256)
            throw new InvalidDataException("F25 campaign receipt lost its immutable preceding signature order.");
        var before = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)
            ?? throw new InvalidDataException("F25 campaign receipt is missing its original owner snapshot.");
        var world = WorldService.ReadSavedWorld(before);
        if (before.AccountId != fact.Owner || world.Profile.Baseline.Role.PlayerId != fact.Owner)
            throw new InvalidDataException("F25 campaign receipt owner differs from original profile.");
        var request = ExecuteActivityActionRequest.Parser.ParseFrom(fact.Request);
        var (response, debit, diamonds) = Apply(data, registry[..fact.PrefixCount], before, world, request, at, opened);
        if (debit != fact.SourceDebitKey || diamonds != fact.DiamondCost || AccountHash(before) != fact.AfterAccountSha256 ||
            !response.ToByteArray().AsSpan().SequenceEqual(record.Response))
            throw new InvalidDataException("F25 activity replay cannot reproduce actual prior qualification, balance and grant.");
        return response;
    }

    private (ExecuteActivityActionResponse Response, string? Debit, ulong Diamonds) Apply(SaveData data,
        LegacyFormationReceipt[] prefix, AccountRecord account, EnterWorldResponse world,
        ExecuteActivityActionRequest request, DateTimeOffset now, long opened)
    {
        ResourceRewardSummary[] rows;
        string? debit = null;
        ulong diamonds = 0;
        uint count;
        if (VoucherVipRules.Contains(request.ActivityId))
        {
            var period = VoucherVipRules.Current(request.ActivityId, now);
            if (period.Id != request.WindowId) throw Reject(ResultCode.VoucherStateChanged, "VIP 礼包周期已更新。");
            var wallet = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3);
            var effective = world.Profile.Baseline.VipLevel;
            var previous = PriorVip(data, prefix, account.AccountId, period.PriorStart, effective);
            var offer = Vip.Value.Select(period, previous, effective, wallet.Balance, Claimed(data, prefix, period, account.AccountId), request.ActionId);
            rows = offer.Rewards;
            diamonds = offer.Cost;
            wallet.Balance -= diamonds;
            count = 1;
        }
        else
        {
            var period = VoucherCampaignRules.Current(request.ActivityId, now, opened);
            if (period.Id != request.WindowId) throw Reject(ResultCode.VoucherStateChanged, "券活动窗口已更新。");
            var source = VoucherCampaignRules.Select(period, account.AccountId, now, request.ActionId, request.TargetType,
                Debits(data, prefix), Claims(data, prefix));
            rows = source.Rewards;
            debit = source.SourceSpend;
            count = source.Count;
        }
        rewards.Value.Validate(rows);
        var grant = rewards.Value.Grant(account, world, now, rows);
        account.World = world.ToByteArray();
        return (Response(request, count, grant), debit, diamonds);
    }

    private GetHomeActivityDetailResponse Projection(SaveData data, EnterWorldResponse world, LegacyFormationReceipt[] prefix,
        AccountRecord account, ulong id, DateTimeOffset now, long opened)
    {
        if (!VoucherVipRules.Contains(id))
            return VoucherCampaignRules.Project(VoucherCampaignRules.Current(id, now, opened), account.AccountId, now,
                Debits(data, prefix), Claims(data, prefix));
        var period = VoucherVipRules.Current(id, now);
        var effective = world.Profile.Baseline.VipLevel;
        var previous = PriorVip(data, prefix, account.AccountId, period.PriorStart, effective);
        return Vip.Value.Project(period, previous, effective, world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3).Balance,
            Claimed(data, prefix, period, account.AccountId));
    }

    private VoucherCampaignRules.Spend[] Debits(SaveData data, LegacyFormationReceipt[] prefix)
    {
        var keys = prefix.Where(receipt => receipt.Command == 151).Select(receipt => receipt.OperationKey).ToHashSet(StringComparer.Ordinal);
        return signedCharges(data).Where(row => keys.Contains(row.Key))
            .Select(row => new VoucherCampaignRules.Spend(row.Key, row.Owner, row.Vouchers, row.AtMs)).ToArray();
    }

    private static VoucherCampaignRules.Claim[] Claims(SaveData data, LegacyFormationReceipt[] prefix) =>
        prefix.Where(entry => entry.Command == Command).Select(entry => data.Operations[entry.OperationKey])
            .Where(IsReceipt).Select(record =>
            {
                var fact = record.VoucherCampaignFact!;
                var q = ExecuteActivityActionRequest.Parser.ParseFrom(fact.Request);
                return new VoucherCampaignRules.Claim(q.ActivityId, q.WindowId, q.ActionId, fact.Owner, fact.SourceDebitKey, fact.PrefixCount);
            }).ToArray();

    private static HashSet<uint> Claimed(SaveData data, LegacyFormationReceipt[] prefix, VoucherVipRules.Period period, ulong owner) =>
        Claims(data, prefix).Where(row => row.Activity == period.Activity && row.Window == period.Id && row.Owner == owner)
            .Select(row => row.Tier).ToHashSet();

    private static uint PriorVip(SaveData data, LegacyFormationReceipt[] prefix, ulong owner, DateTimeOffset cutoff, uint effective)
    {
        // A zone without the old temporary-VIP domain has no VIP-changing operations to replay.
        if (data.TemporaryVipActivation is not { } activation) return effective;
        var row = activation.Baselines.SingleOrDefault(baseline => baseline.AccountId == owner);
        var events = prefix.Where(entry => entry.AccountId == owner).Select(entry => data.Operations[entry.OperationKey])
            .Where(TemporaryVipService.IsReceipt).ToArray();
        var at = cutoff.ToUnixTimeMilliseconds();
        var start = activation.AtMs;
        var permanent = row?.PermanentLevel;
        TemporaryVipLayer[] layers = row?.Layers ?? [];
        if (row is null)
        {
            var open = events.Single(record => record.TemporaryVipFact?.Kind == "open");
            var baseline = JsonSerializer.Deserialize<TemporaryVipAccountState>(open.Response)
                ?? throw new InvalidDataException("VIP gift qualification lost the actual signed role creation.");
            permanent = baseline.PermanentLevel;
            layers = baseline.Layers;
            start = open.CommittedAtMs;
        }
        at = Math.Max(at, start);
        foreach (var use in events.Where(record => record.CommittedAtMs <= at && record.TemporaryVipFact?.Kind == "use"))
        {
            var q = UseDirectItemRequest.Parser.ParseFrom(use.TemporaryVipFact!.Request);
            var rule = TemporaryVipCatalog.Shared.Items[q.ItemId];
            layers = TemporaryVipCatalog.Renew(layers, rule.Level, checked(rule.Seconds * 1000), use.CommittedAtMs);
        }
        return TemporaryVipCatalog.Effective(permanent!.Value, layers, at);
    }

    private static (long Opened, LegacyFormationReceipt[] Registry) Published(SaveData data, DateTimeOffset now)
    {
        var audit = data.FormationReceiptAudit;
        var activation = audit?.NightMarketVouchers ?? throw Reject(ResultCode.ActivityUnavailable, "券活动尚未发布。");
        if (now.ToUnixTimeMilliseconds() < activation.AtMs) throw new InvalidDataException("F25 activity clock predates publication.");
        return (activation.AtMs, audit!.CurrentReceipts);
    }

    public static void ValidateRequest(ExecuteActivityActionRequest q, ReadOnlySpan<byte> wire)
    {
        var group = q.ActivityId == VoucherCampaignRules.Group;
        var expected = group ? ActivityActionKind.ClaimRechargeGroupTier : ActivityActionKind.ClaimRechargeTier;
        if (!Owns(q.ActivityId) || q.OpId.Length != 16 || q.WindowId == 0 || q.ActionId == 0 ||
            q.ActionKind != expected || (group ? q.TargetType is < 1 or > 3 : q.TargetType != 0) ||
            !wire.SequenceEqual(new ExecuteActivityActionRequest { ActivityId = q.ActivityId, WindowId = q.WindowId,
                OpId = q.OpId, ActionKind = expected, ActionId = q.ActionId, TargetType = q.TargetType, Quantity = 1 }.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "券活动领取请求不符合原生参数。");
    }

    private static ExecuteActivityActionResponse Response(ExecuteActivityActionRequest q, uint count, ResourceGrantCommit grant) =>
        new() { OpId = q.OpId, ActivityId = q.ActivityId, WindowId = q.WindowId, ActionKind = q.ActionKind, ActionId = q.ActionId,
            TargetType = q.TargetType, ActionCount = count, Grant = grant };
    private static string Key(ulong owner, ByteString op) => FormattableString.Invariant($"{owner}/{Command}/{Convert.ToHexString(op.Span)}");
    private static string AccountHash(AccountRecord account) => FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(account));
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
