using System.Globalization;
using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Awakening.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record AwakeningResetRefund(uint RewardType, uint DefinitionId, ulong Quantity);
public sealed record AwakeningResetReceipt(string Version, ulong AccountId, ulong HeroInstanceId,
    uint HeroDefinitionId, uint LevelBefore, uint[] SlotsBefore, byte[] Request, byte[] Response,
    AwakeningResetRefund[] Refunds, PartnerInvestmentClaim[] Claims, byte[] WorldBefore, byte[] WorldAfter,
    byte[] PartnersBefore, byte[] PartnersAfter);

public sealed partial class HeroAwakeningService
{
    public const string ResetFeature = "awakening-reset-v1";
    public const string ResetVersion = "awakening-reset-v1";
    public const string ResetKind = "AwakeningReset";
    private const string ResetAction = "reset";

    private sealed record ResetPlan(bool CanReset, string Reason, AwakeningResetRefund[] Refunds,
        PartnerInvestmentClaim[] Claims, string Fingerprint);

    public static bool IsResetReceipt(OperationRecord record) => record.ReceiptFormat == ResetVersion;

    public GetFeatureViewResponse ResetView(ulong accountId, GetFeatureViewRequest request, ReadOnlySpan<byte> wire)
    {
        var heroId = ParseViewHeroId(request, wire);
        var data = store.Read();
        FormationReceiptPolicy.RequireCurrent(data);
        var (_, _, hero, _, _) = heroes.ReadRole(data, accountId, heroId);
        var plan = BuildResetPlan(data, accountId, hero, throwOnIneligible: false);
        var body = new
        {
            feature = ResetFeature,
            hero_instance_id = hero.HeroInstanceId.ToString(CultureInfo.InvariantCulture),
            hero_definition_id = hero.HeroDefinitionId,
            awakening_level = hero.AwakeningLevel,
            awakening_item_ids = hero.AwakeningItemIds.ToArray(),
            can_reset = plan.CanReset,
            reason = plan.Reason,
            refunds = plan.Refunds.Select(x => new
            {
                reward_type = x.RewardType,
                definition_id = x.DefinitionId,
                quantity = x.Quantity
            }).ToArray(),
            fingerprint = plan.Fingerprint
        };
        return new GetFeatureViewResponse { ProjectionJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(body)) };
    }

    public ExecuteFeatureActionResponse Reset(ulong accountId, ExecuteFeatureActionRequest request, ReadOnlySpan<byte> wire)
    {
        var heroId = ParseActionRequest(request, wire);
        var key = $"{accountId}/259/{Convert.ToHexString(request.OperationId.Span)}";
        var hash = FormationReceiptPolicy.Hash(request.ToByteArray());
        return store.Commit(data =>
        {
            FormationReceiptPolicy.RequireCurrent(data);
            var now = clock.GetUtcNow();
            if (data.Operations.TryGetValue(key, out var existing))
            {
                if (existing.ReceiptFormat != ResetVersion || existing.RequestSha256 != hash)
                    throw Reject(ResultCode.RequestConflict, "天启重生操作编号已用于不同请求。");
                ValidateResetCommitted(data, existing, request.OperationId, accountId);
                var saved = JsonSerializer.Deserialize<AwakeningResetReceipt>(existing.Response)!;
                var (_, currentWorld, _, _, _) = heroes.ReadRole(data, accountId, 1, projectionTime: now);
                var currentHero = AllHeroes(currentWorld).SingleOrDefault(x => x.HeroInstanceId == saved.HeroInstanceId);
                return BuildResetResponse(currentWorld, currentHero, saved.HeroInstanceId, saved.Refunds, replayed: true);
            }

            var (account, world, hero, partners, _) = heroes.ReadRole(data, accountId, heroId, projectionTime: now);
            var plan = BuildResetPlan(data, accountId, hero, throwOnIneligible: true);
            var worldBefore = world.ToByteArray();
            var partnersBefore = partners.ToByteArray();
            var capture = hero.HeroInstanceId > 1 ? PartnerInvestmentLedger.Capture(account, hero.HeroInstanceId, world, partners) : null;
            var levelBefore = hero.AwakeningLevel;
            var slotsBefore = hero.AwakeningItemIds.ToArray();

            ApplyRefunds(world, plan.Refunds);
            hero.AwakeningLevel = 0;
            for (var index = 0; index < hero.AwakeningItemIds.Count; index++) hero.AwakeningItemIds[index] = 0;
            growth.ApplyFormation(world, partners, HeartMethodService.Context(account, now));
            account.World = world.ToByteArray();
            account.PartnerState = partners.ToByteArray();

            var response = BuildResetResponse(world, hero, hero.HeroInstanceId, plan.Refunds, replayed: false);
            var receipt = new AwakeningResetReceipt(ResetVersion, accountId, hero.HeroInstanceId, hero.HeroDefinitionId,
                levelBefore, slotsBefore, request.ToByteArray(), response.ToByteArray(), plan.Refunds, plan.Claims,
                worldBefore, account.World, partnersBefore, account.PartnerState);
            var record = new OperationRecord
            {
                ReceiptFormat = ResetVersion,
                RequestSha256 = hash,
                Response = JsonSerializer.SerializeToUtf8Bytes(receipt),
                CommittedAtMs = now.ToUnixTimeMilliseconds()
            };
            data.Operations.Add(key, record);
            if (hero.HeroInstanceId > 1)
                PartnerInvestmentLedger.Seal(data, key, capture!, ResetKind, ResetVersion, claims: plan.Claims, exactCosts: []);
            else
                FormationReceiptPolicy.AddCurrent(data, key, record);
            ValidateResetCommitted(data, record, request.OperationId, accountId);
            return response;
        });
    }

    private ResetPlan BuildResetPlan(SaveData data, ulong accountId, HeroSummary hero, bool throwOnIneligible)
    {
        ResetPlan Fail(ResultCode code, string reason)
        {
            if (throwOnIneligible) throw Reject(code, reason);
            return new ResetPlan(false, reason, [], [], string.Empty);
        }

        if (!growth.Awakening.IsAvailable(hero.HeroDefinitionId))
            return Fail(ResultCode.UnsupportedCommand, "该魂师未开启天启。");
        if (hero.AwakeningLevel == 0 && hero.AwakeningItemIds.All(id => id == 0))
            return Fail(ResultCode.RequestConflict, "该魂师暂无可重生的天启投入。");
        growth.Awakening.Validate(hero);

        if (hero.HeroInstanceId == 1)
        {
            if (!VerifyProtagonistHistory(data, accountId, hero, stopKey: null))
                return Fail(ResultCode.RequestConflict, "主角天启缺少完整真实投入记录，不能推算返还。");
            var refunds = ComputeProtagonistRefunds(hero);
            var fingerprint = ComputeFingerprint(hero, refunds, []);
            return new ResetPlan(true, string.Empty, refunds, [], fingerprint);
        }

        if (!TryBuildPartnerClaims(data, accountId, hero, stopKey: null, out var claims))
            return Fail(ResultCode.RequestConflict, "该魂师天启缺少完整真实投入记录，不能推算返还。");
        if (claims.Length == 0)
            return Fail(ResultCode.RequestConflict, "该魂师天启没有可结算的真实投入。");
        var partnerRefunds = BuildPartnerRefunds(data, claims);
        return new ResetPlan(true, string.Empty, partnerRefunds, claims, ComputeFingerprint(hero, partnerRefunds, claims));
    }

    private static bool TryBuildPartnerClaims(SaveData data, ulong accountId, HeroSummary target, string? stopKey, out PartnerInvestmentClaim[] claims)
    {
        uint level = 0;
        uint[] slots = [0, 0, 0, 0];
        uint? identity = null;
        var paid = new Dictionary<string, PartnerInvestmentProof>(StringComparer.Ordinal);
        var used = new Dictionary<(string Key, int Index), ulong>();

        foreach (var (key, record) in PartnerInvestmentLedger.CurrentHistory(data))
        {
            if (key == stopKey) break;
            var proof = record.PartnerInvestment;
            if (proof is not null && proof.AccountId == accountId && proof.HeroInstanceId == target.HeroInstanceId)
            {
                if (proof.Kind is "AwakeningEquip" or "AwakeningAdvance" or ResetKind)
                {
                    var before = AllHeroes(EnterWorldResponse.Parser.ParseFrom(proof.WorldBefore)).Single(x => x.HeroInstanceId == target.HeroInstanceId);
                    var after = AllHeroes(EnterWorldResponse.Parser.ParseFrom(proof.WorldAfter)).Single(x => x.HeroInstanceId == target.HeroInstanceId);
                    identity ??= before.HeroDefinitionId;
                    if (before.HeroDefinitionId != identity || after.HeroDefinitionId != identity ||
                        before.AwakeningLevel != level || !before.AwakeningItemIds.SequenceEqual(slots))
                    {
                        claims = [];
                        return false;
                    }
                    if (proof.Kind == "AwakeningEquip")
                    {
                        if (after.AwakeningLevel != level) { claims = []; return false; }
                        paid[key] = proof;
                    }
                    else if (proof.Kind == "AwakeningAdvance")
                    {
                        if (after.AwakeningLevel != level && after.AwakeningLevel != level + 1) { claims = []; return false; }
                        paid[key] = proof;
                    }
                    else
                    {
                        if (after.AwakeningLevel != 0 || after.AwakeningItemIds.Any(id => id != 0)) { claims = []; return false; }
                    }
                    level = after.AwakeningLevel;
                    slots = after.AwakeningItemIds.ToArray();
                }
                else if (proof.Kind == HeroMirrorService.Kind)
                {
                    var before = AllHeroes(EnterWorldResponse.Parser.ParseFrom(proof.WorldBefore)).Single(x => x.HeroInstanceId == target.HeroInstanceId);
                    var after = AllHeroes(EnterWorldResponse.Parser.ParseFrom(proof.WorldAfter)).Single(x => x.HeroInstanceId == target.HeroInstanceId);
                    if ((identity is not null && before.HeroDefinitionId != identity) ||
                        before.AwakeningLevel != level || !before.AwakeningItemIds.SequenceEqual(slots) ||
                        after.AwakeningLevel != level)
                    {
                        claims = [];
                        return false;
                    }
                    identity = after.HeroDefinitionId;
                    slots = after.AwakeningItemIds.ToArray();
                }
            }
            if (record.PartnerRecovery is { } recovery && recovery.AccountId == accountId)
            {
                var restored = recovery.Plan.CreatedHeroes.Select(HeroSummary.Parser.ParseFrom)
                    .SingleOrDefault(x => x.HeroInstanceId == target.HeroInstanceId);
                if (restored is not null)
                {
                    level = restored.AwakeningLevel;
                    slots = restored.AwakeningItemIds.ToArray();
                    identity = restored.HeroDefinitionId;
                }
            }
            foreach (var c in record.PartnerInvestment?.Claims ?? [])
                used[(c.OriginalOperationKey, c.CostIndex)] = checked(used.GetValueOrDefault((c.OriginalOperationKey, c.CostIndex)) + c.Quantity);
            foreach (var c in record.PartnerRecovery?.Plan.Claims ?? [])
                used[(c.OriginalOperationKey, c.CostIndex)] = checked(used.GetValueOrDefault((c.OriginalOperationKey, c.CostIndex)) + c.Quantity);
        }

        if (level != target.AwakeningLevel || !slots.SequenceEqual(target.AwakeningItemIds) ||
            (identity is { } last && last != target.HeroDefinitionId))
        {
            claims = [];
            return false;
        }

        claims = paid
            .SelectMany(entry => entry.Value.Costs.Select((cost, index) =>
            {
                var remaining = checked(cost.Quantity - used.GetValueOrDefault((entry.Key, index)));
                // Consumed same-partner instances are converted to fragments, so the original hero instance is closed rather than resurrected.
                var disposition = cost.RewardType == 1 ? "ConsumedWithoutRefund" : "Refunded";
                return new PartnerInvestmentClaim(entry.Key, index, remaining, disposition);
            }))
            .Where(claim => claim.Quantity > 0)
            .OrderBy(claim => claim.OriginalOperationKey, StringComparer.Ordinal)
            .ThenBy(claim => claim.CostIndex)
            .ToArray();
        return true;
    }

    private AwakeningResetRefund[] BuildPartnerRefunds(SaveData data, PartnerInvestmentClaim[] claims)
    {
        var totals = new Dictionary<(uint RewardType, uint DefinitionId), ulong>();
        void Add(uint rewardType, uint definitionId, ulong quantity)
        {
            if (quantity == 0) return;
            totals[(rewardType, definitionId)] = checked(totals.GetValueOrDefault((rewardType, definitionId)) + quantity);
        }

        foreach (var claim in claims)
        {
            var cost = data.Operations[claim.OriginalOperationKey].PartnerInvestment!.Costs[claim.CostIndex];
            if (cost.RewardType == 4)
            {
                Add(4, cost.DefinitionId, claim.Quantity);
            }
            else if (cost.RewardType == 52)
            {
                Add(52, 0, claim.Quantity);
            }
            else if (cost.RewardType == 1)
            {
                var definition = growth.Partners.ByDefinition(cost.DefinitionId);
                if (definition.FragmentId == 0 || definition.FragmentsPerHero == 0)
                    throw new InvalidDataException($"Consumed awakening same-partner {cost.DefinitionId} lacks fragment conversion rules.");
                Add(4, definition.FragmentId, checked((ulong)definition.FragmentsPerHero * claim.Quantity));
            }
            else
            {
                throw new InvalidDataException($"Unsupported awakening paid cost reward type {cost.RewardType}.");
            }
        }

        return totals
            .OrderBy(x => x.Key.RewardType == 4 ? 0 : 1)
            .ThenBy(x => x.Key.DefinitionId)
            .Select(x => new AwakeningResetRefund(x.Key.RewardType, x.Key.DefinitionId, x.Value))
            .ToArray();
    }

    private bool VerifyProtagonistHistory(SaveData data, ulong accountId, HeroSummary hero, string? stopKey)
    {
        var prefix = accountId.ToString(CultureInfo.InvariantCulture) + "/";
        var advanceCounts = new Dictionary<uint, long>();
        var slotMinInstalls = new Dictionary<(uint Level, uint ItemId), long>();
        var slotMaxInstalls = new Dictionary<(uint Level, uint ItemId), long>();
        var resetLevelCounts = new Dictionary<uint, long>();
        var resetSlotCounts = new Dictionary<(uint Level, uint ItemId), long>();
        var currentHasSlots = hero.AwakeningItemIds.Any(id => id != 0);
        long observedCurrentSlots = 0;
        long resetMatchingCurrentSlots = 0;

        foreach (var (key, record) in data.Operations)
        {
            if (key == stopKey || !key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var parts = key.Split('/');
            if (parts.Length != 3) continue;
            if (parts[1] == "111")
            {
                var mutation = EquipHeroAwakeningSlotResponse.Parser.ParseFrom(record.Response).Mutation;
                if (mutation.Hero is not { HeroInstanceId: 1 }) continue;
                var itemId = mutation.Items.Single().ItemId;
                var k = (mutation.Hero.AwakeningLevel, itemId);
                slotMinInstalls[k] = slotMinInstalls.GetValueOrDefault(k) + 1;
                slotMaxInstalls[k] = slotMaxInstalls.GetValueOrDefault(k) + 1;
                if (currentHasSlots && mutation.Hero.AwakeningLevel == hero.AwakeningLevel &&
                    mutation.Hero.AwakeningItemIds.SequenceEqual(hero.AwakeningItemIds))
                    observedCurrentSlots++;
            }
            else if (parts[1] == "115")
            {
                var mutation = AdvanceHeroAwakeningResponse.Parser.ParseFrom(record.Response).Mutation;
                if (mutation.Hero is not { HeroInstanceId: 1 }) continue;
                if (mutation.Hero.AwakeningItemIds.All(id => id == 0))
                {
                    var reached = mutation.Hero.AwakeningLevel;
                    advanceCounts[reached] = advanceCounts.GetValueOrDefault(reached) + 1;
                    var reachedRow = growth.Awakening.Level(mutation.Hero.HeroDefinitionId, reached);
                    // Auto-installed items during the advancing step count toward the previous level's 4 slots;
                    // repeated items (e.g. 4x49810 in levels 71-140) are deduplicated in mutation.Items.
                    foreach (var item in mutation.Items.Where(x => x.ItemId != 40043))
                    {
                        var multiplicity = reachedRow.ItemIds.Count(id => id == item.ItemId);
                        if (multiplicity <= 0) return false;
                        var k = (reached - 1, item.ItemId);
                        slotMinInstalls[k] = slotMinInstalls.GetValueOrDefault(k) + 1;
                        slotMaxInstalls[k] = slotMaxInstalls.GetValueOrDefault(k) + multiplicity;
                    }
                }
                else
                {
                    foreach (var item in mutation.Items.Where(x => x.ItemId != 40043))
                    {
                        var postCount = mutation.Hero.AwakeningItemIds.Count(id => id == item.ItemId);
                        if (postCount <= 0) return false;
                        var k = (mutation.Hero.AwakeningLevel, item.ItemId);
                        slotMinInstalls[k] = slotMinInstalls.GetValueOrDefault(k) + 1;
                        slotMaxInstalls[k] = slotMaxInstalls.GetValueOrDefault(k) + postCount;
                    }
                    if (currentHasSlots && mutation.Hero.AwakeningLevel == hero.AwakeningLevel &&
                        mutation.Hero.AwakeningItemIds.SequenceEqual(hero.AwakeningItemIds))
                        observedCurrentSlots++;
                }
            }
            else if (parts[1] == "259" && record.ReceiptFormat == ResetVersion)
            {
                var receipt = JsonSerializer.Deserialize<AwakeningResetReceipt>(record.Response)!;
                if (receipt.AccountId != accountId || receipt.HeroInstanceId != 1) continue;
                for (uint lv = 1; lv <= receipt.LevelBefore; lv++)
                    resetLevelCounts[lv] = resetLevelCounts.GetValueOrDefault(lv) + 1;
                foreach (var itemId in receipt.SlotsBefore.Where(id => id != 0))
                {
                    var k = (receipt.LevelBefore, itemId);
                    resetSlotCounts[k] = resetSlotCounts.GetValueOrDefault(k) + 1;
                }
                if (currentHasSlots && receipt.LevelBefore == hero.AwakeningLevel &&
                    receipt.SlotsBefore.SequenceEqual(hero.AwakeningItemIds))
                    resetMatchingCurrentSlots++;
            }
        }

        if (currentHasSlots && observedCurrentSlots <= resetMatchingCurrentSlots)
            return false;

        for (uint lv = 1; lv <= AwakeningCatalog.MaximumLevel; lv++)
        {
            var expectedNet = lv <= hero.AwakeningLevel ? 1L : 0L;
            var net = advanceCounts.GetValueOrDefault(lv) - resetLevelCounts.GetValueOrDefault(lv);
            if (net != expectedNet) return false;
        }

        for (uint lv = 0; lv < AwakeningCatalog.MaximumLevel; lv++)
        {
            var advancesOut = advanceCounts.GetValueOrDefault(lv + 1);
            var nextRow = growth.Awakening.Level(hero.HeroDefinitionId, lv + 1);
            foreach (var itemId in nextRow.ItemIds.Distinct())
            {
                var k = (lv, itemId);
                var expectedSlot = lv == hero.AwakeningLevel ? hero.AwakeningItemIds.Count(id => id == itemId) : 0;
                var requiredOut = advancesOut * nextRow.ItemIds.Count(id => id == itemId) + resetSlotCounts.GetValueOrDefault(k);
                var minNet = slotMinInstalls.GetValueOrDefault(k) - requiredOut;
                var maxNet = slotMaxInstalls.GetValueOrDefault(k) - requiredOut;
                if (expectedSlot < minNet || expectedSlot > maxNet) return false;
            }
        }
        return true;
    }

    private AwakeningResetRefund[] ComputeProtagonistRefunds(HeroSummary hero)
    {
        var totals = new Dictionary<(uint RewardType, uint DefinitionId), ulong>();
        void Add(uint rewardType, uint definitionId, ulong quantity)
        {
            if (quantity == 0) return;
            totals[(rewardType, definitionId)] = checked(totals.GetValueOrDefault((rewardType, definitionId)) + quantity);
        }

        for (uint lv = 1; lv <= hero.AwakeningLevel; lv++)
        {
            var row = growth.Awakening.Level(hero.HeroDefinitionId, lv);
            foreach (var itemId in row.ItemIds) Add(4, itemId, 1);
            Add(4, row.PillItemId, row.PillCost);
            Add(52, 0, row.BoundCoinCost);
        }
        foreach (var itemId in hero.AwakeningItemIds.Where(id => id != 0))
            Add(4, itemId, 1);

        return totals
            .OrderBy(x => x.Key.RewardType == 4 ? 0 : 1)
            .ThenBy(x => x.Key.DefinitionId)
            .Select(x => new AwakeningResetRefund(x.Key.RewardType, x.Key.DefinitionId, x.Value))
            .ToArray();
    }

    private static void ApplyRefunds(EnterWorldResponse world, AwakeningResetRefund[] refunds)
    {
        foreach (var refund in refunds)
        {
            if (refund.RewardType == 4)
            {
                var stack = world.Inventory.Baseline.Items.SingleOrDefault(item => item.ItemId == refund.DefinitionId);
                if (stack is null)
                {
                    stack = new ItemStack { ItemId = refund.DefinitionId, Quantity = refund.Quantity };
                    world.Inventory.Baseline.Items.Add(stack);
                }
                else
                {
                    stack.Quantity = checked(stack.Quantity + refund.Quantity);
                }
            }
            else if (refund.RewardType == 52)
            {
                var coin = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 2);
                coin.Balance = checked(coin.Balance + refund.Quantity);
            }
            else
            {
                throw new InvalidDataException($"Unsupported awakening reset refund reward type {refund.RewardType}.");
            }
        }
    }

    private static ExecuteFeatureActionResponse BuildResetResponse(EnterWorldResponse world, HeroSummary? hero,
        ulong heroInstanceId, AwakeningResetRefund[] refunds, bool replayed)
    {
        var body = new
        {
            feature = ResetFeature,
            replayed,
            hero_instance_id = heroInstanceId.ToString(CultureInfo.InvariantCulture),
            hero_bytes = hero is null ? string.Empty : Convert.ToBase64String(hero.ToByteArray()),
            formation_combat_power = world.Formation.Baseline.CombatPower,
            marked_awakening_item_ids = world.Formation.Baseline.MarkedAwakeningItemIds.ToArray(),
            refunds = refunds.Select(x => new
            {
                reward_type = x.RewardType,
                definition_id = x.DefinitionId,
                quantity = x.Quantity
            }).ToArray()
        };
        var response = new ExecuteFeatureActionResponse
        {
            ResultJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(body))
        };
        foreach (var id in refunds.Where(x => x.RewardType == 4).Select(x => x.DefinitionId).Distinct().Order())
            response.ItemStacks.Add(new ItemStack { ItemId = id, Quantity = Quantity(world, id) });
        response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(x => x.Clone()));
        return response;
    }

    private static ulong ParseViewHeroId(GetFeatureViewRequest request, ReadOnlySpan<byte> wire)
    {
        if (request.Feature != ResetFeature ||
            !ulong.TryParse(request.View, NumberStyles.None, CultureInfo.InvariantCulture, out var heroId) || heroId == 0 ||
            request.View != heroId.ToString(CultureInfo.InvariantCulture) ||
            !wire.SequenceEqual(new GetFeatureViewRequest { Feature = ResetFeature, View = request.View }.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "天启重生预览需要规范的魂师实例编号。");
        return heroId;
    }

    internal static ulong ParseActionRequest(ExecuteFeatureActionRequest request, ReadOnlySpan<byte> wire)
    {
        var canonical = new ExecuteFeatureActionRequest
        {
            OperationId = request.OperationId,
            Feature = request.Feature,
            Action = request.Action,
            PayloadJson = request.PayloadJson
        };
        if (request.Feature != ResetFeature || request.Action != ResetAction || request.OperationId.Length != 16 ||
            (!wire.IsEmpty && !wire.SequenceEqual(canonical.ToByteArray())) || !request.Equals(canonical))
            throw Reject(ResultCode.BadPayload, "天启重生请求需要规范的特性键、动作与16字节操作号。");
        try
        {
            using var document = JsonDocument.Parse(request.PayloadJson.Memory);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.EnumerateObject().Select(x => x.Name).SequenceEqual(["hero_instance_id"]) ||
                root.GetProperty("hero_instance_id").ValueKind != JsonValueKind.String)
                throw new JsonException("Expected object containing only hero_instance_id string.");
            var text = root.GetProperty("hero_instance_id").GetString()!;
            if (!ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var heroId) || heroId == 0 ||
                text != heroId.ToString(CultureInfo.InvariantCulture))
                throw new JsonException("Expected positive canonical decimal hero_instance_id.");
            return heroId;
        }
        catch (JsonException error)
        {
            throw Reject(ResultCode.BadPayload, "天启重生请求体无效：" + error.Message);
        }
    }

    internal static ulong ValidateResetActor(OperationRecord record)
    {
        var receipt = JsonSerializer.Deserialize<AwakeningResetReceipt>(record.Response)
            ?? throw new InvalidDataException("Awakening reset receipt is null.");
        var request = ExecuteFeatureActionRequest.Parser.ParseFrom(receipt.Request);
        var heroId = ParseActionRequest(request, []);
        if (heroId != receipt.HeroInstanceId)
            throw new InvalidDataException("Awakening reset actor differs from its committed request.");
        return heroId;
    }

    public static void ValidateResetCommitted(SaveData data, OperationRecord record, ByteString operationId, ulong accountId)
    {
        AwakeningResetReceipt receipt;
        try
        {
            receipt = JsonSerializer.Deserialize<AwakeningResetReceipt>(record.Response)
                ?? throw new InvalidDataException("Awakening reset receipt is null.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Awakening reset receipt JSON is invalid.", error);
        }
        if (record.ReceiptFormat != ResetVersion || receipt.Version != ResetVersion ||
            receipt.AccountId != accountId || receipt.HeroInstanceId == 0 ||
            receipt.Request is not { Length: > 0 } || receipt.Response is not { Length: > 0 } ||
            receipt.WorldBefore is not { Length: > 0 } || receipt.WorldAfter is not { Length: > 0 } ||
            receipt.PartnersBefore is not { Length: > 0 } || receipt.PartnersAfter is not { Length: > 0 } ||
            receipt.SlotsBefore is not { Length: 4 } || receipt.Refunds is null || receipt.Claims is null ||
            record.RequestSha256 != FormationReceiptPolicy.Hash(receipt.Request))
            throw new InvalidDataException("Awakening reset receipt identity or payload is invalid.");

        var request = ExecuteFeatureActionRequest.Parser.ParseFrom(receipt.Request);
        var heroId = ParseActionRequest(request, []);
        if (heroId != receipt.HeroInstanceId || !request.OperationId.Equals(operationId))
            throw new InvalidDataException("Awakening reset request operation ID or hero differs from receipt.");

        var before = EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore);
        var after = EnterWorldResponse.Parser.ParseFrom(receipt.WorldAfter);
        var heroBefore = AllHeroes(before).SingleOrDefault(x => x.HeroInstanceId == heroId)
            ?? throw new InvalidDataException("Awakening reset target missing from predecessor world.");
        var heroAfter = AllHeroes(after).SingleOrDefault(x => x.HeroInstanceId == heroId)
            ?? throw new InvalidDataException("Awakening reset target missing from successor world.");

        if (heroBefore.HeroDefinitionId != receipt.HeroDefinitionId || heroAfter.HeroDefinitionId != receipt.HeroDefinitionId ||
            heroBefore.AwakeningLevel != receipt.LevelBefore || !heroBefore.AwakeningItemIds.SequenceEqual(receipt.SlotsBefore) ||
            (heroBefore.AwakeningLevel == 0 && heroBefore.AwakeningItemIds.All(id => id == 0)) ||
            heroAfter.AwakeningLevel != 0 || heroAfter.AwakeningItemIds.Any(id => id != 0) ||
            !StableOtherCultivation(heroBefore, heroAfter))
            throw new InvalidDataException("Awakening reset transition altered unrelated cultivation or failed to clear awakening.");

        if (heroId > 1)
        {
            var proof = record.PartnerInvestment
                ?? throw new InvalidDataException("Partner awakening reset lacks its signed investment proof.");
            if (proof.AccountId != accountId || proof.HeroInstanceId != heroId || proof.Kind != ResetKind ||
                proof.SourceRule != ResetVersion || proof.Costs.Length != 0 ||
                !JsonSerializer.SerializeToUtf8Bytes(proof.Claims).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(receipt.Claims)))
                throw new InvalidDataException("Partner awakening reset investment proof differs from receipt.");
        }
        else if (record.PartnerInvestment is not null || receipt.Claims.Length != 0)
        {
            throw new InvalidDataException("Protagonist awakening reset must not attach non-protagonist investment proofs.");
        }

        // Verify refund entries are non-empty, well-formed, unique by (RewardType, DefinitionId), and match real claims/deltas.
        if (receipt.Refunds.Length == 0 ||
            receipt.Refunds.Any(x => x.Quantity == 0 || x.RewardType is not (4 or 52) || (x.RewardType == 52 && x.DefinitionId != 0)))
            throw new InvalidDataException("Awakening reset refunds are empty or contain invalid reward entries.");
        var expectedItems = new Dictionary<uint, ulong>();
        ulong expectedCoins = 0;
        var seenRefundKeys = new HashSet<(uint RewardType, uint DefinitionId)>();
        foreach (var refund in receipt.Refunds)
        {
            if (!seenRefundKeys.Add((refund.RewardType, refund.DefinitionId)))
                throw new InvalidDataException($"Awakening reset refunds contain duplicate key ({refund.RewardType}, {refund.DefinitionId}).");
            if (refund.RewardType == 4) expectedItems.Add(refund.DefinitionId, refund.Quantity);
            else expectedCoins = checked(expectedCoins + refund.Quantity);
        }

        if (heroId > 1)
        {
            var stopKey = $"{accountId}/259/{Convert.ToHexString(operationId.Span)}";
            if (!TryBuildPartnerClaims(data, accountId, heroBefore, stopKey, out var expectedClaims) ||
                expectedClaims.Length == 0 ||
                !JsonSerializer.SerializeToUtf8Bytes(expectedClaims).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(receipt.Claims)))
                throw new InvalidDataException("Partner awakening reset claims differ from its real predecessor history.");
            var claimDirectItems = new Dictionary<uint, ulong>();
            ulong claimCoins = 0;
            var hasHeroCost = false;
            foreach (var claim in expectedClaims)
            {
                if (!data.Operations.TryGetValue(claim.OriginalOperationKey, out var originalOp) ||
                    originalOp.PartnerInvestment is not { } originalProof ||
                    claim.CostIndex < 0 || claim.CostIndex >= originalProof.Costs.Length)
                    throw new InvalidDataException("Partner awakening reset claim references a missing original investment.");
                var paid = originalProof.Costs[claim.CostIndex];
                if (paid.RewardType == 4)
                    claimDirectItems[paid.DefinitionId] = checked(claimDirectItems.GetValueOrDefault(paid.DefinitionId) + claim.Quantity);
                else if (paid.RewardType == 52)
                    claimCoins = checked(claimCoins + claim.Quantity);
                else if (paid.RewardType == 1)
                    hasHeroCost = true;
                else
                    throw new InvalidDataException($"Unsupported awakening paid cost reward type {paid.RewardType}.");
            }
            if (expectedCoins != claimCoins)
                throw new InvalidDataException("Partner awakening reset soul-coin refund differs from real claimed coins.");
            foreach (var (itemId, directQty) in claimDirectItems)
            {
                if (!expectedItems.TryGetValue(itemId, out var actualQty) || (hasHeroCost ? actualQty < directQty : actualQty != directQty))
                    throw new InvalidDataException($"Partner awakening reset item {itemId} refund differs from real claimed debits.");
            }
            if (!hasHeroCost)
            {
                if (expectedItems.Count != claimDirectItems.Count)
                    throw new InvalidDataException("Partner awakening reset refunded unexpected items without same-partner conversions.");
            }
            else
            {
                var surplus = expectedItems.Aggregate(0UL, (sum, kv) => checked(sum + (kv.Value - claimDirectItems.GetValueOrDefault(kv.Key))));
                if (surplus == 0)
                    throw new InvalidDataException("Partner awakening reset with consumed same-partner copies lacked fragment conversion refunds.");
            }
        }

        foreach (var itemId in before.Inventory.Baseline.Items.Concat(after.Inventory.Baseline.Items).Select(x => x.ItemId).Distinct())
        {
            var prev = Quantity(before, itemId);
            var curr = Quantity(after, itemId);
            if (curr != checked(prev + expectedItems.GetValueOrDefault(itemId)))
                throw new InvalidDataException($"Awakening reset item {itemId} delta differs from declared refunds.");
        }
        foreach (var currencyId in before.Wallet.Baseline.Currencies.Concat(after.Wallet.Baseline.Currencies).Select(x => x.CurrencyId).Distinct())
        {
            var prev = before.Wallet.Baseline.Currencies.SingleOrDefault(x => x.CurrencyId == currencyId)?.Balance ?? 0;
            var curr = after.Wallet.Baseline.Currencies.SingleOrDefault(x => x.CurrencyId == currencyId)?.Balance ?? 0;
            var delta = currencyId == 2 ? expectedCoins : 0UL;
            if (curr != checked(prev + delta))
                throw new InvalidDataException($"Awakening reset currency {currencyId} delta differs from declared refunds.");
        }

        var expectedResponse = BuildResetResponse(after, heroAfter, heroId, receipt.Refunds, replayed: false);
        if (!expectedResponse.ToByteArray().SequenceEqual(receipt.Response))
            throw new InvalidDataException("Awakening reset stored response differs from committed world state.");
    }

    private static bool StableOtherCultivation(HeroSummary a, HeroSummary b) =>
        a.HeroInstanceId == b.HeroInstanceId && a.HeroDefinitionId == b.HeroDefinitionId &&
        a.Level == b.Level && a.Experience == b.Experience && a.BreakthroughLevel == b.BreakthroughLevel &&
        a.AscensionLevel == b.AscensionLevel && a.StarLevel == b.StarLevel &&
        a.DestinyLevel == b.DestinyLevel && a.DestinyProgress == b.DestinyProgress && a.DestinyDay == b.DestinyDay &&
        a.GoldAdvanced == b.GoldAdvanced && a.SoulSpirits.SequenceEqual(b.SoulSpirits) &&
        a.Promotions.SequenceEqual(b.Promotions) && a.SpecialTrainingLocked == b.SpecialTrainingLocked &&
        a.RecoveryBlocked == b.RecoveryBlocked;

    private static string ComputeFingerprint(HeroSummary hero, AwakeningResetRefund[] refunds, PartnerInvestmentClaim[] claims) =>
        FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(new
        {
            hero.HeroInstanceId,
            hero.HeroDefinitionId,
            hero.AwakeningLevel,
            Slots = hero.AwakeningItemIds.ToArray(),
            refunds,
            claims
        }));

    private static HeroSummary[] AllHeroes(EnterWorldResponse world) =>
        world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToArray();
}
