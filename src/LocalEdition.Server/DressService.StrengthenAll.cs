using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class DressService
{
    public const string StrengthenAllFeature = "dress-strengthen-all-v1";
    public const string StrengthenAllAction = "strengthen-all";
    public const string StrengthenAllFormat = "local-dress-strengthen-all-v1";
    private const ushort StrengthenAllCommand = 259;

    private sealed record StrengthenAllItemOutcome(
        uint DressId,
        uint FromLevel,
        uint ToLevel,
        uint LevelsGained,
        ulong SoulCoinsSpent,
        ulong EssenceSpent);

    private sealed record StrengthenAllOutcome(
        uint CapLevel,
        uint UpgradedCount,
        uint TotalLevelsGained,
        ulong TotalSoulCoinsSpent,
        ulong TotalEssenceSpent,
        StrengthenAllItemOutcome[] Dresses,
        string Message);

    public ExecuteFeatureActionResponse StrengthenAll(ulong accountId, ExecuteFeatureActionRequest request, ReadOnlySpan<byte> wire = default)
    {
        ParseStrengthenAllRequest(request, wire);
        store.SettleTimedDressBeforeBusiness();
        var key = StrengthenAllOperationKey(accountId, request.OperationId);
        var hash = Hash(request.ToByteArray());
        return store.ResolveOrCommit<ExecuteFeatureActionResponse>(data =>
        {
            FormationReceiptPolicy.RequireCurrent(data);
            var (account, world, _, _, _) = heroes.ReadRole(data, accountId);
            ValidateInvestments(account, world);
            RequireOpen(world);
            if (data.Operations.TryGetValue(key, out var previous))
            {
                if (previous.ReceiptFormat != StrengthenAllFormat || previous.RequestSha256 != hash)
                    throw Reject(ResultCode.RequestConflict, "一键强化全部操作标识已用于不同请求。");
                var receipt = ReadReceipt(previous, accountId, StrengthenAllCommand);
                var original = ExecuteFeatureActionResponse.Parser.ParseFrom(receipt.Response);
                return ReconcileStrengthenAllReplay(original, world);
            }
            return null;
        }, data =>
        {
            FormationReceiptPolicy.RequireCurrent(data);
            var at = store.TimedDressMutationTime();
            var (account, world, _, partners, _) = heroes.ReadRole(data, accountId, projectionTime: at);
            ValidateInvestments(account, world);
            RequireOpen(world);
            var before = world.ToByteArray();
            var stateBefore = StateBytes(account.DressState);
            var outcome = ApplyStrengthenAll(account, world, at);
            ResourceRecovery.AfterMutation(world);
            growth.ApplyFormation(world, partners, HeartMethodService.Context(account, at));
            account.World = world.ToByteArray();
            var response = BuildStrengthenAllResponse(outcome, world, replayed: false);
            var receiptAfter = new DressReceipt(
                StrengthenAllFormat,
                DressSourceCatalog.SourceSha256,
                DressSourceCatalog.PolicySha256,
                accountId,
                StrengthenAllCommand,
                request.ToByteArray(),
                response.ToByteArray(),
                before,
                account.World,
                stateBefore,
                StateBytes(account.DressState),
                at.ToUnixTimeMilliseconds());
            var record = new OperationRecord
            {
                ReceiptFormat = StrengthenAllFormat,
                RequestSha256 = hash,
                Response = JsonSerializer.SerializeToUtf8Bytes(receiptAfter),
                CommittedAtMs = at.ToUnixTimeMilliseconds()
            };
            data.Operations.Add(key, record);
            ValidateCommitted(data, record, request.OperationId, accountId, StrengthenAllCommand);
            store.RegisterFinalReceipt(data, key, record);
            return ExecuteFeatureActionResponse.Parser.ParseFrom(response.ToByteArray());
        });
    }

    internal static void ParseStrengthenAllRequest(ExecuteFeatureActionRequest request, ReadOnlySpan<byte> wire)
    {
        var canonical = new ExecuteFeatureActionRequest
        {
            OperationId = request.OperationId,
            Feature = request.Feature,
            Action = request.Action,
            PayloadJson = request.PayloadJson
        };
        if (request.Feature != StrengthenAllFeature || request.Action != StrengthenAllAction || request.OperationId.Length != 16 ||
            (!wire.IsEmpty && !wire.SequenceEqual(canonical.ToByteArray())) || !request.Equals(canonical))
            throw Reject(ResultCode.BadPayload, "一键强化全部请求需要规范的特性键、动作与16字节操作标识。");
        if (request.PayloadJson.IsEmpty)
            return;
        try
        {
            using var doc = JsonDocument.Parse(request.PayloadJson.Memory);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || doc.RootElement.EnumerateObject().Any())
                throw new JsonException("Expected empty JSON object.");
        }
        catch (JsonException error)
        {
            throw Reject(ResultCode.BadPayload, "一键强化全部请求体仅支持空 JSON 对象：" + error.Message);
        }
    }

    private static StrengthenAllOutcome ApplyStrengthenAll(AccountRecord account, EnterWorldResponse world, DateTimeOffset at)
    {
        account.DressState ??= new() { Version = Version };
        var owned = Domain(world).Dresses.OrderBy(x => x.DressId).ToArray();
        if (owned.Length == 0)
            throw Reject(ResultCode.DressNotOwned, "当前尚未激活任何传承，无法一键强化。");
        var cap = Math.Min(Rules.MaximumStrengthenLevel, checked(world.Profile.Baseline.Role.Level * Rules.StrengthenLevelMultiplier));
        if (owned.All(x => x.StrengthenLevel >= cap))
            throw Reject(ResultCode.DressMaxed, cap >= Rules.MaximumStrengthenLevel
                ? "所有已激活传承已达360级满级上限。"
                : "所有已激活传承已达当前主角等级强化上限。");

        var levelRows = Rules.StrengthenLevels.ToDictionary(x => x.Level);
        var coins = world.Wallet.Baseline.Currencies.SingleOrDefault(x => x.CurrencyId == 2)?.Balance ?? 0;
        var essence = Count(world, Rules.StrengthenItemId);
        var upgraded = new List<StrengthenAllItemOutcome>();
        ulong totalCoins = 0, totalEssence = 0;
        uint totalLevels = 0;
        var lackedCoins = false;
        var lackedEssence = false;

        foreach (var dress in owned)
        {
            if (dress.StrengthenLevel >= cap) continue;
            var colorIndex = checked((int)Catalog.Get(dress.DressId).Quality - 4);
            var fromLevel = dress.StrengthenLevel;
            ulong dressCoins = 0, dressEssence = 0;
            while (dress.StrengthenLevel < cap)
            {
                var nextRow = levelRows[dress.StrengthenLevel + 1];
                var needCoins = nextRow.SoulCoinCosts[colorIndex];
                var needEssence = nextRow.ItemCosts[colorIndex];
                if (coins < needCoins) { lackedCoins = true; break; }
                if (essence < needEssence) { lackedEssence = true; break; }
                coins -= needCoins;
                essence -= needEssence;
                dressCoins = checked(dressCoins + needCoins);
                dressEssence = checked(dressEssence + needEssence);
                dress.StrengthenLevel++;
            }
            if (dress.StrengthenLevel == fromLevel) continue;
            PayCultivation(account, world, dress.DressId, "Strengthen", 52, 0, dressCoins);
            PayCultivation(account, world, dress.DressId, "Strengthen", 4, Rules.StrengthenItemId, dressEssence);
            var gained = dress.StrengthenLevel - fromLevel;
            totalLevels = checked(totalLevels + gained);
            totalCoins = checked(totalCoins + dressCoins);
            totalEssence = checked(totalEssence + dressEssence);
            upgraded.Add(new(dress.DressId, fromLevel, dress.StrengthenLevel, gained, dressCoins, dressEssence));
        }

        if (totalLevels == 0)
        {
            if (lackedCoins)
                throw Reject(ResultCode.DressCurrencyNotEnough, "魂币不足，无法执行一键强化全部。");
            if (lackedEssence)
                throw Reject(ResultCode.DressMaterialNotEnough, $"时装精华({Rules.StrengthenItemId})不足，无法执行一键强化全部。");
            throw Reject(ResultCode.DressMaxed, "所有已激活传承已达强化上限。");
        }

        if (account.DressState.Timed is { } timedState)
        {
            if (at.ToUnixTimeMilliseconds() < timedState.AcceptedAtMs)
                throw new InvalidDataException("Timed dress business clock moved backwards.");
            timedState.Sequence = checked(timedState.Sequence + 1);
            timedState.AcceptedAtMs = at.ToUnixTimeMilliseconds();
        }

        var message = $"已强化 {upgraded.Count} 套传承，共提升 {totalLevels} 级";
        return new(cap, checked((uint)upgraded.Count), totalLevels, totalCoins, totalEssence, [.. upgraded], message);
    }

    private static ExecuteFeatureActionResponse BuildStrengthenAllResponse(StrengthenAllOutcome outcome, EnterWorldResponse world, bool replayed)
    {
        var body = new
        {
            feature = StrengthenAllFeature,
            action = StrengthenAllAction,
            replayed,
            cap_level = outcome.CapLevel,
            upgraded_count = outcome.UpgradedCount,
            total_levels_gained = outcome.TotalLevelsGained,
            total_soul_coins_spent = outcome.TotalSoulCoinsSpent,
            total_essence_spent = outcome.TotalEssenceSpent,
            active_dress_id = Domain(world).ActiveDressId,
            combat_power = world.Formation.Baseline.CombatPower,
            dresses = outcome.Dresses.Select(d => new
            {
                dress_id = d.DressId,
                from_level = d.FromLevel,
                to_level = d.ToLevel,
                levels_gained = d.LevelsGained,
                soul_coins_spent = d.SoulCoinsSpent,
                essence_spent = d.EssenceSpent
            }).ToArray(),
            all_dresses = Domain(world).Dresses.OrderBy(x => x.DressId).Select(d => new
            {
                dress_id = d.DressId,
                ownership_mode = d.OwnershipMode,
                strengthen_level = d.StrengthenLevel,
                breakthrough_level = d.BreakthroughLevel,
                expires_at_unix_seconds = d.ExpiresAtUnixSeconds
            }).ToArray(),
            message = outcome.Message
        };
        var response = new ExecuteFeatureActionResponse
        {
            ResultJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(body))
        };
        response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(x => x.Clone()));
        response.ItemStacks.Add(new ItemStack { ItemId = Rules.StrengthenItemId, Quantity = Count(world, Rules.StrengthenItemId) });
        return response;
    }

    private static ExecuteFeatureActionResponse ReconcileStrengthenAllReplay(ExecuteFeatureActionResponse original, EnterWorldResponse world)
    {
        using var doc = JsonDocument.Parse(original.ResultJson.Memory);
        var root = doc.RootElement;
        var dresses = root.GetProperty("dresses").EnumerateArray().Select(d => new StrengthenAllItemOutcome(
            d.GetProperty("dress_id").GetUInt32(),
            d.GetProperty("from_level").GetUInt32(),
            d.GetProperty("to_level").GetUInt32(),
            d.GetProperty("levels_gained").GetUInt32(),
            d.GetProperty("soul_coins_spent").GetUInt64(),
            d.GetProperty("essence_spent").GetUInt64())).ToArray();
        var outcome = new StrengthenAllOutcome(
            root.GetProperty("cap_level").GetUInt32(),
            root.GetProperty("upgraded_count").GetUInt32(),
            root.GetProperty("total_levels_gained").GetUInt32(),
            root.GetProperty("total_soul_coins_spent").GetUInt64(),
            root.GetProperty("total_essence_spent").GetUInt64(),
            dresses,
            root.GetProperty("message").GetString()!);
        return BuildStrengthenAllResponse(outcome, world, replayed: true);
    }

    private static string StrengthenAllOperationKey(ulong id, ByteString operation) =>
        $"{id}/{StrengthenAllCommand}/{Convert.ToHexString(operation.Span)}";
}
