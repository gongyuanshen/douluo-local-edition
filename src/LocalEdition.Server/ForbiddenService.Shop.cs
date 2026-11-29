using System.Globalization;
using System.Runtime.CompilerServices;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.World.V1;
using DLHH.Protocol.Resource.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ForbiddenService
{
    private sealed class ShopSourceProof { }
    private readonly ConditionalWeakTable<SaveData, ShopSourceProof> verifiedShopRoots = new();

    // The store builds this owner selection while auditing the actual receipt table. Include malformed
    // owner labels by the declared receipt owner too, so the owning transaction cannot lose the row.
    internal static void IndexShopProofOperation(Dictionary<ulong, List<string>> index, string key, OperationRecord operation)
    {
        var end = key.IndexOf('/');
        var keyOwner = end > 0 && key.AsSpan(end).StartsWith("/68/", StringComparison.Ordinal) &&
            ulong.TryParse(key.AsSpan(0, end), NumberStyles.None, CultureInfo.InvariantCulture, out var owner) ? owner : 0UL;
        var receiptOwner = operation.ForbiddenReceipt is { Command: 68 } receipt ? receipt.AccountId : 0UL;
        if (keyOwner != 0) Add(keyOwner);
        if (receiptOwner != 0 && receiptOwner != keyOwner) Add(receiptOwner);

        void Add(ulong account)
        {
            if (!index.TryGetValue(account, out var keys)) index.Add(account, keys = []);
            keys.Add(key);
        }
    }

    internal void ValidateShopPurchaseEntrance(SaveData published, SaveData draft, AccountRecord account,
        EnterWorldResponse world, IReadOnlyList<string> ownerKeys)
    {
        // A normal/cross transaction is not evidence that the whole forbidden domain stayed identical.
        // The exact published root (and only the known shop transition below) can carry this proof.
        if (!verifiedShopRoots.TryGetValue(published, out _))
        {
            ReplaySources(published, usePreviousProofs: true, startupAudit: new FormationReceiptPolicy.StartupAudit(published));
            verifiedShopRoots.GetValue(published, _ => new());
        }
        ValidateCurrentShopAccount(draft, account, world, ownerKeys);
    }

    internal void ValidateAndRecordShopPurchase(SaveData draft, AccountRecord account, EnterWorldResponse world,
        IReadOnlyList<string> ownerKeys, (string Key, OperationRecord Operation)? append)
    {
        if (append is { } receipt)
            ValidateShopSourceReceipt(receipt.Operation);
        ValidateCurrentShopAccount(draft, account, world, append is { } added ? [.. ownerKeys, added.Key] : ownerKeys);
        // This exact draft is usable only if LocalStore publishes it after the mandatory final audit.
        // A rejection or write failure cannot make the uncommitted draft the next request's source.
        verifiedShopRoots.GetValue(draft, _ => new());
    }

    private static void ValidateCurrentShopAccount(SaveData data, AccountRecord account, EnterWorldResponse world, IReadOnlyList<string> ownerKeys)
    {
        if (data.Forbidden is null) return; // Old-eight replay can be legitimate before explicit activation.
        var entries = ownerKeys.Select(key => new KeyValuePair<string, OperationRecord>(key, data.Operations[key])).ToArray();
        var legacy = LegacyShopPurchases(entries, account.AccountId);
        var full = entries.Where(row => row.Value.ForbiddenReceipt is { Command: 68 } receipt && receipt.AccountId == account.AccountId)
            .Select(row => row.Value.ForbiddenReceipt!).ToArray();
        var progress = account.Forbidden ?? throw new InvalidDataException("Forbidden shop owner lacks its actual activation projection.");
        var latest = full.Select(receipt => receipt.Sequence).DefaultIfEmpty(0UL).Max();
        if (!progress.Opened && full.Length != 0 || progress.LastShopOperationSequence != latest)
            throw new InvalidDataException("Forbidden current shop consumption marker differs from its canonical purchases.");
        if (progress.Opened && legacy.Any(row => row.AtMs > progress.ShopOpenedAtMs))
            throw new InvalidDataException("Historical eight-row purchase was inserted after full forbidden activation.");
        ValidateShopQuota(world.Shop.Baseline, legacy, full.Select(PurchaseFact), latest, checked((long)world.Ready.ServerTimeMs));
    }

    internal AccountRecord PrepareShopPurchase(SaveData data, AccountRecord account, EnterWorldResponse world, ShopRuntimeOffer offer)
    {
        RequireCurrent(data);
        var progress = account.Forbidden ?? throw new InvalidDataException("Forbidden source shop requires explicit role activation or migration.");
        if (world.Profile.Baseline.Role.Level < offer.MinimumPlayerLevel || world.ForbiddenLand.Baseline.TotalStars < offer.Condition)
            throw new CommandRejectedException(ResultCode.ActivityUnavailable, "The source forbidden-shop level or actual permanent-star requirement has not been reached.");
        if (!progress.Opened) Open(progress, world);
        SettleDay(progress, world);
        Bind(account, world);
        account.World = world.ToByteArray();
        return Copy(account);
    }

    internal void CompleteShopPurchase(SaveData data, AccountRecord account, EnterWorldResponse world, AccountRecord before,
        PurchaseShopItemRequest request, PurchaseShopItemResponse response, ResourceGrantCommit grant, OperationRecord operation)
    {
        var sequence = FinalizeShopAccount(account, world);
        SetShopMutation(response.Mutation, world, grant);
        response.Mutation = ForbiddenProtocol.WithShop(response.Mutation, account.AccountId, request.OfferId, grant, world);
        var receipt = new ForbiddenReceipt { Command = 68, AccountId = account.AccountId, Sequence = sequence,
            ShopGrant = grant.ToByteArray(), AtMs = operation.CommittedAtMs,
            Request = request.ToByteArray(), Response = response.ToByteArray(), BeforeAccount = before, AfterAccount = Copy(account), RandomDraws = [] };
        operation.ReceiptFormat = ForbiddenShopCatalog.Version;
        operation.ForbiddenRuleVersion = ForbiddenCatalog.Version; operation.ForbiddenSourceSha256 = ForbiddenCatalog.ManifestSha256;
        operation.ForbiddenReceipt = receipt; operation.Response = receipt.Response;
    }

    internal void ReconcileShopPurchase(AccountRecord account, EnterWorldResponse world, OperationRecord operation, PurchaseShopItemResponse response)
    {
        ValidateShopReceipt(operation, 68);
        var grant = ResourceGrantCommit.Parser.ParseFrom(operation.ForbiddenReceipt!.ShopGrant);
        rewards.Reconcile(grant, world);
        SettleDay(account.Forbidden!, world); Bind(account, world);
        account.World = world.ToByteArray();
        SetShopMutation(response.Mutation, world, grant);
        var request = PurchaseShopItemRequest.Parser.ParseFrom(operation.ForbiddenReceipt.Request);
        response.Mutation = ForbiddenProtocol.WithShop(response.Mutation, account.AccountId, request.OfferId, grant, world);
    }

    private ulong FinalizeShopAccount(AccountRecord account, EnterWorldResponse world)
    {
        var progress = account.Forbidden!; var sequence = progress.NextOperationSequence;
        progress.NextOperationSequence = checked(sequence + 1); progress.StateVersion = checked(progress.StateVersion + 1);
        progress.LastShopOperationSequence = sequence;
        Bind(account, world); account.World = world.ToByteArray();
        return sequence;
    }

    private static void SetShopMutation(ShopMutation mutation, EnterWorldResponse world, ResourceGrantCommit grant)
    {
        mutation.Shop = world.Shop.Clone();
        mutation.Currencies.Clear(); mutation.Currencies.Add(grant.CurrencyBalances.Select(row => new ShopCurrencyState { CurrencyId = row.CurrencyId, Balance = row.Balance }));
        mutation.Items.Clear(); mutation.Items.Add(grant.ItemStacks.Select(row => new ShopItemState { ItemId = row.ItemId, Quantity = row.Quantity }));
        mutation.HeroUpserts.Clear(); mutation.HeroUpserts.Add(grant.HeroUpserts.Select(row => row.Clone()));
    }

    private static void ValidateShopReceipt(OperationRecord operation, ushort command)
    {
        var r = operation.ForbiddenReceipt;
        if (command != 68 || r is null || r.Command != 68 || operation.ReceiptFormat != ForbiddenShopCatalog.Version ||
            operation.ForbiddenRuleVersion != ForbiddenCatalog.Version || operation.ForbiddenSourceSha256 != ForbiddenCatalog.ManifestSha256 ||
            operation.NormalShopRuleVersion != ForbiddenShopCatalog.Version || operation.NormalShopSourceSha256 != ForbiddenCatalog.ManifestSha256 ||
            r.AccountId == 0 || r.Sequence == 0 || r.ShopGrant is null || r.ShopGrant.Length == 0 ||
            r.BeforeAccount.AccountId != r.AccountId || r.AfterAccount.AccountId != r.AccountId || r.BeforeAccount.Forbidden is null || r.AfterAccount.Forbidden is null ||
            r.BeforeAccount.Forbidden.NextOperationSequence != r.Sequence || r.AfterAccount.Forbidden.NextOperationSequence != checked(r.Sequence + 1) ||
            r.AfterAccount.Forbidden.LastShopOperationSequence != r.Sequence || r.AtMs != operation.CommittedAtMs ||
            r.AtMs <= 0 || Hash(r.Request) != operation.RequestSha256 || !r.Response.AsSpan().SequenceEqual(operation.Response) ||
            r.RandomDraws is not { Length: 0 } || r.Battle is not null || r.AffectedAccounts is not null)
            throw new InvalidDataException("Forbidden source shop receipt lost its one canonical68 command/account/source/sequence/before/after/grant closure.");
        var request = PurchaseShopItemRequest.Parser.ParseFrom(r.Request);
        var response = PurchaseShopItemResponse.Parser.ParseFrom(r.Response);
        var grant = ResourceGrantCommit.Parser.ParseFrom(r.ShopGrant);
        var after = EnterWorldResponse.Parser.ParseFrom(r.AfterAccount.World);
        var marker = ForbiddenProtocol.ShopProjection(response.Mutation);
        var wallet = ForbiddenProtocol.WalletProjection(response.Mutation);
        if (marker.AccountId != r.AccountId || marker.OfferId != request.OfferId || !marker.Grant.Equals(grant) ||
            !marker.State.Equals(after.ForbiddenLand.Baseline) || wallet.ServerTimeMs != after.Ready.ServerTimeMs || !wallet.Wallet.Equals(after.Wallet.Baseline))
            throw new InvalidDataException("Forbidden shop native marker differs from its actual receipt/source/grant/full wallet anchors.");
        if (request.OpId.Length != 16 || request.Quantity == 0 || !ForbiddenShopCatalog.IsOffer(request.OfferId) || response.Mutation is null || response.Mutation.Replayed ||
            !response.Mutation.Shop.Equals(after.Shop) || response.Mutation.Rewards.Count != 1 || grant.Rewards.Count != 1 ||
            response.Mutation.Rewards[0].RewardType != grant.Rewards[0].RewardType || response.Mutation.Rewards[0].DefinitionId != grant.Rewards[0].DefinitionId || response.Mutation.Rewards[0].Quantity != grant.Rewards[0].Quantity ||
            response.Mutation.Currencies.Count != grant.CurrencyBalances.Count || response.Mutation.Items.Count != grant.ItemStacks.Count ||
            !response.Mutation.HeroUpserts.SequenceEqual(grant.HeroUpserts) ||
            response.Mutation.Currencies.Where((row, index) => row.CurrencyId != grant.CurrencyBalances[index].CurrencyId || row.Balance != grant.CurrencyBalances[index].Balance).Any() ||
            response.Mutation.Items.Where((row, index) => row.ItemId != grant.ItemStacks[index].ItemId || row.Quantity != grant.ItemStacks[index].Quantity).Any() ||
            grant.CurrencyBalances.Count != after.Wallet.Baseline.Currencies.Count || grant.CurrencyBalances.Any(row => !after.Wallet.Baseline.Currencies.Any(value => value.CurrencyId == row.CurrencyId && value.Balance == row.Balance)))
            throw new InvalidDataException("Forbidden source shop canonical response differs from its actual full wallet/inventory/grant/shop state.");
    }

    private sealed record PreviousShopPurchase(uint OfferId, uint Quantity, long AtMs, ulong Sequence = 0);
    private static PreviousShopPurchase[] LegacyShopPurchases(IEnumerable<KeyValuePair<string, OperationRecord>> operations, ulong accountId)
    {
        var result = new List<PreviousShopPurchase>();
        var prefix = $"{accountId}/68/";
        foreach (var (key, operation) in operations)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal) || operation.ForbiddenReceipt is not null) continue;
            if (operation.NormalShopRuleVersion == ForbiddenShopCatalog.Version)
                throw new InvalidDataException("An unpublished full80 forbidden purchase has no canonical complete receipt; no implicit v1 migration is permitted.");
            if (operation.NormalShopRuleVersion is not (NormalShopCatalog.Version or NormalShopCatalog.LegacyVersion)) continue;
            NormalShopCatalog.ValidateOperationSource(operation.NormalShopRuleVersion, operation.NormalShopSourceSha256);
            var mutation = PurchaseShopItemResponse.Parser.ParseFrom(operation.Response).Mutation;
            if (mutation?.Rewards.Count != 1) continue;
            var reward = mutation.Rewards[0];
            // Exact eight existing source rows2..9, quantity1, items47009..47016.
            // ForbiddenShopCatalog verifies them against both frozen old tables.
            if (reward.RewardType != 4 || reward.DefinitionId is < 47009 or > 47016 || reward.Quantity is 0 or > uint.MaxValue) continue;
            var offer = checked(1002002u + reward.DefinitionId - 47009u); var quantity = checked((uint)reward.Quantity);
            var request = new PurchaseShopItemRequest { OpId = ByteString.CopyFrom(Convert.FromHexString(key.Split('/')[2])), OfferId = offer, Quantity = quantity };
            if (Hash(request.ToByteArray()) == operation.RequestSha256) result.Add(new(offer, quantity, operation.CommittedAtMs));
        }
        return result.ToArray();
    }

    private sealed class OwnerShopHistory(bool opened)
    {
        public bool Opened { get; } = opened;
        public List<KeyValuePair<string, OperationRecord>> RawLegacy { get; } = [];
        public List<ForbiddenReceipt> Purchases { get; } = [];
        public List<(AccountRecord Account, long ObservedAt)> Observations { get; } = [];
    }

    private static Dictionary<ulong, OwnerShopHistory> IndexShopHistory(SaveData data, AccountRecord[] owners)
    {
        var index = new Dictionary<ulong, OwnerShopHistory>(owners.Length);
        foreach (var owner in owners)
            index.TryAdd(owner.AccountId, new OwnerShopHistory(owner.Forbidden is { Opened: true }));
        var anyOpened = index.Values.Any(owner => owner.Opened);
        foreach (var (key, operation) in data.Operations)
        {
            if (operation.ForbiddenReceipt is { } r)
            {
                if (r.Command == 68 && index.TryGetValue(r.AccountId, out var buyer)) buyer.Purchases.Add(r);
                if (anyOpened)
                {
                    // A purchase already audits both actual owner observations in sequence order.
                    if (r.Command != 68 || r.BeforeAccount.AccountId != r.AccountId) Observe(r.BeforeAccount, r.AtMs);
                    if (r.Command != 68 || r.AfterAccount.AccountId != r.AccountId) Observe(r.AfterAccount, r.AtMs);
                    foreach (var affected in r.AffectedAccounts ?? [])
                    {
                        Observe(affected.Before, r.AtMs);
                        Observe(affected.After, r.AtMs);
                    }
                }
            }
            else if (operation.NormalShopRuleVersion is ForbiddenShopCatalog.Version or NormalShopCatalog.Version or NormalShopCatalog.LegacyVersion)
            {
                var end = key.IndexOf('/');
                if (end > 0 && key.AsSpan(end).StartsWith("/68/", StringComparison.Ordinal) &&
                    ulong.TryParse(key.AsSpan(0, end), NumberStyles.None, CultureInfo.InvariantCulture, out var owner) &&
                    index.TryGetValue(owner, out var target))
                    target.RawLegacy.Add(new(key, operation)); // Exact textual owner is still checked by the legacy validator.
            }

            // A patrol event belongs to its deterministic event owner; the old validation checks both
            // historical snapshots even when their own state would fail an "opened" filter.
            if (operation.ForbiddenPatrolEvent is { } patrol && index.TryGetValue(patrol.Identity.AccountId, out var watcher) && watcher.Opened)
            {
                watcher.Observations.Add((patrol.BeforeAccount, patrol.CommittedAtMs));
                watcher.Observations.Add((patrol.AfterAccount, patrol.CommittedAtMs));
            }
            if (anyOpened && operation.ForbiddenFriendReceipt is { } friend)
            {
                foreach (var frozen in friend.BeforeAccounts) Observe(frozen, friend.AtMs);
                foreach (var frozen in friend.AfterAccounts) Observe(frozen, friend.AtMs);
            }
        }
        return index;

        void Observe(AccountRecord frozen, long at)
        {
            if (frozen.Forbidden is { Opened: true } && index.TryGetValue(frozen.AccountId, out var target) && target.Opened)
                target.Observations.Add((frozen, at));
        }
    }

    private static void ValidateShopPurchaseHistory(SaveData data)
    {
        var owners = data.Accounts.Where(row => row.World is not null).ToArray();
        var byOwner = IndexShopHistory(data, owners);
        foreach (var account in owners)
        {
            var history = byOwner[account.AccountId];
            var legacy = LegacyShopPurchases(history.RawLegacy, account.AccountId);
            var own = history.Purchases.OrderBy(row => row.Sequence).ToArray();
            var world = WorldService.ReadSavedWorldDomains(account.World!, [EnterWorldResponse.ShopFieldNumber, EnterWorldResponse.ReadyFieldNumber]);
            var progress = account.Forbidden!;
            if (!progress.Opened)
            {
                if (own.Length != 0) throw new InvalidDataException("Forbidden source purchase belongs to an unopened account.");
                ValidateShopQuota(world.Shop.Baseline, legacy, [], 0, checked((long)world.Ready.ServerTimeMs));
                continue;
            }
            if (legacy.Any(row => row.AtMs > progress.ShopOpenedAtMs)) throw new InvalidDataException("Historical eight-row purchase was inserted after full forbidden activation.");
            ValidateShopQuota(ShopBaseline.Parser.ParseFrom(progress.InitialShop), legacy, [], 0, progress.ShopOpenedAtMs);
            var facts = own.Select(PurchaseFact).ToArray();
            // Canonical sequence validation has already verified owner-local sequence uniqueness.
            var atByMarker = facts.ToDictionary(row => row.Sequence, row => row.AtMs);
            ulong last = 0;
            foreach (var r in own)
            {
                if (r.BeforeAccount.Forbidden!.LastShopOperationSequence != last || r.AfterAccount.Forbidden!.LastShopOperationSequence != r.Sequence)
                    throw new InvalidDataException("Forbidden account shop consumption marker lost its adjacent real purchase history.");
                Observe(r.BeforeAccount, r.AtMs, validatedWorld: true);
                Observe(r.AfterAccount, r.AtMs, validatedWorld: true);
                last = r.Sequence;
            }
            if (progress.LastShopOperationSequence != last) throw new InvalidDataException("Forbidden current shop consumption marker differs from its canonical purchases.");
            Observe(account, checked((long)world.Ready.ServerTimeMs), world.Shop.Baseline);
            foreach (var (frozen, observedAt) in history.Observations) Observe(frozen, observedAt);

            void Observe(AccountRecord frozen, long observedAt, ShopBaseline? shop = null, bool validatedWorld = false)
            {
                var state = frozen.Forbidden!; var marker = state.LastShopOperationSequence;
                if (state.ShopOpenedAtMs != progress.ShopOpenedAtMs || !state.InitialShop.SequenceEqual(progress.InitialShop) ||
                    marker != 0 && (!atByMarker.TryGetValue(marker, out var at) || at > observedAt))
                    throw new InvalidDataException("A frozen forbidden observation references missing purchase history or a changed activation baseline.");
                // The complete world for each canonical purchase endpoint was parsed in sequence validation.
                shop ??= (validatedWorld ? WorldService.ReadSavedWorldDomains(frozen.World!, [EnterWorldResponse.ShopFieldNumber])
                    : EnterWorldResponse.Parser.ParseFrom(frozen.World)).Shop.Baseline;
                ValidateShopQuota(shop, legacy, facts, marker, observedAt);
            }
        }
    }

    private static PreviousShopPurchase PurchaseFact(ForbiddenReceipt receipt)
    {
        var request = PurchaseShopItemRequest.Parser.ParseFrom(receipt.Request);
        return new(request.OfferId, request.Quantity, receipt.AtMs, receipt.Sequence);
    }

    private static void ValidateShopQuota(ShopBaseline shop, PreviousShopPurchase[] legacy, IEnumerable<PreviousShopPurchase> purchases, ulong through, long observedAt)
    {
        if (shop.BusinessDay == 0 || shop.BusinessDay > Day(DateTimeOffset.FromUnixTimeMilliseconds(observedAt)))
            throw new InvalidDataException("Forbidden shop day has no actual accepted time transition.");
        var counters = new Dictionary<uint, ShopPurchaseState>();
        foreach (var row in shop.Purchases)
            if (ForbiddenShopCatalog.IsOffer(row.OfferId) && !counters.TryAdd(row.OfferId, row))
                throw new InvalidDataException("Forbidden shop contains duplicate source product quotas.");
        var totals = new Dictionary<uint, (ulong Daily, ulong Lifetime)>();
        foreach (var row in legacy) Accumulate(row);
        foreach (var row in purchases)
            if (row.Sequence <= through) Accumulate(row);

        foreach (var (id, counter) in counters)
        {
            var (daily, lifetime) = totals.GetValueOrDefault(id);
            if (counter.TotalPurchased != lifetime || counter.Purchased != daily) RejectQuota();
        }
        foreach (var (id, expected) in totals)
            if (expected.Lifetime != 0 && !counters.ContainsKey(id)) RejectQuota();

        void Accumulate(PreviousShopPurchase row)
        {
            var day = Day(DateTimeOffset.FromUnixTimeMilliseconds(row.AtMs));
            if (day > shop.BusinessDay) throw new InvalidDataException("Forbidden shop day precedes a real consumed purchase.");
            if (!ForbiddenShopCatalog.IsOffer(row.OfferId)) return;
            var (daily, lifetime) = totals.GetValueOrDefault(row.OfferId);
            totals[row.OfferId] = (checked(daily + (day == shop.BusinessDay ? row.Quantity : 0)), checked(lifetime + row.Quantity));
        }

        static void RejectQuota() => throw new InvalidDataException("Forbidden current/frozen daily and lifetime quota differ from complete real old8/full80 purchase history.");
    }

    private void ValidateShopSourceReceipt(OperationRecord operation)
    {
        ValidateShopReceipt(operation, 68);
        var r = operation.ForbiddenReceipt!; var request = PurchaseShopItemRequest.Parser.ParseFrom(r.Request);
        var account = Copy(r.BeforeAccount); var world = EnterWorldResponse.Parser.ParseFrom(account.World);
        var offer = forbiddenShop.Value.Offers[request.OfferId].Runtime;
        var quota = world.Shop.Baseline.Purchases.SingleOrDefault(row => row.OfferId == offer.OfferId);
        var daily = checked((quota?.Purchased ?? 0) + request.Quantity); var total = checked((quota?.TotalPurchased ?? 0) + request.Quantity);
        if (world.Ready.ServerTimeMs != checked((ulong)r.AtMs) || world.Shop.Baseline.BusinessDay != Day(DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs)) ||
            world.Profile.Baseline.Role.Level < offer.MinimumPlayerLevel || world.ForbiddenLand.Baseline.TotalStars < offer.Condition ||
            offer.DailyLimit != 0 && daily > offer.DailyLimit || offer.TotalLimit != 0 && total > offer.TotalLimit)
            throw new InvalidDataException("Frozen forbidden shop purchase did not satisfy its actual source time/day/level/stars/quota.");
        var costs = offer.Costs.Select(cost => new ShopCostDefinition { RewardType = cost.RewardType, DefinitionId = cost.DefinitionId, Quantity = checked(cost.Quantity * request.Quantity) }).ToArray();
        try { ShopService.ValidateCosts(world, costs); }
        catch (CommandRejectedException error) when (error.ResultCode == ResultCode.ShopCurrencyNotEnough)
        { throw new InvalidDataException("Frozen forbidden shop purchase could not afford its complete actual source price.", error); }
        ShopService.DebitCosts(world, costs);
        var grant = rewards.Grant(account, world, DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs), [new ResourceRewardSummary
            { RewardType = offer.Reward.RewardType, DefinitionId = offer.Reward.DefinitionId, Quantity = checked(offer.Reward.Quantity * request.Quantity) }]);
        if (quota is null) { quota = new ShopPurchaseState { OfferId = offer.OfferId }; world.Shop.Baseline.Purchases.Add(quota); }
        quota.Purchased = daily; quota.TotalPurchased = total;
        var sequence = FinalizeShopAccount(account, world);
        if (sequence != r.Sequence || !grant.Equals(ResourceGrantCommit.Parser.ParseFrom(r.ShopGrant)) ||
            !System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(account).AsSpan().SequenceEqual(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(r.AfterAccount)))
            throw new InvalidDataException("Forbidden shop source re-execution differs in full price/grant/instance allocation/quota/current attributes or actual account state.");
    }
}
