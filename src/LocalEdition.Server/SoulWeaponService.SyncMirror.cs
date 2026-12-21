using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.SoulWeapon.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record SoulWeaponSyncMirrorPreview(
    string Version,
    string SourceSha256,
    string PolicySha256,
    ulong AccountId,
    ulong ExpiresAtMs,
    ulong InstanceId,
    uint SourceDefinitionId,
    uint TargetDefinitionId,
    uint SourceFragmentId,
    uint TargetFragmentId,
    ulong BagFragmentCount,
    ulong LedgerFragmentCount,
    string WeaponFingerprint);

public sealed partial class SoulWeaponService
{
    public const string SyncMirrorFeature = "soul-weapon-sync-mirror-v1";
    public const string SyncMirrorVersion = "soul-weapon-sync-mirror-v1";
    public const string SyncMirrorAction = "sync-mirror";
    public const uint SyncMirrorOpenLevel = 112;
    public const uint SyncMirrorTicketItemId = 40511;
    public const ulong SyncMirrorTicketCost = 1;
    private const string SyncMirrorLedgerNote = "改写本件魂兵的碎片投入账本，后续重生/回收按新系碎片返还；精魄与背包内其他未穿戴同名魂兵不受影响。";

    private sealed record SyncMirrorOutcome(
        ulong InstanceId,
        uint SourceDefinitionId,
        uint TargetDefinitionId,
        uint SourceFragmentId,
        uint TargetFragmentId,
        ulong ConvertedBagFragments,
        ulong RewrittenLedgerFragments,
        ConfirmSoulWeaponLifecycleResponse MirrorResponse);

    public GetFeatureViewResponse SyncMirrorPreview(ulong id, GetFeatureViewRequest request, ReadOnlySpan<byte> wire)
    {
        var (instanceId, targetDefId) = ParseSyncMirrorPreviewRequest(request, wire);
        var data = store.Read();
        FormationReceiptPolicy.RequireCurrent(data);
        var (account, world, _, _, _) = heroes.ReadRole(data, id);
        ValidateInvestments(account, world);
        RequireOpen(world);
        RequireSyncMirrorOpen(world);

        var item = Owned(world, instanceId);
        if (item.OwnerHeroInstanceId != 0)
            throw Reject(ResultCode.SoulWeaponWorn, "请先卸下所选魂兵。");
        if (item.SoulWeaponDefinitionId == targetDefId)
            throw Reject(ResultCode.SoulWeaponTargetInvalid, "镜像目标必须是另一种魂兵。");

        var sourceDefId = item.SoulWeaponDefinitionId;
        var sourceFrag = Fragment(sourceDefId);
        var targetFrag = Fragment(targetDefId);
        var bagFrags = Count(world, sourceFrag);
        var ledgerFrags = LedgerFragmentTotal(Investment(account, instanceId));
        var ticketOwned = Count(world, SyncMirrorTicketItemId);
        var otherSameCount = Items(world).Count(x =>
            x.SoulWeaponInstanceId != instanceId && x.SoulWeaponDefinitionId == sourceDefId);
        var expires = checked((ulong)clock.GetUtcNow().AddMinutes(5).ToUnixTimeMilliseconds());
        var preview = new SoulWeaponSyncMirrorPreview(
            SyncMirrorVersion, SoulWeaponSourceCatalog.SourceSha256, SoulWeaponSourceCatalog.PolicySha256,
            id, expires, instanceId, sourceDefId, targetDefId, sourceFrag, targetFrag,
            bagFrags, ledgerFrags, Fingerprint(account, item));
        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(preview);
        var tokenBytes = payloadBytes.Concat(HMACSHA256.HashData(data.TicketSigningKey, payloadBytes)).ToArray();

        var body = new
        {
            feature = SyncMirrorFeature,
            open_level = SyncMirrorOpenLevel,
            soul_weapon_instance_id = instanceId.ToString(CultureInfo.InvariantCulture),
            source_definition_id = sourceDefId,
            target_definition_id = targetDefId,
            source_fragment_id = sourceFrag,
            target_fragment_id = targetFrag,
            bag_fragment_count = bagFrags,
            ledger_fragment_count = ledgerFrags,
            ledger_sync_note = SyncMirrorLedgerNote,
            ticket_item_id = SyncMirrorTicketItemId,
            ticket_cost = SyncMirrorTicketCost,
            ticket_owned = ticketOwned,
            diamond_cost = 0uL,
            affordable = ticketOwned >= SyncMirrorTicketCost,
            other_same_definition_count = otherSameCount,
            expires_at_ms = expires,
            preview_token = Convert.ToBase64String(tokenBytes)
        };
        return new GetFeatureViewResponse { ProjectionJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(body)) };
    }

    public ExecuteFeatureActionResponse SyncMirrorConfirm(ulong id, ExecuteFeatureActionRequest request, ReadOnlySpan<byte> wire)
    {
        _ = ParseSyncMirrorRequest(request, wire);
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
                if (previous.ReceiptFormat != SyncMirrorVersion || previous.RequestSha256 != hash)
                    throw Reject(ResultCode.RequestConflict, "魂兵整系同步镜像操作标识已用于不同请求。");
                var receipt = ReadReceipt(previous, id, 259);
                var originalFeature = ExecuteFeatureActionResponse.Parser.ParseFrom(receipt.Response);
                using var doc = JsonDocument.Parse(originalFeature.ResultJson.Memory);
                var root = doc.RootElement;
                var mirror = ConfirmSoulWeaponLifecycleResponse.Parser.ParseFrom(
                    Convert.FromBase64String(root.GetProperty("mirror_response_bytes").GetString()!));
                Reconcile(mirror.Mutation, world, true, mirror.Mutation.ItemStacks.Select(x => x.ItemId).ToArray());
                var current = Items(world).Select(x => x.SoulWeaponInstanceId).ToHashSet();
                foreach (var retired in Items(EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore))
                    .Concat(Items(EnterWorldResponse.Parser.ParseFrom(receipt.WorldAfter)))
                    .Select(x => x.SoulWeaponInstanceId).Distinct().Where(x => !current.Contains(x)))
                    if (!mirror.Mutation.RemovedSoulWeaponInstanceIds.Contains(retired))
                        mirror.Mutation.RemovedSoulWeaponInstanceIds.Add(retired);
                var replayOutcome = new SyncMirrorOutcome(
                    ulong.Parse(root.GetProperty("soul_weapon_instance_id").GetString()!, NumberStyles.None, CultureInfo.InvariantCulture),
                    root.GetProperty("source_definition_id").GetUInt32(),
                    root.GetProperty("target_definition_id").GetUInt32(),
                    root.GetProperty("source_fragment_id").GetUInt32(),
                    root.GetProperty("target_fragment_id").GetUInt32(),
                    root.GetProperty("converted_bag_fragments").GetUInt64(),
                    root.GetProperty("rewritten_ledger_fragments").GetUInt64(),
                    mirror);
                return BuildSyncMirrorResponse(replayOutcome, world, replayed: true);
            }

            var before = world.ToByteArray();
            var stateBefore = StateBytes(account.SoulWeaponState);
            var outcome = ApplySyncMirror(account, world, request, at, data.TicketSigningKey);
            Refresh(world);
            growth.ApplyFormation(world, partners, HeartMethodService.Context(account, at));
            Reconcile(outcome.MirrorResponse.Mutation, world, false,
                EnterWorldResponse.Parser.ParseFrom(before).Inventory.Baseline.Items.Select(x => x.ItemId));
            account.World = world.ToByteArray();

            var featureResponse = BuildSyncMirrorResponse(outcome, world, replayed: false);
            var receiptAfter = new SoulWeaponReceipt(
                SyncMirrorVersion, SoulWeaponSourceCatalog.SourceSha256, SoulWeaponSourceCatalog.PolicySha256,
                id, 259, request.ToByteArray(), featureResponse.ToByteArray(), before, account.World,
                stateBefore, StateBytes(account.SoulWeaponState), [], at.ToUnixTimeMilliseconds());
            var record = new OperationRecord
            {
                ReceiptFormat = SyncMirrorVersion,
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

    private static SyncMirrorOutcome ApplySyncMirror(
        AccountRecord account, EnterWorldResponse world, ExecuteFeatureActionRequest request,
        DateTimeOffset at, byte[] signingKey)
    {
        RequireSyncMirrorOpen(world);
        var (instanceId, targetDefId, previewToken) = ParseSyncMirrorRequest(request, []);
        var preview = ReadSyncMirrorPreview(previewToken, signingKey);
        if (preview.Version != SyncMirrorVersion ||
            preview.SourceSha256 != SoulWeaponSourceCatalog.SourceSha256 ||
            preview.PolicySha256 != SoulWeaponSourceCatalog.PolicySha256 ||
            preview.AccountId != account.AccountId ||
            preview.InstanceId != instanceId ||
            preview.TargetDefinitionId != targetDefId ||
            preview.ExpiresAtMs <= checked((ulong)at.ToUnixTimeMilliseconds()))
            throw Reject(ResultCode.SoulWeaponRuleChanged, "魂兵同步镜像预览账号、目标、规则或有效期已改变，请重新预览。");

        var item = Owned(world, instanceId);
        if (item.OwnerHeroInstanceId != 0)
            throw Reject(ResultCode.SoulWeaponWorn, "请先卸下所选魂兵。");
        if (!Catalog.ContainsDefinition(targetDefId) || item.SoulWeaponDefinitionId == targetDefId)
            throw Reject(ResultCode.SoulWeaponTargetInvalid, "镜像目标必须是另一种魂兵。");

        var sourceDefId = item.SoulWeaponDefinitionId;
        var sourceFrag = Fragment(sourceDefId);
        var targetFrag = Fragment(targetDefId);
        var bagFrags = Count(world, sourceFrag);
        var investment = Investment(account, instanceId);
        var ledgerFrags = LedgerFragmentTotal(investment);
        if (sourceDefId != preview.SourceDefinitionId ||
            sourceFrag != preview.SourceFragmentId ||
            targetFrag != preview.TargetFragmentId ||
            Fingerprint(account, item) != preview.WeaponFingerprint ||
            bagFrags != preview.BagFragmentCount ||
            ledgerFrags != preview.LedgerFragmentCount)
            throw Reject(ResultCode.SoulWeaponStateChanged, "魂兵、投入账本或背包对应碎片数量已在预览后改变，请重新预览。");

        if (!CanPay(world, 4, SyncMirrorTicketItemId, SyncMirrorTicketCost))
            throw Reject(ResultCode.SoulWeaponMaterialNotEnough, $"整系同步镜像需要镜像符({SyncMirrorTicketItemId})×{SyncMirrorTicketCost}。");

        Pay(world, 4, SyncMirrorTicketItemId, SyncMirrorTicketCost);
        item.SoulWeaponDefinitionId = targetDefId;
        StopSessions(account, item.SoulWeaponInstanceId);

        if (bagFrags > 0)
        {
            Pay(world, 4, sourceFrag, bagFrags);
            Add(world, 4, targetFrag, bagFrags);
        }

        var rewrittenLedger = RewriteInvestmentFragments(investment, targetFrag);
        var mirrorResponse = new ConfirmSoulWeaponLifecycleResponse { Mutation = new() };
        mirrorResponse.Costs.Add(new SoulWeaponRewardSummary
        {
            RewardType = 4,
            DefinitionId = SyncMirrorTicketItemId,
            Quantity = SyncMirrorTicketCost
        });
        return new SyncMirrorOutcome(
            instanceId, sourceDefId, targetDefId, sourceFrag, targetFrag,
            bagFrags, rewrittenLedger, mirrorResponse);
    }

    private static ExecuteFeatureActionResponse BuildSyncMirrorResponse(
        SyncMirrorOutcome outcome, EnterWorldResponse world, bool replayed)
    {
        var body = new
        {
            feature = SyncMirrorFeature,
            replayed,
            soul_weapon_instance_id = outcome.InstanceId.ToString(CultureInfo.InvariantCulture),
            source_definition_id = outcome.SourceDefinitionId,
            target_definition_id = outcome.TargetDefinitionId,
            source_fragment_id = outcome.SourceFragmentId,
            target_fragment_id = outcome.TargetFragmentId,
            converted_bag_fragments = outcome.ConvertedBagFragments,
            rewritten_ledger_fragments = outcome.RewrittenLedgerFragments,
            ledger_sync_note = SyncMirrorLedgerNote,
            ticket_item_id = SyncMirrorTicketItemId,
            ticket_cost = SyncMirrorTicketCost,
            diamond_cost = 0uL,
            mirror_response_bytes = Convert.ToBase64String(outcome.MirrorResponse.ToByteArray())
        };
        var response = new ExecuteFeatureActionResponse
        {
            ResultJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(body))
        };
        foreach (var itemId in new[] { SyncMirrorTicketItemId, outcome.SourceFragmentId, outcome.TargetFragmentId }.Distinct().Order())
            response.ItemStacks.Add(new ItemStack { ItemId = itemId, Quantity = Count(world, itemId) });
        response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(x => x.Clone()));
        return response;
    }

    private static void RequireSyncMirrorOpen(EnterWorldResponse world)
    {
        if (world.Profile.Baseline.Role.Level < SyncMirrorOpenLevel)
            throw Reject(ResultCode.SoulWeaponFeatureLocked, $"魂兵整系同步镜像需要角色{SyncMirrorOpenLevel}级。");
    }

    private static bool IsFragmentItem(uint itemId) => itemId is >= 53003 and <= 53006;

    private static ulong LedgerFragmentTotal(SoulWeaponInvestment investment) =>
        investment.Costs.Where(x => x.RewardType == 4 && IsFragmentItem(x.DefinitionId))
            .Aggregate(0uL, (sum, x) => checked(sum + x.Quantity));

    private static ulong RewriteInvestmentFragments(SoulWeaponInvestment investment, uint targetFragmentId)
    {
        ulong total = 0;
        var rewritten = new List<SoulWeaponPaidCost>(investment.Costs.Count);
        foreach (var cost in investment.Costs)
        {
            var isFrag = cost.RewardType == 4 && IsFragmentItem(cost.DefinitionId);
            var mapped = isFrag ? cost with { DefinitionId = targetFragmentId } : cost;
            if (isFrag) total = checked(total + cost.Quantity);
            var existingIndex = rewritten.FindIndex(x =>
                x.Kind == mapped.Kind && x.RewardType == mapped.RewardType && x.DefinitionId == mapped.DefinitionId);
            if (existingIndex < 0) rewritten.Add(mapped);
            else rewritten[existingIndex] = rewritten[existingIndex] with { Quantity = checked(rewritten[existingIndex].Quantity + mapped.Quantity) };
        }
        investment.Costs.Clear();
        investment.Costs.AddRange(rewritten);
        return total;
    }

    private static SoulWeaponSyncMirrorPreview ReadSyncMirrorPreview(string token, byte[] signingKey)
    {
        byte[] raw;
        try { raw = Convert.FromBase64String(token); }
        catch (FormatException) { throw Reject(ResultCode.SoulWeaponTargetInvalid, "魂兵同步镜像预览凭证编码无效。"); }
        if (raw.Length <= 32)
            throw Reject(ResultCode.SoulWeaponTargetInvalid, "魂兵同步镜像预览凭证长度无效。");
        var payload = raw.AsSpan(0, raw.Length - 32);
        var sig = raw.AsSpan(raw.Length - 32);
        if (!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(signingKey, payload), sig))
            throw Reject(ResultCode.SoulWeaponTargetInvalid, "魂兵同步镜像预览签名无效。");
        try
        {
            return JsonSerializer.Deserialize<SoulWeaponSyncMirrorPreview>(payload)
                ?? throw new JsonException("Null sync-mirror preview.");
        }
        catch (JsonException error)
        {
            throw Reject(ResultCode.SoulWeaponTargetInvalid, "魂兵同步镜像预览无效：" + error.Message);
        }
    }

    internal static (ulong InstanceId, uint TargetDefinitionId) ParseSyncMirrorPreviewRequest(
        GetFeatureViewRequest request, ReadOnlySpan<byte> wire)
    {
        var canonical = new GetFeatureViewRequest { Feature = SyncMirrorFeature, View = request.View };
        if (request.Feature != SyncMirrorFeature ||
            (!wire.IsEmpty && !wire.SequenceEqual(canonical.ToByteArray())) || !request.Equals(canonical))
            throw Reject(ResultCode.BadPayload, "魂兵同步镜像预览需要规范的特性键与视图参数。");
        var parts = request.View.Split('/');
        if (parts.Length != 3 || parts[0] != "preview" ||
            !ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var instanceId) ||
            instanceId == 0 || parts[1] != instanceId.ToString(CultureInfo.InvariantCulture) ||
            !uint.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var targetDefId) ||
            parts[2] != targetDefId.ToString(CultureInfo.InvariantCulture) ||
            !Catalog.ContainsDefinition(targetDefId))
            throw Reject(ResultCode.BadPayload, "魂兵同步镜像预览需要规范的 preview/<魂兵实例号>/<目标魂兵编号>。");
        return (instanceId, targetDefId);
    }

    internal static (ulong InstanceId, uint TargetDefinitionId, string PreviewToken) ParseSyncMirrorRequest(
        ExecuteFeatureActionRequest request, ReadOnlySpan<byte> wire)
    {
        var canonical = new ExecuteFeatureActionRequest
        {
            OperationId = request.OperationId,
            Feature = request.Feature,
            Action = request.Action,
            PayloadJson = request.PayloadJson
        };
        if (request.Feature != SyncMirrorFeature || request.Action != SyncMirrorAction || request.OperationId.Length != 16 ||
            (!wire.IsEmpty && !wire.SequenceEqual(canonical.ToByteArray())) || !request.Equals(canonical))
            throw Reject(ResultCode.BadPayload, "魂兵同步镜像请求需要规范的特性键、动作与16字节操作号。");
        try
        {
            using var doc = JsonDocument.Parse(request.PayloadJson.Memory);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new JsonException("Expected JSON object.");
            var names = root.EnumerateObject().Select(x => x.Name).ToArray();
            if (names.Length != 3 ||
                !names.Contains("soul_weapon_instance_id") ||
                !names.Contains("target_definition_id") ||
                !names.Contains("preview_token"))
                throw new JsonException("Expected soul_weapon_instance_id, target_definition_id and preview_token.");
            var idProp = root.GetProperty("soul_weapon_instance_id");
            var targetProp = root.GetProperty("target_definition_id");
            var tokenProp = root.GetProperty("preview_token");
            if (idProp.ValueKind != JsonValueKind.String ||
                targetProp.ValueKind != JsonValueKind.Number || !targetProp.TryGetUInt32(out var targetDefId) || !Catalog.ContainsDefinition(targetDefId) ||
                tokenProp.ValueKind != JsonValueKind.String)
                throw new JsonException("Invalid soul_weapon_instance_id, target_definition_id or preview_token.");
            var idText = idProp.GetString()!;
            if (!ulong.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out var instanceId) || instanceId == 0 ||
                idText != instanceId.ToString(CultureInfo.InvariantCulture))
                throw new JsonException("Expected positive canonical decimal soul_weapon_instance_id.");
            var token = tokenProp.GetString()!;
            if (string.IsNullOrEmpty(token))
                throw new JsonException("preview_token must be non-empty.");
            return (instanceId, targetDefId, token);
        }
        catch (JsonException error)
        {
            throw Reject(ResultCode.BadPayload, "魂兵同步镜像请求体无效：" + error.Message);
        }
    }
}
