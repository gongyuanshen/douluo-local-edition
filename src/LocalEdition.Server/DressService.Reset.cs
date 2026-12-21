using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Dress.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class DressService
{
    private OperateDressResponse Preview(ulong accountId, OperateDressRequest request)
    {
        var data = store.Read(); FormationReceiptPolicy.RequireCurrent(data);
        var (account, world, _, _, _) = heroes.ReadRole(data, accountId);
        ValidateInvestments(account, world); RequireOpen(world);
        if (data.Operations.ContainsKey(OperationKey(accountId, request.OperationId))) throw Reject(ResultCode.RequestConflict, "预览操作标识已用于已提交的时装操作。");
        var item = ResetTarget(account, world, request.DressId); var refunds = Refunds(account, item);
        var expires = checked((ulong)clock.GetUtcNow().AddMinutes(5).ToUnixTimeMilliseconds());
        var quote = new DressPreview(Version, DressSourceCatalog.SourceSha256, DressSourceCatalog.PolicySha256, accountId, request.DressId,
            expires, Convert.ToHexString(request.OperationId.Span), Fingerprint(account, item));
        var payload = JsonSerializer.SerializeToUtf8Bytes(quote);
        var response = new OperateDressResponse
        { Mutation = new(), PreviewToken = ByteString.CopyFrom(payload.Concat(HMACSHA256.HashData(data.TicketSigningKey, payload)).ToArray()), PreviewRewards = { refunds } };
        Reconcile(response.Mutation, world, request.DressId, false, world.Inventory.Baseline.Items.Select(x => x.ItemId));
        return response;
    }
    private static void Reset(AccountRecord account, EnterWorldResponse world, OperateDressRequest request, DateTimeOffset at, byte[] signingKey, string expectedSourceSha256)
    {
        var payload = request.PreviewToken.Span[..^32];
        if (!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(signingKey, payload), request.PreviewToken.Span[^32..]))
            throw Reject(ResultCode.DressPreviewInvalid, "时装还原预览签名无效。");
        DressPreview preview;
        try { preview = JsonSerializer.Deserialize<DressPreview>(payload) ?? throw new JsonException("Null dress preview."); }
        catch (JsonException error) { throw Reject(ResultCode.DressPreviewInvalid, "时装还原预览无效：" + error.Message); }
        if (preview.Version != Version || preview.SourceSha256 != expectedSourceSha256 || preview.PolicySha256 != DressSourceCatalog.PolicySha256 ||
            preview.AccountId != account.AccountId || preview.DressId != request.DressId || preview.ExpiresAtMs <= checked((ulong)at.ToUnixTimeMilliseconds()))
            throw Reject(ResultCode.DressRuleChanged, "时装还原预览账号、目标、规则或有效期已改变。");
        if (preview.PreviewOperationId == Convert.ToHexString(request.OperationId.Span)) throw Reject(ResultCode.RequestConflict, "还原确认必须使用新的操作标识。");
        var item = ResetTarget(account, world, request.DressId);
        if (preview.Fingerprint != Fingerprint(account, item)) throw Reject(ResultCode.DressStateChanged, "时装拥有状态或实际投入已在预览后改变。");
        var refunds = Refunds(account, item);
        Pay(world, 95, 0, Rules.ResetUnboundDiamondCost);
        foreach (var refund in refunds) Add(world, refund.RewardType, refund.DefinitionId, refund.Quantity);
        Domain(world).Dresses.Remove(item); account.DressState!.Timed?.Dormant.Remove(item.DressId); account.DressState!.Investments.Remove(item.DressId);
        if (Domain(world).ActiveDressId == item.DressId) Domain(world).ActiveDressId = 0;
    }
    private static DressReward[] Refunds(AccountRecord account, PlayerDressState item)
    {
        if (item.StrengthenLevel <= 1 && item.BreakthroughLevel == 0) throw Reject(ResultCode.DressStateChanged, "还原需要已有强化或突破投入。");
        var investment = account.DressState!.Investments[item.DressId];
        return investment.Costs.Select(x => new DressReward { RewardType = x.RewardType, DefinitionId = x.DefinitionId, Quantity = x.Quantity })
            .Concat(item.OwnershipMode == 1 ? new[] { new DressReward { RewardType = 4, DefinitionId = investment.OriginalCommodityId, Quantity = 1 } } : Array.Empty<DressReward>())
            .GroupBy(x => (x.RewardType, x.DefinitionId)).OrderBy(x => x.Key.RewardType).ThenBy(x => x.Key.DefinitionId)
            .Select(group => new DressReward { RewardType = group.Key.RewardType, DefinitionId = group.Key.DefinitionId, Quantity = group.Aggregate(0uL, (sum, x) => checked(sum + x.Quantity)) }).ToArray();
    }
}
