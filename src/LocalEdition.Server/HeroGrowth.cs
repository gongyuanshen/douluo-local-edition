using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed class HeroGrowth
{
    internal string CatalogRoot { get; }
    private readonly Dictionary<(uint DefinitionId, uint Breakthrough), GrowthRow> _growth;
    private readonly ulong[] _requiredExperience;
    public uint FirstBreakthroughMinimumLevel { get; }
    public ulong FirstBreakthroughStoneCost { get; }
    public ulong FirstBreakthroughSoulCoinCost { get; }
    public CultivationCatalog Cultivation { get; }
    public AwakeningCatalog Awakening { get; }
    public PartnerCatalog Partners { get; }
    public SoulSpiritCatalog SoulSpirit { get; }
    public FormationCatalog Formation { get; }
    public PartnerBattleCatalog PartnerBattle { get; }
    public EquipmentCatalog Equipment { get; }
    public SoulBoneCatalog SoulBones { get; }
    public PromotionCatalog Promotion { get; }
    public DomainAuraCatalog DomainAura { get; }
    public TrainingCatalog Training { get; }
    public DivinitySourceCatalog Divinity { get; }
    public HiddenWeaponSourceCatalog HiddenWeapons { get; } = new();
    public HeartMethodCatalog HeartMethods { get; }
    private readonly Lazy<SoulCoreCatalog> _soulCores;
    internal SoulCoreCatalog SoulCores=>_soulCores.Value;

    public HeroGrowth(string formationCatalogPath, string developmentCatalogPath)
    {
        CatalogRoot=Path.GetDirectoryName(Path.GetFullPath(formationCatalogPath))!;
        using var formation = JsonDocument.Parse(ReadVerified(formationCatalogPath,
            "5AB72898C14C304E0234AE624A5DB244CB2F3A272E48B31FDE17CE3001DDB1BD"));
        using var development = JsonDocument.Parse(ReadVerified(developmentCatalogPath,
            "07AA8F8EFD7B94337315EDA93D4C2EC16356ADBADC35BA88913C19D199EAB430"));
        _growth = formation.RootElement.GetProperty("partners").EnumerateArray()
            .Where(partner => DivinitySourceCatalog.IsProtagonistDefinition(partner.GetProperty("definitionId").GetUInt32()))
            .SelectMany(partner => partner.GetProperty("growthVariants").EnumerateArray()
                .Where(row => row.GetProperty("breakthroughLevel").GetUInt32() <= 18)
                .Select(row => new GrowthRow(partner.GetProperty("definitionId").GetUInt32(),
                    row.GetProperty("breakthroughLevel").GetUInt32(),
                    Amount(row, "atk"), Amount(row, "maxHp"), Amount(row, "def"), Amount(row, "magicDef"),
                    Amount(row, "atkPerLevel"), Amount(row, "maxHpPerLevel"), Amount(row, "defPerLevel"), Amount(row, "magicDefPerLevel"),
                    row.GetProperty("atkPercent").GetDecimal(), row.GetProperty("maxHpPercent").GetDecimal(),
                    row.GetProperty("defPercent").GetDecimal(), row.GetProperty("magicDefPercent").GetDecimal(),
                    new Dictionary<string, decimal>
                    {
                        ["crichance"] = row.GetProperty("criticalChance").GetDecimal(),
                        ["damadd"] = row.GetProperty("damageAdd").GetDecimal(),
                        ["anticrichance"] = row.GetProperty("antiCriticalChance").GetDecimal(),
                        ["hurtsub"] = row.GetProperty("damageSub").GetDecimal(),
                        ["hit"] = row.GetProperty("hit").GetDecimal() - 1m,
                        ["dodge"] = row.GetProperty("dodge").GetDecimal()
                    })))
            .ToDictionary(row => (row.DefinitionId, row.Breakthrough));
        foreach (var rainbowId in new[] { DivinitySourceCatalog.MaleRainbowDefinitionId, DivinitySourceCatalog.FemaleRainbowDefinitionId })
        {
            var fallbackId = DivinitySourceCatalog.GrowthFallbackDefinition(rainbowId);
            for (uint bt = 0; bt <= 18; bt++)
                _growth.Add((rainbowId, bt), _growth[(fallbackId, bt)] with { DefinitionId = rainbowId });
        }
        Cultivation = new CultivationCatalog(development.RootElement);
        Awakening = new AwakeningCatalog(development.RootElement, CatalogRoot);
        SoulSpirit = new SoulSpiritCatalog(Path.GetDirectoryName(Path.GetFullPath(formationCatalogPath))!);
        Partners = new PartnerCatalog(formation.RootElement, development.RootElement,
            new NormalDropCatalog(Path.GetDirectoryName(Path.GetFullPath(formationCatalogPath))!).WhitePartners, SoulSpirit);
        Formation = new FormationCatalog(formation.RootElement);
        PartnerBattle = new PartnerBattleCatalog(formation.RootElement, development.RootElement, SoulSpirit);
        Equipment = new EquipmentCatalog(Path.GetDirectoryName(Path.GetFullPath(formationCatalogPath))!);
        SoulBones = new SoulBoneCatalog(Path.GetDirectoryName(Path.GetFullPath(formationCatalogPath))!);
        Promotion = new PromotionCatalog(development.RootElement);
        DomainAura = new DomainAuraCatalog(Path.GetDirectoryName(Path.GetFullPath(formationCatalogPath))!);
        Training = new TrainingCatalog(development.RootElement, formation.RootElement);
        Divinity = new DivinitySourceCatalog(Path.GetDirectoryName(Path.GetFullPath(formationCatalogPath))!);
        HeartMethods = new HeartMethodCatalog(Path.GetDirectoryName(Path.GetFullPath(formationCatalogPath))!);
        _soulCores=new(()=>new SoulCoreCatalog(Path.GetDirectoryName(Path.GetFullPath(formationCatalogPath))!));
        var first = development.RootElement.GetProperty("breakthroughLevels").EnumerateArray()
            .Single(row => row.GetProperty("breakthroughLevel").GetUInt32() == 1);
        FirstBreakthroughMinimumLevel = first.GetProperty("minimumPartnerLevel").GetUInt32();
        FirstBreakthroughStoneCost = first.GetProperty("starterStoneCost").GetUInt64();
        FirstBreakthroughSoulCoinCost = first.GetProperty("boundCoinCost").GetUInt64();
        var resources = new BanxiaResourceCatalog(Path.GetDirectoryName(Path.GetFullPath(formationCatalogPath))!);
        _requiredExperience = PlayerExperienceCatalog.Parser.ParseFrom(resources.ReadCatalog("PlayerExperienceCatalog.bytes"))
            .Levels.Select(row => row.EffectiveExperience).ToArray();
    }

    public void ApplyFormation(EnterWorldResponse world, GetPartnerDevelopmentStateResponse states, HeartMethodContext? heartMethods, bool dressPvp = false)
    {
        DivinitySourceCatalog.ValidateWorld(world);
        var guildResearch = GuildResearchEffects.Read(world);
        // Only current-account contexts advance time; source replay retains its exact BeforeWorld clock.
        if (heartMethods?.CurrentEvaluationAtMs is { } evaluatedAt) NightMarketBuffEffects.Evaluate(world, DateTimeOffset.FromUnixTimeMilliseconds(evaluatedAt));
        var nightMarketBuffs = NightMarketBuffEffects.Read(world);
        var blessings = DivineBlessing.Attributes(world, states);
        // FormationRules validates identities, membership and slots at the command/save boundary.
        var heroes = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToDictionary(hero => hero.HeroInstanceId);
        var development = states.States.ToDictionary(state => state.HeroInstanceId);
        var lineup = world.Formation.Baseline.Formations.Single();
        var primary = lineup.MainHeroInstanceIds.Where(id => id != 0).Select(id => heroes[id]).ToArray();
        var primaryIds = primary.Select(hero => hero.HeroInstanceId).ToHashSet();
        var affinityDefinitions = lineup.MainHeroInstanceIds.Concat(lineup.ReinforcementHeroInstanceIds)
            .Where(id => id != 0).Select(id => heroes[id].HeroDefinitionId).ToHashSet();
        var equipment = world.Equipment.SelectMany(block => block.BaselineChunk.Equipment).ToArray();
        var soulBones = world.SoulBones.SelectMany(block => block.BaselineChunk.SoulBones).ToArray();
        foreach (var item in equipment) Equipment.Apply(item);
        foreach (var item in soulBones) SoulBones.Apply(item);
        foreach (var item in world.DivineWings.SelectMany(block => block.BaselineChunk.DivineWings)) DivineWingSourceCatalog.Shared.Apply(item);
        foreach (var item in world.SoulWeapons.SelectMany(block => block.BaselineChunk.SoulWeapons)) SoulWeaponSourceCatalog.Shared.Apply(item);
        Dictionary<ulong, List<DLHH.Protocol.Equipment.V1.EquipmentInstance>>? equipmentByOwner = null;
        foreach (var item in equipment)
        {
            if (item.OwnerHeroInstanceId == 0) continue;
            equipmentByOwner ??= [];
            if (!equipmentByOwner.TryGetValue(item.OwnerHeroInstanceId, out var list))
                equipmentByOwner.Add(item.OwnerHeroInstanceId, list = []);
            list.Add(item);
        }
        Dictionary<ulong, List<DLHH.Protocol.SoulBone.V1.SoulBoneInstance>>? bonesByOwner = null;
        foreach (var item in soulBones)
        {
            if (item.OwnerHeroInstanceId == 0) continue;
            bonesByOwner ??= [];
            if (!bonesByOwner.TryGetValue(item.OwnerHeroInstanceId, out var list))
                bonesByOwner.Add(item.OwnerHeroInstanceId, list = []);
            list.Add(item);
        }
        HashSet<ulong>? soulToolOwners = null;
        foreach (var block in world.SoulTools)
            foreach (var placement in block.Placements)
                if (placement.HeroInstanceId != 0)
                    (soulToolOwners ??= []).Add(placement.HeroInstanceId);
        HashSet<ulong>? divineWingOwners = null;
        foreach (var block in world.DivineWings)
            foreach (var item in block.BaselineChunk.DivineWings)
                if (item.OwnerHeroInstanceId != 0)
                    (divineWingOwners ??= []).Add(item.OwnerHeroInstanceId);
        HashSet<ulong>? soulWeaponOwners = null;
        foreach (var block in world.SoulWeapons)
            foreach (var item in block.BaselineChunk.SoulWeapons)
                if (item.OwnerHeroInstanceId != 0)
                    (soulWeaponOwners ??= []).Add(item.OwnerHeroInstanceId);
        HashSet<ulong>? heartMethodOwners = null;
        if (heartMethods is not null && heartMethods.State.HeartMethods.Count > 0)
        {
            heartMethodOwners = [];
            foreach (var method in heartMethods.State.HeartMethods)
                heartMethodOwners.Add(method.HeroInstanceId);
        }
        var guildResearchNonMaterial = guildResearch is { GuildId: not 0 }
            ? GuildResearchEffects.Attributes(guildResearch, heroes[1])
            : null;
        IReadOnlyDictionary<string, decimal>? soulCoreAttributes = null;
        static void AccumulateFiltered(ref Dictionary<string, decimal>? target, IEnumerable<KeyValuePair<string, decimal>> source)
        {
            foreach (var attribute in source)
            {
                if (attribute.Key is "initialrage" or "addanger") continue;
                target ??= new Dictionary<string, decimal>(StringComparer.Ordinal);
                target[attribute.Key] = target.GetValueOrDefault(attribute.Key) + attribute.Value;
            }
        }
        static void AccumulateAll(ref Dictionary<string, decimal>? target, IEnumerable<KeyValuePair<string, decimal>> source)
        {
            foreach (var attribute in source)
            {
                target ??= new Dictionary<string, decimal>(StringComparer.Ordinal);
                target[attribute.Key] = target.GetValueOrDefault(attribute.Key) + attribute.Value;
            }
        }
        foreach (var hero in heroes.Values)
        {
            var heroId = hero.HeroInstanceId;
            var isPrimary = primaryIds.Contains(heroId);
            var isMaterial = PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId);
            List<DLHH.Protocol.Equipment.V1.EquipmentInstance>? equippedList = null;
            equipmentByOwner?.TryGetValue(heroId, out equippedList);
            List<DLHH.Protocol.SoulBone.V1.SoulBoneInstance>? boneList = null;
            bonesByOwner?.TryGetValue(heroId, out boneList);
            PromotionBonuses? promotion = hero.Promotions.Count > 0 ? Promotion.GetAttributes(hero) : null;
            Dictionary<string, decimal>? additions = null;
            DLHH.Protocol.Equipment.V1.EquipmentInstance[]? equipped = null;
            if (equippedList is { Count: > 0 })
            {
                equipped = equippedList.ToArray();
                foreach (var item in equipped) AccumulateFiltered(ref additions, Equipment.Attributes(item));
                AccumulateFiltered(ref additions, Equipment.SetAttributes(equipped));
                AccumulateFiltered(ref additions, Equipment.MasterAttributes(equipped, promotion?.StrengthenMasterBonus ?? 0m, promotion?.RefineMasterBonus ?? 0m));
            }
            DLHH.Protocol.SoulBone.V1.SoulBoneInstance[]? equippedBones = null;
            if (boneList is { Count: > 0 })
            {
                equippedBones = boneList.ToArray();
                foreach (var item in equippedBones) AccumulateFiltered(ref additions, SoulBones.Attributes(item));
                AccumulateFiltered(ref additions, SoulBones.MasterAttributes(equippedBones));
            }
            if (soulToolOwners?.Contains(heroId) == true)
                AccumulateFiltered(ref additions, SoulToolSourceCatalog.Shared.HeroAttributes(world, heroId));
            if (divineWingOwners?.Contains(heroId) == true)
                AccumulateFiltered(ref additions, DivineWingSourceCatalog.Shared.HeroAttributes(world, heroId));
            if (soulWeaponOwners?.Contains(heroId) == true)
                AccumulateFiltered(ref additions, SoulWeaponSourceCatalog.Shared.HeroAttributes(world, heroId));
            if (isPrimary)
            {
                AccumulateFiltered(ref additions, DressGrowth.Attributes(world, heroId, dressPvp));
            }
            if (guildResearchNonMaterial is { Count: > 0 } && !isMaterial)
                AccumulateFiltered(ref additions, guildResearchNonMaterial);
            if (isPrimary && nightMarketBuffs is not null)
                AccumulateFiltered(ref additions, NightMarketBuffEffects.Attributes(nightMarketBuffs, hero, primaryIds));
            if (isPrimary)
                AccumulateFiltered(ref additions, DomainAura.GetAttributes(world, hero, promotion?.DomainAuraBonus ?? 0m));
            if (heartMethods?.SoulCore is { } core && !isMaterial)
                AccumulateFiltered(ref additions, soulCoreAttributes ??= _soulCores.Value.CombatAttributes(core));
            if (isPrimary)
            {
                AccumulateAll(ref additions, HiddenWeapons.DiscoveryAttributes(world.HiddenWeapons.SelectMany(block => block.DiscoveredDefinitionIds)));
                var rosterPosition = checked((uint)lineup.MainHeroInstanceIds.IndexOf(heroId) + 1);
                var guard = HiddenWeaponService.Loadouts(world).SingleOrDefault(row => row.Mode == DLHH.Protocol.HiddenWeapon.V1.HiddenWeaponLoadoutMode.Guard && row.Position == rosterPosition);
                if (guard is not null)
                {
                    var weapon = HiddenWeaponService.Items(world).Single(row => row.HiddenWeaponInstanceId == guard.HiddenWeaponInstanceId);
                    AccumulateAll(ref additions, HiddenWeapons.GuardAttributes(weapon, promotion?.HiddenWeaponGuardBonus ?? 0m));
                }
                AccumulateAll(ref additions, blessings);
                AccumulateAll(ref additions, DivinitySourceCatalog.Attributes(world.Divinity.Baseline.LitNodeCount));
                var equippedDefIds = new HashSet<uint>();
                if (equipped is not null) foreach (var item in equipped) equippedDefIds.Add(item.EquipmentDefinitionId);
                if (equippedBones is not null) foreach (var item in equippedBones) equippedDefIds.Add(item.SoulBoneDefinitionId);
                AccumulateAll(ref additions, Formation.Attributes(hero, primary, affinityDefinitions, equippedDefIds, Partners));
            }
            if (heartMethodOwners is not null && (isPrimary || heartMethodOwners.Contains(heroId)))
                AccumulateAll(ref additions, HeartMethodAttributes(heroId, primaryIds, heartMethods));
            if (isPrimary && heartMethods?.Title is { TitleId: not 0 })
                AccumulateAll(ref additions, TitleEffects.Attributes(heartMethods.Title, hero, primaryIds));
            Apply(hero, development[heroId], additions ?? PartnerCatalog.EmptyAdditions);
        }
        var sixHeroPower = primary.Aggregate(0uL, (total, hero) => checked(total + hero.CombatPower));
        var battleLoadout = HiddenWeaponService.Loadouts(world).SingleOrDefault(row => row.Mode == DLHH.Protocol.HiddenWeapon.V1.HiddenWeaponLoadoutMode.Battle);
        var battleWeapon = battleLoadout is null ? null : HiddenWeaponService.Items(world).Single(row => row.HiddenWeaponInstanceId == battleLoadout.HiddenWeaponInstanceId);
        world.Formation.Baseline = FormationHiddenWeaponPower.Attach(world.Formation.Baseline, battleWeapon, sixHeroPower);
    }

    private IEnumerable<KeyValuePair<string, decimal>> HeartMethodAttributes(ulong receiver, HashSet<ulong> primary, HeartMethodContext? context)
    {
        if (context is null) yield break; // Explicit caller assertion: no opened heart-method state exists.
        foreach (var method in context.State.HeartMethods)
            foreach (var row in method.Attributes.Where(row => row.Using))
            {
                var rule = HeartMethods.Attributes[row.AttributeId];
                if (rule.AllFriends ? primary.Contains(receiver) && primary.Contains(method.HeroInstanceId) : method.HeroInstanceId == receiver)
                    yield return new(rule.Stat, rule.Base + method.Level * rule.PerLevel);
            }
    }

    public void Apply(HeroSummary hero, PartnerDevelopmentState partner) => Apply(hero, partner, PartnerCatalog.EmptyAdditions);

    internal void ValidateMaterialProjection(HeroSummary hero, PartnerDevelopmentState partner)
    {
        if (!PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId)) return;
        var expected = hero.Clone();
        Apply(expected, partner);
        if (!expected.Equals(hero))
            throw new InvalidDataException("Saved experience beast panel differs from its real source growth and cultivation.");
    }


    private void Apply(HeroSummary hero, PartnerDevelopmentState partner, IReadOnlyDictionary<string, decimal> formationAdditions)
    {
        if (hero.HeroInstanceId != 1 &&
            partner.SoulStars.Count == 0 && partner.SoulGrids.Count == 0 &&
            partner.TrainingAttack == 0 && partner.TrainingMaxHp == 0 &&
            partner.TrainingDefense == 0 && partner.TrainingMagicDefense == 0 &&
            hero.Promotions.Count == 0 && hero.AwakeningLevel == 0 &&
            hero.AwakeningItemIds.Count == 4 &&
            hero.AwakeningItemIds[0] == 0 && hero.AwakeningItemIds[1] == 0 &&
            hero.AwakeningItemIds[2] == 0 && hero.AwakeningItemIds[3] == 0)
        {
            hero.AwakeningAttack = 0;
            hero.AwakeningHealth = 0;
            hero.AwakeningPhysicalDefense = 0;
            hero.AwakeningMagicDefense = 0;
            hero.AwakeningAttackBasisPoints = 0;
            hero.AwakeningHealthBasisPoints = 0;
            hero.AwakeningPhysicalDefenseBasisPoints = 0;
            hero.AwakeningMagicDefenseBasisPoints = 0;
            Partners.Apply(hero, formationAdditions);
            return;
        }
        // State validation belongs to the service entrance; composition trusts the validated saved cursors.
        var additions = SoulAttributes(partner);
        additions["atk"] += partner.TrainingAttack;
        additions["maxhp"] += partner.TrainingMaxHp;
        additions["def"] += partner.TrainingDefense;
        additions["mdef"] += partner.TrainingMagicDefense;
        foreach (var value in Promotion.GetAttributes(hero).Attributes) additions[value.Key] += value.Value;
        foreach (var value in formationAdditions) additions[value.Key] += value.Value;
        var awakening = Awakening.GetAttributes(hero);
        foreach (var value in awakening.Total) additions[value.Key] += value.Value;
        // The client maps these four fields to atkjx/maxhpjx/defjx/mdefjx: equipped materials only.
        hero.AwakeningAttack = checked((ulong)awakening.Equipped["atk"]);
        hero.AwakeningHealth = checked((ulong)awakening.Equipped["maxhp"]);
        hero.AwakeningPhysicalDefense = checked((ulong)awakening.Equipped["def"]);
        hero.AwakeningMagicDefense = checked((ulong)awakening.Equipped["mdef"]);
        hero.AwakeningAttackBasisPoints = checked((uint)(awakening.Total["atkpercent"] * 10000m));
        hero.AwakeningHealthBasisPoints = checked((uint)(awakening.Total["maxhppercent"] * 10000m));
        hero.AwakeningPhysicalDefenseBasisPoints = checked((uint)(awakening.Total["defpercent"] * 10000m));
        hero.AwakeningMagicDefenseBasisPoints = checked((uint)(awakening.Total["mdefpercent"] * 10000m));
        if (hero.HeroInstanceId != 1)
        {
            Partners.Apply(hero, additions);
            return;
        }
        var ownTalents = Partners.Talents.Sum(Partners.ActiveTalentIds(hero), 0);
        foreach (var value in ownTalents) additions[value.Key] += value.Value;
        var current = Attributes(hero.HeroDefinitionId, hero.BreakthroughLevel, hero.Level, hero.DestinyLevel, additions);
        hero.Attack = current.Attack; hero.Health = current.Health;
        hero.PhysicalDefense = current.Physical; hero.MagicDefense = current.Magic;
        hero.BreakthroughDisplayAttack = current.Attack; hero.BreakthroughDisplayHealth = current.Health;
        hero.BreakthroughDisplayPhysicalDefense = current.Physical; hero.BreakthroughDisplayMagicDefense = current.Magic;
        var next = current;
        if (hero.BreakthroughLevel < Partners.MaximumBreakthrough(hero.HeroDefinitionId))
        {
            var preview = hero.Clone(); preview.BreakthroughLevel++;
            var nextTalents = Partners.Talents.Sum(Partners.ActiveTalentIds(preview), 0);
            var nextAdditions = additions.ToDictionary(value => value.Key,
                value => value.Value - ownTalents[value.Key] + nextTalents[value.Key]);
            next = Attributes(hero.HeroDefinitionId, preview.BreakthroughLevel, hero.Level, hero.DestinyLevel, nextAdditions);
        }
        hero.NextBreakthroughAttack = next.Attack; hero.NextBreakthroughHealth = next.Health;
        hero.NextBreakthroughPhysicalDefense = next.Physical; hero.NextBreakthroughMagicDefense = next.Magic;
        var row = _growth[(hero.HeroDefinitionId, hero.BreakthroughLevel)];
        uint Ppm(string key, decimal basis) => checked((uint)Math.Round(
            (basis + additions[key]) * 1_000_000m, MidpointRounding.ToEven));
        hero.CriticalChancePartsPerMillion = Ppm("crichance", row.AdvancedAttributes["crichance"]);
        hero.DamageAddPartsPerMillion = Ppm("damadd", row.AdvancedAttributes["damadd"]);
        hero.AntiCriticalChancePartsPerMillion = Ppm("anticrichance", row.AdvancedAttributes["anticrichance"]);
        hero.DamageReducePartsPerMillion = Ppm("hurtsub", row.AdvancedAttributes["hurtsub"]);
        hero.HitPartsPerMillion = Ppm("hit", row.AdvancedAttributes["hit"]);
        hero.DodgePartsPerMillion = Ppm("dodge", row.AdvancedAttributes["dodge"]);
        // The published main growth rows have no base PVP or faction bonus; the naked world projection confirms zero.
        hero.PvpDamageAddPartsPerMillion = Ppm("pvpdamadd", 0m);
        hero.PvpDamageReducePartsPerMillion = Ppm("pvpdamsub", 0m);
        hero.GoodDamageAddPartsPerMillion = Ppm("damaddshan", 0m);
        hero.GoodDamageReducePartsPerMillion = Ppm("hurtsubshan", 0m);
        hero.BeastDamageAddPartsPerMillion = Ppm("damaddshou", 0m);
        hero.BeastDamageReducePartsPerMillion = Ppm("hurtsubshou", 0m);
        hero.EvilDamageAddPartsPerMillion = Ppm("damadde", 0m);
        hero.EvilDamageReducePartsPerMillion = Ppm("hurtsube", 0m);
        hero.NeutralDamageAddPartsPerMillion = Ppm("damaddzhongli", 0m);
        hero.NeutralDamageReducePartsPerMillion = Ppm("hurtsubzhongli", 0m);
        hero.AdvancedAttributesConfirmed = true;
        hero.CombatPower = HeroCombatPower.Calculate(hero);
    }

    internal ulong RequiredExperience(uint level) => level == 180 ? 0 : _requiredExperience[checked((int)level)];

    private (ulong Attack, ulong Health, ulong Physical, ulong Magic) Attributes(uint definitionId, uint breakthrough,
        uint level, uint destinyLevel, IReadOnlyDictionary<string, decimal> additions)
    {
        var row = _growth[(definitionId, breakthrough)];
        var growth = checked((ulong)level - 1);
        var destiny = 0.06m * checked(destinyLevel - 1);
        static ulong Final(decimal value) => checked((ulong)Math.Round(value, MidpointRounding.ToEven));
        return (Final((row.Attack + row.AttackPerLevel * growth + additions["atk"]) *
                (1m + row.AttackPercent + additions["atkpercent"] + destiny)),
            Final((row.Health + row.HealthPerLevel * growth + additions["maxhp"]) *
                (1m + row.HealthPercent + additions["maxhppercent"] + destiny)),
            Final((row.Physical + row.PhysicalPerLevel * growth + additions["def"]) *
                (1m + row.PhysicalPercent + additions["defpercent"] + destiny)),
            Final((row.Magic + row.MagicPerLevel * growth + additions["mdef"]) *
                (1m + row.MagicPercent + additions["mdefpercent"] + destiny)));
    }

    private Dictionary<string, decimal> SoulAttributes(PartnerDevelopmentState partner)
    {
        var attributes = PartnerTalentCatalog.CreateZeroAttributes();
        void Add(uint level, uint experience, Func<uint, SoulCultivationRow> lookup)
        {
            // Source ProgressValue uses the completed row's cumulative total and the next row's per-EXP value.
            if (level > 0)
                foreach (var value in lookup(level).MaxValueTotal) attributes[value.Key] += value.Value;
            if (experience > 0)
                foreach (var value in lookup(level + 1).AddValue) attributes[value.Key] += value.Value * experience;
        }
        foreach (var star in partner.SoulStars)
            Add(star.Level, star.Experience, level => Cultivation.SoulStar(star.Position, level));
        foreach (var grid in partner.SoulGrids)
            Add(grid.Level, grid.Experience, level => Cultivation.SoulGrid(grid.Type, level));
        return attributes;
    }

    private static ulong Amount(JsonElement row, string name) => checked((ulong)row.GetProperty(name).GetDecimal());
    private static byte[] ReadVerified(string path, string expected)
    {
        var bytes = File.ReadAllBytes(path);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != expected)
            throw new InvalidDataException($"Hero growth catalog does not match the verified source: {Path.GetFileName(path)}.");
        return bytes;
    }

    private sealed record GrowthRow(uint DefinitionId, uint Breakthrough, ulong Attack, ulong Health, ulong Physical, ulong Magic,
        ulong AttackPerLevel, ulong HealthPerLevel, ulong PhysicalPerLevel, ulong MagicPerLevel,
        decimal AttackPercent, decimal HealthPercent, decimal PhysicalPercent, decimal MagicPercent,
        IReadOnlyDictionary<string, decimal> AdvancedAttributes);
}
