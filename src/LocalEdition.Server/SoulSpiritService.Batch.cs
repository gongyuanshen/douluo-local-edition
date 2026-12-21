using System.Globalization;
using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record SoulSpiritBatchReceipt(
    string RuleVersion,
    string SourceSha256,
    byte[] Request,
    byte[] Response,
    byte[] PartnerResponse,
    byte[] Before,
    byte[] After,
    uint AccountLevel,
    int[] Rolls,
    string StopReason);

public sealed partial class SoulSpiritService
{
    public const string BatchFeature = "soul-spirit-batch-v1";
    public const string BatchFormat = "soul-spirit-batch-v1";
    public const string BatchKind = "SoulSpiritBatch";
    private const string BatchAction = "cultivate-batch";
    public const uint MaxBatchAttempts = 50;

    internal static bool IsBatchReceipt(OperationRecord record) => record.ReceiptFormat == BatchFormat;

    internal static ulong ValidateBatchActor(OperationRecord record)
    {
        var audit = DeserializeBatchReceipt(record.Response);
        var request = ExecuteFeatureActionRequest.Parser.ParseFrom(audit.Request);
        return ParseBatchRequest(request, []).HeroInstanceId;
    }

    public ExecuteFeatureActionResponse ExecuteBatch(ulong accountId, ExecuteFeatureActionRequest request, ReadOnlySpan<byte> wire)
    {
        var parsed = ParseBatchRequest(request, wire);
        var key = $"{accountId}/259/{Convert.ToHexString(request.OperationId.Span)}";
        var hash = Hash(request.ToByteArray());
        return store.Commit(data =>
        {
            FormationReceiptPolicy.RequireCurrent(data);
            if (data.Operations.TryGetValue(key, out var committed) &&
                (committed.ReceiptFormat != BatchFormat || committed.RequestSha256 != hash))
                throw Reject(ResultCode.RequestConflict, "化魂批量培养操作编号已经用于其他请求。");
            var (account, world, hero, partners, _) = heroes.ReadRole(data, accountId, parsed.HeroInstanceId);
            if (committed is not null)
            {
                ValidateBatchOperation(committed, request.OperationId);
                var old = DeserializeBatchReceipt(committed.Response);
                if (HeroSummary.Parser.ParseFrom(old.After).HeroDefinitionId != hero.HeroDefinitionId)
                    throw Reject(ResultCode.RequestConflict, "魂灵目标定义已改变，请重新读取伙伴。");
                var oldPartner = ExecutePartnerDevelopmentResponse.Parser.ParseFrom(old.PartnerResponse);
                Reconcile(oldPartner, world, partners);
                oldPartner.Replayed = true;
                var oldFeature = ExecuteFeatureActionResponse.Parser.ParseFrom(old.Response);
                using var doc = JsonDocument.Parse(oldFeature.ResultJson.Memory);
                var root = doc.RootElement;
                return BuildBatchResponse(
                    parsed.HeroInstanceId,
                    parsed.Position,
                    root.GetProperty("attempts").GetUInt32(),
                    root.GetProperty("total_experience").GetUInt32(),
                    root.GetProperty("crit1_count").GetUInt32(),
                    root.GetProperty("crit2_count").GetUInt32(),
                    root.GetProperty("crit3_count").GetUInt32(),
                    root.GetProperty("previous_level").GetUInt32(),
                    root.GetProperty("level").GetUInt32(),
                    root.GetProperty("upgraded").GetBoolean(),
                    root.GetProperty("gold_advanced_now").GetBoolean(),
                    root.GetProperty("stop_reason").GetString()!,
                    oldPartner,
                    world,
                    replayed: true);
            }

            growth.SoulSpirit.Eligible(hero, world.Profile.Baseline.Role.Level);
            ValidateState(data, accountId, world);
            SoulSpiritCatalog.RequireUnlocked(hero, parsed.Position);

            var startLevel = hero.SoulSpirits.SingleOrDefault(x => x.Position == parsed.Position)?.Level ?? 0u;
            if (startLevel >= 6)
                throw Reject(ResultCode.UnsupportedCommand, "该魂灵位置已满六级，不能继续付费。");

            var partner = growth.SoulSpirit.Partners[hero.HeroDefinitionId];
            var firstRow = growth.SoulSpirit.Levels[(parsed.Position, startLevel + 1)];
            if (!CanAfford(world, firstRow, partner.Fragment, out var missingReason))
                throw Reject(ResultCode.ItemNotEnough, missingReason);

            var capture = PartnerInvestmentLedger.Capture(account, hero.HeroInstanceId, world, partners);
            var before = hero.ToByteArray();
            var wasGold = hero.GoldAdvanced;

            var rolls = new List<int>((int)parsed.MaxAttempts);
            var touchedItems = new HashSet<uint>();
            uint totalExp = 0;
            uint crit1 = 0, crit2 = 0, crit3 = 0;
            uint maxCrit = 1;
            string stopReason = "target_reached";

            for (uint attempt = 0; attempt < parsed.MaxAttempts; attempt++)
            {
                var curLevel = hero.SoulSpirits.SingleOrDefault(x => x.Position == parsed.Position)?.Level ?? 0u;
                if (curLevel >= 6)
                {
                    stopReason = "max_level";
                    break;
                }
                var row = growth.SoulSpirit.Levels[(parsed.Position, curLevel + 1)];
                if (!CanAfford(world, row, partner.Fragment, out _))
                {
                    stopReason = "insufficient_resources";
                    break;
                }

                Debit(world, 4, row.ItemId, row.ItemCost);
                Debit(world, 4, partner.Fragment, row.FragmentCost);
                Debit(world, 52, 0, row.Coins);
                touchedItems.Add(row.ItemId);
                touchedItems.Add(partner.Fragment);

                var roll = draw(100);
                if (roll is < 0 or >= 100)
                    throw new InvalidDataException("魂灵随机源必须给出0到99的独立样本。");
                rolls.Add(roll);

                uint exp = (uint)(roll < 80 ? 1 : roll < 95 ? 2 : 3);
                totalExp = checked(totalExp + exp);
                if (exp == 1) crit1++;
                else if (exp == 2) crit2++;
                else crit3++;
                if (exp > maxCrit) maxCrit = exp;

                Advance(hero, parsed.Position, exp, growth.SoulSpirit);
                var afterStepLevel = hero.SoulSpirits.Single(x => x.Position == parsed.Position).Level;
                var leveledUp = afterStepLevel > curLevel;

                if (hero.GoldAdvanced && !wasGold)
                {
                    stopReason = "gold_advanced";
                    break;
                }
                if (afterStepLevel >= 6)
                {
                    stopReason = "max_level";
                    break;
                }
                if (parsed.StopOnUpgrade && leveledUp)
                {
                    stopReason = "upgraded";
                    break;
                }
            }

            var endState = hero.SoulSpirits.Single(x => x.Position == parsed.Position);
            var endLevel = endState.Level;
            var upgraded = endLevel > startLevel;
            var goldNow = hero.GoldAdvanced && !wasGold;

            var partnerResponse = new ExecutePartnerDevelopmentResponse
            {
                OperationId = request.OperationId,
                Action = PartnerDevelopmentAction.SoulSpiritUpgrade,
                PreviousLevel = startLevel,
                Level = endLevel,
                ExperienceGained = totalExp,
                CriticalMultiplier = maxCrit,
                Upgraded = upgraded,
                Milestone = hero.GoldAdvanced,
                QualityUpgrade = goldNow
            };
            foreach (var itemId in touchedItems.OrderBy(x => x))
                partnerResponse.ItemStacks.Add(new ItemStack { ItemId = itemId });

            growth.ApplyFormation(world, partners, HeartMethodService.Context(account, clock.GetUtcNow()));
            Reconcile(partnerResponse, world, partners);
            account.World = world.ToByteArray();
            account.PartnerState = partners.ToByteArray();

            var featureResponse = BuildBatchResponse(
                parsed.HeroInstanceId,
                parsed.Position,
                (uint)rolls.Count,
                totalExp,
                crit1,
                crit2,
                crit3,
                startLevel,
                endLevel,
                upgraded,
                goldNow,
                stopReason,
                partnerResponse,
                world,
                replayed: false);

            var audit = new SoulSpiritBatchReceipt(
                BatchFormat,
                SoulSpiritCatalog.SourceSha256,
                request.ToByteArray(),
                featureResponse.ToByteArray(),
                partnerResponse.ToByteArray(),
                before,
                hero.ToByteArray(),
                world.Profile.Baseline.Role.Level,
                rolls.ToArray(),
                stopReason);
            var record = new OperationRecord
            {
                ReceiptFormat = BatchFormat,
                RequestSha256 = hash,
                Response = JsonSerializer.SerializeToUtf8Bytes(audit),
                CommittedAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds()
            };
            ValidateBatchOperation(record, request.OperationId, requireProof: false);
            data.Operations.Add(key, record);
            PartnerInvestmentLedger.Seal(data, key, capture, BatchKind, BatchFormat);
            ValidateBatchOperation(record, request.OperationId, requireProof: true);
            return ExecuteFeatureActionResponse.Parser.ParseFrom(featureResponse.ToByteArray());
        });
    }

    public static void ValidateBatchOperation(OperationRecord record, ByteString operationId) =>
        ValidateBatchOperation(record, operationId, requireProof: true);

    private static void ValidateBatchOperation(OperationRecord record, ByteString operationId, bool requireProof)
    {
        var audit = DeserializeBatchReceipt(record.Response);
        if (record.ReceiptFormat != BatchFormat || audit.RuleVersion != BatchFormat ||
            audit.SourceSha256 != SoulSpiritCatalog.SourceSha256 ||
            audit.Request is not { Length: > 0 } || audit.Response is not { Length: > 0 } ||
            audit.PartnerResponse is not { Length: > 0 } || audit.Before is not { Length: > 0 } ||
            audit.After is not { Length: > 0 } || audit.Rolls is not { Length: >= 1 and <= (int)MaxBatchAttempts } ||
            string.IsNullOrEmpty(audit.StopReason) || record.RequestSha256 != Hash(audit.Request))
            throw new InvalidDataException("Soul-spirit batch receipt lost its exact source identity or payload.");

        var request = ExecuteFeatureActionRequest.Parser.ParseFrom(audit.Request);
        var featureResponse = ExecuteFeatureActionResponse.Parser.ParseFrom(audit.Response);
        var partnerResponse = ExecutePartnerDevelopmentResponse.Parser.ParseFrom(audit.PartnerResponse);
        var before = HeroSummary.Parser.ParseFrom(audit.Before);
        var after = HeroSummary.Parser.ParseFrom(audit.After);
        var catalog = SoulSpiritCatalog.Shared;

        (ulong HeroInstanceId, uint Position, uint MaxAttempts, bool StopOnUpgrade) parsed;
        try
        {
            parsed = ParseBatchRequest(request, []);
            catalog.Eligible(before, audit.AccountLevel);
            SoulSpiritCatalog.RequireUnlocked(before, parsed.Position);
        }
        catch (CommandRejectedException error)
        {
            throw new InvalidDataException("Soul-spirit batch receipt source eligibility is invalid.", error);
        }

        catalog.Validate(before);
        catalog.Validate(after);

        if (request.OperationId != operationId || partnerResponse.OperationId != operationId ||
            partnerResponse.Action != PartnerDevelopmentAction.SoulSpiritUpgrade || partnerResponse.Replayed ||
            before.HeroInstanceId != parsed.HeroInstanceId || after.HeroInstanceId != parsed.HeroInstanceId ||
            before.HeroDefinitionId != after.HeroDefinitionId ||
            !partnerResponse.HeroUpserts.Single(x => x.HeroInstanceId == parsed.HeroInstanceId).Equals(after) ||
            partnerResponse.Formation is null || !partnerResponse.Formation.Heroes.SequenceEqual(partnerResponse.HeroUpserts) ||
            partnerResponse.RemovedHeroInstanceIds.Count != 0 || partnerResponse.Rewards.Count != 0 ||
            partnerResponse.ResetPreviewToken.Length != 0 || partnerResponse.ResetRefunds.Count != 0 ||
            partnerResponse.ResetCosts.Count != 0 || audit.Rolls.Length > parsed.MaxAttempts)
            throw new InvalidDataException("Soul-spirit batch receipt action, target or authoritative formation differs.");

        var startLevel = before.SoulSpirits.SingleOrDefault(x => x.Position == parsed.Position)?.Level ?? 0u;
        if (startLevel >= 6)
            throw new InvalidDataException("Soul-spirit batch started from an already max-level position.");

        var partner = catalog.Partners[before.HeroDefinitionId];
        var expected = before.Clone();
        var wasGold = before.GoldAdvanced;
        var itemCosts = new Dictionary<uint, ulong>();
        ulong totalCoins = 0;
        uint totalExp = 0, crit1 = 0, crit2 = 0, crit3 = 0, maxCrit = 1;
        string? terminalStop = null;

        for (int i = 0; i < audit.Rolls.Length; i++)
        {
            if (terminalStop is not null)
                throw new InvalidDataException("Soul-spirit batch continued after reaching a terminal stop condition.");
            var curLevel = expected.SoulSpirits.SingleOrDefault(x => x.Position == parsed.Position)?.Level ?? 0u;
            if (curLevel >= 6)
                throw new InvalidDataException("Soul-spirit batch rolled past level 6.");
            var roll = audit.Rolls[i];
            if (roll is < 0 or >= 100)
                throw new InvalidDataException("Soul-spirit batch roll is out of range 0..99.");

            var row = catalog.Levels[(parsed.Position, curLevel + 1)];
            itemCosts[row.ItemId] = checked(itemCosts.GetValueOrDefault(row.ItemId) + row.ItemCost);
            itemCosts[partner.Fragment] = checked(itemCosts.GetValueOrDefault(partner.Fragment) + row.FragmentCost);
            totalCoins = checked(totalCoins + row.Coins);

            uint exp = (uint)(roll < 80 ? 1 : roll < 95 ? 2 : 3);
            totalExp = checked(totalExp + exp);
            if (exp == 1) crit1++;
            else if (exp == 2) crit2++;
            else crit3++;
            if (exp > maxCrit) maxCrit = exp;

            Advance(expected, parsed.Position, exp, catalog);
            var afterStepLevel = expected.SoulSpirits.Single(x => x.Position == parsed.Position).Level;
            var leveledUp = afterStepLevel > curLevel;

            if (expected.GoldAdvanced && !wasGold) terminalStop = "gold_advanced";
            else if (afterStepLevel >= 6) terminalStop = "max_level";
            else if (parsed.StopOnUpgrade && leveledUp) terminalStop = "upgraded";
        }

        var expectedStop = terminalStop ?? ((uint)audit.Rolls.Length == parsed.MaxAttempts ? "target_reached" : "insufficient_resources");
        if (audit.StopReason != expectedStop)
            throw new InvalidDataException($"Soul-spirit batch stop reason '{audit.StopReason}' differs from expected '{expectedStop}'.");

        var endLevel = expected.SoulSpirits.Single(x => x.Position == parsed.Position).Level;
        if (Cursor(expected) != Cursor(after) || !StableCultivation(before, after))
            throw new InvalidDataException("Soul-spirit batch receipt changes an unrelated cultivation or source cursor.");

        if (partnerResponse.PreviousLevel != startLevel || partnerResponse.Level != endLevel ||
            partnerResponse.ExperienceGained != totalExp || partnerResponse.CriticalMultiplier != maxCrit ||
            partnerResponse.Upgraded != (endLevel > startLevel) ||
            partnerResponse.Milestone != expected.GoldAdvanced ||
            partnerResponse.QualityUpgrade != (expected.GoldAdvanced && !wasGold))
            throw new InvalidDataException("Soul-spirit batch partner response differs from deterministic roll replay.");

        using (var doc = JsonDocument.Parse(featureResponse.ResultJson.Memory))
        {
            var root = doc.RootElement;
            if (root.GetProperty("feature").GetString() != BatchFeature ||
                root.GetProperty("replayed").GetBoolean() ||
                root.GetProperty("hero_instance_id").GetString() != parsed.HeroInstanceId.ToString(CultureInfo.InvariantCulture) ||
                root.GetProperty("position").GetUInt32() != parsed.Position ||
                root.GetProperty("attempts").GetUInt32() != (uint)audit.Rolls.Length ||
                root.GetProperty("total_experience").GetUInt32() != totalExp ||
                root.GetProperty("crit1_count").GetUInt32() != crit1 ||
                root.GetProperty("crit2_count").GetUInt32() != crit2 ||
                root.GetProperty("crit3_count").GetUInt32() != crit3 ||
                root.GetProperty("previous_level").GetUInt32() != startLevel ||
                root.GetProperty("level").GetUInt32() != endLevel ||
                root.GetProperty("upgraded").GetBoolean() != (endLevel > startLevel) ||
                root.GetProperty("gold_advanced_now").GetBoolean() != (expected.GoldAdvanced && !wasGold) ||
                root.GetProperty("stop_reason").GetString() != expectedStop ||
                root.GetProperty("partner_response_bytes").GetString() != Convert.ToBase64String(audit.PartnerResponse))
                throw new InvalidDataException("Soul-spirit batch feature response differs from frozen receipt.");
        }

        if (requireProof)
        {
            var proof = record.PartnerInvestment ?? throw new InvalidDataException("Soul-spirit batch receipt has no independently anchored investment proof.");
            if (proof.SourceRule != BatchFormat || proof.HeroInstanceId != parsed.HeroInstanceId ||
                proof.Kind != BatchKind || proof.Claims.Length != 0)
                throw new InvalidDataException("Soul-spirit batch investment proof differs from action/source/settlement.");
            var bw = EnterWorldResponse.Parser.ParseFrom(proof.WorldBefore);
            var aw = EnterWorldResponse.Parser.ParseFrom(proof.WorldAfter);
            if (bw.Profile.Baseline.Role.Level != audit.AccountLevel ||
                !All(bw).Single(x => x.HeroInstanceId == parsed.HeroInstanceId).Equals(before) ||
                !All(aw).Single(x => x.HeroInstanceId == parsed.HeroInstanceId).Equals(after))
                throw new InvalidDataException("Soul-spirit batch before/after world differs from its receipt.");

            var expectedCosts = itemCosts.OrderBy(x => x.Key)
                .Select(x => new PartnerPaidCost(4, x.Key, x.Value, true))
                .Append(new PartnerPaidCost(52, 0, totalCoins, true))
                .ToArray();
            if (!Same(expectedCosts, proof.Costs))
                throw new InvalidDataException("Soul-spirit batch payment differs from exact sum of paid source steps.");

            if (expectedStop == "insufficient_resources")
            {
                var nextRow = catalog.Levels[(parsed.Position, endLevel + 1)];
                if (CanAfford(aw, nextRow, partner.Fragment, out _))
                    throw new InvalidDataException("Soul-spirit batch claimed insufficient_resources while next step remained affordable.");
            }
        }
    }

    private static ExecuteFeatureActionResponse BuildBatchResponse(
        ulong heroInstanceId, uint position, uint attempts, uint totalExperience,
        uint crit1, uint crit2, uint crit3, uint previousLevel, uint level,
        bool upgraded, bool goldAdvancedNow, string stopReason,
        ExecutePartnerDevelopmentResponse partnerResponse, EnterWorldResponse world, bool replayed)
    {
        var body = new
        {
            feature = BatchFeature,
            replayed,
            hero_instance_id = heroInstanceId.ToString(CultureInfo.InvariantCulture),
            position,
            attempts,
            total_experience = totalExperience,
            crit1_count = crit1,
            crit2_count = crit2,
            crit3_count = crit3,
            previous_level = previousLevel,
            level,
            upgraded,
            gold_advanced_now = goldAdvancedNow,
            stop_reason = stopReason,
            partner_response_bytes = Convert.ToBase64String(partnerResponse.ToByteArray())
        };
        var response = new ExecuteFeatureActionResponse
        {
            ResultJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(body))
        };
        foreach (var stack in partnerResponse.ItemStacks)
            response.ItemStacks.Add(stack.Clone());
        response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(x => x.Clone()));
        return response;
    }

    private static bool CanAfford(EnterWorldResponse world, SoulSpiritLevel row, uint fragmentId, out string reason)
    {
        var itemQty = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == row.ItemId)?.Quantity ?? 0;
        if (itemQty < row.ItemCost)
        {
            reason = $"魂灵需要物品{row.ItemId}×{row.ItemCost}。";
            return false;
        }
        var fragQty = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == fragmentId)?.Quantity ?? 0;
        if (fragQty < row.FragmentCost)
        {
            reason = $"魂灵需要物品{fragmentId}×{row.FragmentCost}。";
            return false;
        }
        var coins = world.Wallet.Baseline.Currencies.Single(x => x.CurrencyId == 2u).Balance;
        if (coins < row.Coins)
        {
            reason = $"魂灵需要货币52×{row.Coins}。";
            return false;
        }
        reason = string.Empty;
        return true;
    }

    private static SoulSpiritBatchReceipt DeserializeBatchReceipt(byte[] bytes)
    {
        try
        {
            return JsonSerializer.Deserialize<SoulSpiritBatchReceipt>(bytes)
                ?? throw new InvalidDataException("Soul-spirit batch receipt is null.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Soul-spirit batch receipt JSON is invalid.", error);
        }
    }

    internal static (ulong HeroInstanceId, uint Position, uint MaxAttempts, bool StopOnUpgrade) ParseBatchRequest(
        ExecuteFeatureActionRequest request, ReadOnlySpan<byte> wire)
    {
        var canonical = new ExecuteFeatureActionRequest
        {
            OperationId = request.OperationId,
            Feature = request.Feature,
            Action = request.Action,
            PayloadJson = request.PayloadJson
        };
        if (request.Feature != BatchFeature || request.Action != BatchAction || request.OperationId.Length != 16 ||
            (!wire.IsEmpty && !wire.SequenceEqual(canonical.ToByteArray())) || !request.Equals(canonical))
            throw Reject(ResultCode.BadPayload, "化魂批量培养请求需要规范的特性键、动作与16字节操作号。");
        try
        {
            using var doc = JsonDocument.Parse(request.PayloadJson.Memory);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new JsonException("Expected JSON object.");
            var names = root.EnumerateObject().Select(x => x.Name).ToArray();
            if (names.Length != 4 || !names.Contains("hero_instance_id") || !names.Contains("position") ||
                !names.Contains("max_attempts") || !names.Contains("stop_on_upgrade"))
                throw new JsonException("Expected hero_instance_id, position, max_attempts and stop_on_upgrade.");
            var idProp = root.GetProperty("hero_instance_id");
            var posProp = root.GetProperty("position");
            var maxProp = root.GetProperty("max_attempts");
            var stopProp = root.GetProperty("stop_on_upgrade");
            if (idProp.ValueKind != JsonValueKind.String ||
                posProp.ValueKind != JsonValueKind.Number || !posProp.TryGetUInt32(out var position) || position is < 1 or > 6 ||
                maxProp.ValueKind != JsonValueKind.Number || !maxProp.TryGetUInt32(out var maxAttempts) || maxAttempts is < 1 or > MaxBatchAttempts ||
                stopProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new JsonException("Invalid hero_instance_id, position (1..6), max_attempts (1..50) or stop_on_upgrade.");
            var idText = idProp.GetString()!;
            if (!ulong.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out var heroId) || heroId <= 1 ||
                idText != heroId.ToString(CultureInfo.InvariantCulture))
                throw new JsonException("Expected partner hero_instance_id > 1 as canonical decimal string.");
            return (heroId, position, maxAttempts, stopProp.GetBoolean());
        }
        catch (JsonException error)
        {
            throw Reject(ResultCode.BadPayload, "化魂批量培养请求体无效：" + error.Message);
        }
    }
}
