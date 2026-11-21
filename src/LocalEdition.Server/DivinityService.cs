using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Divinity.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record DivinityReceipt(string Version, string SourceSha256, ulong AccountId,
    byte[] Request, byte[] Response, byte[] WorldBefore, byte[] PartnerStateBefore, HeartMethodProgress? HeartMethodBefore = null, long HeartMethodAtSeconds = 0,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] SoulCoreCombatContext? SoulCoreBefore=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]TitleCombatContext? TitleBefore=null);

public sealed class DivinityService(LocalStore store, TimeProvider clock, HeroDevelopmentService heroes, HeroGrowth growth)
{
    public const string CoreContextReceiptFormat="divinity-v2-core-context";
    public static bool IsReceiptFormat(string? value)=>value is DivinitySourceCatalog.Version or CoreContextReceiptFormat;
    internal static SoulCoreCombatContext? FrozenCoreContext(OperationRecord operation)=>Read(operation).SoulCoreBefore;
    public LightDivinityNodeResponse Light(ulong accountId, LightDivinityNodeRequest request)
    {
        if (request.OpId.Length != 16 || request.TargetLevel is < 1 or > 80 || request.ChoiceIndex > 4)
            throw Reject(ResultCode.BadPayload, "Divinity requires an operation16, target1..80 and a source choice index.");
        var key = $"{accountId}/15/{Convert.ToHexString(request.OpId.Span)}";
        var hash = DivinitySourceCatalog.Hash(request.ToByteArray());
        return store.Commit(data =>
        {
            data.Operations.TryGetValue(key, out var committed);
            if (committed is not null && committed.RequestSha256 != hash)
                throw Reject(ResultCode.RequestConflict, "Divinity operation ID was committed with different node or reward parameters.");
            var (account, world, _, partners, _) = heroes.ReadRole(data, accountId);
            if(account.SoulCore is not null)FormationReceiptPolicy.RequireCurrent(data);
            DivinitySourceCatalog.ValidateWorld(world);
            if (committed is not null)
            {
                ValidateCommitted(committed, request.OpId, accountId);
                var receipt = Read(committed); ValidateSourceReceipt(receipt);
                var replay = LightDivinityNodeResponse.Parser.ParseFrom(receipt.Response);
                Reconcile(replay, world); replay.Replayed = true;
                return replay;
            }
            if (world.Profile.Baseline.Role.Level < growth.Divinity.MinimumPlayerLevel)
                throw Reject(ResultCode.DivinityLocked, "The original divinity entry requires player level13.");
            var current = world.Divinity.Baseline.LitNodeCount;
            if (current == 80) throw Reject(ResultCode.DivinityMaxed, "All eighty original divinity nodes are already lit.");
            if (request.TargetLevel != current + 1)
                throw Reject(ResultCode.RequestConflict, "Divinity must advance exactly the next unlit source node.");
            var node = DivinitySourceCatalog.Node(request.TargetLevel);
            RequireChoice(node.Rewards.Count, request.ChoiceIndex);
            if (Quantity(world, 40001) < node.FragmentCost)
                throw Reject(ResultCode.DivinityFragmentNotEnough, "The next divinity node requires its exact owned source fragments.");
            var heartMethodAt = clock.GetUtcNow();
            var heartMethods = HeartMethodService.Context(account, heartMethodAt);
            growth.ApplyFormation(world, partners, heartMethods);
            var before = world.ToByteArray(); var beforePartners = partners.ToByteArray();
            var response = Apply(world, partners, request, heartMethods);
            var audit = new DivinityReceipt(DivinitySourceCatalog.Version, DivinitySourceCatalog.ManifestSha256,
                accountId, request.ToByteArray(), response.ToByteArray(), before, beforePartners, account.HeartMethods, heartMethodAt.ToUnixTimeSeconds(),SoulCoreService.CombatContext(account.SoulCore),heartMethods?.Title);
            var operation = new OperationRecord
            {
                ReceiptFormat = account.SoulCore is null?DivinitySourceCatalog.Version:CoreContextReceiptFormat, DivinityRuleVersion = DivinitySourceCatalog.Version,
                DivinitySourceSha256 = DivinitySourceCatalog.ManifestSha256, RequestSha256 = hash,
                Response = JsonSerializer.SerializeToUtf8Bytes(audit), TitleContext=heartMethods?.Title, CommittedAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds()
            };
            ValidateCommitted(operation, request.OpId, accountId); ValidateSourceReceipt(audit);
            account.World = world.ToByteArray(); account.PartnerState = partners.ToByteArray();
            data.Operations.Add(key, operation);
            if(account.SoulCore is not null||heartMethods?.Title is not null)FormationReceiptPolicy.AddCurrent(data,key,operation);
            return response;
        });
    }

    private LightDivinityNodeResponse Apply(EnterWorldResponse world, GetPartnerDevelopmentStateResponse partners,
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

    private static void Reconcile(LightDivinityNodeResponse response, EnterWorldResponse world)
    {
        response.Divinity = world.Divinity.Baseline.Clone(); response.AppliedLevel = response.Divinity.LitNodeCount;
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
        var heartMethods = HeartMethodService.Context(receipt.HeartMethodBefore, DateTimeOffset.FromUnixTimeSeconds(receipt.HeartMethodAtSeconds),receipt.SoulCoreBefore,receipt.TitleBefore);
        growth.ApplyFormation(before, partners, heartMethods);
        if (!before.ToByteArray().SequenceEqual(receipt.WorldBefore))
            throw new InvalidDataException("Divinity frozen predecessor attributes are not the actual source-derived complete formation.");
        var expected = Apply(before, partners, LightDivinityNodeRequest.Parser.ParseFrom(receipt.Request), heartMethods);
        if (!expected.ToByteArray().SequenceEqual(receipt.Response))
            throw new InvalidDataException("Divinity frozen authoritative formation/reward differs from exact source execution.");
    }

    public static void ValidateState(SaveData data)
    {
        foreach (var account in data.Accounts.Where(account => account.World is not null))
        {
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            DivinitySourceCatalog.ValidateWorld(world);
            var prefix = $"{account.AccountId}/15/";
            var levels = data.Operations.Where(row => row.Key.StartsWith(prefix, StringComparison.Ordinal))
                .Select(row => LightDivinityNodeRequest.Parser.ParseFrom(Read(row.Value).Request).TargetLevel).Order().ToArray();
            if (!levels.SequenceEqual(Enumerable.Range(1, checked((int)world.Divinity.Baseline.LitNodeCount)).Select(value => (uint)value)))
                throw new InvalidDataException("Saved divinity progress lacks the complete unique real paid operation history from its first source node.");
        }
    }

    public static void ValidateOperationSource(OperationRecord operation, ushort command)
    {
        var marked = operation.DivinityRuleVersion is not null || operation.DivinitySourceSha256 is not null ||
            IsReceiptFormat(operation.ReceiptFormat);
        if (command == 15 && (operation.DivinityRuleVersion != DivinitySourceCatalog.Version ||
            operation.DivinitySourceSha256 != DivinitySourceCatalog.ManifestSha256 || !IsReceiptFormat(operation.ReceiptFormat)) ||
            command != 15 && marked)
            throw new InvalidDataException("Divinity command/source/receipt provenance must be a complete matching command15 pair.");
    }

    public static void ValidateCommitted(OperationRecord operation, ByteString operationId, ulong accountId = 0)
    {
        ValidateOperationSource(operation, 15);
        var receipt = Read(operation);
        if(operation.ReceiptFormat==CoreContextReceiptFormat?receipt.SoulCoreBefore is null:receipt.SoulCoreBefore is not null)
            throw new InvalidDataException("Divinity source Core context is missing on the new format or attached to a legacy format.");
        if(receipt.SoulCoreBefore is { } core && (core.Version!=SoulCoreCatalog.Version||core.SourceSha256!=SoulCoreCatalog.SourceSha256))
            throw new InvalidDataException("Divinity frozen Core context lacks the exact source version and manifest.");
        if (receipt.Version != DivinitySourceCatalog.Version || receipt.SourceSha256 != DivinitySourceCatalog.ManifestSha256 ||
            receipt.AccountId == 0 || accountId != 0 && receipt.AccountId != accountId ||
            receipt.Request is not { Length: > 0 } || receipt.Response is not { Length: > 0 } ||
            receipt.WorldBefore is not { Length: > 0 } || receipt.PartnerStateBefore is not { Length: > 0 } ||
            operation.RequestSha256 != DivinitySourceCatalog.Hash(receipt.Request))
            throw new InvalidDataException("Divinity frozen receipt identity, source or actual input evidence is incomplete.");
        var request = LightDivinityNodeRequest.Parser.ParseFrom(receipt.Request);
        var response = LightDivinityNodeResponse.Parser.ParseFrom(receipt.Response);
        var world = EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore);
        DivinitySourceCatalog.ValidateWorld(world);
        if (!request.OpId.Equals(operationId) || request.OpId.Length != 16 || request.TargetLevel != world.Divinity.Baseline.LitNodeCount + 1 ||
            request.TargetLevel > 80 || world.Profile.Baseline.Role.PlayerId != receipt.AccountId || world.Profile.Baseline.Role.Level < 13 ||
            response.Replayed || response.Divinity?.LitNodeCount != request.TargetLevel || response.AppliedLevel != request.TargetLevel)
            throw new InvalidDataException("Divinity frozen request, actual predecessor and applied cursor disagree.");
        var node = DivinitySourceCatalog.Node(request.TargetLevel);
        if (request.ChoiceIndex > 4 || node.Rewards.Count <= 1 && request.ChoiceIndex != 0 ||
            node.Rewards.Count > 1 && (request.ChoiceIndex == 0 || request.ChoiceIndex > node.Rewards.Count))
            throw new InvalidDataException("Divinity receipt omitted or invented an original presenter reward choice.");
        var balances = world.Inventory.Baseline.Items.ToDictionary(row => row.ItemId, row => row.Quantity);
        if (balances.GetValueOrDefault(40001u) < node.FragmentCost)
            throw new InvalidDataException("Divinity receipt lacks its actual source fragment cost.");
        var expected = new Dictionary<uint, ulong> { [40001] = balances[40001] - node.FragmentCost };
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
        if (response.ItemPatches.Count != expected.Count || response.ItemPatches.Select(row => row.ItemId).Distinct().Count() != expected.Count ||
            response.ItemPatches.Any(row => !expected.TryGetValue(row.ItemId, out var quantity) || quantity != row.Quantity))
            throw new InvalidDataException("Divinity frozen item patches do not prove exact source costs and rewards including absolute zero.");
        var protagonist = response.Formation?.Heroes.SingleOrDefault(row => row.HeroInstanceId == 1);
        if (protagonist is null || protagonist.HeroDefinitionId != DivinitySourceCatalog.DefinitionFor(world.Profile.Baseline.Role.Sex, request.TargetLevel))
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
