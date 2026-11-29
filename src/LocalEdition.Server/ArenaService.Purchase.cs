using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    public static bool IsArenaOffer(uint id) => id is >= 1001001 and <= 1001039;
    public PurchaseArenaPrestigeItemResponse Purchase(ulong accountId, PurchaseArenaPrestigeItemRequest request)
    {
        PurchaseInput(request);
        return _store.CommitWithBattleEquipmentKeys(accountId, (data, keys) => PurchaseCore(data, accountId, request, _clock.GetUtcNow(), keys));
    }
    public PurchaseShopItemResponse PurchaseViaShop(ulong accountId, PurchaseShopItemRequest request)
    {
        if (!IsArenaOffer(request.OfferId))
            throw Reject(ResultCode.BadPayload, "This shop bridge only accepts the complete source arena offers.");
        var canonical = new PurchaseArenaPrestigeItemRequest { OperationId = request.OpId, ProductId = request.OfferId - 1001000, Quantity = request.Quantity };
        PurchaseInput(canonical);
        return _store.CommitWithBattleEquipmentOwners((data, equipmentKeys) =>
        {
            var now = _clock.GetUtcNow();
            var result = PurchaseCore(data, accountId, canonical, now, equipmentKeys(accountId));
            var account = Account(data, accountId);
            var world = World(account);
            var mutation = new ShopMutation
            {
                Shop = world.Shop.Clone(),
                Replayed = result.Replayed,
                HeroUpserts = { result.Grant.HeroUpserts.Select(h => h.Clone()) },
                Currencies = { result.Grant.CurrencyBalances.Select(c => new ShopCurrencyState { CurrencyId = c.CurrencyId, Balance = c.Balance }) },
                Items = { result.Grant.ItemStacks.Select(i => new ShopItemState { ItemId = i.ItemId, Quantity = i.Quantity }) },
                Rewards = { result.Grant.Rewards.Select(r => new ShopRewardSummary { RewardType = r.RewardType, DefinitionId = r.DefinitionId, Quantity = r.Quantity }) }
            };
            mutation = ArenaShopMarker.Attach(mutation, canonical.ProductId, result.Grant, result.Purchase, Projection(data, account, world, false, now, equipmentKeys), accountId);
            return new PurchaseShopItemResponse { Mutation = mutation };
        });
    }
    private static void PurchaseInput(PurchaseArenaPrestigeItemRequest request)
    {
        Operation(request.OperationId);
        if (request.ProductId is < 1 or > 39 || request.Quantity == 0)
            throw Reject(ResultCode.BadPayload, "Arena purchase requires a source product1–39 and positive quote quantity.");
    }
    private PurchaseArenaPrestigeItemResponse PurchaseCore(SaveData data, ulong id, PurchaseArenaPrestigeItemRequest request, DateTimeOffset now, IReadOnlyList<string> equipmentKeys)
    {
        SettleDue(data, now);
        ValidatePurchaseHistory(data, now.ToUnixTimeMilliseconds(), frozenQuotaProofs);
        var (account, world) = Read(data, id, now, equipmentKeys);
        Enroll(data, account, world, now.ToUnixTimeMilliseconds());
        var key = Key(id, 71, request.OperationId);
        var fingerprint = Hash(request.ToByteArray());
        if (data.Operations.TryGetValue(key, out var prior))
        {
            ValidateOperationSource(prior, 71);
            if (prior.RequestSha256 != fingerprint)
                throw Reject(ResultCode.RequestConflict, "The shared arena purchase operation was already used with different product or quantity.");
            ValidateSource(data, prior.ArenaReceipt!);
            var replay = PurchaseArenaPrestigeItemResponse.Parser.ParseFrom(prior.Response);
            RecruitService.Settle(world.Shop.Baseline, now);
            _rewards.Reconcile(replay.Grant, world);
            replay.SoulBoneUpserts.Clear();
            replay.SoulBoneUpserts.Add(replay.Grant.SoulBoneUpserts.Select(s => s.Clone()));
            replay.Purchase = PurchaseState(world, _catalog.Products[request.ProductId], now);
            replay.Replayed = true;
            account.World = world.ToByteArray();
            return replay;
        }
        var oldKey = Key(id, 68, request.OperationId);
        if (data.Operations.TryGetValue(oldKey, out var old))
        {
            // Preserve the previously published heart-method68 receipt. Never rewrite its historical source or charge again through71.
            ResourceMigration.ValidateOperationResources(old);
            NormalShopCatalog.ValidateOperationSource(old.NormalShopRuleVersion, old.NormalShopSourceSha256);
            var oldRequest = new PurchaseShopItemRequest { OpId = request.OperationId, OfferId = 1001000 + request.ProductId, Quantity = request.Quantity };
            if (old.RequestSha256 != Hash(oldRequest.ToByteArray()) || request.ProductId != 39 || old.NormalShopRuleVersion is null)
                throw Reject(ResultCode.RequestConflict, "The operation belongs to an existing historical68 transaction with different source parameters.");
            var legacy = PurchaseShopItemResponse.Parser.ParseFrom(old.Response);
            var reward = _catalog.Products[39].Reward;
            if (legacy.Mutation is null || legacy.Mutation.Rewards.Count != 1 || legacy.Mutation.Rewards[0].RewardType != reward.RewardType || legacy.Mutation.Rewards[0].DefinitionId != reward.DefinitionId || legacy.Mutation.Rewards[0].Quantity != checked(reward.Quantity * request.Quantity))
                throw new InvalidDataException("Historical heart-method purchase does not match the unchanged source39 grant.");
            var grant = new ResourceGrantCommit();
            grant.Rewards.Add(new ResourceRewardSummary { RewardType = reward.RewardType, DefinitionId = reward.DefinitionId, Quantity = checked(reward.Quantity * request.Quantity) });
            _rewards.Reconcile(grant, world);
            RecruitService.Settle(world.Shop.Baseline, now);
            account.World = world.ToByteArray();
            return new()
            {
                Purchase = PurchaseState(world, _catalog.Products[39], now),
                Grant = grant,
                Replayed = true
            };
        }
        RecruitService.Settle(world.Shop.Baseline, now);
        var product = _catalog.Products[request.ProductId];
        if (world.Profile.Baseline.Role.Level < product.MinimumPlayerLevel || product.Condition != 0 && account.Arena!.HighestRank > product.Condition)
            throw Reject(ResultCode.ActivityUnavailable, "The actual level or historical highest arena rank does not meet this complete source offer.");
        var counter = world.Shop.Baseline.Purchases.SingleOrDefault(p => p.OfferId == product.OfferId);
        var daily = checked((counter?.Purchased ?? 0) + request.Quantity);
        var total = checked((counter?.TotalPurchased ?? 0) + request.Quantity);
        if (product.DailyLimit != 0 && daily > product.DailyLimit || product.TotalLimit != 0 && total > product.TotalLimit)
            throw Reject(ResultCode.ShopPurchaseLimit, "This shared68/71 source offer exceeds its daily or permanent quote limit.");
        foreach (var cost in product.Costs)
        {
            var quantity = checked(cost.Quantity * request.Quantity);
            var balance = cost.RewardType == 4 ? Items(world, cost.DefinitionId) : Currency(world, cost.RewardType);
            if (balance < quantity)
                throw Reject(ResultCode.ShopCurrencyNotEnough, "Source reputation or the required second material is insufficient.");
        }
        var before = Copy(account);
        before.World = world.ToByteArray();
        foreach (var cost in product.Costs)
        {
            var q = checked(cost.Quantity * request.Quantity);
            if (cost.RewardType == 4)
                SpendItem(world, cost.DefinitionId, q);
            else
                world.Wallet.Baseline.Currencies.Single(c => c.CurrencyId == cost.RewardType).Balance -= q;
        }
        var grantResult = _rewards.Grant(account, world, now, [new ResourceRewardSummary { RewardType = product.Reward.RewardType, DefinitionId = product.Reward.DefinitionId, Quantity = checked(product.Reward.Quantity * request.Quantity) }]);
        if (counter is null)
        {
            counter = new ShopPurchaseState { OfferId = product.OfferId };
            world.Shop.Baseline.Purchases.Add(counter);
        }
        counter.Purchased = daily;
        counter.TotalPurchased = total;
        var purchaseSequence = data.Arena!.NextPurchaseSequence;
        data.Arena.NextPurchaseSequence = checked(purchaseSequence + 1);
        account.Arena!.LastPurchaseSequence = purchaseSequence;
        var result = new PurchaseArenaPrestigeItemResponse { Purchase = PurchaseState(world, product, now), Grant = grantResult, SoulBoneUpserts = { grantResult.SoulBoneUpserts.Select(s => s.Clone()) } };
        account.World = world.ToByteArray();
        Save(data, key, request, result, new ArenaReceipt
        {
            Command = 71,
            AccountId = id,
            Request = request.ToByteArray(),
            Response = result.ToByteArray(),
            AtMs = now.ToUnixTimeMilliseconds(),
            RankSequenceBefore = data.Arena!.NextBattleSequence,
            PurchaseSequence = purchaseSequence,
            BeforeAccount = before,
            AfterWorld = account.World,
            AfterPartnerState = account.PartnerState!,
            AfterAccount = Copy(account),
            RandomDraws = [],
            Battles = []
        });
        return result;
    }
    private static AccountRecord Copy(AccountRecord account) => JsonSerializer.Deserialize<AccountRecord>(JsonSerializer.SerializeToUtf8Bytes(account))!;
    private static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value));
    private static string Key(ulong account, ushort command, ByteString id) => $"{account}/{command}/{Convert.ToHexString(id.Span)}";
    private static void Operation(ByteString id)
    {
        if (id.Length != 16)
            throw Reject(ResultCode.BadPayload, "Arena writes require the original16-byte operation identity.");
    }
    private void Save(SaveData data, string key, IMessage request, IMessage response, ArenaReceipt receipt)
    {data.Operations.Add(key, new OperationRecord
    {
        RequestSha256 = Hash(request.ToByteArray()),
        Response = response.ToByteArray(),
        CommittedAtMs = receipt.AtMs,
        ArenaRuleVersion = ArenaCatalog.Version,
        ArenaSourceSha256 = ArenaCatalog.ManifestSha256,
        ArenaReceipt = receipt,
        ResourceRuleVersion = BanxiaResourceCatalog.Version,
        ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256,
        ReceiptFormat = HasCore(receipt)?CoreContextReceiptFormat:ArenaCatalog.Version,
        TaskRuleVersion = receipt.Command is 61 or 62 ? TaskCatalog.Version : null,
        TaskSourceSha256 = receipt.Command is 61 or 62 ? TaskCatalog.ManifestSha256 : null
    });
        if(HasCore(receipt)||receipt.FestivalWindowId is not null)_store.RegisterFinalReceipt(data,key,data.Operations[key]);
    }
}

public static class ArenaShopMarker
{
    public const int FieldNumber = 19003;
    public static ShopMutation Attach(ShopMutation mutation, uint product, ResourceGrantCommit grant, ArenaPrestigePurchaseState purchase, ArenaState arena, ulong accountId)
    {
        using var marker = new MemoryStream();
        using (var output = new CodedOutputStream(marker, true))
        {
            output.WriteTag(1, WireFormat.WireType.LengthDelimited);
            output.WriteString("arena-shop-v1");
            output.WriteTag(2, WireFormat.WireType.Varint);
            output.WriteUInt32(68);
            output.WriteTag(3, WireFormat.WireType.Varint);
            output.WriteUInt32(product);
            output.WriteTag(4, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(grant.ToByteArray()));
            output.WriteTag(5, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(purchase.ToByteArray()));
            output.WriteTag(6, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(arena.ToByteArray()));
            output.WriteTag(7, WireFormat.WireType.LengthDelimited);
            output.WriteString(ArenaCatalog.ManifestSha256);
            output.WriteTag(8, WireFormat.WireType.Varint);
            output.WriteUInt64(accountId);
            output.Flush();
        }
        using var body = new MemoryStream();
        body.Write(mutation.ToByteArray());
        using (var output = new CodedOutputStream(body, true))
        {
            output.WriteTag(FieldNumber, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(marker.ToArray()));
            output.Flush();
        }
        return ShopMutation.Parser.ParseFrom(body.ToArray());
    }
}
