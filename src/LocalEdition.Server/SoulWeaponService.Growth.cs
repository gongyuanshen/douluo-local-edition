using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.SoulWeapon.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SoulWeaponService
{
    private static SoulWeaponInstance Create(AccountRecord account, EnterWorldResponse world, uint definition, string origin)
    {
        if (Items(world).Length >= Domain(world).BagCapacity) throw Reject(ResultCode.SoulWeaponTargetInvalid, "魂兵背包已满。");
        var state = account.SoulWeaponState!; var id = state.NextInstanceId; state.NextInstanceId = checked(id + 1);
        var item = new SoulWeaponInstance { SoulWeaponInstanceId = id, SoulWeaponDefinitionId = definition, StrengthenLevel = 1 };
        Catalog.Apply(item); Domain(world).BaselineChunk.SoulWeapons.Add(item);
        state.Investments.Add(id, new() { OriginalDefinitionId = definition, Origin = origin }); return item;
    }
    private static ComposeSoulWeaponResponse ApplyCompose(AccountRecord account, EnterWorldResponse world, ComposeSoulWeaponRequest r)
    {
        if ((ulong)Items(world).Length + r.ComposeCount > Domain(world).BagCapacity) throw Reject(ResultCode.SoulWeaponTargetInvalid, "魂兵背包容量不足。");
        Pay(world, 4, Fragment(r.SoulWeaponDefinitionId), checked((ulong)N(Policy, "fragment_compose_count") * r.ComposeCount));
        for (uint i = 0; i < r.ComposeCount; i++) Create(account, world, r.SoulWeaponDefinitionId, "Compose");
        return new() { Mutation = new() };
    }
    private static ChangeSoulWeaponLoadoutResponse ApplyLoadout(AccountRecord account, EnterWorldResponse world, ChangeSoulWeaponLoadoutRequest r)
    {
        var item = Owned(world, r.SoulWeaponInstanceId);
        if (r.Operation == SoulWeaponLoadoutOperation.Unequip)
        {
            if (item.OwnerHeroInstanceId == 0 || r.HeroInstanceId != 0 && r.HeroInstanceId != item.OwnerHeroInstanceId) throw Reject(ResultCode.SoulWeaponTargetInvalid, "指定魂兵未由该伙伴穿戴。");
            item.OwnerHeroInstanceId = 0;
        }
        else
        {
            var hero = world.Heroes.SelectMany(x => x.BaselineChunk.Heroes).SingleOrDefault(x => x.HeroInstanceId == r.HeroInstanceId)
                ?? throw Reject(ResultCode.SoulWeaponTargetInvalid, "穿戴魂兵的伙伴不存在。");
            if (PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId)) throw Reject(ResultCode.SoulWeaponTargetInvalid, "经验材料不能穿戴魂兵。");
            if (item.OwnerHeroInstanceId != 0) throw Reject(ResultCode.SoulWeaponWorn, "魂兵已穿戴，须先卸下。");
            var previous = Items(world).SingleOrDefault(x => x.OwnerHeroInstanceId == r.HeroInstanceId);
            if (previous is not null) previous.OwnerHeroInstanceId = 0;
            item.OwnerHeroInstanceId = r.HeroInstanceId;
        }
        StopSessions(account, item.SoulWeaponInstanceId); return new() { Mutation = new() };
    }
    private static StrengthenSoulWeaponResponse ApplyStrengthen(AccountRecord account, EnterWorldResponse world, StrengthenSoulWeaponRequest r)
    {
        var item = Owned(world, r.SoulWeaponInstanceId); var maximum = Math.Min(360u, checked(world.Profile.Baseline.Role.Level * 2));
        if (item.StrengthenLevel >= maximum) throw Reject(ResultCode.SoulWeaponMaxed, "魂兵强化已达到当前上限。");
        var before = item.StrengthenLevel; var materials = r.Materials.ToArray(); var target = maximum;
        if (r.Mode == SoulWeaponStrengthenMode.OneClick)
        {
            materials = Policy.GetProperty("strengthen_materials").EnumerateArray().Select(x => new SoulWeaponStrengthenMaterial
                { Kind = SoulWeaponMaterialKind.Item, DefinitionId = N(x, "definition_id"), Quantity = checked((uint)Math.Min(uint.MaxValue, Count(world, N(x, "definition_id")))) })
                .Append(new() { Kind = SoulWeaponMaterialKind.Fragment, DefinitionId = Fragment(item.SoulWeaponDefinitionId), Quantity = checked((uint)Math.Min(uint.MaxValue, Count(world, Fragment(item.SoulWeaponDefinitionId)))) }).ToArray();
            var possible = item.StrengthenExperience;
            foreach (var material in materials) possible = checked(possible + checked(MaterialExperience(material, item) * material.Quantity));
            target = Math.Min(maximum, checked(item.StrengthenLevel + r.DesiredLevelGain));
            var attainable = item.StrengthenLevel;
            while (attainable < target && possible >= N(Catalog.StrengthenRule(attainable), "exp_color"))
            { possible -= N(Catalog.StrengthenRule(attainable), "exp_color"); attainable++; }
            if (attainable == item.StrengthenLevel) throw Reject(ResultCode.SoulWeaponMaterialNotEnough, "现有材料及已付余经验不足强化一级。");
            target = attainable;
        }
        foreach (var material in materials)
        {
            if (material.Quantity == 0) continue;
            _ = MaterialExperience(material, item);
            if (material.Kind == SoulWeaponMaterialKind.Weapon)
            {
                var donor = Owned(world, material.SoulWeaponInstanceId);
                if (donor.SoulWeaponInstanceId == item.SoulWeaponInstanceId || donor.SoulWeaponDefinitionId != material.DefinitionId || donor.OwnerHeroInstanceId != 0 ||
                    donor.StrengthenLevel != 1 || donor.StrengthenExperience != 0 || donor.AdvanceLevel != 0 || donor.StarLevel != 0 || donor.Washes.Count != 0 || donor.PendingWashes.Count != 0 || Investment(account, donor.SoulWeaponInstanceId).Costs.Count != 0)
                    throw Reject(ResultCode.SoulWeaponTargetInvalid, "强化成品材料必须为未穿戴、无成长和投入的同名初始魂兵。");
            }
            else if (r.Mode == SoulWeaponStrengthenMode.Manual && !CanPay(world, 4, material.DefinitionId, material.Quantity))
                throw Reject(ResultCode.SoulWeaponMaterialNotEnough, "所选强化材料不足。");
        }
        ulong gained = 0; var response = new StrengthenSoulWeaponResponse { Mutation = new() };
        void Level()
        {
            while (item.StrengthenLevel < target && item.StrengthenExperience >= N(Catalog.StrengthenRule(item.StrengthenLevel), "exp_color"))
            { item.StrengthenExperience -= N(Catalog.StrengthenRule(item.StrengthenLevel), "exp_color"); item.StrengthenLevel++; }
        }
        Level();
        foreach (var material in materials)
        {
            if (item.StrengthenLevel >= target) break;
            var unit = MaterialExperience(material, item);
            for (uint n = 0; n < material.Quantity && item.StrengthenLevel < target; n++)
            {
                if (material.Kind == SoulWeaponMaterialKind.Weapon)
                {
                    var donor = Owned(world, material.SoulWeaponInstanceId); Domain(world).BaselineChunk.SoulWeapons.Remove(donor);
                    account.SoulWeaponState!.Investments.Remove(donor.SoulWeaponInstanceId); StopSessions(account, donor.SoulWeaponInstanceId);
                    RecordCost(account, item, "StrengthenWeapon", 34, donor.SoulWeaponDefinitionId, 1);
                    response.Mutation.RemovedSoulWeaponInstanceIds.Add(donor.SoulWeaponInstanceId);
                }
                else PayCultivation(account, world, item, "Strengthen", 4, material.DefinitionId, 1);
                gained = checked(gained + unit); item.StrengthenExperience = checked(item.StrengthenExperience + unit); Level();
            }
        }
        StopSessions(account, item.SoulWeaponInstanceId); response.GainedExperience = gained; response.LevelGain = item.StrengthenLevel - before; return response;
    }
    private static ulong MaterialExperience(SoulWeaponStrengthenMaterial material, SoulWeaponInstance target) => material.Kind switch
    {
        SoulWeaponMaterialKind.Item => Policy.GetProperty("strengthen_materials").EnumerateArray().Where(x => N(x, "definition_id") == material.DefinitionId).Select(x => (ulong)N(x, "experience")).Single(),
        SoulWeaponMaterialKind.Fragment when material.DefinitionId == Fragment(target.SoulWeaponDefinitionId) => N(Policy, "fragment_exp"),
        SoulWeaponMaterialKind.Weapon when material.DefinitionId == target.SoulWeaponDefinitionId => N(Policy, "whole_weapon_exp"),
        _ => throw Reject(ResultCode.SoulWeaponTargetInvalid, "强化材料必须是精魄或同名魂兵/碎片。")
    };
    private static AdvanceSoulWeaponResponse ApplyAdvance(AccountRecord account, EnterWorldResponse world, AdvanceSoulWeaponRequest r, Func<int, int> draw)
    {
        var item = Owned(world, r.SoulWeaponInstanceId);
        if (item.AdvanceLevel >= 42) throw Reject(ResultCode.SoulWeaponMaxed, "魂兵进阶已满。");
        foreach (var cost in Catalog.AdvanceRule(item.SoulWeaponDefinitionId).GetProperty((item.AdvanceLevel + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)).EnumerateArray())
            PayCultivation(account, world, item, "Advance", N(cost, "RewardType"), N(cost, "DefineID"), N(cost, "Count"));
        item.AdvanceLevel++; SyncSlots(item, draw); StopSessions(account, item.SoulWeaponInstanceId); return new() { Mutation = new() };
    }
    private static StarSoulWeaponResponse ApplyStar(AccountRecord account, EnterWorldResponse world, StarSoulWeaponRequest r, Func<int, int> draw)
    {
        var item = Owned(world, r.SoulWeaponInstanceId);
        if (item.StarLevel >= 5) throw Reject(ResultCode.SoulWeaponMaxed, "魂兵升星已满。");
        var cost = Catalog.StarRule(item.SoulWeaponDefinitionId).GetProperty("cost")[checked((int)item.StarLevel)];
        PayCultivation(account, world, item, "Star", 4, N(Policy, "star_item_id"), N(cost, "count"));
        PayCultivation(account, world, item, "Star", 4, Fragment(item.SoulWeaponDefinitionId), N(cost, "hbsp"));
        item.StarLevel++; SyncSlots(item, draw); StopSessions(account, item.SoulWeaponInstanceId); return new() { Mutation = new() };
    }
    private static uint Slots(SoulWeaponInstance item) => Math.Min(item.AdvanceLevel / 6, 6) + item.StarLevel;
    private static void SyncSlots(SoulWeaponInstance item, Func<int, int> draw)
    { while (item.Washes.Count < Slots(item)) item.Washes.Add(RollWash(checked((uint)item.Washes.Count + 1), null, draw)); }
    private static void StopSessions(AccountRecord account, ulong id)
    { foreach (var session in account.SoulWeaponState!.WashSessions.Values.Where(x => x.InstanceId == id)) session.Stopped = true; }
}
