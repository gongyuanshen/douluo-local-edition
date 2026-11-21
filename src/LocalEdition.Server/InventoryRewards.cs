using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Equipment.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.SoulBone.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public static class InventoryRewards
{
    public static SoulBoneInstance[] GrantSoulBones(AccountRecord account, EnterWorldResponse world,
        SoulBoneCatalog catalog, uint definitionId, uint quantity)
    {
        if (quantity == 0 || !catalog.Definitions.ContainsKey(definitionId))
            throw new CommandRejectedException(ResultCode.ItemRewardUnavailable, "Soul-bone grant requires a source definition and positive quantity.");
        if ((ulong)world.SoulBones.Sum(block => block.BaselineChunk.SoulBones.Count) + quantity > 99999)
            throw new CommandRejectedException(ResultCode.ItemResourceAtLimit, "Soul-bone grant exceeds the original 99999-instance capacity.");
        // A missing cursor is accepted only for the validated empty historical domain.
        var next = account.NextSoulBoneInstanceId ?? 1uL;
        var after = checked(next + quantity);
        var granted = new List<SoulBoneInstance>();
        for (; next < after; next++)
        {
            var item = catalog.Create(definitionId, next);
            world.SoulBones[0].BaselineChunk.SoulBones.Add(item);
            SoulBoneService.RegisterOrigin(account, item);
            granted.Add(item);
        }
        account.NextSoulBoneInstanceId = after;
        return granted.ToArray();
    }

    public static HeroSummary[] GrantPartners(AccountRecord account, EnterWorldResponse world,
        GetPartnerDevelopmentStateResponse partners, HeroGrowth growth, uint definitionId, uint quantity)
    {
        if (quantity == 0) throw new CommandRejectedException(ResultCode.BadPayload, "Partner grant quantity must be positive.");
        if (!growth.Partners.CanGrant(definitionId))
            throw new CommandRejectedException(ResultCode.ItemRewardUnavailable, $"Partner reward {definitionId} has no supported source definition.");
        if ((ulong)world.Heroes.Sum(block => block.BaselineChunk.Heroes.Count) + quantity > PartnerCatalog.MaximumOwnedCount)
            throw new CommandRejectedException(ResultCode.ItemResourceAtLimit, $"Partner grant exceeds {PartnerCatalog.MaximumOwnedCount} owned heroes including the protagonist.");
        // Missing cursor is the validated historical single-protagonist format.
        var next = account.NextHeroInstanceId ?? 2uL;
        var after = checked(next + quantity);
        var granted = new List<HeroSummary>();
        for (; next < after; next++)
        {
            var hero = growth.Partners.CreateHero(definitionId, next);
            world.Heroes[0].BaselineChunk.Heroes.Add(hero);
            partners.States.Add(new PartnerDevelopmentState { HeroInstanceId = next });
            granted.Add(hero);
        }
        account.NextHeroInstanceId = after;
        return granted.ToArray();
    }

    public static EquipmentInstance[] GrantEquipment(AccountRecord account, EnterWorldResponse world,
        ClientGameCatalog verifiedGameCatalog, uint definitionId, uint quantity)
    {
        if (quantity == 0) throw new CommandRejectedException(ResultCode.BadPayload, "Equipment grant quantity must be positive.");
        var definition = verifiedGameCatalog.EquipmentDefinitions.SingleOrDefault(row => row.DefinitionId == definitionId)
            ?? throw new CommandRejectedException(ResultCode.ItemRewardUnavailable, $"Equipment reward {definitionId} has no verified source definition.");
        if ((ulong)world.Equipment.Sum(block => block.BaselineChunk.Equipment.Count) + quantity > 500)
            throw new CommandRejectedException(ResultCode.ItemResourceAtLimit, "Equipment grant exceeds the existing 500-instance capacity.");
        var attributes = new EquipmentAttributes();
        foreach (var row in definition.BaseAttributes)
        {
            if (row.Denominator != 1 || row.Numerator <= 0)
                throw new InvalidDataException($"Pristine equipment {definitionId} contains an unsupported nonintegral base attribute.");
            var value = checked((ulong)row.Numerator);
            switch (row.Type)
            {
                case EquipmentAttributeType.Attack: attributes.Attack = value; break;
                case EquipmentAttributeType.Health: attributes.Health = value; break;
                case EquipmentAttributeType.PhysicalDefense: attributes.PhysicalDefense = value; break;
                case EquipmentAttributeType.MagicDefense: attributes.MagicDefense = value; break;
                default: throw new InvalidDataException($"Pristine equipment {definitionId} contains unsupported base attribute {row.Type}.");
            }
        }
        // Missing cursor is valid only for an empty historical equipment domain.
        var next = account.NextEquipmentInstanceId ?? 1uL;
        var after = checked(next + quantity);
        var granted = new List<EquipmentInstance>();
        for (; next < after; next++)
        {
            var item = new EquipmentInstance
            {
                EquipmentInstanceId = next, EquipmentDefinitionId = definitionId,
                Slot = (EquipmentSlot)definition.Slot, Quality = definition.Quality,
                Level = 1, Attributes = attributes.Clone()
            };
            world.Equipment[0].BaselineChunk.Equipment.Add(item);
            granted.Add(item);
        }
        account.NextEquipmentInstanceId = after;
        return granted.ToArray();
    }

    public static void ValidateEquipment(AccountRecord account, EnterWorldResponse world)
    {
        var equipment = world.Equipment.SelectMany(block => block.BaselineChunk.Equipment).ToArray();
        if (world.Equipment.Any(block => block.BagCapacity != 500) || equipment.Length > 500 ||
            equipment.Any(item => item.EquipmentInstanceId == 0) ||
            equipment.Select(item => item.EquipmentInstanceId).Distinct().Count() != equipment.Length ||
            (account.NextEquipmentInstanceId is null ? equipment.Length != 0 :
                account.NextEquipmentInstanceId == 0 || equipment.Any(item => item.EquipmentInstanceId >= account.NextEquipmentInstanceId)))
            throw new InvalidDataException("Saved equipment capacity, identities or allocation cursor is invalid.");
        var heroes = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Select(hero => hero.HeroInstanceId).ToHashSet();
        foreach (var item in equipment)
        {
            if (item.EquipmentDefinitionId == 0 || item.Slot is < EquipmentSlot.Weapon or > EquipmentSlot.Belt ||
                item.Quality is < 1 or > 8 || item.Level == 0 || item.Attributes is null ||
                !double.IsFinite(item.StarSuccessBonus) || item.OwnerHeroInstanceId != 0 && !heroes.Contains(item.OwnerHeroInstanceId))
                throw new InvalidDataException($"Saved equipment {item.EquipmentInstanceId} has incomplete source fields or an absent owner.");
        }
        if (equipment.Where(item => item.OwnerHeroInstanceId != 0).GroupBy(item => (item.OwnerHeroInstanceId, item.Slot)).Any(group => group.Count() != 1))
            throw new InvalidDataException("A saved hero owns multiple equipment instances in the same slot.");
        EquipmentService.ValidateInvestmentShape(account, world);
    }
}
