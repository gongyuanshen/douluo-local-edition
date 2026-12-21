using System.Globalization;
using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.SoulWeapon.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SoulWeaponService
{
    public const string CastUpgradeFeature = "soul-weapon-cast-upgrade-v1";
    public const string CastUpgradeVersion = "soul-weapon-cast-upgrade-v1";
    private const string CastUpgradeAction = "upgrade-purple-to-orange";
    // Local mapping: 40685 is 至尊铸魂剂 (Banxia 40664 collides with local 蒜).
    public const uint CastUpgradeMaterialId = 40685;
    public const ulong CastUpgradeMaterialCost = 3;
    public const ulong CastUpgradeDiamondCost = 500;

    public ExecuteFeatureActionResponse CastUpgrade(ulong id, ExecuteFeatureActionRequest request, ReadOnlySpan<byte> wire)
    {
        ParseCastUpgradeRequest(request, wire);
        var key = $"{id}/259/{Convert.ToHexString(request.OperationId.Span)}";
        var hash = Hash(request.ToByteArray());
        return store.Commit(data =>
        {
            FormationReceiptPolicy.RequireCurrent(data);
            var at = clock.GetUtcNow();
            var (account, world, _, partners, _) = heroes.ReadRole(data, id, projectionTime: at);
            ValidateInvestments(account, world);
            RequireOpen(world);

            if (data.Operations.TryGetValue(key, out var previous))
            {
                if (previous.ReceiptFormat != CastUpgradeVersion || previous.RequestSha256 != hash)
                    throw Reject(ResultCode.RequestConflict, "魂兵紫升同名橙操作标识已用于不同请求。");
                var receipt = ReadReceipt(previous, id, 259);
                var originalFeature = ExecuteFeatureActionResponse.Parser.ParseFrom(receipt.Response);
                using var doc = JsonDocument.Parse(originalFeature.ResultJson.Memory);
                var cast = CastSoulWeaponResponse.Parser.ParseFrom(
                    Convert.FromBase64String(doc.RootElement.GetProperty("cast_response_bytes").GetString()!));
                Reconcile(cast.Mutation, world, true, cast.Mutation.ItemStacks.Select(x => x.ItemId).ToArray());
                var current = Items(world).Select(x => x.SoulWeaponInstanceId).ToHashSet();
                foreach (var retired in Items(EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore))
                    .Concat(Items(EnterWorldResponse.Parser.ParseFrom(receipt.WorldAfter)))
                    .Select(x => x.SoulWeaponInstanceId).Distinct().Where(x => !current.Contains(x)))
                    if (!cast.Mutation.RemovedSoulWeaponInstanceIds.Contains(retired))
                        cast.Mutation.RemovedSoulWeaponInstanceIds.Add(retired);
                return BuildCastUpgradeResponse(
                    doc.RootElement.GetProperty("soul_weapon_instance_id").GetString()!,
                    doc.RootElement.GetProperty("position").GetUInt32(),
                    doc.RootElement.GetProperty("attribute_type").GetUInt32(),
                    doc.RootElement.GetProperty("value").GetUInt64(),
                    cast, world, replayed: true);
            }

            var before = world.ToByteArray();
            var stateBefore = StateBytes(account.SoulWeaponState);
            var draws = new List<SoulWeaponDraw>();
            int Draw(int upper)
            {
                var value = _draw(upper);
                if (value < 0 || value >= upper)
                    throw new InvalidDataException("Soul-weapon RNG returned an out-of-range result.");
                draws.Add(new(upper, value));
                return value;
            }

            var (castResponse, upgraded) = ApplyCastUpgrade(account, world, request, Draw);
            Refresh(world);
            growth.ApplyFormation(world, partners, HeartMethodService.Context(account, at));
            Reconcile(castResponse.Mutation, world, false,
                EnterWorldResponse.Parser.ParseFrom(before).Inventory.Baseline.Items.Select(x => x.ItemId));
            account.World = world.ToByteArray();
            var (instanceId, position) = ParseCastUpgradeRequest(request, []);
            var featureResponse = BuildCastUpgradeResponse(
                instanceId.ToString(CultureInfo.InvariantCulture), position,
                upgraded.AttributeType, upgraded.Value, castResponse, world, replayed: false);
            var receiptAfter = new SoulWeaponReceipt(
                CastUpgradeVersion, SoulWeaponSourceCatalog.SourceSha256, SoulWeaponSourceCatalog.PolicySha256,
                id, 259, request.ToByteArray(), featureResponse.ToByteArray(), before, account.World,
                stateBefore, StateBytes(account.SoulWeaponState), draws.ToArray(), at.ToUnixTimeMilliseconds());
            var record = new OperationRecord
            {
                ReceiptFormat = CastUpgradeVersion,
                RequestSha256 = hash,
                Response = JsonSerializer.SerializeToUtf8Bytes(receiptAfter),
                CommittedAtMs = at.ToUnixTimeMilliseconds()
            };
            data.Operations.Add(key, record);
            ValidateCommitted(data, record, request.OperationId, id, 259);
            store.RegisterFinalReceipt(data, key, record);
            return ExecuteFeatureActionResponse.Parser.ParseFrom(featureResponse.ToByteArray());
        });
    }

    private static (CastSoulWeaponResponse Response, SoulWeaponWashAttribute Upgraded) ApplyCastUpgrade(
        AccountRecord account, EnterWorldResponse world, ExecuteFeatureActionRequest request, Func<int, int> draw)
    {
        account.SoulWeaponState ??= new() { Version = Version };
        var (instanceId, position) = ParseCastUpgradeRequest(request, []);
        var item = Owned(world, instanceId);
        var slot = item.Washes.SingleOrDefault(x => x.Position == position)
            ?? throw Reject(ResultCode.SoulWeaponWashUnavailable, "铸魂目标槽尚无当前属性。");
        if (slot.Color != 4)
            throw Reject(ResultCode.RequestConflict, "仅紫色词条可进行紫升同名橙。");
        if (!CanPay(world, 4, CastUpgradeMaterialId, CastUpgradeMaterialCost))
            throw Reject(ResultCode.SoulWeaponMaterialNotEnough, $"紫升同名橙需要至尊铸魂剂({CastUpgradeMaterialId})×{CastUpgradeMaterialCost}。");
        if (!CanPay(world, 95, 0, CastUpgradeDiamondCost))
            throw Reject(ResultCode.SoulWeaponCurrencyNotEnough, $"紫升同名橙需要钻石×{CastUpgradeDiamondCost}。");

        PayCultivation(account, world, item, "Cast", 4, CastUpgradeMaterialId, CastUpgradeMaterialCost);
        PayCultivation(account, world, item, "CastDiamond", 95, 0, CastUpgradeDiamondCost);

        var rule = Catalog.WashPool.Single(x => N(x, "defineid") == slot.AttributeType);
        var orangeRange = rule.GetProperty("value_range")[4];
        var minimum = N(orangeRange, "min");
        var maximum = N(orangeRange, "max");
        var result = new SoulWeaponWashAttribute
        {
            Position = position,
            AttributeType = slot.AttributeType,
            Color = 5,
            Value = checked(minimum + (uint)draw(checked((int)(maximum - minimum + 1)))),
            Locked = slot.Locked
        };
        item.Washes.Remove(slot);
        item.Washes.Add(result);
        var ordered = item.Washes.OrderBy(x => x.Position).ToArray();
        item.Washes.Clear();
        item.Washes.Add(ordered);
        item.PendingWashes.Clear();
        StopSessions(account, item.SoulWeaponInstanceId);
        return (new CastSoulWeaponResponse { Mutation = new() }, result);
    }

    private static ExecuteFeatureActionResponse BuildCastUpgradeResponse(string instanceId, uint position,
        uint attributeType, ulong value, CastSoulWeaponResponse castResponse, EnterWorldResponse world, bool replayed)
    {
        var body = new
        {
            feature = CastUpgradeFeature,
            replayed,
            soul_weapon_instance_id = instanceId,
            position,
            attribute_type = attributeType,
            color = 5u,
            value,
            material_id = CastUpgradeMaterialId,
            material_cost = CastUpgradeMaterialCost,
            diamond_cost = CastUpgradeDiamondCost,
            cast_response_bytes = Convert.ToBase64String(castResponse.ToByteArray())
        };
        var response = new ExecuteFeatureActionResponse
        {
            ResultJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(body))
        };
        response.ItemStacks.Add(new ItemStack { ItemId = CastUpgradeMaterialId, Quantity = Count(world, CastUpgradeMaterialId) });
        response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(x => x.Clone()));
        return response;
    }

    internal static (ulong InstanceId, uint Position) ParseCastUpgradeRequest(ExecuteFeatureActionRequest request, ReadOnlySpan<byte> wire)
    {
        var canonical = new ExecuteFeatureActionRequest
        {
            OperationId = request.OperationId,
            Feature = request.Feature,
            Action = request.Action,
            PayloadJson = request.PayloadJson
        };
        if (request.Feature != CastUpgradeFeature || request.Action != CastUpgradeAction || request.OperationId.Length != 16 ||
            (!wire.IsEmpty && !wire.SequenceEqual(canonical.ToByteArray())) || !request.Equals(canonical))
            throw Reject(ResultCode.BadPayload, "魂兵紫升同名橙请求需要规范的特性键、动作与16字节操作号。");
        try
        {
            using var doc = JsonDocument.Parse(request.PayloadJson.Memory);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new JsonException("Expected JSON object.");
            var names = root.EnumerateObject().Select(x => x.Name).ToArray();
            if (names.Length != 2 || !names.Contains("soul_weapon_instance_id") || !names.Contains("position"))
                throw new JsonException("Expected soul_weapon_instance_id and position.");
            var idProp = root.GetProperty("soul_weapon_instance_id");
            var posProp = root.GetProperty("position");
            if (idProp.ValueKind != JsonValueKind.String || posProp.ValueKind != JsonValueKind.Number || !posProp.TryGetUInt32(out var position) || position is < 1 or > 11)
                throw new JsonException("Expected valid soul_weapon_instance_id string and position 1..11.");
            var idText = idProp.GetString()!;
            if (!ulong.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out var instanceId) || instanceId == 0 ||
                idText != instanceId.ToString(CultureInfo.InvariantCulture))
                throw new JsonException("Expected positive canonical decimal soul_weapon_instance_id.");
            return (instanceId, position);
        }
        catch (JsonException error)
        {
            throw Reject(ResultCode.BadPayload, "魂兵紫升同名橙请求体无效：" + error.Message);
        }
    }
}
