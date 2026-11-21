using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.World.V1;
using DLHH.Protocol.Resource.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ForbiddenService
{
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

    private sealed record PreviousShopPurchase(uint OfferId, uint Quantity, long AtMs);
    private static PreviousShopPurchase[] LegacyShopPurchases(SaveData data, ulong accountId)
    {
        var result = new List<PreviousShopPurchase>();
        foreach (var (key, operation) in data.Operations.Where(pair => pair.Key.StartsWith($"{accountId}/68/", StringComparison.Ordinal) && pair.Value.ForbiddenReceipt is null))
        {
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

    private static void ValidateShopPurchaseHistory(SaveData data)
    {
        var purchases = data.Operations.Values.Where(row => row.ForbiddenReceipt?.Command == 68).Select(row => row.ForbiddenReceipt!).OrderBy(row => row.Sequence).ToArray();
        foreach (var account in data.Accounts.Where(row => row.World is not null))
        {
            var legacy = LegacyShopPurchases(data, account.AccountId); var own = purchases.Where(row => row.AccountId == account.AccountId).ToArray();
            var world = EnterWorldResponse.Parser.ParseFrom(account.World); var progress = account.Forbidden!;
            if (!progress.Opened)
            {
                if (own.Length != 0) throw new InvalidDataException("Forbidden source purchase belongs to an unopened account.");
                ValidateShopQuota(world.Shop.Baseline, legacy, [], 0, checked((long)world.Ready.ServerTimeMs));
                continue;
            }
            if (legacy.Any(row => row.AtMs > progress.ShopOpenedAtMs)) throw new InvalidDataException("Historical eight-row purchase was inserted after full forbidden activation.");
            ValidateShopQuota(ShopBaseline.Parser.ParseFrom(progress.InitialShop), legacy, [], 0, progress.ShopOpenedAtMs);
            ulong last = 0;
            foreach (var r in own)
            {
                if (r.BeforeAccount.Forbidden!.LastShopOperationSequence != last || r.AfterAccount.Forbidden!.LastShopOperationSequence != r.Sequence)
                    throw new InvalidDataException("Forbidden account shop consumption marker lost its adjacent real purchase history.");
                Observe(r.BeforeAccount, r.AtMs); Observe(r.AfterAccount, r.AtMs); last = r.Sequence;
            }
            if (progress.LastShopOperationSequence != last) throw new InvalidDataException("Forbidden current shop consumption marker differs from its canonical purchases.");
            Observe(account, checked((long)world.Ready.ServerTimeMs));
            foreach (var operation in data.Operations.Values)
            {
                if (operation.ForbiddenReceipt is { } r)
                {
                    foreach (var frozen in new[] { r.BeforeAccount, r.AfterAccount }.Concat((r.AffectedAccounts ?? []).SelectMany(row => new[] { row.Before, row.After })))
                        if (frozen.AccountId == account.AccountId && frozen.Forbidden is { Opened: true }) Observe(frozen, r.AtMs);
                }
                if (operation.ForbiddenPatrolEvent is { } system && system.Identity.AccountId == account.AccountId)
                { Observe(system.BeforeAccount, system.CommittedAtMs); Observe(system.AfterAccount, system.CommittedAtMs); }
                if (operation.ForbiddenFriendReceipt is { } friend)
                    foreach (var frozen in friend.BeforeAccounts.Concat(friend.AfterAccounts).Where(row => row.AccountId == account.AccountId && row.Forbidden is { Opened: true })) Observe(frozen, friend.AtMs);
            }
            void Observe(AccountRecord frozen, long observedAt)
            {
                var state = frozen.Forbidden!; var marker = state.LastShopOperationSequence;
                if (state.ShopOpenedAtMs != progress.ShopOpenedAtMs || !state.InitialShop.SequenceEqual(progress.InitialShop) ||
                    marker != 0 && !own.Any(row => row.Sequence == marker && row.AtMs <= observedAt))
                    throw new InvalidDataException("A frozen forbidden observation references missing purchase history or a changed activation baseline.");
                ValidateShopQuota(EnterWorldResponse.Parser.ParseFrom(frozen.World).Shop.Baseline, legacy, own, marker, observedAt);
            }
        }
    }

    private static void ValidateShopQuota(ShopBaseline shop, PreviousShopPurchase[] legacy, ForbiddenReceipt[] purchases, ulong through, long observedAt)
    {
        if (shop.BusinessDay == 0 || shop.BusinessDay > Day(DateTimeOffset.FromUnixTimeMilliseconds(observedAt)))
            throw new InvalidDataException("Forbidden shop day has no actual accepted time transition.");
        var rows = shop.Purchases.Where(row => ForbiddenShopCatalog.IsOffer(row.OfferId)).ToArray();
        if (rows.Select(row => row.OfferId).Distinct().Count() != rows.Length) throw new InvalidDataException("Forbidden shop contains duplicate source product quotas.");
        var history = legacy.Concat(purchases.Where(row => row.Sequence <= through).Select(row => {
            var request = PurchaseShopItemRequest.Parser.ParseFrom(row.Request); return new PreviousShopPurchase(request.OfferId, request.Quantity, row.AtMs); })).ToArray();
        if (history.Any(row => Day(DateTimeOffset.FromUnixTimeMilliseconds(row.AtMs)) > shop.BusinessDay)) throw new InvalidDataException("Forbidden shop day precedes a real consumed purchase.");
        foreach (var id in Enumerable.Range(1002001, 81).Select(value => (uint)value).Where(ForbiddenShopCatalog.IsOffer))
        {
            var total = history.Where(row => row.OfferId == id).Aggregate(0uL, (sum, row) => checked(sum + row.Quantity));
            var daily = history.Where(row => row.OfferId == id && Day(DateTimeOffset.FromUnixTimeMilliseconds(row.AtMs)) == shop.BusinessDay).Aggregate(0uL, (sum, row) => checked(sum + row.Quantity));
            var counter = rows.SingleOrDefault(row => row.OfferId == id);
            if ((counter?.TotalPurchased ?? 0) != total || (counter?.Purchased ?? 0) != daily || total != 0 && counter is null)
                throw new InvalidDataException("Forbidden current/frozen daily and lifetime quota differ from complete real old8/full80 purchase history.");
        }
    }

    private void ValidateShopSourceReceipts(SaveData data)
    {
        foreach (var operation in data.Operations.Values.Where(row => row.ForbiddenReceipt?.Command == 68))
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
}
