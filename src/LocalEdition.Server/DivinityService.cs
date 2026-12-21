using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Divinity.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record DivinityAttemptContext(
    ulong AvailableExperienceBefore,
    ulong AvailableExperienceAfter,
    uint FailedAttemptsBefore,
    uint FailedAttemptsAfter,
    uint SuccessPercent,
    uint GuaranteeAttempts,
    int? Roll,
    bool Guaranteed,
    bool Succeeded);

public sealed record DivinityReceipt(string Version, string SourceSha256, ulong AccountId,
    byte[] Request, byte[] Response, byte[] WorldBefore, byte[] PartnerStateBefore, HeartMethodProgress? HeartMethodBefore = null, long HeartMethodAtSeconds = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SoulCoreCombatContext? SoulCoreBefore = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TitleCombatContext? TitleBefore = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DivinityAttemptContext? Attempt = null);

public sealed class DivinityService(LocalStore store, TimeProvider clock, HeroDevelopmentService heroes, HeroGrowth growth, Func<int, int>? draw = null)
{
    public const string CoreContextReceiptFormat = "divinity-v2-core-context";
    public const string ExtendedFeatureName = "divinity-extended-v1";
    private readonly Func<int, int> _draw = draw ?? RandomNumberGenerator.GetInt32;

    public static bool IsReceiptFormat(string? value) => value is DivinitySourceCatalog.Version or CoreContextReceiptFormat;
    internal static SoulCoreCombatContext? FrozenCoreContext(OperationRecord operation) => Read(operation).SoulCoreBefore;

    public GetFeatureViewResponse GetExtendedView(ulong accountId, GetFeatureViewRequest request)
    {
        if (request.Feature != ExtendedFeatureName)
            throw Reject(ResultCode.BadPayload, "Divinity extended view requires feature 'divinity-extended-v1'.");
        var data = store.ReadBusiness();
        var (account, world, hero, _, _) = heroes.ReadRole(data, accountId);
        var lit = world.Divinity.Baseline.LitNodeCount;
        object? nextNode = null;
        if (lit < DivinitySourceCatalog.MaxNodeLevel)
        {
            var nextLevel = lit + 1;
            var node = DivinitySourceCatalog.Node(nextLevel);
            var rule = DivinitySourceCatalog.NodeRule(nextLevel);
            nextNode = new
            {
                level = nextLevel,
                node_id = node.NodeId,
                constellation_id = node.ConstellationId,
                experience_cost = rule.ExperienceCost.ToString(CultureInfo.InvariantCulture),
                material_item_id = rule.MaterialItemId,
                material_quantity = rule.MaterialQuantity.ToString(CultureInfo.InvariantCulture),
                success_percent = rule.SuccessPercent,
                guarantee_attempts = rule.GuaranteeAttempts
            };
        }
        var payload = new
        {
            feature = ExtendedFeatureName,
            lit_node_count = lit,
            max_node_level = DivinitySourceCatalog.MaxNodeLevel,
            failed_attempts = account.DivinityFailedAttempts,
            available_experience = account.DivinityAvailableExperience.ToString(CultureInfo.InvariantCulture),
            offensive_aura = account.ProtagonistOffensiveAura,
            is_rainbow = DivinitySourceCatalog.IsRainbowProtagonistDefinition(hero.HeroDefinitionId),
            protagonist_definition_id = hero.HeroDefinitionId,
            material_item_id = DivinitySourceCatalog.ExtendedMaterialItemId,
            material_quantity = Quantity(world, DivinitySourceCatalog.ExtendedMaterialItemId).ToString(CultureInfo.InvariantCulture),
            next_node = nextNode
        };
        return new GetFeatureViewResponse
        {
            ProjectionJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(payload))
        };
    }

    public LightDivinityNodeResponse Light(ulong accountId, LightDivinityNodeRequest request)
    {
        if (request.OpId.Length != 16 || request.TargetLevel is < 1 or > DivinitySourceCatalog.MaxNodeLevel || request.ChoiceIndex > 4)
            throw Reject(ResultCode.BadPayload, $"Divinity requires an operation16, target 1..{DivinitySourceCatalog.MaxNodeLevel} and a source choice index.");
        var key = $"{accountId}/15/{Convert.ToHexString(request.OpId.Span)}";
        var hash = DivinitySourceCatalog.Hash(request.ToByteArray());
        return store.Commit(data =>
        {
            data.Operations.TryGetValue(key, out var committed);
            if (committed is not null && committed.RequestSha256 != hash)
                throw Reject(ResultCode.RequestConflict, "Divinity operation ID was committed with different node or reward parameters.");
            var (account, world, _, partners, _) = heroes.ReadRole(data, accountId);
            if (account.SoulCore is not null) FormationReceiptPolicy.RequireCurrent(data);
            DivinitySourceCatalog.ValidateWorld(world);
            if (committed is not null)
            {
                ValidateCommitted(committed, request.OpId, accountId);
                var receipt = Read(committed); ValidateSourceReceipt(receipt);
                var replay = LightDivinityNodeResponse.Parser.ParseFrom(receipt.Response);
                var (failed, guaranteed, attemptNum, attemptedLevel) = DivinityWireProtocol.ReadResponseExtension(replay);
                Reconcile(replay, world);
                replay.Divinity = DivinityWireProtocol.StampBaseline(replay.Divinity, account.DivinityFailedAttempts, account.DivinityAvailableExperience);
                replay = DivinityWireProtocol.StampResponse(replay, failed, guaranteed, attemptNum, attemptedLevel);
                replay.Replayed = true;
                return replay;
            }
            if (world.Profile.Baseline.Role.Level < growth.Divinity.MinimumPlayerLevel)
                throw Reject(ResultCode.DivinityLocked, "The original divinity entry requires player level13.");
            var current = world.Divinity.Baseline.LitNodeCount;
            if (current == DivinitySourceCatalog.MaxNodeLevel)
                throw Reject(ResultCode.DivinityMaxed, "All 130 divinity nodes are already lit.");
            if (request.TargetLevel != current + 1)
                throw Reject(ResultCode.RequestConflict, "Divinity must advance exactly the next unlit source node.");
            var node = DivinitySourceCatalog.Node(request.TargetLevel);
            var rule = DivinitySourceCatalog.NodeRule(request.TargetLevel);
            RequireChoice(node.Rewards.Count, request.ChoiceIndex);
            if (!rule.IsExtended)
            {
                if (Quantity(world, 40001) < node.FragmentCost)
                    throw Reject(ResultCode.DivinityFragmentNotEnough, "The next divinity node requires its exact owned source fragments.");
            }
            else
            {
                if (Quantity(world, rule.MaterialItemId) < rule.MaterialQuantity)
                    throw Reject(ResultCode.DivinityFragmentNotEnough, "主角突破精华不足。");
                if (account.DivinityAvailableExperience < rule.ExperienceCost)
                    throw Reject(ResultCode.ActivityResourceNotEnough, "主角可用经验不足，需要500万溢出经验。");
            }

            var heartMethodAt = clock.GetUtcNow();
            var heartMethods = HeartMethodService.Context(account, heartMethodAt);
            growth.ApplyFormation(world, partners, heartMethods);
            var before = world.ToByteArray(); var beforePartners = partners.ToByteArray();

            DivinityAttemptContext? attempt = null;
            LightDivinityNodeResponse response;
            if (!rule.IsExtended)
            {
                response = ApplyLegacy(world, partners, request, heartMethods);
            }
            else
            {
                var failedBefore = account.DivinityFailedAttempts;
                var expBefore = account.DivinityAvailableExperience;
                var attemptNumber = checked(failedBefore + 1u);
                var guaranteed = rule.GuaranteeAttempts > 0 && attemptNumber >= rule.GuaranteeAttempts;
                int? roll = null;
                bool succeeded;
                if (guaranteed)
                {
                    succeeded = true;
                }
                else
                {
                    var value = _draw(100);
                    if (value is < 0 or >= 100)
                        throw new InvalidDataException("Divinity probability sampler returned a value outside 0..99.");
                    roll = value;
                    succeeded = value < (int)rule.SuccessPercent;
                }
                var expAfter = checked(expBefore - rule.ExperienceCost);
                var failedAfter = succeeded ? 0u : attemptNumber;
                attempt = new DivinityAttemptContext(expBefore, expAfter, failedBefore, failedAfter,
                    rule.SuccessPercent, rule.GuaranteeAttempts, roll, guaranteed, succeeded);
                response = ApplyExtended(world, partners, request, heartMethods, attempt);
                account.DivinityAvailableExperience = expAfter;
                account.DivinityFailedAttempts = failedAfter;
            }

            var audit = new DivinityReceipt(DivinitySourceCatalog.Version, DivinitySourceCatalog.ManifestSha256,
                accountId, request.ToByteArray(), response.ToByteArray(), before, beforePartners,
                account.HeartMethods, heartMethodAt.ToUnixTimeSeconds(), SoulCoreService.CombatContext(account.SoulCore),
                heartMethods?.Title, attempt);
            var operation = new OperationRecord
            {
                ReceiptFormat = account.SoulCore is null ? DivinitySourceCatalog.Version : CoreContextReceiptFormat,
                DivinityRuleVersion = DivinitySourceCatalog.Version,
                DivinitySourceSha256 = DivinitySourceCatalog.ManifestSha256,
                RequestSha256 = hash,
                Response = JsonSerializer.SerializeToUtf8Bytes(audit),
                TitleContext = heartMethods?.Title,
                CommittedAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds()
            };
            ValidateCommitted(operation, request.OpId, accountId); ValidateSourceReceipt(audit);
            account.World = world.ToByteArray(); account.PartnerState = partners.ToByteArray();
            data.Operations.Add(key, operation);
            if (account.SoulCore is not null || heartMethods?.Title is not null)
                store.RegisterFinalReceipt(data, key, operation);

            if (!rule.IsExtended && (account.DivinityFailedAttempts != 0 || account.DivinityAvailableExperience != 0))
            {
                var wireResponse = response.Clone();
                wireResponse.Divinity = DivinityWireProtocol.StampBaseline(wireResponse.Divinity,
                    account.DivinityFailedAttempts, account.DivinityAvailableExperience);
                return wireResponse;
            }
            return response;
        });
    }

    private LightDivinityNodeResponse ApplyLegacy(EnterWorldResponse world, GetPartnerDevelopmentStateResponse partners,
        LightDivinityNodeRequest request, HeartMethodContext? heartMethods)
    {
        var node = DivinitySourceCatalog.Node(request.TargetLevel);
        var fragment = world.Inventory.Baseline.Items.Single(row => row.ItemId == 40001);
        fragment.Quantity -= node.FragmentCost;
        if (fragment.Quantity == 0) world.Inventory.Baseline.Items.Remove(fragment);
        var response = new LightDivinityNodeResponse();
        response.ItemPatches.Add(new ItemQuantityPatch { ItemId = 40001 });
        if (node.Rewards.Count != 0)
        {
            var reward = node.Rewards[node.Rewards.Count == 1 ? 0 : checked((int)request.ChoiceIndex - 1)];
            var item = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == reward.ItemId);
            if (item is null)
            {
                item = new DLHH.Protocol.Inventory.V1.ItemStack { ItemId = reward.ItemId };
                world.Inventory.Baseline.Items.Add(item);
            }
            item.Quantity = checked(item.Quantity + reward.Quantity);
            response.Reward = new DivinityRewardSummary { ItemId = reward.ItemId, Quantity = reward.Quantity };
            if (reward.ItemId != 40001) response.ItemPatches.Add(new ItemQuantityPatch { ItemId = reward.ItemId });
        }
        world.Divinity.Baseline.LitNodeCount = request.TargetLevel;
        world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Single(row => row.HeroInstanceId == 1).HeroDefinitionId =
            DivinitySourceCatalog.DefinitionFor(world.Profile.Baseline.Role.Sex, request.TargetLevel);
        growth.ApplyFormation(world, partners, heartMethods);
        Reconcile(response, world);
        return response;
    }

    private LightDivinityNodeResponse ApplyExtended(EnterWorldResponse world, GetPartnerDevelopmentStateResponse partners,
        LightDivinityNodeRequest request, HeartMethodContext? heartMethods, DivinityAttemptContext attempt)
    {
        var node = DivinitySourceCatalog.Node(request.TargetLevel);
        var rule = DivinitySourceCatalog.NodeRule(request.TargetLevel);
        var material = world.Inventory.Baseline.Items.Single(row => row.ItemId == rule.MaterialItemId);
        material.Quantity -= rule.MaterialQuantity;
        if (material.Quantity == 0) world.Inventory.Baseline.Items.Remove(material);
        var response = new LightDivinityNodeResponse();
        response.ItemPatches.Add(new ItemQuantityPatch { ItemId = rule.MaterialItemId });
        if (attempt.Succeeded)
        {
            if (node.Rewards.Count != 0)
            {
                var reward = node.Rewards[node.Rewards.Count == 1 ? 0 : checked((int)request.ChoiceIndex - 1)];
                var item = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == reward.ItemId);
                if (item is null)
                {
                    item = new DLHH.Protocol.Inventory.V1.ItemStack { ItemId = reward.ItemId };
                    world.Inventory.Baseline.Items.Add(item);
                }
                item.Quantity = checked(item.Quantity + reward.Quantity);
                response.Reward = new DivinityRewardSummary { ItemId = reward.ItemId, Quantity = reward.Quantity };
                if (reward.ItemId != rule.MaterialItemId) response.ItemPatches.Add(new ItemQuantityPatch { ItemId = reward.ItemId });
            }
            world.Divinity.Baseline.LitNodeCount = request.TargetLevel;
            world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Single(row => row.HeroInstanceId == 1).HeroDefinitionId =
                DivinitySourceCatalog.DefinitionFor(world.Profile.Baseline.Role.Sex, request.TargetLevel);
            growth.ApplyFormation(world, partners, heartMethods);
        }
        Reconcile(response, world);
        response.Divinity = DivinityWireProtocol.StampBaseline(response.Divinity,
            attempt.FailedAttemptsAfter, attempt.AvailableExperienceAfter);
        return DivinityWireProtocol.StampResponse(response,
            activationFailed: !attempt.Succeeded,
            guaranteed: attempt.Guaranteed,
            attemptNumber: checked(attempt.FailedAttemptsBefore + 1u),
            attemptedLevel: request.TargetLevel);
    }

    private static void Reconcile(LightDivinityNodeResponse response, EnterWorldResponse world)
    {
        response.Divinity = DivinityWireProtocol.StripBaselineExtension(world.Divinity.Baseline);
        response.AppliedLevel = response.Divinity.LitNodeCount;
        foreach (var patch in response.ItemPatches) patch.Quantity = Quantity(world, patch.ItemId);
        response.Formation = world.Formation.Baseline.Clone();
        response.Formation.Heroes.Add(world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Select(hero => hero.Clone()));
    }

    public void ValidateSourceReceipts(SaveData data)
    {
        ValidateState(data);
        foreach (var (key, operation) in data.Operations.Where(row => row.Key.Split('/')[1] == "15"))
        {
            var parts = key.Split('/'); ValidateCommitted(operation, ByteString.CopyFrom(Convert.FromHexString(parts[2])), ulong.Parse(parts[0]));
            ValidateSourceReceipt(Read(operation));
        }
        foreach (var account in data.Accounts.Where(account => account.World is not null))
            DivinitySourceCatalog.ValidateWorld(EnterWorldResponse.Parser.ParseFrom(account.World));
    }

    private void ValidateSourceReceipt(DivinityReceipt receipt)
    {
        var before = EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore);
        var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(receipt.PartnerStateBefore);
        var heartMethods = HeartMethodService.Context(receipt.HeartMethodBefore, DateTimeOffset.FromUnixTimeSeconds(receipt.HeartMethodAtSeconds), receipt.SoulCoreBefore, receipt.TitleBefore);
        growth.ApplyFormation(before, partners, heartMethods);
        if (!before.ToByteArray().SequenceEqual(receipt.WorldBefore))
            throw new InvalidDataException("Divinity frozen predecessor attributes are not the actual source-derived complete formation.");
        var request = LightDivinityNodeRequest.Parser.ParseFrom(receipt.Request);
        var expected = receipt.Attempt is null
            ? ApplyLegacy(before, partners, request, heartMethods)
            : ApplyExtended(before, partners, request, heartMethods, receipt.Attempt);
        if (!expected.ToByteArray().SequenceEqual(receipt.Response))
            throw new InvalidDataException("Divinity frozen authoritative formation/reward differs from exact source execution.");
    }

    public static void ValidateState(SaveData data)
    {
        foreach (var account in data.Accounts.Where(account => account.World is not null))
        {
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            DivinitySourceCatalog.ValidateWorld(world);
            var protagonist = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Single(row => row.HeroInstanceId == 1);
            var rawOffensive = DivinityWireProtocol.ReadRawOffensiveAura(protagonist);
            if (account.ProtagonistOffensiveAura != rawOffensive ||
                account.ProtagonistOffensiveAura && !DivinitySourceCatalog.IsRainbowProtagonistDefinition(protagonist.HeroDefinitionId))
                throw new InvalidDataException("Saved protagonist aura flag disagrees with hero 1 rainbow identity.");

            var lit = world.Divinity.Baseline.LitNodeCount;
            var prefix = $"{account.AccountId}/15/";
            var succeededLevels = new List<uint>();
            var failedAttemptsByLevel = new Dictionary<uint, List<uint>>();
            var succeededAttemptByLevel = new Dictionary<uint, uint>();

            foreach (var row in data.Operations.Where(r => r.Key.StartsWith(prefix, StringComparison.Ordinal)))
            {
                var receipt = Read(row.Value);
                var req = LightDivinityNodeRequest.Parser.ParseFrom(receipt.Request);
                var res = LightDivinityNodeResponse.Parser.ParseFrom(receipt.Response);
                var (failed, _, attemptNum, _) = DivinityWireProtocol.ReadResponseExtension(res);
                if (failed)
                {
                    if (req.TargetLevel <= DivinitySourceCatalog.LegacyMaxNodeLevel)
                        throw new InvalidDataException("Legacy divinity nodes 1..80 cannot record failed attempts.");
                    if (!failedAttemptsByLevel.TryGetValue(req.TargetLevel, out var list))
                        failedAttemptsByLevel.Add(req.TargetLevel, list = []);
                    list.Add(attemptNum);
                }
                else
                {
                    succeededLevels.Add(req.TargetLevel);
                    if (req.TargetLevel > DivinitySourceCatalog.LegacyMaxNodeLevel)
                        succeededAttemptByLevel[req.TargetLevel] = attemptNum;
                }
            }

            succeededLevels.Sort();
            if (!succeededLevels.SequenceEqual(Enumerable.Range(1, checked((int)lit)).Select(value => (uint)value)))
                throw new InvalidDataException("Saved divinity progress lacks the complete unique real paid operation history from its first source node.");

            foreach (var (level, attempts) in failedAttemptsByLevel)
            {
                if (level > Math.Min(lit + 1, DivinitySourceCatalog.MaxNodeLevel))
                    throw new InvalidDataException($"Saved divinity failed attempts exist beyond current cursor at node {level}.");
                attempts.Sort();
                if (!attempts.SequenceEqual(Enumerable.Range(1, attempts.Count).Select(v => (uint)v)))
                    throw new InvalidDataException($"Saved divinity failed attempts for node {level} are non-consecutive.");
                var rule = DivinitySourceCatalog.NodeRule(level);
                if (rule.GuaranteeAttempts > 0 && attempts.Count >= rule.GuaranteeAttempts)
                    throw new InvalidDataException($"Saved divinity failed attempts for node {level} reached or exceeded guarantee threshold.");
            }

            for (uint level = DivinitySourceCatalog.LegacyMaxNodeLevel + 1; level <= lit; level++)
            {
                var failCount = failedAttemptsByLevel.TryGetValue(level, out var list) ? (uint)list.Count : 0u;
                if (!succeededAttemptByLevel.TryGetValue(level, out var winAttempt) || winAttempt != failCount + 1)
                    throw new InvalidDataException($"Saved divinity succeeded attempt number at node {level} disagrees with recorded failures.");
            }

            if (lit < DivinitySourceCatalog.LegacyMaxNodeLevel || lit == DivinitySourceCatalog.MaxNodeLevel)
            {
                if (account.DivinityFailedAttempts != 0 || failedAttemptsByLevel.ContainsKey(lit + 1))
                    throw new InvalidDataException("Saved divinity failure counter must be zero outside extended nodes 81..130.");
            }
            else
            {
                var pendingFails = failedAttemptsByLevel.TryGetValue(lit + 1, out var list) ? (uint)list.Count : 0u;
                if (account.DivinityFailedAttempts != pendingFails)
                    throw new InvalidDataException("Saved divinity failure counter disagrees with committed failed attempt receipts.");
            }
        }
    }

    public static void ValidateOperationSource(OperationRecord operation, ushort command)
    {
        var marked = operation.DivinityRuleVersion is not null || operation.DivinitySourceSha256 is not null ||
            IsReceiptFormat(operation.ReceiptFormat);
        if (command == 15 && (!DivinitySourceCatalog.IsSupportedVersion(operation.DivinityRuleVersion) ||
            !DivinitySourceCatalog.IsSupportedManifestSha256(operation.DivinitySourceSha256) || !IsReceiptFormat(operation.ReceiptFormat)) ||
            command != 15 && marked)
            throw new InvalidDataException("Divinity command/source/receipt provenance must be a complete matching command15 pair.");
    }

    public static void ValidateCommitted(OperationRecord operation, ByteString operationId, ulong accountId = 0)
    {
        ValidateOperationSource(operation, 15);
        var receipt = Read(operation);
        if (operation.ReceiptFormat == CoreContextReceiptFormat ? receipt.SoulCoreBefore is null : receipt.SoulCoreBefore is not null)
            throw new InvalidDataException("Divinity source Core context is missing on the new format or attached to a legacy format.");
        if (receipt.SoulCoreBefore is { } core && !SoulCoreCatalog.IsAcceptedSource(core.Version, core.SourceSha256))
            throw new InvalidDataException("Divinity frozen Core context lacks the exact source version and manifest.");
        if (!DivinitySourceCatalog.IsSupportedVersion(receipt.Version) ||
            !DivinitySourceCatalog.IsSupportedManifestSha256(receipt.SourceSha256) ||
            operation.DivinitySourceSha256 != receipt.SourceSha256 ||
            receipt.AccountId == 0 || accountId != 0 && receipt.AccountId != accountId ||
            receipt.Request is not { Length: > 0 } || receipt.Response is not { Length: > 0 } ||
            receipt.WorldBefore is not { Length: > 0 } || receipt.PartnerStateBefore is not { Length: > 0 } ||
            operation.RequestSha256 != DivinitySourceCatalog.Hash(receipt.Request))
            throw new InvalidDataException("Divinity frozen receipt identity, source or actual input evidence is incomplete.");

        var request = LightDivinityNodeRequest.Parser.ParseFrom(receipt.Request);
        var response = LightDivinityNodeResponse.Parser.ParseFrom(receipt.Response);
        var world = EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore);
        DivinitySourceCatalog.ValidateWorld(world);
        if (!request.OpId.Equals(operationId) || request.OpId.Length != 16 ||
            request.TargetLevel != world.Divinity.Baseline.LitNodeCount + 1 ||
            request.TargetLevel > DivinitySourceCatalog.MaxNodeLevel ||
            world.Profile.Baseline.Role.PlayerId != receipt.AccountId || world.Profile.Baseline.Role.Level < 13 ||
            response.Replayed || response.Divinity is null)
            throw new InvalidDataException("Divinity frozen request, actual predecessor and applied cursor disagree.");

        var node = DivinitySourceCatalog.Node(request.TargetLevel);
        var rule = DivinitySourceCatalog.NodeRule(request.TargetLevel);
        if (request.ChoiceIndex > 4 || node.Rewards.Count <= 1 && request.ChoiceIndex != 0 ||
            node.Rewards.Count > 1 && (request.ChoiceIndex == 0 || request.ChoiceIndex > node.Rewards.Count))
            throw new InvalidDataException("Divinity receipt omitted or invented an original presenter reward choice.");

        var (activationFailed, guaranteed, attemptNumber, attemptedLevel) = DivinityWireProtocol.ReadResponseExtension(response);
        var balances = world.Inventory.Baseline.Items.ToDictionary(row => row.ItemId, row => row.Quantity);
        Dictionary<uint, ulong> expected;
        uint expectedLitAfter;

        if (!rule.IsExtended)
        {
            if (receipt.Attempt is not null || activationFailed || guaranteed || attemptNumber != 0 || attemptedLevel != 0)
                throw new InvalidDataException("Legacy divinity nodes 1..80 cannot carry extended attempt metadata.");
            expectedLitAfter = request.TargetLevel;
            if (response.Divinity.LitNodeCount != expectedLitAfter || response.AppliedLevel != expectedLitAfter)
                throw new InvalidDataException("Legacy divinity receipt cursor disagrees with target level.");
            if (balances.GetValueOrDefault(40001u) < node.FragmentCost)
                throw new InvalidDataException("Divinity receipt lacks its actual source fragment cost.");
            expected = new Dictionary<uint, ulong> { [40001] = balances[40001] - node.FragmentCost };
            if (node.Rewards.Count == 0)
            {
                if (response.Reward is not null) throw new InvalidDataException("Divinity source node has no item reward.");
            }
            else
            {
                var reward = node.Rewards[node.Rewards.Count == 1 ? 0 : checked((int)request.ChoiceIndex - 1)];
                if (response.Reward?.ItemId != reward.ItemId || response.Reward.Quantity != reward.Quantity)
                    throw new InvalidDataException("Divinity frozen reward is not the exact selected source identity and quantity.");
                expected[reward.ItemId] = checked(balances.GetValueOrDefault(reward.ItemId) + reward.Quantity);
            }
        }
        else
        {
            if (receipt.SourceSha256 != DivinitySourceCatalog.ManifestSha256 || receipt.Attempt is not { } attempt)
                throw new InvalidDataException("Extended divinity nodes 81..130 require v2 manifest provenance and attempt audit.");
            var expectedAttemptNumber = checked(attempt.FailedAttemptsBefore + 1u);
            var expectedGuaranteed = rule.GuaranteeAttempts > 0 && expectedAttemptNumber >= rule.GuaranteeAttempts;
            var rollValid = expectedGuaranteed
                ? attempt.Roll is null && attempt.Succeeded
                : attempt.Roll is >= 0 and < 100 && attempt.Succeeded == (attempt.Roll.Value < (int)rule.SuccessPercent);
            if (attempt.AvailableExperienceBefore < rule.ExperienceCost ||
                attempt.AvailableExperienceAfter != attempt.AvailableExperienceBefore - rule.ExperienceCost ||
                attempt.SuccessPercent != rule.SuccessPercent ||
                attempt.GuaranteeAttempts != rule.GuaranteeAttempts ||
                attempt.Guaranteed != expectedGuaranteed ||
                !rollValid ||
                attempt.FailedAttemptsAfter != (attempt.Succeeded ? 0u : expectedAttemptNumber))
                throw new InvalidDataException("Extended divinity attempt audit violates calibrated experience, probability or guarantee rules.");
            if (activationFailed != !attempt.Succeeded || guaranteed != attempt.Guaranteed ||
                attemptNumber != expectedAttemptNumber || attemptedLevel != request.TargetLevel)
                throw new InvalidDataException("Extended divinity response wire extension disagrees with attempt audit.");
            var (wireFailed, wireExp) = DivinityWireProtocol.ReadBaselineExtension(response.Divinity);
            if (wireFailed != attempt.FailedAttemptsAfter || wireExp != attempt.AvailableExperienceAfter)
                throw new InvalidDataException("Extended divinity baseline extension disagrees with attempt audit.");
            expectedLitAfter = attempt.Succeeded ? request.TargetLevel : request.TargetLevel - 1;
            if (response.Divinity.LitNodeCount != expectedLitAfter || response.AppliedLevel != expectedLitAfter)
                throw new InvalidDataException("Extended divinity response cursor disagrees with attempt outcome.");
            if (balances.GetValueOrDefault(rule.MaterialItemId) < rule.MaterialQuantity)
                throw new InvalidDataException("Extended divinity receipt lacks its actual 40734 material cost.");
            expected = new Dictionary<uint, ulong> { [rule.MaterialItemId] = balances[rule.MaterialItemId] - rule.MaterialQuantity };
            if (!attempt.Succeeded || node.Rewards.Count == 0)
            {
                if (response.Reward is not null) throw new InvalidDataException("Failed or non-reward extended divinity attempt cannot carry a reward.");
            }
            else
            {
                var reward = node.Rewards[node.Rewards.Count == 1 ? 0 : checked((int)request.ChoiceIndex - 1)];
                if (response.Reward?.ItemId != reward.ItemId || response.Reward.Quantity != reward.Quantity)
                    throw new InvalidDataException("Extended divinity frozen reward disagrees with source node.");
                expected[reward.ItemId] = checked(balances.GetValueOrDefault(reward.ItemId) + reward.Quantity);
            }
        }

        if (response.ItemPatches.Count != expected.Count || response.ItemPatches.Select(row => row.ItemId).Distinct().Count() != expected.Count ||
            response.ItemPatches.Any(row => !expected.TryGetValue(row.ItemId, out var quantity) || quantity != row.Quantity))
            throw new InvalidDataException("Divinity frozen item patches do not prove exact source costs and rewards including absolute zero.");
        var protagonist = response.Formation?.Heroes.SingleOrDefault(row => row.HeroInstanceId == 1);
        if (protagonist is null || protagonist.HeroDefinitionId != DivinitySourceCatalog.DefinitionFor(world.Profile.Baseline.Role.Sex, expectedLitAfter))
            throw new InvalidDataException("Divinity frozen protagonist did not adopt its exact source milestone definition.");
        HeroDevelopmentService.ValidateFormationReceipt(response.Formation!, protagonist);
        var beforeHeroes = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToDictionary(row => row.HeroInstanceId);
        if (response.Formation!.Heroes.Count != beforeHeroes.Count || response.Formation.Heroes.Any(row => !beforeHeroes.ContainsKey(row.HeroInstanceId)))
            throw new InvalidDataException("Divinity must preserve the complete owned hero identity set.");
        _ = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(receipt.PartnerStateBefore);
    }

    private static DivinityReceipt Read(OperationRecord operation) =>
        JsonSerializer.Deserialize<DivinityReceipt>(operation.Response) ?? throw new InvalidDataException("Divinity receipt JSON is null.");
    private static ulong Quantity(EnterWorldResponse world, uint id) =>
        world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == id)?.Quantity ?? 0;
    private static void RequireChoice(int count, uint choice)
    {
        if (count <= 1 && choice != 0 || count > 1 && (choice == 0 || choice > count))
            throw Reject(ResultCode.DivinityChoiceRequired, "Original divinity presenter requires0 for fixed/no reward and one-based1..N for selectable rewards.");
    }
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
