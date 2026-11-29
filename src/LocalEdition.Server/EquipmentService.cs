using System.Security.Cryptography;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Equipment.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class EquipmentInvestment
{
    public ulong SoulCoins { get; set; }
    public Dictionary<uint, ulong> RefineMaterials { get; set; } = [];
    public List<EquipmentLateStep> LateSteps { get; set; } = [];
    public string? LateRuleVersion { get; set; }
    public string? LateSourceSha256 { get; set; }
}

public sealed partial class EquipmentService(LocalStore store, TimeProvider clock, HeroDevelopmentService heroes, HeroGrowth growth)
{
    internal static void ValidateInvestmentShape(AccountRecord account, EnterWorldResponse world)
    {
        var items = AllEquipment(world).ToDictionary(row => row.EquipmentInstanceId);
        if (account.EquipmentInvestments is { } investments)
            foreach (var (id, investment) in investments)
            {
                if (!items.TryGetValue(id, out var item) || investment is null || investment.RefineMaterials is null ||
                    investment.SoulCoins != item.RecycleSoulCoins ||
                    investment.RefineMaterials.Any(row => row.Key is not (40008 or 40009 or 40010 or 40011 or EquipmentRefinementSource.CrystalItemId) || row.Value == 0))
                    throw new InvalidDataException($"Equipment investment {id} has an absent instance, invalid materials or inconsistent actual soul-coin spend.");
            }
        foreach (var item in items.Values)
            if ((item.Level > 1 || item.RefineLevel > 0 || item.RefineExperience > 0 || item.RecycleSoulCoins > 0 ||
                item.StarLevel!=0 || item.StarExperience!=0 || item.JewelLevel!=0 || item.QuenchLevel!=0 || item.QuenchCount!=0 ||
                item.DuanjinLevel!=0 || item.GodQuenchLevel!=0 || item.AdvanceLevel!=0) &&
                (account.EquipmentInvestments is null || !account.EquipmentInvestments.ContainsKey(item.EquipmentInstanceId)))
                throw new InvalidDataException($"Cultivated equipment {item.EquipmentInstanceId} lacks its actual investment ledger; historical spend cannot be guessed.");
    }

    internal static void ValidateInvestments(AccountRecord account, EnterWorldResponse world, EquipmentCatalog catalog)
    {
        // Structural ownership and material checks run in InventoryRewards.ValidateEquipment at this same entrance.
        if (account.EquipmentInvestments is null) return;
        var items = AllEquipment(world).ToDictionary(row => row.EquipmentInstanceId);
        foreach (var (id, investment) in account.EquipmentInvestments)
        {
            var item = items[id];
            ValidateLateInvestment(item,investment,catalog);
            var (expectedCoins,representedExperience)=HistoricalBasicInvestment(item,investment,catalog);
            if (investment.SoulCoins != expectedCoins)
                throw new InvalidDataException($"Equipment investment {id} does not match the approved deterministic strengthening costs.");
            var totalExperience = investment.RefineMaterials.Aggregate(0uL,
                (sum, row) => checked(sum + checked(catalog.RefineMaterialExperience(row.Key) * row.Value)));
            if (totalExperience != representedExperience)
                throw new InvalidDataException($"Equipment investment {id} does not account for its full refinement experience.");
        }
    }

    private static EquipmentInvestment BeginInvestment(AccountRecord account, EquipmentInstance item)
    {
        account.EquipmentInvestments ??= [];
        if (!account.EquipmentInvestments.TryGetValue(item.EquipmentInstanceId, out var investment))
        {
            // Called only after the entrance has proved this previously unrecorded item is pristine.
            investment = new EquipmentInvestment();
            account.EquipmentInvestments.Add(item.EquipmentInstanceId, investment);
        }
        return investment;
    }

    public ChangeEquipmentLoadoutResponse ChangeLoadout(ulong accountId, ChangeEquipmentLoadoutRequest request)
    {
        RequireOperation(request.OperationId);
        if (request.Operation is not (EquipmentLoadoutOperation.Equip or EquipmentLoadoutOperation.Unequip) ||
            request.EquipmentInstanceId == 0 || request.HeroInstanceId == 0 || request.Slot is < EquipmentSlot.Weapon or > EquipmentSlot.Belt)
            throw Reject(ResultCode.BadPayload, "Equipment loadout requires an operation, owned instance, hero and source slot.");
        var key = Key(accountId, CommandId.ChangeEquipmentLoadout, request.OperationId);
        var hash = Hash(request);
        return store.CommitWithBattleEquipmentKeys(accountId, (data, equipmentKeys) =>
        {
            var (account, world, hero, partners, _) = heroes.ReadRole(data, accountId, request.HeroInstanceId,
                committedEquipmentKeys: equipmentKeys);
            if (PartnerCatalog.IsWhiteMaterialDefinition(hero.HeroDefinitionId))
                throw Reject(ResultCode.UnsupportedCommand, "Experience-material partners cannot wear equipment; they remain available as upgrade material.");
            var equipment = AllEquipment(world);
            if (data.Operations.TryGetValue(key, out var saved))
            {
                RequireReplay(saved, hash);
                var replay = ChangeEquipmentLoadoutResponse.Parser.ParseFrom(saved.Response);
                foreach (var old in replay.Equipment) RequireCurrent(equipment, old);
                replay.Equipment.Clear();
                replay.Equipment.Add(equipment.Select(row => row.Clone()));
                FillHeroes(replay.AffectedHeroes, world);
                replay.FormationCombatPower = world.Formation.Baseline.CombatPower;
                replay.Replayed = true;
                return replay;
            }
            var target = RequireEquipment(equipment, request.EquipmentInstanceId);
            if (target.Slot != request.Slot)
                throw Reject(ResultCode.EquipmentSlotMismatch, "The equipment definition does not belong to the requested slot.");
            var changed = new List<EquipmentInstance> { target };
            if (request.Operation == EquipmentLoadoutOperation.Equip)
            {
                if (target.OwnerHeroInstanceId != 0)
                    throw Reject(ResultCode.EquipmentAlreadyEquipped, "Equipment must be unequipped before assigning it to another slot or hero.");
                var previous = equipment.SingleOrDefault(row => row.OwnerHeroInstanceId == request.HeroInstanceId && row.Slot == request.Slot);
                if (previous is not null) { previous.OwnerHeroInstanceId = 0; changed.Add(previous); }
                target.OwnerHeroInstanceId = request.HeroInstanceId;
            }
            else
            {
                if (target.OwnerHeroInstanceId != request.HeroInstanceId)
                    throw Reject(ResultCode.EquipmentSlotMismatch, "The requested hero does not wear this equipment.");
                target.OwnerHeroInstanceId = 0;
            }
            growth.ApplyFormation(world, partners, HeartMethodService.Context(account, clock.GetUtcNow()));
            var result = new ChangeEquipmentLoadoutResponse { FormationCombatPower = world.Formation.Baseline.CombatPower };
            result.Equipment.Add(changed.OrderBy(row => row.EquipmentInstanceId).Select(row => row.Clone()));
            FillHeroes(result.AffectedHeroes, world);
            account.World = world.ToByteArray();
            Save(data, key, hash, result);
            return result;
        });
    }

    private void Save(SaveData data, string key, string hash, IMessage response,
        string version = EquipmentCatalog.Version, string sourceSha256 = EquipmentCatalog.CatalogSha256) => data.Operations.Add(key, new OperationRecord
    {
        RequestSha256 = hash, Response = response.ToByteArray(), CommittedAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds(),
        EquipmentRuleVersion = version, EquipmentSourceSha256 = sourceSha256
    });

    internal static void ValidateOperationSource(OperationRecord operation)
    {
        if (operation.EquipmentRuleVersion is null && operation.EquipmentSourceSha256 is null) return;
        if(operation.EquipmentRuleVersion==EquipmentCatalog.LateVersion && operation.ReceiptFormat!=PaidHistoryFormat)
            throw new InvalidDataException("Unreleased cultivated late equipment lacks its complete version3 actual payment receipt; history cannot be reconstructed.");
        if (!(operation.EquipmentRuleVersion == EquipmentCatalog.Version && operation.EquipmentSourceSha256 == EquipmentCatalog.CatalogSha256 ||
            operation.EquipmentRuleVersion == EquipmentRefinementSource.Version && operation.EquipmentSourceSha256 == EquipmentRefinementSource.ManifestSha256 ||
            operation.EquipmentRuleVersion == EquipmentCatalog.RecoveryVersion && operation.EquipmentSourceSha256 == EquipmentCatalog.RecoveryManifestSha256 ||
            operation.EquipmentRuleVersion == EquipmentCatalog.LateVersion && operation.EquipmentSourceSha256 == EquipmentCatalog.LateManifestSha256))
            throw new InvalidDataException("Equipment operation has unknown rule/source provenance.");
    }

    private static void RequireReplay(OperationRecord saved, string hash)
    {
        ValidateOperationSource(saved);
        if (saved.EquipmentRuleVersion is null) throw new InvalidDataException("Equipment operation is missing its rule provenance.");
        if (saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "Equipment operation ID was committed with different parameters.");
    }
    private static EquipmentInstance RequireCurrent(IReadOnlyList<EquipmentInstance> current, EquipmentInstance previous)
    {
        var item = current.SingleOrDefault(row => row.EquipmentInstanceId == previous.EquipmentInstanceId);
        if (item is null || item.EquipmentDefinitionId != previous.EquipmentDefinitionId)
            throw Reject(ResultCode.RequestConflict, "操作已完成，装备已消耗或改变，请重新登录同步；不会再次扣发。");
        return item;
    }
    private static EquipmentInstance RequireEquipment(IReadOnlyList<EquipmentInstance> equipment, ulong instanceId) =>
        equipment.SingleOrDefault(row => row.EquipmentInstanceId == instanceId)
        ?? throw Reject(ResultCode.EquipmentNotFound, $"Equipment instance {instanceId} is not owned by this account.");
    private static EquipmentInstance[] AllEquipment(EnterWorldResponse world) =>
        world.Equipment.SelectMany(block => block.BaselineChunk.Equipment).OrderBy(row => row.EquipmentInstanceId).ToArray();
    private static void FillHeroes(Google.Protobuf.Collections.RepeatedField<HeroSummary> target, EnterWorldResponse world)
    {
        target.Clear(); target.Add(world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).OrderBy(row => row.HeroInstanceId).Select(row => row.Clone()));
    }
    private static void RequireOperation(ByteString operationId)
    {
        if (operationId.Length != 16) throw Reject(ResultCode.BadPayload, "Equipment operation requires a 16-byte operation ID.");
    }
    private static string Key(ulong accountId, CommandId command, ByteString operationId) => $"{accountId}/{(uint)command}/{Convert.ToHexString(operationId.Span)}";
    private static string Hash(IMessage request) => Convert.ToHexString(SHA256.HashData(request.ToByteArray()));
    private static CommandRejectedException Reject(ResultCode code, string reason) => new(code, reason);
}
