using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Community.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ClaimCenterService(LocalStore store, TimeProvider clock, string catalogRoot)
{
    public const string Version = "SM-claim-v1";
    private readonly Lazy<AcquisitionRewards> rewards = new(() => new(catalogRoot));
    private ZoneRegistry? _zoneRegistry;

    internal void BindZoneRegistry(ZoneRegistry registry) => _zoneRegistry = registry;

    public GetRedPacketsResponse Get(ulong owner, GetRedPacketsRequest request)
    {
        var canonical = new GetRedPacketsRequest { IncludeRankings = request.IncludeRankings };
        var wire = request.ToByteArray().AsSpan();
        var vouchers = wire.SequenceEqual(VoucherClaimWire.Enable(canonical).ToByteArray());
        if (!vouchers && !wire.SequenceEqual(canonical.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "领奖中心256包含未知字段。");
        // The shared settlement acquires CrossWorldStore before taking any home lock.
        _zoneRegistry?.CrossFieldFight.SettleDueAndRollovers();
        DateTimeOffset observed = default;
        return store.ResolveOrCommit<GetRedPacketsResponse>(data =>
        {
            var account = WorldService.RequireAccount(data, owner);
            _ = WorldService.ReadSavedWorld(account);
            observed = clock.GetUtcNow();
            RequireClock(data, observed);
            return SourceMineService.HasDue(data, observed) || FieldFightService.HasDue(data, observed) ? null : Projection(account, vouchers);
        }, data =>
        {
            SourceMineService.SettleDue(data, observed);
            FieldFightService.SettleDue(data, observed);
            return Projection(WorldService.RequireAccount(data, owner), vouchers);
        });
    }

    public ExecuteRedPacketActionResponse Execute(ulong owner, ExecuteRedPacketActionRequest request)
    {
        var wire = request.ToByteArray();
        ValidateWire(request, wire);
        var key = Key(owner, request.OperationId);
        var hash = FormationReceiptPolicy.Hash(wire);
        _zoneRegistry?.CrossFieldFight.SettleDueAndRollovers();
        return store.ResolveOrCommit(data =>
        {
            RequireClock(data, clock.GetUtcNow());
            if (!data.Operations.TryGetValue(key, out var prior)) return null;
            if (!IsReceipt(prior) || prior.RequestSha256 != hash)
                throw Reject(ResultCode.RequestConflict, "领奖操作号已绑定其他请求。");
            ValidateOperation(prior, key, 257);
            var result = Reconstruct(data, prior, key);
            var account = WorldService.RequireAccount(data, owner);
            if (result.Grant is not null)
                rewards.Value.Reconcile(result.Grant, WorldService.ReadSavedWorld(account));
            result.Replayed = true;
            return prior.ReceiptFormat == VoucherClaimVersion
                ? VoucherClaimWire.WithState(result, MonthCardService.ProjectState(data, account, clock.GetUtcNow())) : result;
        }, data =>
        {
            var now = clock.GetUtcNow();
            RequireClock(data, now);
            SourceMineService.SettleDue(data, now);
            FieldFightService.SettleDue(data, now);
            var account = WorldService.RequireAccount(data, owner);
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.Settle(world, now);
            var selected = Select(account, request);
            var sources = selected.Select(row => RequireSource(data, owner, row)).ToArray();
            var before = Snapshot(account, world);
            var audit = data.FormationReceiptAudit ?? throw new InvalidDataException("领奖中心缺少真实来源签名注册表。");
            var ids = selected.Select(row => Reward(row).EntryId.ToByteArray()).ToArray();
            var format = ReceiptVersion(selected);
            var result = ApplyClaim(format, data, account, world, selected, now);
            account.World = world.ToByteArray();
            var fact = new ClaimCenterTransaction(ClaimRulesSha(format), before, wire, ids,
                selected.Select(row => row.SourceOperationKey).ToArray(), sources.Select(FormationReceiptPolicy.RecordHash).ToArray(),
                audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts), AccountHash(account));
            var record = new OperationRecord { ReceiptFormat = format, RequestSha256 = hash, CommittedAtMs = now.ToUnixTimeMilliseconds(),
                Response = result.ToByteArray(), ClaimCenterTransaction = fact, ResourceRuleVersion = BanxiaResourceCatalog.Version,
                ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256 };
            data.Operations.Add(key, record);
            store.RegisterFinalReceipt(data, key, record);
            // The signed response is the original grant; each live reply carries the current wallet projection.
            return format == VoucherClaimVersion ? VoucherClaimWire.WithState(result, MonthCardService.ProjectState(data, account, now)) : result;
        });
    }

    internal static ByteString EntryId(ulong owner, string sourceOperationKey) => ByteString.CopyFrom(
        SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{Version}/{owner}/{sourceOperationKey}"))).AsSpan(0, 16));

    internal static void Append(AccountRecord account, CommunityClaimReward reward, string sourceOperationKey)
    {
        var id = EntryId(account.AccountId, sourceOperationKey);
        if (sourceOperationKey.Split('/') is not [var owner, SourceMineService.EventNamespace, var op] ||
            owner != account.AccountId.ToString(System.Globalization.CultureInfo.InvariantCulture) || op.Length != 32 || !op.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Claim-center append source key has no exact source-mine owner/event identity.");
        var copy = reward.Clone();
        if (copy.EntryId != id) throw new InvalidDataException("Claim-center source entry ID differs from its deterministic owner/event identity.");
        ValidateReward(copy);
        if (account.ClaimCenter is { } prior && prior.Entries.Any(row => row.SourceOperationKey == sourceOperationKey || Reward(row).EntryId == id))
            throw new InvalidDataException("Claim-center deterministic ID collision or repeated source debt.");
        account.ClaimCenter ??= new([]);
        account.ClaimCenter.Entries.Add(new(sourceOperationKey, copy.ToByteArray(), false));
    }

    private static GetRedPacketsResponse Projection(AccountRecord account, bool vouchers)
    {
        var result = new GetRedPacketsResponse();
        if (account.ClaimCenter is { } state) result.ClaimRewards.Add(state.Entries.Where(row => Available(row, vouchers)).Select(Reward));
        return result;
    }

    private static ClaimCenterEntry[] Select(AccountRecord account, ExecuteRedPacketActionRequest request)
    {
        if (account.ClaimCenter is not { } state) throw Reject(ResultCode.ActivityUnavailable, "没有真实待领奖励。");
        var vouchers = VoucherClaimWire.Amount(request) == 1;
        if (request.Action == RedPacketAction.ClaimCenterAll)
        {
            var rows = state.Entries.Where(row => Available(row, vouchers)).ToArray();
            if (rows.Length == 0) throw Reject(ResultCode.ActivityUnavailable, "全部奖励已领取。");
            return rows;
        }
        var row = state.Entries.SingleOrDefault(row => Reward(row).EntryId == request.PacketId)
            ?? throw Reject(ResultCode.ActivityUnavailable, "该角色没有此领奖条目。");
        if (!Available(row, vouchers)) throw Reject(ResultCode.ActivityUnavailable, "该奖励已领取或当前客户端不支持。");
        return [row];
    }

    private static bool Available(ClaimCenterEntry row, bool vouchers) => !row.Claimed &&
        (vouchers || !VoucherIssueService.IsIssueKey(row.SourceOperationKey));

    private ExecuteRedPacketActionResponse Apply(AccountRecord account, EnterWorldResponse world, ClaimCenterEntry[] selected, DateTimeOffset now)
    {
        var total = selected.Aggregate(0UL, (sum, row) => checked(sum + Reward(row).Diamonds));
        ResourceRewardSummary[] rows = [new() { RewardType = 95, DefinitionId = 0, Quantity = total }];
        rewards.Value.Validate(rows);
        var grant = rewards.Value.Grant(account, world, now, rows);
        MarkClaimed(account, selected);
        return new ExecuteRedPacketActionResponse { Grant = grant, ClaimedAmount = total };
    }

    private static void MarkClaimed(AccountRecord account, ClaimCenterEntry[] selected)
    {
        foreach (var row in selected)
        {
            var index = account.ClaimCenter!.Entries.IndexOf(row);
            if (index < 0 || row.Claimed) throw new InvalidDataException("Claim-center selected source was removed or already claimed.");
            account.ClaimCenter.Entries[index] = row with { Claimed = true };
        }
    }

    public static void ValidateWire(ExecuteRedPacketActionRequest request, ReadOnlySpan<byte> wire)
    {
        var canonical = new ExecuteRedPacketActionRequest { OperationId = request.OperationId, Action = request.Action, PacketId = request.PacketId };
        if (request.OperationId.Length != 16 || request.Action is not (RedPacketAction.ClaimCenter or RedPacketAction.ClaimCenterAll) ||
            request.Action == RedPacketAction.ClaimCenter && request.PacketId.Length != 16 ||
            request.Action == RedPacketAction.ClaimCenterAll && request.PacketId.Length != 0 ||
            request.TriggerId.Length != 0 || request.DefinitionId != 0 || (int)request.Channel != 0 ||
            !wire.SequenceEqual(canonical.ToByteArray()) && !wire.SequenceEqual(VoucherClaimWire.Enable(canonical).ToByteArray()))
            throw Reject(ResultCode.BadPayload, "领奖257仅支持动作4/5、16字节操作号和规范单领PacketId/空全领参数。");
    }

    private static CommunityClaimReward Reward(ClaimCenterEntry row) => CommunityClaimReward.Parser.ParseFrom(row.Reward);
    private static void ValidateReward(CommunityClaimReward reward)
    {
        if (reward.EntryId.Length != 16 || reward.Diamonds == 0 || reward.CreatedAtMs == 0 || reward.ExpiresAtMs != 0 ||
            string.IsNullOrWhiteSpace(reward.Title) || string.IsNullOrWhiteSpace(reward.Description) ||
            !reward.ToByteArray().AsSpan().SequenceEqual(new CommunityClaimReward { EntryId = reward.EntryId, Title = reward.Title,
                Description = reward.Description, CreatedAtMs = reward.CreatedAtMs, Diamonds = reward.Diamonds }.ToByteArray()))
            throw new InvalidDataException("Claim-center source reward is not a canonical permanent diamond debt.");
    }
    private static OperationRecord RequireSource(SaveData data, ulong owner, ClaimCenterEntry entry)
    {
        if (!data.Operations.TryGetValue(entry.SourceOperationKey, out var source)) throw new InvalidDataException("Claim-center original source operation was removed.");
        var fact = ResolveClaimSource(entry.SourceOperationKey, source);
        if (fact.Owner != owner || !fact.Reward.ToByteArray().AsSpan().SequenceEqual(entry.Reward))
            throw new InvalidDataException("Claim-center owner/amount/full original source reward changed.");
        return source;
    }
    private static void RequireClock(SaveData data, DateTimeOffset now)
    {
        var at = now.ToUnixTimeMilliseconds();
        if (at <= 0 || data.Operations.Values.Any(row => (IsReceipt(row) || IsClaimSource(row)) && row.CommittedAtMs > at) ||
            data.Accounts.Any(account => account.ClaimCenter is { } state && state.Entries.Any(row => Reward(row).CreatedAtMs > checked((ulong)at))))
            throw new InvalidDataException("Claim-center clock predates real source maturity or signed claim history.");
    }
    private static string Key(ulong owner, ByteString op) => FormattableString.Invariant($"{owner}/257/{Convert.ToHexString(op.Span)}");
    private static AccountRecord Before(byte[] bytes)
    {
        var account = JsonSerializer.Deserialize<AccountRecord>(bytes) ?? throw new InvalidDataException("Claim-center before-account is null.");
        if (account.AccountId == 0 || account.World is not { Length: > 0 } || account.PartnerState is null ||
            WorldService.ReadSavedWorld(account).Profile.Baseline.Role.PlayerId != account.AccountId)
            throw new InvalidDataException("Claim-center before-account has no real matching role.");
        return account;
    }
    private static byte[] Snapshot(AccountRecord account, EnterWorldResponse world)
    {
        var copy = Before(JsonSerializer.SerializeToUtf8Bytes(account));
        copy.World = world.ToByteArray();
        return JsonSerializer.SerializeToUtf8Bytes(copy);
    }
    private static string AccountHash(AccountRecord account) => FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(account));
    internal static bool IsReceipt(OperationRecord record) => record.ReceiptFormat is Version or FieldFightVersion or VoucherClaimVersion || record.ClaimCenterTransaction is not null;
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
