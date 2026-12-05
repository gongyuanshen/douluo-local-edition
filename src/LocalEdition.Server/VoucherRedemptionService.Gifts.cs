using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Redeem.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record GiftCodeRewardFact(uint RewardType, uint DefinitionId, ulong Quantity, ulong BeforeQuantity, ulong BeforeAnchorMs);
public sealed record GiftCodeRedemptionTransaction(ulong Owner, uint HomeZoneId, string CodeSha256,
    uint[] ZoneIds, long StartsAtMs, long ExpiresAtMs, GiftCodeRewardFact[] Rewards);

public sealed partial class OperationRecord
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GiftCodeRedemptionTransaction? GiftCodeRedemptionTransaction { get; set; }
}

public sealed partial class VoucherRedemptionService
{
    internal const string GiftVersion = "local-gift-redemption-v1";
    // The native reward dialog projects grants as signed 64-bit quantities.
    private const ulong GiftQuantityLimit = long.MaxValue;

    private ResourceRewardSummary[] ParseGifts(JsonElement value)
    {
        var rewards = value.EnumerateArray().Select(row =>
        {
            var fields = row.EnumerateObject().Select(field => field.Name).ToArray();
            if (fields.Length != 3 || !fields.ToHashSet(StringComparer.Ordinal).SetEquals(["rewardType", "definitionId", "quantity"]))
                throw new InvalidDataException("Ordinary gift rewards require exactly rewardType, definitionId and quantity.");
            return new ResourceRewardSummary
            {
                RewardType = row.GetProperty("rewardType").GetUInt32(),
                DefinitionId = row.GetProperty("definitionId").GetUInt32(),
                Quantity = row.GetProperty("quantity").GetUInt64()
            };
        }).ToArray();
        var facts = rewards.Select(reward => new GiftCodeRewardFact(reward.RewardType, reward.DefinitionId, reward.Quantity, 0, 0)).ToArray();
        ValidateGiftRewards(facts);
        _giftRewards.Value.Validate(rewards);
        return rewards;
    }

    private RedeemCodeResponse CommitGift(SaveData data, AccountRecord account, ulong owner, uint zone, CodeRule rule,
        ResourceRewardSummary[] rewards, string requestSha, string codeSha, string key, DateTimeOffset at)
    {
        var world = WorldService.ReadSavedWorld(account);
        ResourceRecovery.SettleCurrent(world, at);
        var facts = rewards.Select(reward =>
        {
            var (before, anchor) = GiftBalance(world, reward.RewardType, reward.DefinitionId);
            if (before > GiftQuantityLimit - reward.Quantity)
                throw Reject(ResultCode.ItemResourceAtLimit, "礼包奖励将超过角色持有量上限，未领取。");
            return new GiftCodeRewardFact(reward.RewardType, reward.DefinitionId, reward.Quantity, before, anchor);
        }).ToArray();
        _giftRewards.Value.Grant(account, world, at, rewards);
        var response = GiftResponse(facts, world, replayed: false);
        var record = new OperationRecord
        {
            RequestSha256 = requestSha, CommittedAtMs = at.ToUnixTimeMilliseconds(), ReceiptFormat = GiftVersion,
            Response = response.ToByteArray(),
            GiftCodeRedemptionTransaction = new(owner, zone, codeSha, rule.ZoneIds.ToArray(), rule.StartsAtMs, rule.ExpiresAtMs, facts)
        };
        _ = ValidateGiftReceipt(record, key);
        account.World = world.ToByteArray();
        data.Operations.Add(key, record);
        store.RegisterFinalReceipt(data, key, record);
        return response;
    }

    private static GiftCodeRedemptionTransaction ValidateGiftReceipt(OperationRecord operation, string key)
    {
        if (operation.ReceiptFormat != GiftVersion || operation.VoucherRedemptionTransaction is not null ||
            operation.GiftCodeRedemptionTransaction is not { } gift ||
            key.Split('/') is not [var owner, "34", { Length: 32 } op] || !UpperHex(op, 32) ||
            owner != gift.Owner.ToString(CultureInfo.InvariantCulture) ||
            !CrossRoleKey.TryDecode(gift.Owner, out var zone, out _, out _) || zone != gift.HomeZoneId ||
            !UpperHex(gift.CodeSha256, 64) || !UpperHex(operation.RequestSha256, 64) ||
            !ValidZones(gift.ZoneIds) || !gift.ZoneIds.Contains(gift.HomeZoneId) ||
            gift.StartsAtMs <= 0 || gift.ExpiresAtMs <= gift.StartsAtMs ||
            operation.CommittedAtMs < gift.StartsAtMs || operation.CommittedAtMs >= gift.ExpiresAtMs)
            throw new InvalidDataException("Gift receipt lost its exact role, code identity, zone or validity window.");
        ValidateGiftRewards(gift.Rewards);
        var expected = new RedeemCodeResponse();
        foreach (var reward in gift.Rewards)
        {
            var after = checked(reward.BeforeQuantity + reward.Quantity);
            var anchor = reward.BeforeAnchorMs;
            var id = AcquisitionRewards.WalletCurrencyId(reward.RewardType);
            if (id is 5 or 8)
            {
                ResourceRecovery.ValidateCursor(id, reward.BeforeQuantity, anchor, checked((ulong)operation.CommittedAtMs));
                if (after >= ResourceRecovery.Maximum(id)) anchor = 0;
            }
            AddGiftReward(expected, reward, after, anchor);
        }
        if (!operation.Response.AsSpan().SequenceEqual(expected.ToByteArray()))
            throw new InvalidDataException("Gift receipt changed its exact ordinary grants or resulting state.");
        return gift;
    }

    private static void ValidateGiftRewards(GiftCodeRewardFact[]? facts)
    {
        if (facts is not { Length: > 0 } || facts.Any(reward => reward is null ||
                reward.Quantity is 0 or > GiftQuantityLimit || reward.BeforeQuantity > GiftQuantityLimit - reward.Quantity ||
                (reward.RewardType == 4 ? reward.DefinitionId == 0 || reward.BeforeAnchorMs != 0 :
                    reward.DefinitionId != 0 || AcquisitionRewards.WalletCurrencyId(reward.RewardType) == 0)) ||
            facts.Select(reward => (reward.RewardType, reward.DefinitionId)).Distinct().Count() != facts.Length)
            throw new InvalidDataException("Gift codes need distinct approved stackable items or wallet rewards within the native quantity limit.");
    }

    private static RedeemCodeResponse GiftResponse(GiftCodeRewardFact[] rewards, EnterWorldResponse world, bool replayed)
    {
        var response = new RedeemCodeResponse { Replayed = replayed };
        foreach (var reward in rewards)
        {
            var (current, anchor) = GiftBalance(world, reward.RewardType, reward.DefinitionId);
            AddGiftReward(response, reward, current, anchor);
        }
        return response;
    }

    private static (ulong Quantity, ulong Anchor) GiftBalance(EnterWorldResponse world, uint rewardType, uint definitionId)
    {
        if (rewardType == 4)
            return (world.Inventory.Baseline.Items.SingleOrDefault(item => item.ItemId == definitionId)?.Quantity ?? 0, 0);
        var id = AcquisitionRewards.WalletCurrencyId(rewardType);
        var currency = world.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == id);
        return (currency?.Balance ?? 0, currency?.RecoveryAnchorMs ?? 0);
    }

    private static void AddGiftReward(RedeemCodeResponse response, GiftCodeRewardFact reward, ulong absolute, ulong anchor)
    {
        if (reward.RewardType == 4)
        {
            response.Rewards.Add(new RedeemReward { Item = new RedeemedItem { ItemId = reward.DefinitionId, Quantity = reward.Quantity } });
            response.ItemPatches.Add(new RedeemItemPatch { ItemId = reward.DefinitionId, Quantity = absolute });
            return;
        }
        response.Rewards.Add(new RedeemReward { Resource = new RedeemedResource { RewardType = reward.RewardType,
            DefinitionId = reward.DefinitionId, Quantity = reward.Quantity, Absolute = absolute } });
        response.CurrencyPatches.Add(new CurrencyBalance { CurrencyId = AcquisitionRewards.WalletCurrencyId(reward.RewardType),
            Balance = absolute, RecoveryAnchorMs = anchor });
    }
}
