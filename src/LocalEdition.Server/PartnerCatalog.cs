using System.Collections.Concurrent;
using System.Text.Json;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.PartnerDevelopment.V1;

namespace LocalEdition.Server;

public sealed record PartnerDefinition(uint Id, string Name, uint FragmentId, uint FragmentsPerHero,
    uint Color, ulong BaseExperience, uint ExperienceType, bool IsFengshenAllowed, uint MaximumFengshenLevel,
    bool IsSoulAllowed, bool IsDestinyAllowed, bool IsAwakeningAllowed);
public sealed record PartnerBreakthroughRow(uint Level, uint MinimumLevel, ulong StoneCost, ulong CoinCost, uint PartnerCost);
public sealed record PartnerFengshenRow(uint Level, ulong CoinCost, uint ItemId, ulong ItemCost, ulong FragmentCost);

public sealed class PartnerCatalog
{
    public const int MaximumOwnedCount = 99_999;
    // The source and the already-signed V1 response must both keep this item when adding a future catalog.
    internal const uint FrozenFengshenV1ItemId = 40352;

    private readonly Dictionary<uint, PartnerDefinition> _definitions;
    private readonly Dictionary<uint, PartnerDefinition> _fragments;
    private readonly Dictionary<uint, PartnerSource> _sources;
    private readonly Dictionary<(uint Definition, uint Breakthrough), Growth> _growth;
    private readonly Dictionary<(uint Profile, uint Stage), FourGrowth> _fengshenGrowth;
    private readonly Dictionary<uint, PartnerBreakthroughRow> _breakthrough;
    private readonly Dictionary<uint, PartnerBreakthroughRow> _starterBreakthrough;
    private readonly Dictionary<uint, PartnerFengshenRow> _fengshen;
    private readonly Dictionary<(uint Color, uint Level), (ulong Required, ulong Total)> _experience;
    private readonly Dictionary<uint, PartnerDefinition> _experienceMaterials = [];
    private readonly Dictionary<uint, HeroSummary> _experienceMaterialInitial = [];
    private readonly IReadOnlyDictionary<uint, WhitePartnerRule> _whitePartners;
    private readonly SoulSpiritCatalog _soulSpirit;
    private readonly ConcurrentDictionary<(uint Definition, uint Breakthrough, bool Upgraded, bool Gold), IReadOnlyDictionary<string, decimal>> _talentSums = new();
    internal static readonly IReadOnlyDictionary<string, decimal> EmptyAdditions = new Dictionary<string, decimal>(0, StringComparer.Ordinal);

    public IReadOnlyCollection<PartnerDefinition> Definitions => _definitions.Values;
    public PartnerTalentCatalog Talents { get; }

    // HeroGrowth supplies both roots only after verifying their fixed APK source hashes.
    internal PartnerCatalog(JsonElement formation, JsonElement development, IReadOnlyDictionary<uint, WhitePartnerRule> whitePartners, SoulSpiritCatalog soulSpirit)
    {
        _whitePartners = whitePartners; _soulSpirit = soulSpirit;
        Talents = new PartnerTalentCatalog(development, soulSpirit);
        var compose = development.GetProperty("partnerFragmentComposeRules").EnumerateArray()
            .Where(row => row.GetProperty("requiredCount").GetUInt32() > 0)
            .ToDictionary(row => row.GetProperty("color").GetUInt32(), row => row.GetProperty("requiredCount").GetUInt32());
        var sourceRows = development.GetProperty("partners").EnumerateArray()
            .Where(row => !row.GetProperty("isStarter").GetBoolean() &&
                (IsWhiteMaterialDefinition(row.GetProperty("definitionId").GetUInt32()) ||
                 row.GetProperty("color").GetUInt32() == 2 && row.GetProperty("experienceType").GetUInt32() == 0 ||
                 row.GetProperty("fragmentDefinitionId").GetUInt32() > 0 &&
                 compose.ContainsKey(row.GetProperty("color").GetUInt32()))).ToArray();
        _definitions = sourceRows.Select(row =>
        {
            var color = row.GetProperty("color").GetUInt32();
            var allowed = (color is 5 or 6) && row.GetProperty("featureOpen")[6].GetUInt32() != 0;
            var fragment = row.GetProperty("fragmentDefinitionId").GetUInt32();
            return new PartnerDefinition(row.GetProperty("definitionId").GetUInt32(), row.GetProperty("name").GetString()!,
                fragment, fragment == 0 ? 0 : compose[color], color,
                row.GetProperty("baseExp").GetUInt64(), row.GetProperty("experienceType").GetUInt32(),
                allowed, allowed ? (color == 5 ? 24u : 12u) : 0u,
                row.GetProperty("featureOpen")[3].GetUInt32() != 0, row.GetProperty("featureOpen")[4].GetUInt32() != 0,
                row.GetProperty("featureOpen")[5].GetUInt32() != 0);
        }).ToDictionary(row => row.Id);
        _fragments = _definitions.Values.Where(row => row.FragmentId != 0).ToDictionary(row => row.FragmentId);
        var allFormationRows = formation.GetProperty("partners").EnumerateArray()
            .ToDictionary(row => row.GetProperty("definitionId").GetUInt32());
        var formationRows = allFormationRows.Where(row => _definitions.ContainsKey(row.Key) || IsMaterialDefinition(row.Key)).ToDictionary(row => row.Key, row => row.Value);
        var metadata = sourceRows.Concat(development.GetProperty("partners").EnumerateArray()
            .Where(row => DivinitySourceCatalog.IsProtagonistDefinition(row.GetProperty("definitionId").GetUInt32()) ||
                IsMaterialDefinition(row.GetProperty("definitionId").GetUInt32()))).ToArray();
        _sources = metadata.ToDictionary(row => row.GetProperty("definitionId").GetUInt32(), row => new PartnerSource(
            row.GetProperty("attributeType").GetUInt32(),
            allFormationRows[row.GetProperty("definitionId").GetUInt32()].GetProperty("faction").GetUInt32(),
            row.GetProperty("color").GetUInt32(), row.GetProperty("isStarter").GetBoolean(),
            row.GetProperty("talentIds").EnumerateArray().Select(id => id.GetUInt32()).ToArray(),
            row.GetProperty("upgradedTalentIds").EnumerateArray().Select(id => id.GetUInt32()).ToArray()));
        foreach (var row in metadata)
            if (row.GetProperty("talentCount").GetUInt32() != MaximumBreakthrough(row.GetProperty("definitionId").GetUInt32()))
                throw new InvalidDataException("Partner talentCount disagrees with its complete breakthrough talent sequence.");
        foreach (var rainbowId in new[] { DivinitySourceCatalog.MaleRainbowDefinitionId, DivinitySourceCatalog.FemaleRainbowDefinitionId })
        {
            var gold = _sources[DivinitySourceCatalog.GrowthFallbackDefinition(rainbowId)];
            _sources.Add(rainbowId, new PartnerSource(
                gold.AttributeType,
                gold.Faction,
                DivinitySourceCatalog.RainbowProtagonistQuality,
                true,
                gold.Talents.Select(id => DivinitySourceCatalog.RainbowTalentId(id, offensive: false)).ToArray(),
                gold.Talents.Select(id => DivinitySourceCatalog.RainbowTalentId(id, offensive: true)).ToArray()));
        }
        _growth = formationRows.SelectMany(partner => partner.Value.GetProperty("growthVariants").EnumerateArray()
                .Where(row => row.GetProperty("breakthroughLevel").GetUInt32() <= MaximumBreakthrough(partner.Key))
                .Select(row => (partner.Key, Breakthrough: row.GetProperty("breakthroughLevel").GetUInt32(),
                    Growth: new Growth(ReadFour(row), row.GetProperty("atkPercent").GetDecimal(),
                        row.GetProperty("maxHpPercent").GetDecimal(), row.GetProperty("defPercent").GetDecimal(),
                        row.GetProperty("magicDefPercent").GetDecimal(), row.GetProperty("criticalChance").GetDecimal(),
                        row.GetProperty("damageAdd").GetDecimal(), row.GetProperty("antiCriticalChance").GetDecimal(),
                        row.GetProperty("damageSub").GetDecimal(), row.GetProperty("hit").GetDecimal() - 1m,
                        row.GetProperty("dodge").GetDecimal()))))
            .ToDictionary(row => (row.Key, row.Breakthrough), row => row.Growth);
        _fengshenGrowth = development.GetProperty("fengshenGrowths").EnumerateArray()
            .SelectMany(profile => profile.GetProperty("stages").EnumerateArray()
                .Select(row => (Profile: profile.GetProperty("growthId").GetUInt32(), Stage: row.GetProperty("stage").GetUInt32(),
                    Growth: ReadFour(row))))
            .ToDictionary(row => (row.Profile, row.Stage), row => row.Growth);
        _breakthrough = development.GetProperty("breakthroughLevels").EnumerateArray()
            .Where(row => row.GetProperty("breakthroughLevel").GetUInt32() is >= 1 and <= 18)
            .Select(row => new PartnerBreakthroughRow(row.GetProperty("breakthroughLevel").GetUInt32(),
                row.GetProperty("minimumPartnerLevel").GetUInt32(), row.GetProperty("otherStoneCost").GetUInt64(),
                row.GetProperty("boundCoinCost").GetUInt64(), row.GetProperty("otherPartnerCost").GetUInt32()))
            .ToDictionary(row => row.Level);
        _starterBreakthrough = development.GetProperty("breakthroughLevels").EnumerateArray()
            .Where(row => row.GetProperty("breakthroughLevel").GetUInt32() is >= 1 and <= 18)
            .Select(row => new PartnerBreakthroughRow(row.GetProperty("breakthroughLevel").GetUInt32(),
                row.GetProperty("minimumPartnerLevel").GetUInt32(), row.GetProperty("starterStoneCost").GetUInt64(),
                row.GetProperty("boundCoinCost").GetUInt64(), row.GetProperty("starterPartnerCost").GetUInt32()))
            .ToDictionary(row => row.Level);
        _fengshen = development.GetProperty("fengshenConsumes").EnumerateArray().Select(row =>
        {
            var item = row.GetProperty("itemCosts").EnumerateArray().Single();
            if (item.GetProperty("rewardType").GetUInt32() != 4 || item.GetProperty("definitionId").GetUInt32() != FrozenFengshenV1ItemId)
                throw new InvalidDataException($"Verified fengshen V1 source cost is not the expected item {FrozenFengshenV1ItemId}.");
            return new PartnerFengshenRow(row.GetProperty("level").GetUInt32(), row.GetProperty("boundCoinCost").GetUInt64(),
                item.GetProperty("definitionId").GetUInt32(), item.GetProperty("quantity").GetUInt64(),
                row.GetProperty("fragmentCost").GetUInt64());
        }).ToDictionary(row => row.Level);
        _experience = development.GetProperty("upgradeLevels").EnumerateArray()
            .SelectMany(row => _definitions.Values.Select(partner => partner.Color).Distinct().Select(color => (Color: color, Level: row.GetProperty("level").GetUInt32(),
                Required: row.GetProperty("expByColor")[checked((int)color - 1)].GetUInt64(),
                Total: row.GetProperty("totalExpByColor")[checked((int)color - 1)].GetUInt64())))
            .ToDictionary(row => (row.Color, row.Level), row => (row.Required, row.Total));
        // All three source beasts are loadable; a definition alone is not a normal producer.
        foreach (var material in development.GetProperty("partners").EnumerateArray().Where(row => IsMaterialDefinition(row.GetProperty("definitionId").GetUInt32())))
        {
        var id = material.GetProperty("definitionId").GetUInt32();
        var materialFormation = formation.GetProperty("partners").EnumerateArray().Single(row => row.GetProperty("definitionId").GetUInt32() == id);
        var materialGrowth = materialFormation.GetProperty("growthVariants").EnumerateArray().Single();
        if (material.GetProperty("experienceType").GetUInt32() != 1 || material.GetProperty("fragmentDefinitionId").GetUInt32() != 0 ||
            materialGrowth.GetProperty("breakthroughLevel").GetUInt32() != 0 || material.GetProperty("talentIds").GetArrayLength() != 0)
            throw new InvalidDataException("Verified experience material is not the published level-one, no-fragment/no-talent definition.");
        _experienceMaterials.Add(id, new PartnerDefinition(id, material.GetProperty("name").GetString()!, 0, 0,
            material.GetProperty("color").GetUInt32(), material.GetProperty("baseExp").GetUInt64(), 1, false, 0,
            material.GetProperty("featureOpen")[3].GetUInt32() != 0, material.GetProperty("featureOpen")[4].GetUInt32() != 0,
            material.GetProperty("featureOpen")[5].GetUInt32() != 0));
        var four = ReadFour(materialGrowth);
        static ulong Amount(decimal value) => checked((ulong)Math.Round(value, MidpointRounding.ToEven));
        uint Ppm(string name, decimal offset = 0m) => checked((uint)Math.Round((materialGrowth.GetProperty(name).GetDecimal() + offset) * 1000000m, MidpointRounding.ToEven));
        var initial = new HeroSummary
        {
            HeroDefinitionId = id, Level = 1, DestinyLevel = 1, AwakeningItemIds = { 0u, 0u, 0u, 0u },
            Attack = Amount(four.Attack), Health = Amount(four.Health), PhysicalDefense = Amount(four.Physical), MagicDefense = Amount(four.Magic),
            BreakthroughDisplayAttack = Amount(four.Attack), BreakthroughDisplayHealth = Amount(four.Health),
            BreakthroughDisplayPhysicalDefense = Amount(four.Physical), BreakthroughDisplayMagicDefense = Amount(four.Magic),
            CriticalChancePartsPerMillion = Ppm("criticalChance"), AntiCriticalChancePartsPerMillion = Ppm("antiCriticalChance"),
            DamageAddPartsPerMillion = Ppm("damageAdd"), DamageReducePartsPerMillion = Ppm("damageSub"),
            HitPartsPerMillion = Ppm("hit", -1m), DodgePartsPerMillion = Ppm("dodge"), AdvancedAttributesConfirmed = true
        };
        initial.CombatPower = HeroCombatPower.Calculate(initial);
        _experienceMaterialInitial.Add(id, initial);
        }
        if (!_experienceMaterials.Keys.Order().SequenceEqual(new uint[] { 24511, 24521, 24531 }))
            throw new InvalidDataException("Published experience-partner source definitions are incomplete.");
        ValidateSource();
    }

    public static bool IsMaterialDefinition(uint id) => id is 24511 or 24521 or 24531;
    public static bool IsWhiteMaterialDefinition(uint id) => id is >= 24601 and <= 24711 && (id - 24601) % 10 == 0;
    public static bool IsExperienceMaterialDefinition(uint id) => IsMaterialDefinition(id) || IsWhiteMaterialDefinition(id);
    public uint InitialLevel(uint id) => IsWhiteMaterialDefinition(id) ? _whitePartners[id].InitialLevel : 1u;
    public bool CanGrant(uint id) => IsMaterialDefinition(id) || _definitions.ContainsKey(id);
    public PartnerDefinition ByDefinition(uint id) => IsMaterialDefinition(id) ? _experienceMaterials[id] : _definitions[id];
    public PartnerDefinition ByFragment(uint fragmentId) => _fragments[fragmentId];
    public ulong RequiredExperience(uint definitionId, uint currentLevel) =>
        currentLevel == 180 ? 0 : _experience[(ByDefinition(definitionId).Color, checked(currentLevel + 1))].Required;
    public ulong TotalExperience(uint definitionId, uint level) => _experience[(ByDefinition(definitionId).Color, level)].Total;
    public PartnerBreakthroughRow Breakthrough(uint nextLevel) => _breakthrough[nextLevel];
    public uint MaximumBreakthrough(uint definitionId) => IsMaterialDefinition(definitionId) ? 0u : checked((uint)_sources[definitionId].Talents.Length);
    public PartnerBreakthroughRow Breakthrough(uint definitionId, uint nextLevel)
    {
        if (nextLevel == 0 || nextLevel > MaximumBreakthrough(definitionId))
            throw new ArgumentOutOfRangeException(nameof(nextLevel), "Breakthrough level is outside this definition's published talent range.");
        return (_sources[definitionId].IsStarter ? _starterBreakthrough : _breakthrough)[nextLevel];
    }

    public void ValidateBreakthrough(HeroSummary hero, uint playerLevel)
    {
        // Command73's player5 entry gate does not invalidate an already held +1 after an approved manual downgrade.
        if (hero.BreakthroughLevel > MaximumBreakthrough(hero.HeroDefinitionId) ||
            hero.BreakthroughLevel > 0 && (playerLevel < Breakthrough(hero.HeroDefinitionId, hero.BreakthroughLevel).MinimumLevel ||
                hero.Level < Breakthrough(hero.HeroDefinitionId, hero.BreakthroughLevel).MinimumLevel))
            throw new InvalidDataException("Saved partner breakthrough exceeds its definition's talent count or source level gate.");
    }
    public PartnerFengshenRow Fengshen(uint definitionId, uint nextLevel)
    {
        var definition = ByDefinition(definitionId);
        if (!definition.IsFengshenAllowed || nextLevel == 0 || nextLevel > definition.MaximumFengshenLevel)
            throw new ArgumentOutOfRangeException(nameof(nextLevel), "Fengshen level is outside this partner's published range.");
        return _fengshen[checked(nextLevel + (definition.Color == 6 ? 12u : 0u))] with { Level = nextLevel };
    }

    public HeroSummary CreateHero(uint definitionId, ulong instanceId)
    {
        _ = ByDefinition(definitionId);
        if (instanceId <= 1) throw new ArgumentOutOfRangeException(nameof(instanceId), "Ordinary partner IDs must be greater than the reserved protagonist ID.");
        if (IsMaterialDefinition(definitionId))
        {
            var material = _experienceMaterialInitial[definitionId].Clone();
            material.HeroInstanceId = instanceId;
            return material;
        }
        var hero = new HeroSummary
        {
            HeroInstanceId = instanceId, HeroDefinitionId = definitionId, Level = InitialLevel(definitionId), DestinyLevel = 1,
            AwakeningItemIds = { 0u, 0u, 0u, 0u }, AdvancedAttributesConfirmed = true
        };
        Apply(hero);
        return hero;
    }

    public IReadOnlyList<uint> ActiveTalentIds(HeroSummary hero)
    {
        if (IsMaterialDefinition(hero.HeroDefinitionId)) return [];
        if (DivinitySourceCatalog.IsRainbowProtagonistDefinition(hero.HeroDefinitionId))
        {
            var source = _sources[hero.HeroDefinitionId];
            var talents = DivinityWireProtocol.IsOffensiveAura(hero) ? source.UpgradedTalents : source.Talents;
            return talents.Take(checked((int)hero.BreakthroughLevel)).ToArray();
        }
        return TalentIds(hero.HeroDefinitionId, hero.BreakthroughLevel, hero.AscensionLevel, hero.GoldAdvanced);
    }

    // Initial creation and independent base-growth checks have no PartnerState cultivation additions.
    public void Apply(HeroSummary hero) => Apply(hero, EmptyAdditions);

    public void Apply(HeroSummary hero, IReadOnlyDictionary<string, decimal> additions)
    {
        var current = Calculate(hero, hero.BreakthroughLevel, additions);
        hero.Attack = current.Attack; hero.Health = current.Health;
        hero.PhysicalDefense = current.Physical; hero.MagicDefense = current.Magic;
        hero.BreakthroughDisplayAttack = current.Attack; hero.BreakthroughDisplayHealth = current.Health;
        hero.BreakthroughDisplayPhysicalDefense = current.Physical; hero.BreakthroughDisplayMagicDefense = current.Magic;
        if (!IsExperienceMaterialDefinition(hero.HeroDefinitionId))
        {
            var next = hero.BreakthroughLevel == MaximumBreakthrough(hero.HeroDefinitionId) ? current :
                Calculate(hero, checked(hero.BreakthroughLevel + 1), additions);
            hero.NextBreakthroughAttack = next.Attack; hero.NextBreakthroughHealth = next.Health;
            hero.NextBreakthroughPhysicalDefense = next.Physical; hero.NextBreakthroughMagicDefense = next.Magic;
        }
        var row = _growth[(hero.HeroDefinitionId, hero.BreakthroughLevel)];
        var talents = current.Talents;
        uint Ppm(string key, decimal basis = 0m) => checked((uint)Math.Round((basis + talents[key]) * 1_000_000m, MidpointRounding.ToEven));
        hero.CriticalChancePartsPerMillion = Ppm("crichance", row.Critical);
        hero.DamageAddPartsPerMillion = Ppm("damadd", row.DamageAdd);
        hero.AntiCriticalChancePartsPerMillion = Ppm("anticrichance", row.AntiCritical);
        hero.DamageReducePartsPerMillion = Ppm("hurtsub", row.DamageReduce);
        hero.HitPartsPerMillion = Ppm("hit", row.Hit);
        hero.DodgePartsPerMillion = Ppm("dodge", row.Dodge);
        hero.PvpDamageAddPartsPerMillion = Ppm("pvpdamadd");
        hero.PvpDamageReducePartsPerMillion = Ppm("pvpdamsub");
        hero.GoodDamageAddPartsPerMillion = Ppm("damaddshan");
        hero.GoodDamageReducePartsPerMillion = Ppm("hurtsubshan");
        hero.BeastDamageAddPartsPerMillion = Ppm("damaddshou");
        hero.BeastDamageReducePartsPerMillion = Ppm("hurtsubshou");
        hero.EvilDamageAddPartsPerMillion = Ppm("damadde");
        hero.EvilDamageReducePartsPerMillion = Ppm("hurtsube");
        hero.NeutralDamageAddPartsPerMillion = Ppm("damaddzhongli");
        hero.NeutralDamageReducePartsPerMillion = Ppm("hurtsubzhongli");
        hero.AdvancedAttributesConfirmed = true;
        hero.CombatPower = HeroCombatPower.Calculate(hero);
    }

    public void Validate(HeroSummary hero, uint playerLevel, PartnerDevelopmentState partner)
    {
        PartnerDefinition definition;
        if (IsMaterialDefinition(hero.HeroDefinitionId)) definition = _experienceMaterials[hero.HeroDefinitionId];
        else if (!_definitions.TryGetValue(hero.HeroDefinitionId, out definition!))
            throw new InvalidDataException("Saved ordinary partner definition has no supported source.");
        if (hero.HeroInstanceId <= 1 ||
            partner.HeroInstanceId != hero.HeroInstanceId || playerLevel is < 1 or > 180 || hero.Level < InitialLevel(hero.HeroDefinitionId) ||
            hero.Level > Math.Max(playerLevel, InitialLevel(hero.HeroDefinitionId)))
            throw new InvalidDataException("Saved ordinary partner identity or player/partner level is invalid.");
        // Manual player-level changes preserve valid partner EXP; only an actual upgrade reaching the player cap discards overflow.
        if (hero.Experience != 0 && (hero.Level == 180 || hero.Experience >= RequiredExperience(hero.HeroDefinitionId, hero.Level)))
            throw new InvalidDataException("Saved ordinary partner experience exceeds its next source level or the published level-180 maximum.");
        ValidateBreakthrough(hero, playerLevel);
        if (hero.AscensionLevel > definition.MaximumFengshenLevel || hero.AscensionLevel > 0 && hero.BreakthroughLevel < 8)
            throw new InvalidDataException("Saved ordinary partner breakthrough or fengshen cursor is outside the implemented source range.");
        // Common soul/destiny/awakening shape and source validation runs at HeroDevelopmentService.ReadRole.
        _soulSpirit.Validate(hero);
        if (hero.StarLevel>5||hero.StarLevel>0&&!PartnerStarService.Eligible(hero,this)||hero.SpecialTrainingLocked || hero.RecoveryBlocked)
            throw new InvalidDataException("Saved ordinary partner contains unsupported star, soul-spirit or gold advancement state.");
        ValidateMaterialShape(hero, partner);
    }

    internal static void ValidateMaterialShape(HeroSummary hero, PartnerDevelopmentState partner)
    {
        if (!IsExperienceMaterialDefinition(hero.HeroDefinitionId)) return;
        if (hero.BreakthroughLevel != 0 || hero.AscensionLevel != 0 || hero.StarLevel != 0 || hero.GoldAdvanced ||
            hero.SpecialTrainingLocked || hero.RecoveryBlocked || hero.Promotions.Count != 0 || hero.SoulSpirits.Count != 0 ||
            hero.AwakeningLevel != 0 || hero.AwakeningItemIds.Any(id => id != 0) ||
            hero.AwakeningAttack != 0 || hero.AwakeningHealth != 0 || hero.AwakeningPhysicalDefense != 0 || hero.AwakeningMagicDefense != 0 ||
            hero.AwakeningAttackBasisPoints != 0 || hero.AwakeningHealthBasisPoints != 0 ||
            hero.AwakeningPhysicalDefenseBasisPoints != 0 || hero.AwakeningMagicDefenseBasisPoints != 0 ||
            hero.NextBreakthroughAttack != 0 || hero.NextBreakthroughHealth != 0 || hero.NextBreakthroughPhysicalDefense != 0 || hero.NextBreakthroughMagicDefense != 0 ||
            partner.TrainingAttack != 0 || partner.TrainingDefense != 0 || partner.TrainingMagicDefense != 0 || partner.TrainingMaxHp != 0 || partner.TrainingPending is not null)
            throw new InvalidDataException("Saved experience material contains a source-disabled cultivation or training state.");
    }

    private IReadOnlyList<uint> TalentIds(uint definitionId, uint breakthrough, uint fengshen, bool gold = false)
    {
        var source = _sources[definitionId];
        return (gold ? _soulSpirit.Partners[definitionId].Talents : source.Color == 5 && fengshen >= 12 ? source.UpgradedTalents : source.Talents)
            .Take(checked((int)breakthrough)).ToArray();
    }

    private IReadOnlyDictionary<string, decimal> BaseTalents(uint definitionId, uint breakthrough, uint fengshen, bool gold)
    {
        var source = _sources[definitionId];
        if (source.Faction > 4)
            throw new ArgumentOutOfRangeException(nameof(source.Faction), "Source faction must be zero through four.");
        if (breakthrough == 0) return PartnerTalentCatalog.ZeroAttributes;
        var upgraded = !gold && source.Color == 5 && fengshen >= 12;
        return _talentSums.GetOrAdd((definitionId, breakthrough, upgraded, gold), key =>
            Talents.Sum(TalentIds(key.Definition, key.Breakthrough, key.Upgraded ? 12u : 0u, key.Gold), _sources[key.Definition].Faction));
    }

    private Attributes Calculate(HeroSummary hero, uint breakthrough, IReadOnlyDictionary<string, decimal> additions)
    {
        var definitionId=hero.HeroDefinitionId;var level=hero.Level;var fengshen=hero.AscensionLevel;var destinyLevel=hero.DestinyLevel;
        var row = _growth[(definitionId, breakthrough)];
        var baseTalents = BaseTalents(definitionId, breakthrough, fengshen, hero.GoldAdvanced);
        IReadOnlyDictionary<string, decimal> talents;
        if (additions.Count == 0 && !hero.GoldAdvanced && hero.SoulSpirits.Count == 0)
        {
            talents = baseTalents;
        }
        else
        {
            var merged = new Dictionary<string, decimal>(baseTalents, StringComparer.Ordinal);
            foreach (var addition in additions) merged[addition.Key] += addition.Value;
            if (hero.GoldAdvanced || hero.SoulSpirits.Count > 0)
                foreach (var addition in _soulSpirit.Attributes(hero, breakthrough)) merged[addition.Key] += addition.Value;
            talents = merged;
        }
        var extra = FengshenAttributes(definitionId, level, breakthrough, fengshen);
        var levels = checked(level - 1);
        var destiny = 0.06m * checked(destinyLevel - 1);
        ulong Final(decimal value) => checked((ulong)Math.Round(value*(1m+0.05m*hero.StarLevel), MidpointRounding.ToEven));
        return new Attributes(
            Final((row.Four.Attack + row.Four.AttackPerLevel * levels + talents["atk"] + extra.Attack) * (1m + row.AttackPercent + talents["atkpercent"] + destiny)),
            Final((row.Four.Health + row.Four.HealthPerLevel * levels + talents["maxhp"] + extra.Health) * (1m + row.HealthPercent + talents["maxhppercent"] + destiny)),
            Final((row.Four.Physical + row.Four.PhysicalPerLevel * levels + talents["def"] + extra.Physical) * (1m + row.PhysicalPercent + talents["defpercent"] + destiny)),
            Final((row.Four.Magic + row.Four.MagicPerLevel * levels + talents["mdef"] + extra.Magic) * (1m + row.MagicPercent + talents["mdefpercent"] + destiny)), talents);
    }

    private (decimal Attack, decimal Health, decimal Physical, decimal Magic) FengshenAttributes(
        uint definitionId, uint level, uint breakthrough, uint fengshen)
    {
        if (fengshen == 0) return (0m, 0m, 0m, 0m);
        var profile = checked(_sources[definitionId].AttributeType * 10 + breakthrough + 1);
        var first = ByDefinition(definitionId).Color == 6 ? 13u : 1u;
        var end = checked(fengshen + first - 1);
        decimal attack = 0m, health = 0m, physical = 0m, magic = 0m;
        uint milestone = 0;
        for (var stage = first; stage <= end; stage++)
        {
            var row = _fengshenGrowth[(profile, stage)];
            attack += row.Attack; health += row.Health; physical += row.Physical; magic += row.Magic;
            if (stage % 4 == 0) milestone = stage;
        }
        if (milestone != 0)
        {
            var current = _fengshenGrowth[(profile, milestone)];
            var zero = _fengshenGrowth[(profile, 0)];
            var levels = checked(level - 1);
            attack += (current.AttackPerLevel - zero.AttackPerLevel) * levels - zero.Attack;
            health += (current.HealthPerLevel - zero.HealthPerLevel) * levels - zero.Health;
            physical += (current.PhysicalPerLevel - zero.PhysicalPerLevel) * levels - zero.Physical;
            magic += (current.MagicPerLevel - zero.MagicPerLevel) * levels - zero.Magic;
        }
        return (attack, health, physical, magic);
    }

    private void ValidateSource()
    {
        if (_definitions.Count != 221 || _fragments.Count != 151 || _definitions.Values.Count(row => row.IsFengshenAllowed) != 44 ||
            _breakthrough.Count != 18 || _starterBreakthrough.Count != 18 || _fengshen.Count != 24)
            throw new InvalidDataException("Verified ordinary partner catalog has an incomplete composition, breakthrough or fengshen range.");
        foreach (var definition in _definitions.Values)
        {
            var maximumBreakthrough = MaximumBreakthrough(definition.Id);
            for (uint breakthrough = 0; breakthrough <= maximumBreakthrough; breakthrough++)
            {
                _ = _growth[(definition.Id, breakthrough)];
                if (breakthrough > 0)
                {
                    var source = _sources[definition.Id];
                    _ = Talents.Talent(source.Talents[checked((int)breakthrough - 1)]);
                    if (definition.Color == 5) _ = Talents.Talent(source.UpgradedTalents[checked((int)breakthrough - 1)]);
                }
            }
            if (definition.IsFengshenAllowed)
                for (uint breakthrough = 8; breakthrough <= maximumBreakthrough; breakthrough++)
                    for (uint stage = 0; stage <= 24; stage++)
                        _ = _fengshenGrowth[(checked(_sources[definition.Id].AttributeType * 10 + breakthrough + 1), stage)];
            for (uint level = 1; level <= 180; level++) _ = _experience[(definition.Color, level)];
            if (IsWhiteMaterialDefinition(definition.Id) && (definition.Color != 1 || definition.ExperienceType != 1 || definition.FragmentId != 0 ||
                definition.BaseExperience != _whitePartners[definition.Id].BaseExperience || _sources[definition.Id].Faction != 0 ||
                _sources[definition.Id].Talents.Length != 0 ||
                checked(definition.BaseExperience + TotalExperience(definition.Id, InitialLevel(definition.Id))) != _whitePartners[definition.Id].SellSoulCoins))
                throw new InvalidDataException("White experience partner differs from its verified initial-level, feed/sale or no-faction source.");
        }
    }

    private static FourGrowth ReadFour(JsonElement row) => new(row.GetProperty("atk").GetDecimal(), row.GetProperty("maxHp").GetDecimal(),
        row.GetProperty("def").GetDecimal(), row.GetProperty("magicDef").GetDecimal(), row.GetProperty("atkPerLevel").GetDecimal(),
        row.GetProperty("maxHpPerLevel").GetDecimal(), row.GetProperty("defPerLevel").GetDecimal(), row.GetProperty("magicDefPerLevel").GetDecimal());
    private sealed record PartnerSource(uint AttributeType, uint Faction, uint Color, bool IsStarter, uint[] Talents, uint[] UpgradedTalents);
    private sealed record FourGrowth(decimal Attack, decimal Health, decimal Physical, decimal Magic,
        decimal AttackPerLevel, decimal HealthPerLevel, decimal PhysicalPerLevel, decimal MagicPerLevel);
    private sealed record Growth(FourGrowth Four, decimal AttackPercent, decimal HealthPercent, decimal PhysicalPercent, decimal MagicPercent,
        decimal Critical, decimal DamageAdd, decimal AntiCritical, decimal DamageReduce, decimal Hit, decimal Dodge);
    private sealed record Attributes(ulong Attack, ulong Health, ulong Physical, ulong Magic, IReadOnlyDictionary<string, decimal> Talents);
}
