using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.OpeningFund.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class OpeningFundService(LocalStore store, TimeProvider clock, string catalogRoot)
{
    public const string Version = OpeningFundCatalog.Version;
    public const string SourceSha256 = OpeningFundCatalog.SourceSha256;
    public const ulong ActivityId = 8000000000000008;
    private static OpeningFundCatalog Catalog => OpeningFundCatalog.Shared;
    private readonly Lazy<AcquisitionRewards> rewards = new(() => new(catalogRoot));

    public GetOpeningFundStateResponse GetState(ulong owner) => store.ReadActivityProjection(data =>
    {
        var now = clock.GetUtcNow();
        var activation = Require(data, now);
        var account = WorldService.RequireAccount(data, owner);
        return new GetOpeningFundStateResponse { State = Project(account, WorldService.ReadSavedWorld(account), activation.AtMs, BuyerCount(data)) };
    });

    public PurchaseOpeningFundResponse Purchase(ulong owner, PurchaseOpeningFundRequest request)
    {
        ValidateWire(request, request.ToByteArray());
        return (PurchaseOpeningFundResponse)Execute(owner, 245, request);
    }

    public ClaimOpeningFundResponse ClaimLevel(ulong owner, ClaimOpeningFundRequest request)
    {
        ValidateWire(request, request.ToByteArray(), 246);
        return (ClaimOpeningFundResponse)Execute(owner, 246, request);
    }

    public ClaimOpeningFundResponse ClaimWelfare(ulong owner, ClaimOpeningFundRequest request)
    {
        ValidateWire(request, request.ToByteArray(), 247);
        return (ClaimOpeningFundResponse)Execute(owner, 247, request);
    }

    private IMessage Execute(ulong owner, uint command, IMessage request)
    {
        var wire = request.ToByteArray();
        var (opId, id) = Request(command, wire);
        var key = Key(owner, command, opId);
        var hash = FormationReceiptPolicy.Hash(wire);
        return store.ResolveOrCommit<IMessage>(data =>
        {
            if (!data.Operations.TryGetValue(key, out var saved)) return null;
            if (saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "操作编号已用于其他参数。");
            if (!IsReceipt(saved)) throw new InvalidDataException("Opening-fund replay has another receipt format.");
            ValidateOperation(saved, key, command);
            var now = clock.GetUtcNow();
            var activation = Require(data, now);
            var account = WorldService.RequireAccount(data, owner);
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.SettleCurrent(world, now);
            var prior = ResponseParts(command, saved.Response);
            rewards.Value.Reconcile(prior.Grant, world);
            return Response(command, opId, id, Project(account, world, activation.AtMs, BuyerCount(data)), prior.Grant, true);
        }, data =>
        {
            var now = clock.GetUtcNow();
            var activation = Require(data, now);
            var account = WorldService.RequireAccount(data, owner);
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.SettleCurrent(world, now);
            var before = JsonSerializer.Deserialize<AccountRecord>(JsonSerializer.SerializeToUtf8Bytes(account))!;
            before.World = world.ToByteArray();
            var audit = data.FormationReceiptAudit!;
            var fact = new OpeningFundTransaction(SourceSha256, activation.AtMs, JsonSerializer.SerializeToUtf8Bytes(before),
                wire, audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts));
            var buyers = BuyerCount(data);
            var grant = Apply(account, world, command, id, activation.AtMs, now, buyers);
            var result = Response(command, opId, id, Project(account, world, activation.AtMs, buyers + (command == 245 ? 1UL : 0)), grant);
            var record = new OperationRecord { ReceiptFormat = Version, RequestSha256 = hash,
                CommittedAtMs = now.ToUnixTimeMilliseconds(), ResourceRuleVersion = BanxiaResourceCatalog.Version,
                ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256, Response = result.ToByteArray(), OpeningFundTransaction = fact };
            ValidateOperation(record, key, command);
            RefreshHome(data, world, activation, buyers + (command == 245 ? 1UL : 0));
            account.World = world.ToByteArray();
            data.Operations.Add(key, record);
            store.RegisterFinalReceipt(data, key, record);
            return result;
        });
    }

    private ResourceGrantCommit Apply(AccountRecord account, EnterWorldResponse world, uint command, uint id,
        long opening, DateTimeOffset now, ulong buyers)
    {
        Change(account, world, command, id, opening, now, buyers);
        var rows = RewardRows(command, id);
        rewards.Value.Validate(rows);
        return rewards.Value.Grant(account, world, now, rows);
    }

    private static void Change(AccountRecord account, EnterWorldResponse world, uint command, uint id,
        long opening, DateTimeOffset now, ulong buyers)
    {
        var at = now.ToUnixTimeMilliseconds();
        var state = account.OpeningFund;
        ValidateAccountState(state);
        if (at < opening || state is not null && (state.OpeningAtMs != opening || state.PurchasedAtMs > at))
            throw new InvalidDataException("Opening-fund state or clock differs from its explicit opening.");
        switch (command)
        {
            case 245:
                if (state?.PurchasedAtMs > 0) throw Reject(ResultCode.ActivityUnavailable, "开服基金终身只能购买一次。");
                if (world.Profile.Baseline.VipLevel < Catalog.MinimumVip) throw Reject(ResultCode.ActivityUnavailable, "购买开服基金需要VIP2。");
                ShopCostDefinition[] costs = [new() { RewardType = 95, DefinitionId = 0, Quantity = Catalog.PurchaseCost.Quantity }];
                ShopService.ValidateCosts(world, costs);
                ShopService.DebitCosts(world, costs);
                account.OpeningFund = (state ?? new(SourceSha256, opening, 0, [], [])) with { PurchasedAtMs = at };
                return;
            case 246:
                var row = Catalog.LevelReturns[(int)id - 1];
                if (state is null || state.PurchasedAtMs == 0 || world.Profile.Baseline.Role.Level < row.RequiredLevel || state.ClaimedReturns.Contains(id))
                    throw Reject(ResultCode.ActivityUnavailable, "基金未购买、等级不足或该档返利已领取。");
                state.ClaimedReturns.Add(id);
                state.ClaimedReturns.Sort();
                return;
            case 247:
                if (buyers < Catalog.WelfareRewards[(int)id - 1].RequiredPurchases || state?.ClaimedWelfare.Contains(id) == true)
                    throw Reject(ResultCode.ActivityUnavailable, "真实购买人数不足或该档全民福利已领取。");
                state ??= new(SourceSha256, opening, 0, [], []);
                state.ClaimedWelfare.Add(id);
                state.ClaimedWelfare.Sort();
                account.OpeningFund = state;
                return;
            default: throw new InvalidDataException("Unknown opening-fund mutation command.");
        }
    }

    private static ResourceRewardSummary[] RewardRows(uint command, uint id) => command switch
    {
        245 => [], 246 => [Catalog.LevelReward(id)], 247 => [Catalog.WelfareReward(id)],
        _ => throw new InvalidDataException("Unknown opening-fund reward command.")
    };

    private static OpeningFundState Project(AccountRecord account, EnterWorldResponse world, long opening, ulong buyers, ulong pendingDiamonds = 0)
    {
        var state = account.OpeningFund;
        var purchased = state?.PurchasedAtMs > 0;
        var vip = world.Profile.Baseline.VipLevel >= Catalog.MinimumVip;
        // Static receipt checks project the source-known diamond credit; full source replay reconstructs every typed grant.
        var balance = checked((world.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == 3)?.Balance ?? 0) + pendingDiamonds);
        var result = new OpeningFundState { Enabled = true, Open = true, StartsAtMs = checked((ulong)opening), EndsAtMs = 0,
            Purchased = purchased, PurchasedAtMs = checked((ulong)(state?.PurchasedAtMs ?? 0)), PurchaseCount = buyers,
            CanPurchase = !purchased && vip && balance >= Catalog.PurchaseCost.Quantity,
            LimitReason = purchased ? "基金已购买" : !vip ? "购买需要VIP2" : balance < Catalog.PurchaseCost.Quantity ? "钻石不足1000" : "" };
#pragma warning disable CS0612 // The original 244 client consumes this field for the approved diamond purchase, not cash151.
        result.PurchaseCost = Reward(Catalog.PurchaseCost);
#pragma warning restore CS0612
        foreach (var row in Catalog.LevelReturns)
        {
            var claimed = state?.ClaimedReturns.Contains(row.Id) == true;
            result.ReturnRows.Add(new OpeningFundReturnRow { Id = row.Id, RequiredLevel = row.RequiredLevel, Reward = Reward(Catalog.LevelReward(row.Id)),
                Claimed = claimed, Claimable = purchased && !claimed && world.Profile.Baseline.Role.Level >= row.RequiredLevel });
        }
        foreach (var row in Catalog.WelfareRewards)
        {
            var claimed = state?.ClaimedWelfare.Contains(row.Id) == true;
            result.WelfareRows.Add(new OpeningFundWelfareRow { Id = row.Id, RequiredPurchases = row.RequiredPurchases,
                Reward = Reward(Catalog.WelfareReward(row.Id)), Claimed = claimed, Claimable = !claimed && buyers >= row.RequiredPurchases });
        }
        result.RedDot = result.CanPurchase || result.ReturnRows.Any(row => row.Claimable) || result.WelfareRows.Any(row => row.Claimable);
        return result;
    }

    private static OpeningFundReward Reward(ResourceRewardSummary row) => new() { RewardType = row.RewardType, DefinitionId = row.DefinitionId, Quantity = row.Quantity };

    public static void RefreshHome(SaveData data, EnterWorldResponse world, DateTimeOffset now)
    {
        if (data.FormationReceiptAudit?.OpeningFund is null) return;
        var buyers = BuyerCount(data);
        RefreshHome(data, world, Require(data, now), buyers);
    }

    private static void RefreshHome(SaveData data, EnterWorldResponse world, OpeningFundActivation activation, ulong buyers)
    {
        var account = WorldService.RequireAccount(data, world.Profile.Baseline.Role.PlayerId);
        var home = world.Home.Baseline;
        var entry = home.Activities.SingleOrDefault(row => row.DefinitionId == 10000008);
        if (entry is not null && entry.ActivityId != ActivityId) throw new InvalidDataException("Home opening-fund definition belongs to another activity.");
        if (entry is null) { entry = new ActivityEntry { DefinitionId = 10000008, ActivityId = ActivityId }; home.Activities.Add(entry); }
        entry.WindowId = 1;
        entry.RedDot = Project(account, world, activation.AtMs, buyers).RedDot;
    }

    private static IMessage Response(uint command, ByteString opId, uint id, OpeningFundState state, ResourceGrantCommit grant, bool replayed = false) =>
        command == 245 ? new PurchaseOpeningFundResponse { OpId = opId, State = state, Grant = grant, Replayed = replayed } :
            new ClaimOpeningFundResponse { OpId = opId, Id = id, State = state, Grant = grant, Replayed = replayed };

    private static (ByteString OpId, uint Id, OpeningFundState State, ResourceGrantCommit Grant, bool Replayed) ResponseParts(uint command, byte[] wire)
    {
        if (command == 245)
        {
            var response = PurchaseOpeningFundResponse.Parser.ParseFrom(wire);
            return (response.OpId, 0, response.State, response.Grant, response.Replayed);
        }
        var claim = ClaimOpeningFundResponse.Parser.ParseFrom(wire);
        return (claim.OpId, claim.Id, claim.State, claim.Grant, claim.Replayed);
    }

    public static void ValidateWire(GetOpeningFundStateRequest request, ReadOnlySpan<byte> wire)
    {
        if (wire.Length != 0 || !request.Equals(new GetOpeningFundStateRequest())) throw Reject(ResultCode.BadPayload, "基金状态请求含未支持字段。");
    }

    public static void ValidateWire(PurchaseOpeningFundRequest request, ReadOnlySpan<byte> wire)
    {
        if (request.OpId.Length != 16 || !request.Equals(new PurchaseOpeningFundRequest { OpId = request.OpId }) || !wire.SequenceEqual(request.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "基金购买请求非规范编码或操作编号无效。");
    }

    public static void ValidateWire(ClaimOpeningFundRequest request, ReadOnlySpan<byte> wire, uint command)
    {
        if (command is not (246 or 247) || request.OpId.Length != 16 || request.Id == 0 || request.Id > (command == 246 ? 6u : 12u) ||
            !request.Equals(new ClaimOpeningFundRequest { OpId = request.OpId, Id = request.Id }) || !wire.SequenceEqual(request.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "基金领取请求非规范编码或奖励编号无效。");
    }

    private static (ByteString OpId, uint Id) Request(uint command, byte[] wire)
    {
        if (command == 245) { var q = PurchaseOpeningFundRequest.Parser.ParseFrom(wire); ValidateWire(q, wire); return (q.OpId, 0); }
        var claim = ClaimOpeningFundRequest.Parser.ParseFrom(wire); ValidateWire(claim, wire, command); return (claim.OpId, claim.Id);
    }

    public static bool IsReceipt(OperationRecord record) => record.ReceiptFormat == Version || record.OpeningFundTransaction is not null;

    public static void ValidateOperation(OperationRecord record, string key, uint command)
    {
        if (!IsReceipt(record)) return;
        if (command is not (245 or 246 or 247) || record.ReceiptFormat != Version || record.OpeningFundTransaction is not { } fact ||
            fact.SourceSha256 != SourceSha256 || fact.OpeningAtMs <= 0 || record.CommittedAtMs < fact.OpeningAtMs ||
            fact.BeforeAccount is not { Length: > 0 } || fact.Request is not { Length: > 0 } || fact.BeforeReceiptCount < 0 ||
            fact.BeforeReceiptSha256 is not { Length: 64 } || !fact.BeforeReceiptSha256.All(char.IsAsciiHexDigit) ||
            record.ResourceRuleVersion != BanxiaResourceCatalog.Version || record.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
            throw new InvalidDataException($"Opening-fund receipt {key} lost its protected source/input.");
        try
        {
            var (opId, id) = Request(command, fact.Request);
            var account = Before(fact);
            var world = WorldService.ReadSavedWorld(account);
            var result = ResponseParts(command, record.Response);
            if (account.AccountId == 0 || world.Profile.Baseline.Role.PlayerId != account.AccountId || key != Key(account.AccountId, command, opId) ||
                record.RequestSha256 != FormationReceiptPolicy.Hash(fact.Request) || result.OpId != opId || result.Id != id || result.Replayed ||
                result.State is null || result.Grant is null || command == 245 && result.State.PurchaseCount == 0)
                throw new InvalidDataException($"Opening-fund receipt {key} changed its owner/canonical request/response.");
            var buyers = result.State.PurchaseCount - (command == 245 ? 1UL : 0);
            Change(account, world, command, id, fact.OpeningAtMs, DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs), buyers);
            var expectedState = Project(account, world, fact.OpeningAtMs, result.State.PurchaseCount, GrantedDiamonds(command, id));
            if (!expectedState.Equals(result.State) || !result.Grant.Rewards.SequenceEqual(RewardRows(command, id)) ||
                !record.Response.AsSpan().SequenceEqual(Response(command, opId, id, result.State, result.Grant).ToByteArray()))
                throw new InvalidDataException($"Opening-fund receipt {key} changed its frozen entitlement or reward projection.");
        }
        catch (CommandRejectedException error) { throw new InvalidDataException($"Opening-fund receipt {key} has an ineligible input.", error); }
    }

    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        FormationReceiptPolicy.Validate(data, startupAudit);
        ValidateState(data);
        foreach (var entry in data.FormationReceiptAudit?.CurrentReceipts ?? [])
        {
            var record = data.Operations[entry.OperationKey];
            if (!IsReceipt(record)) continue;
            var fact = record.OpeningFundTransaction!;
            var account = Before(fact);
            var world = WorldService.ReadSavedWorld(account);
            var (opId, id) = Request(entry.Command, fact.Request);
            var result = ResponseParts(entry.Command, record.Response);
            var now = DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs);
            var grant = Apply(account, world, entry.Command, id, fact.OpeningAtMs, now, result.State.PurchaseCount - (entry.Command == 245 ? 1UL : 0));
            if (!Response(entry.Command, opId, id, Project(account, world, fact.OpeningAtMs, result.State.PurchaseCount), grant).ToByteArray().AsSpan().SequenceEqual(record.Response))
                throw new InvalidDataException($"Opening-fund receipt {entry.OperationKey} cannot reconstruct its complete actual Grant.");
        }
    }

    public static void ValidateState(SaveData data)
    {
        foreach (var account in data.Accounts)
        {
            ValidateAccountState(account.OpeningFund);
            if (account.OpeningFund is not null && account.World is null)
                throw new InvalidDataException("Opening-fund rights require a real role.");
        }
        var operations = data.Operations.Where(row => IsReceipt(row.Value)).ToDictionary(row => row.Key, row => row.Value);
        if (operations.Count == 0 && data.Accounts.All(row => row.OpeningFund is null))
        {
            ActivityReceiptReadIndex.RecordOpeningFund(data, 0, 0);
            return;
        }
        var activation = OpeningFundMigration.RequireCurrent(data);
        var audit = data.FormationReceiptAudit!;
        var states = new Dictionary<ulong, OpeningFundAccountState?>();
        var buyers = new HashSet<ulong>();
        var seen = new HashSet<string>();
        long lastAt = activation.AtMs;
        // Prefix hashes cover exact JSON registry bytes: O(fund rows * preceding registry bytes), no count-only proof.
        for (var index = 0; index < audit.CurrentReceipts.Length; index++)
        {
            var entry = audit.CurrentReceipts[index];
            if (!operations.TryGetValue(entry.OperationKey, out var record)) continue;
            ValidateOperation(record, entry.OperationKey, entry.Command);
            var fact = record.OpeningFundTransaction!;
            var account = Before(fact);
            if (index < activation.BeforeAuditCount || !seen.Add(entry.OperationKey) || account.AccountId != entry.AccountId ||
                fact.OpeningAtMs != activation.AtMs || record.CommittedAtMs < lastAt || fact.BeforeReceiptCount != index ||
                fact.BeforeReceiptSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..index]) ||
                entry.RecordSha256 != FormationReceiptPolicy.RecordHash(record) || !Same(account.OpeningFund, states.GetValueOrDefault(entry.AccountId)))
                throw new InvalidDataException("Opening-fund history changed its owner, source, time, exact preceding registry or entitlement.");
            var world = WorldService.ReadSavedWorld(account);
            var (_, id) = Request(entry.Command, fact.Request);
            Change(account, world, entry.Command, id, activation.AtMs, DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs), checked((ulong)buyers.Count));
            if (entry.Command == 245 && !buyers.Add(entry.AccountId)) throw new InvalidDataException("Opening-fund signed history has a duplicate buyer.");
            var result = ResponseParts(entry.Command, record.Response);
            if (!Project(account, world, activation.AtMs, checked((ulong)buyers.Count), GrantedDiamonds(entry.Command, id)).Equals(result.State))
                throw new InvalidDataException("Opening-fund result differs from its actual preceding unique paid buyers.");
            states[entry.AccountId] = account.OpeningFund;
            lastAt = record.CommittedAtMs;
        }
        if (seen.Count != operations.Count || states.Keys.Any(id => !data.Accounts.Any(row => row.AccountId == id)) ||
            data.Accounts.Any(row => !Same(row.OpeningFund, states.GetValueOrDefault(row.AccountId))))
            throw new InvalidDataException("Opening-fund rights differ from their complete signed history.");
        ActivityReceiptReadIndex.RecordOpeningFund(data, (ulong)buyers.Count, lastAt);
    }

    private static ulong BuyerCount(SaveData data)
    {
        if (ActivityReceiptReadIndex.OpeningFund(data) is { } index) return index.Buyers;
        var buyers = new HashSet<ulong>();
        foreach (var entry in data.FormationReceiptAudit!.CurrentReceipts)
            if (entry.Command == 245 && IsReceipt(data.Operations[entry.OperationKey]) && !buyers.Add(entry.AccountId))
                throw new InvalidDataException("Opening-fund registry repeats a successful unique buyer.");
        return checked((ulong)buyers.Count);
    }

    public static AccountRecord Before(OpeningFundTransaction fact)
    {
        var account = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount) ?? throw new InvalidDataException("Opening-fund before-account is absent.");
        ValidateAccountState(account.OpeningFund);
        return account;
    }

    private static void ValidateAccountState(OpeningFundAccountState? state)
    {
        if (state is null) return;
        if (state.SourceSha256 != SourceSha256 || state.OpeningAtMs <= 0 || state.PurchasedAtMs != 0 && state.PurchasedAtMs < state.OpeningAtMs ||
            state.ClaimedReturns is null || state.ClaimedWelfare is null || state.ClaimedReturns.Any(id => id is < 1 or > 6) ||
            state.ClaimedWelfare.Any(id => id is < 1 or > 12) || !state.ClaimedReturns.SequenceEqual(state.ClaimedReturns.Distinct().Order()) ||
            !state.ClaimedWelfare.SequenceEqual(state.ClaimedWelfare.Distinct().Order()) || state.PurchasedAtMs == 0 && state.ClaimedReturns.Count != 0 ||
            state.PurchasedAtMs == 0 && state.ClaimedWelfare.Count == 0)
            throw new InvalidDataException("Opening-fund account source, opening, purchase or claimed rows are invalid.");
    }

    private static bool Same(OpeningFundAccountState? a, OpeningFundAccountState? b) => JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);
    private static ulong GrantedDiamonds(uint command, uint id) => RewardRows(command, id).Where(row => row.RewardType == 95).Aggregate(0UL, (sum, row) => checked(sum + row.Quantity));
    private static string Key(ulong owner, uint command, ByteString id) => FormattableString.Invariant($"{owner}/{command}/{Convert.ToHexString(id.Span)}");
    private static OpeningFundActivation Require(SaveData data, DateTimeOffset now)
    {
        var at = now.ToUnixTimeMilliseconds();
        if (ActivityReceiptReadIndex.OpeningFund(data) is { } index && data.FormationReceiptAudit?.OpeningFund is { } verified)
        {
            DurableClockBehindException.ThrowIfBehind("Opening fund", at, Math.Max(verified.AtMs, index.LastAt));
            return verified;
        }
        var activation = OpeningFundMigration.RequireCurrent(data);
        DurableClockBehindException.ThrowIfBehind("Opening fund activation", at, activation.AtMs);
        if (data.Operations.Values.FirstOrDefault(row => IsReceipt(row) && row.CommittedAtMs > at) is { } ahead)
            throw new DurableClockBehindException("Opening fund history", at, ahead.CommittedAtMs);
        return activation;
    }
    private static CommandRejectedException Reject(ResultCode code, string text) => new(code, text);
}
