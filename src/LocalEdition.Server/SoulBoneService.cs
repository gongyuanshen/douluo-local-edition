using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.SoulBone.V1;
using DLHH.Protocol.World.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SoulBoneService(LocalStore store, TimeProvider clock, HeroDevelopmentService heroes, HeroGrowth growth)
{
    private SoulBoneCatalog Catalog => growth.SoulBones;

    public ChangeSoulBoneLoadoutResponse ChangeLoadout(ulong accountId, ChangeSoulBoneLoadoutRequest request)
    {
        Operation(request.OperationId);
        if (request.SoulBoneInstanceId == 0 || request.HeroInstanceId == 0 || request.Slot is not (SoulBoneSlot.Attack or SoulBoneSlot.Defense) ||
            request.Operation is not (SoulBoneLoadoutOperation.Equip or SoulBoneLoadoutOperation.Unequip))
            throw Reject(ResultCode.BadPayload, "Soul-bone loadout requires an owned target, hero, slot and explicit operation.");
        return store.Commit(data =>
        {
            var (account, world, _, partners, _) = heroes.ReadRole(data, accountId, request.HeroInstanceId);
            var key = Key(accountId, 41, request.OperationId);
            if (Replay(data, key, request, request.OperationId, world, ChangeSoulBoneLoadoutResponse.Parser, value => value.Mutation, out var replay)) return replay;
            var target = RequireBone(world, request.SoulBoneInstanceId);
            if (target.Kind != SoulBoneKind.Equippable || target.Slot != request.Slot)
                throw Reject(ResultCode.SoulBoneSlotMismatch, "The source soul-bone does not fit this slot.");
            var mutation = new SoulBoneMutation();
            if (request.Operation == SoulBoneLoadoutOperation.Equip)
            {
                if (target.OwnerHeroInstanceId != 0) throw Reject(ResultCode.SoulBoneWorn, "Unequip this soul-bone before assigning it again.");
                var previous = Bones(world).SingleOrDefault(item => item.OwnerHeroInstanceId == request.HeroInstanceId && item.Slot == request.Slot);
                if (previous is not null) { previous.OwnerHeroInstanceId = 0; mutation.SoulBoneUpserts.Add(previous); }
                target.OwnerHeroInstanceId = request.HeroInstanceId;
            }
            else
            {
                if (target.OwnerHeroInstanceId != request.HeroInstanceId) throw Reject(ResultCode.SoulBoneSlotMismatch, "This hero does not wear the requested soul-bone.");
                target.OwnerHeroInstanceId = 0;
            }
            mutation.SoulBoneUpserts.Add(target);
            Finish(account, world, partners, mutation);
            return Save(data, key, 41, request, new ChangeSoulBoneLoadoutResponse { Mutation = mutation });
        });
    }

    public ComposeSoulBoneResponse Compose(ulong accountId, ComposeSoulBoneRequest request)
    {
        Operation(request.OperationId);
        if (request.ComposeCount == 0 || !Catalog.ComposeRules.TryGetValue(request.SoulBoneDefinitionId, out var rule))
            throw Reject(ResultCode.BadPayload, "Soul-bone composition requires a complete source recipe and a positive count.");
        return store.Commit(data =>
        {
            var (account, world, _, partners, _) = heroes.ReadRole(data, accountId);
            var key = Key(accountId, 42, request.OperationId);
            if (Replay(data, key, request, request.OperationId, world, ComposeSoulBoneResponse.Parser, value => value.Mutation, out var replay)) return replay;
            DailyTaskService.EnsureDay(account, world, clock.GetUtcNow());
            var mutation = new SoulBoneMutation();
            foreach (var fragment in rule.FragmentItemIds) SpendItem(world, mutation, fragment, request.ComposeCount);
            var composed = InventoryRewards.GrantSoulBones(account, world, Catalog, request.SoulBoneDefinitionId, request.ComposeCount);
            mutation.SoulBoneUpserts.Add(composed);
            SoulBoneRobService.RecordCompose(data, account, world, Catalog.Source, request.SoulBoneDefinitionId, request.ComposeCount);
            Finish(account, world, partners, mutation);
            DailyTaskService.Record(account, DailyTaskService.SoulBoneComposeCounter, checked((ulong)composed.Length));
            var response = Save(data, key, 42, request, new ComposeSoulBoneResponse { Mutation = mutation });
            data.Operations[key].TaskRuleVersion = TaskCatalog.Version;
            data.Operations[key].TaskSourceSha256 = TaskCatalog.ManifestSha256;
            return response;
        });
    }

    private void Finish(AccountRecord account, EnterWorldResponse world, GetPartnerDevelopmentStateResponse partners, SoulBoneMutation mutation)
    {
        foreach (var item in mutation.SoulBoneUpserts)
        {
            Catalog.Apply(item);
            account.SoulBoneInvestments![item.SoulBoneInstanceId].CurrentGrowthSha256 = GrowthHash(item);
        }
        ValidateInvestments(account, world, Catalog);
        growth.ApplyFormation(world, partners, HeartMethodService.Context(account, clock.GetUtcNow()));
        Reconcile(mutation, world);
        account.World = world.ToByteArray();
    }

    private static void Reconcile(SoulBoneMutation mutation, EnterWorldResponse world)
    {
        // The original command client requires this shared absolute cursor for every soul-bone mutation.
        mutation.RobState = world.SoulBones.Single(block => block.RobState is not null).RobState.Clone();
        mutation.Achievements.Clear();
        mutation.Achievements.Add(world.SoulBones.Single(block => block.RobState is not null).Achievements.Select(row => row.Clone()));
        var current = Bones(world).ToDictionary(item => item.SoulBoneInstanceId);
        var ids = mutation.SoulBoneUpserts.Select(item => item.SoulBoneInstanceId).ToArray();
        mutation.SoulBoneUpserts.Clear();
        mutation.SoulBoneUpserts.Add(ids.Select(id => current[id].Clone()));
        var removed = mutation.RemovedSoulBoneInstanceIds.Where(id => !current.ContainsKey(id)).ToArray();
        mutation.RemovedSoulBoneInstanceIds.Clear(); mutation.RemovedSoulBoneInstanceIds.Add(removed);
        foreach (var stack in mutation.ItemStacks) stack.Quantity = ItemCount(world, stack.ItemId);
        mutation.CurrencyBalances.Clear(); mutation.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(row => row.Clone()));
        mutation.AffectedHeroes.Clear(); mutation.AffectedHeroes.Add(world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Select(hero => hero.Clone()));
        mutation.FormationCombatPower = world.Formation.Baseline.CombatPower;
    }

    private T Save<T>(SaveData data, string key, uint command, IMessage request, T response) where T : IMessage<T>
    {
        var receipt = new SoulBoneReceipt(SoulBoneCatalog.Version, SoulBoneCatalog.ManifestSha256, command, request.ToByteArray(), response.ToByteArray());
        var record = new OperationRecord
        {
            ReceiptFormat = SoulBoneCatalog.Version, RequestSha256 = Hash(request), Response = JsonSerializer.SerializeToUtf8Bytes(receipt),
            SoulBoneRuleVersion = SoulBoneCatalog.Version, SoulBoneSourceSha256 = SoulBoneCatalog.ManifestSha256,
            CommittedAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds()
        };
        ValidateCommitted(record, RequestId(command, receipt.Request));
        data.Operations.Add(key, record);
        return response;
    }

    private static bool Replay<T>(SaveData data, string key, IMessage request, ByteString id, EnterWorldResponse world,
        MessageParser<T> parser, Func<T, SoulBoneMutation> mutationOf, out T response) where T : class, IMessage<T>
    {
        response = null!;
        if (!data.Operations.TryGetValue(key, out var operation)) return false;
        if (operation.RequestSha256 != Hash(request)) throw Reject(ResultCode.RequestConflict, "Soul-bone operation ID was committed with different parameters.");
        ValidateCommitted(operation, id);
        var receipt = JsonSerializer.Deserialize<SoulBoneReceipt>(operation.Response)!;
        response = parser.ParseFrom(receipt.Response);
        var mutation = mutationOf(response);
        foreach (var previous in mutation.SoulBoneUpserts)
        {
            var current = Bones(world).SingleOrDefault(item => item.SoulBoneInstanceId == previous.SoulBoneInstanceId);
            if (current is null || current.SoulBoneDefinitionId != previous.SoulBoneDefinitionId)
                throw Reject(ResultCode.RequestConflict, "已提交神骨已消耗或变色，请重新同步；不会再次扣发。");
        }
        Reconcile(mutation, world); mutation.Replayed = true;
        return true;
    }

    public static void ValidateCommitted(OperationRecord operation, ByteString operationId)
    {
        ValidateOperationSource(operation);
        var receipt = JsonSerializer.Deserialize<SoulBoneReceipt>(operation.Response)
            ?? throw new InvalidDataException("Soul-bone receipt is absent.");
        if (operation.ReceiptFormat != SoulBoneCatalog.Version || receipt.Version != SoulBoneCatalog.Version ||
            receipt.SourceSha256 != SoulBoneCatalog.ManifestSha256 || receipt.Request is null || receipt.Response is null ||
            Convert.ToHexString(SHA256.HashData(receipt.Request)) != operation.RequestSha256 || !RequestId(receipt.Command, receipt.Request).Equals(operationId))
            throw new InvalidDataException("Soul-bone committed receipt has invalid source, request identity or hash.");
        var mutation = receipt.Command switch
        {
            41 => ChangeSoulBoneLoadoutResponse.Parser.ParseFrom(receipt.Response).Mutation,
            42 => ComposeSoulBoneResponse.Parser.ParseFrom(receipt.Response).Mutation,
            43 => StrengthenSoulBoneResponse.Parser.ParseFrom(receipt.Response).Mutation,
            44 => AdvanceSoulBoneGrowthResponse.Parser.ParseFrom(receipt.Response).Mutation,
            45 => TransformSoulBoneResponse.Parser.ParseFrom(receipt.Response).Mutation,
            46 => SellSoulBonesResponse.Parser.ParseFrom(receipt.Response).Mutation,
            52 => ConfirmSoulBoneRecoveryResponse.Parser.ParseFrom(receipt.Response).Mutation,
            _ => throw new InvalidDataException("Unknown soul-bone committed command.")
        };
        if (mutation is null || mutation.Replayed || mutation.SoulBoneUpserts.Any(item => item.SoulBoneInstanceId == 0 || item.Attributes is null) ||
            mutation.SoulBoneUpserts.Select(item => item.SoulBoneInstanceId).Distinct().Count() != mutation.SoulBoneUpserts.Count ||
            mutation.RemovedSoulBoneInstanceIds.Any(id => id == 0) || mutation.RemovedSoulBoneInstanceIds.Distinct().Count() != mutation.RemovedSoulBoneInstanceIds.Count ||
            mutation.ItemStacks.Any(item => item.ItemId == 0) || mutation.ItemStacks.Select(item => item.ItemId).Distinct().Count() != mutation.ItemStacks.Count ||
            mutation.CurrencyBalances.Select(row => row.CurrencyId).Distinct().Count() != mutation.CurrencyBalances.Count)
            throw new InvalidDataException("Soul-bone receipt has invalid absolute mutation identities.");
        if (receipt.Command == 43)
        {
            var request = StrengthenSoulBoneRequest.Parser.ParseFrom(receipt.Request);
            var response = StrengthenSoulBoneResponse.Parser.ParseFrom(receipt.Response);
            if (!response.ActionId.Equals(request.ActionId) || response.ProcessedMaterialCount != request.MaterialSoulBoneInstanceIds.Count || response.GainedExperience == 0)
                throw new InvalidDataException("Soul-bone strengthening receipt lost its material/action cursor.");
        }
        if (receipt.Command == 44)
        {
            var request = AdvanceSoulBoneGrowthRequest.Parser.ParseFrom(receipt.Request);
            var response = AdvanceSoulBoneGrowthResponse.Parser.ParseFrom(receipt.Response);
            if (!response.ActionId.Equals(request.ActionId) || request.DesiredTotal != 1 || response.ProcessedTotal != 1 || response.AppliedTotal != 1 ||
                response.SealedTotal != 1 || response.ActionStatus != SoulBoneActionStatus.Sealed)
                throw new InvalidDataException("Soul-bone growth receipt differs from the native single-step contract.");
        }
    }

    public static void ValidateCommitted(OperationRecord operation, ByteString operationId, ushort command)
    {
        ValidateCommitted(operation, operationId);
        if (JsonSerializer.Deserialize<SoulBoneReceipt>(operation.Response)!.Command != command)
            throw new InvalidDataException("Soul-bone receipt command differs from its operation-store key.");
    }

    public static void ValidateOperationSource(OperationRecord operation)
    {
        if (operation.SoulBoneRuleVersion is null && operation.SoulBoneSourceSha256 is null && operation.ReceiptFormat != SoulBoneCatalog.Version) return;
        if (operation.ReceiptFormat != SoulBoneCatalog.Version || operation.SoulBoneRuleVersion != SoulBoneCatalog.Version ||
            operation.SoulBoneSourceSha256 != SoulBoneCatalog.ManifestSha256)
            throw new InvalidDataException("Soul-bone operation has no published receipt format.");
        var receipt = JsonSerializer.Deserialize<SoulBoneReceipt>(operation.Response)
            ?? throw new InvalidDataException("Soul-bone source receipt is absent.");
        if (receipt.Version != SoulBoneCatalog.Version || receipt.SourceSha256 != SoulBoneCatalog.ManifestSha256)
            throw new InvalidDataException("Soul-bone operation has unknown rule/source provenance.");
    }

    private static ByteString RequestId(uint command, byte[] bytes) => command switch
    {
        41 => ChangeSoulBoneLoadoutRequest.Parser.ParseFrom(bytes).OperationId,
        42 => ComposeSoulBoneRequest.Parser.ParseFrom(bytes).OperationId,
        43 => StrengthenSoulBoneRequest.Parser.ParseFrom(bytes).ActionId,
        44 => AdvanceSoulBoneGrowthRequest.Parser.ParseFrom(bytes).ActionId,
        45 => TransformSoulBoneRequest.Parser.ParseFrom(bytes).OperationId,
        46 => SellSoulBonesRequest.Parser.ParseFrom(bytes).OperationId,
        52 => ConfirmSoulBoneRecoveryRequest.Parser.ParseFrom(bytes).OperationId,
        _ => throw new InvalidDataException("Unknown soul-bone request command.")
    };

    private static SoulBoneInstance[] Bones(EnterWorldResponse world) => world.SoulBones.SelectMany(block => block.BaselineChunk.SoulBones).OrderBy(item => item.SoulBoneInstanceId).ToArray();
    private static SoulBoneInstance RequireBone(EnterWorldResponse world, ulong id) => Bones(world).SingleOrDefault(item => item.SoulBoneInstanceId == id)
        ?? throw Reject(ResultCode.SoulBoneNotFound, $"Soul-bone {id} is not owned by this account.");
    private static void Operation(ByteString id) { if (id.Length != 16) throw Reject(ResultCode.BadPayload, "Soul-bone operation requires a16-byte ID."); }
    private static string Key(ulong account, uint command, ByteString id) => $"{account}/{command}/{Convert.ToHexString(id.Span)}";
    private static string Hash(IMessage value) => Convert.ToHexString(SHA256.HashData(value.ToByteArray()));
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
    private static void Gate(EnterWorldResponse world, uint level)
    { if (world.Profile.Baseline.Role.Level < level) throw Reject(ResultCode.SoulBoneFeatureLocked, $"This soul-bone operation requires player level{level}."); }
    private static ulong ItemCount(EnterWorldResponse world, uint id) => world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == id)?.Quantity ?? 0;
    private static void SpendCurrency(EnterWorldResponse world, uint id, ulong count)
    {
        var row = world.Wallet.Baseline.Currencies.Single(value => value.CurrencyId == id);
        if (row.Balance < count) throw Reject(ResultCode.SoulBoneCurrencyNotEnough, $"Currency{id} cannot pay the source soul-bone cost.");
        row.Balance -= count;
    }
    private static void SpendItem(EnterWorldResponse world, SoulBoneMutation mutation, uint id, ulong count)
    {
        if (ItemCount(world, id) < count) throw Reject(ResultCode.SoulBoneMaterialNotEnough, $"Item{id} cannot pay the source soul-bone cost.");
        ChangeItem(world, mutation, id, count, subtract: true);
    }
    private static void ChangeItem(EnterWorldResponse world, SoulBoneMutation mutation, uint id, ulong count, bool subtract = false)
    {
        var item = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == id);
        if (item is null) { item = new ItemStack { ItemId = id }; world.Inventory.Baseline.Items.Add(item); }
        item.Quantity = subtract ? checked(item.Quantity - count) : checked(item.Quantity + count);
        if (item.Quantity == 0) world.Inventory.Baseline.Items.Remove(item);
        var existing = mutation.ItemStacks.SingleOrDefault(row => row.ItemId == id);
        if (existing is null) mutation.ItemStacks.Add(new ItemStack { ItemId = id, Quantity = item.Quantity });
        else existing.Quantity = item.Quantity;
    }
    private static void Remove(AccountRecord account, EnterWorldResponse world, SoulBoneMutation mutation, SoulBoneInstance item)
    {
        world.SoulBones.Single(block => block.BaselineChunk.SoulBones.Contains(item)).BaselineChunk.SoulBones.Remove(item);
        account.SoulBoneInvestments!.Remove(item.SoulBoneInstanceId);
        mutation.RemovedSoulBoneInstanceIds.Add(item.SoulBoneInstanceId);
    }
    private static bool Pristine(SoulBoneInstance item, SoulBoneInvestment investment) => item.OwnerHeroInstanceId == 0 && item.Level == 1 && item.Experience == 0 &&
        item.RefineLevel == 0 && item.SpiritLevel == 0 && item.ForgeColorLevel == 0 && !HasPaidInvestment(investment);
    private static void Consume(AccountRecord account, EnterWorldResponse world, SoulBoneMutation mutation, SoulBoneInstance target,
        SoulBoneInstance material, uint purpose, uint level)
    {
        account.SoulBoneInvestments![target.SoulBoneInstanceId].ConsumedMaterials.Add(new SoulBoneConsumedMaterial
        {
            Purpose = purpose, TargetDefinitionId = target.SoulBoneDefinitionId, TargetLevel = level,
            Instance = material.ToByteArray(), Investment = JsonSerializer.SerializeToUtf8Bytes(account.SoulBoneInvestments[material.SoulBoneInstanceId])
        });
        Remove(account, world, mutation, material);
    }
    private sealed record SoulBoneReceipt(string Version, string SourceSha256, uint Command, byte[] Request, byte[] Response);
}
