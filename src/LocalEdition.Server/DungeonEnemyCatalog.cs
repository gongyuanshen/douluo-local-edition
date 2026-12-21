using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Formation.V1;

namespace LocalEdition.Server;

public sealed class DungeonEnemyCatalog
{
    public const string RuleVersion = "personal-pve-banxia-v1";
    private const string ExpectedSourceHash = "66632739f2efa5ec11e742ddb71e62ce3f157e323786df77b64104508ec621e8";
    private readonly Dictionary<uint, BattleCombatant[]> _enemies = [];
    public string SourceHash { get; }
    public string SourceProvenance { get; }
    public int SourceMonsterCount { get; }
    public int SourceStageCount { get; }
    public int ChapterCount { get; }
    public int EnemyInstanceCount => _enemies.Values.Sum(rows => rows.Length);
    public int SkillCount => Definitions.Count;
    public IReadOnlyList<BattleSkillDefinition> Definitions { get; }

    public DungeonEnemyCatalog(string catalogRoot, HeroGrowth growth) : this(catalogRoot) { }

    public DungeonEnemyCatalog(string catalogRoot)
    {
        var path = Path.Combine(catalogRoot, "BanxiaDungeonEnemies.json");
        var bytes = File.ReadAllBytes(path);
        SourceHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (SourceHash != ExpectedSourceHash)
            throw new InvalidDataException($"Dungeon enemy source SHA-256 mismatch: {path}; expected {ExpectedSourceHash}, actual {SourceHash}.");
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (root.GetProperty("schemaVersion").GetUInt32() != 2 || root.GetProperty("ruleVersion").GetString() != RuleVersion)
            throw new InvalidDataException("Unsupported complete enemy catalog schema or rule version.");
        SourceProvenance = root.GetProperty("sources").GetRawText();
        var monsters = root.GetProperty("monsters").EnumerateArray().Concat(NormalChapterExtension.Rows("monsters")).ToDictionary(row => U(row, "monsterId"));
        var skills = root.GetProperty("skills").EnumerateArray().ToDictionary(row => U(row, "skillId"));
        var results = root.GetProperty("skillResults").EnumerateArray().ToDictionary(row => U(row, "effectId"), row => row.GetProperty("rawFields"));
        var numericIds = root.GetProperty("numericSkillIds").EnumerateArray().Select(row => row.GetUInt32()).ToHashSet();
        var descriptions = root.GetProperty("compiledBindings").EnumerateArray().ToDictionary(row => U(row, "skillId"));
        if (monsters.Count != 4021 || skills.Count != 320 || descriptions.Count != 279 || numericIds.Count != 41 || descriptions.Keys.Intersect(numericIds).Any() ||
            !descriptions.Keys.Concat(numericIds).Order().SequenceEqual(skills.Keys.Order()))
            throw new InvalidDataException("Complete source coverage requires 4021 monsters and 320 skills: 279 descriptions plus 41 numeric.");
        var definitions = new Dictionary<uint, BattleSkillDefinition>();
        foreach (var (id, source) in skills)
        {
            var raw = source.GetProperty("rawFields");
            var tier = U(raw, "SkillType");
            BattleSkillDefinition definition;
            if (numericIds.Contains(id)) definition = Numeric(source, results);
            else
            {
                var binding = descriptions[id];
                if (U(binding, "tier") != tier || U(binding, "sourceLevel") != U(raw, "grow") || U(raw, "grow") > 1)
                    throw new InvalidDataException($"Skill{id} explicit static0/growth1 source selection changed.");
                definition = PartnerBattleCatalog.CompileSource(id, tier, binding.GetProperty("sourceDescription").GetString()!, "banxia-source-static0-or-growth1") with { RuleVersion = RuleVersion };
            }
            definitions.Add(id, definition);
        }
        Definitions = Array.AsReadOnly(definitions.Values.OrderBy(row => row.Id).ToArray());
        SourceMonsterCount = monsters.Count;
        var stages = root.GetProperty("stages").EnumerateArray().Concat(NormalChapterExtension.Rows("encounters")).ToArray();
        SourceStageCount = stages.Length;
        ChapterCount = stages.Select(row => U(row, "chapterId")).Distinct().Count();
        var seenMonsters = new HashSet<uint>();
        var sourceInstances = 0;
        var superMonsters = new HashSet<uint>();
        foreach (var stage in stages)
        {
            var id = U(stage, "stageId");
            var forms = stage.GetProperty("formations").EnumerateArray().ToArray();
            if (forms.Length != 1 || stage.GetProperty("teamIds").GetArrayLength() != 1 || U(forms[0], "teamId") != stage.GetProperty("teamIds")[0].GetUInt32())
                throw new InvalidDataException($"Stage{id} requires its exact single source TeamID.");
            var actors = new List<BattleCombatant>();
            var slots = forms[0].GetProperty("slots").EnumerateArray().ToArray();
            if (slots.Length != 6) throw new InvalidDataException($"Stage{id} must preserve six source slots.");
            for (var index = 0; index < slots.Length; index++)
            {
                var slot = slots[index];
                if (U(slot, "sourcePosition") != index || U(slot, "enginePosition") != index + 7 || U(slot, "protocolSlot") != index + 1)
                    throw new InvalidDataException($"Stage{id} source slot{index} mapping changed.");
                var monsterId = U(slot, "monsterId");
                if (monsterId == 0) continue;
                seenMonsters.Add(monsterId);
                sourceInstances++;
                var monster = monsters[monsterId];
                var raw = monster.GetProperty("rawFields");
                var stats = monster.GetProperty("stats");
                var ids = monster.GetProperty("skillIds").EnumerateArray().Select(row => row.GetUInt32()).ToArray();
                var physical = U(raw, "occupation") switch
                {
                    1 or 3 => true,
                    2 or 4 => false,
                    _ => throw new InvalidDataException($"Monster{monsterId} has an unknown occupation.")
                };
                if (Number(raw, "hurtadd") != 0 || Number(raw, "damsub") != 0 || U(raw, "maxanger") != 1000)
                    throw new InvalidDataException($"Monster{monsterId} has an unreviewed source attribute or anger maximum.");
                if (ids.Length is < 2 or > 4 || !ids.Select(key => definitions[key].Tier).SequenceEqual(Enumerable.Range(1, ids.Length).Select(value => (uint)value)))
                    throw new InvalidDataException($"Monster{monsterId} requires exact ordered source tiers1..N.");
                var identity = U(monster, "fusionIdentityId");
                var fusion = monster.GetProperty("fusionPartnerIds").EnumerateArray().Select(row => row.GetUInt32()).ToArray();
                if (ids.Length == 2)
                {
                    if (identity != U(raw, "bothmark") || fusion.Length != 0)
                        throw new InvalidDataException($"Monster{monsterId} two-skill identity differs from approved source bothmark.");
                }
                else
                {
                    var compose = skills[ids[2]].GetProperty("rawFields").GetProperty("composeid").EnumerateObject().Select(row => row.Value.GetUInt32()).ToArray();
                    if (compose.Count(value => value == identity) != 1 || fusion.Length == 0 || !compose.Where(value => value != identity).SequenceEqual(fusion))
                        throw new InvalidDataException($"Monster{monsterId} explicit fusion identity/partners disagree with source composeIDs.");
                    if (ids.Length == 4 && !skills[ids[3]].GetProperty("rawFields").GetProperty("composeid").EnumerateObject().Select(row => row.Value.GetUInt32()).SequenceEqual(compose))
                        throw new InvalidDataException($"Monster{monsterId} Type3/4 composeID lists differ.");
                }
                var activation = monster.GetProperty("superCombinedActivation").GetString() switch
                {
                    "Enabled" when ids.Length == 4 => BattleSuperCombinedActivation.Enabled,
                    "NotApplicable" when ids.Length < 4 => BattleSuperCombinedActivation.NotApplicable,
                    _ => throw new InvalidDataException($"Monster{monsterId} is missing its approved Type4 activation policy.")
                };
                if (ids.Length == 4) superMonsters.Add(monsterId);
                var set = new BattlePartnerSkillSet(monsterId, U(raw, "faction"), physical, fusion, definitions[ids[0]], definitions[ids[1]], ids.Length > 2 ? definitions[ids[2]] : null)
                { SuperCombined = ids.Length == 4 ? definitions[ids[3]] : null };
                var hero = new HeroSummary
                {
                    HeroInstanceId = checked((ulong)index + 7),
                    HeroDefinitionId = monsterId,
                    Level = 1,
                    DestinyLevel = 1,
                    Health = stats.GetProperty("maxhp").GetUInt64(),
                    Attack = stats.GetProperty("atk").GetUInt64(),
                    PhysicalDefense = stats.GetProperty("def").GetUInt64(),
                    MagicDefense = stats.GetProperty("mdef").GetUInt64(),
                    DodgePartsPerMillion = Ppm(raw, "dodge"),
                    CriticalChancePartsPerMillion = Ppm(raw, "crichance"),
                    AntiCriticalChancePartsPerMillion = Ppm(raw, "anticrichance"),
                    DamageAddPartsPerMillion = Ppm(raw, "damadd"),
                    DamageReducePartsPerMillion = Ppm(raw, "hurtsub"),
                    AdvancedAttributesConfirmed = true
                };
                var hit = Scaled(Number(raw, "hit") - 1m, "hit");
                actors.Add(new(hero, checked((uint)index + 7), U(raw, "faction"), U(raw, "modelID"), U(raw, "color"), physical, set,
                    checked((int)U(raw, "anger")), 0, new(1000, 4, 2), hit, identity, U(raw, "isboss") == 1)
                { SuperCombinedActivation = activation });
            }
            if (id == 101)
            {
                if (stage.GetProperty("ruleSource").GetString() != "personal-pve-101-v3" || !stage.TryGetProperty("approvedException", out _))
                    throw new InvalidDataException("Stage101 must retain its explicitly approvedv3 exception.");
            }
            else _enemies.Add(id, actors.ToArray());
        }
        if (SourceStageCount != 1985 || ChapterCount != 200 || _enemies.Count != 1984 || seenMonsters.Count != 4021 || superMonsters.Count != 62 || sourceInstances != 11773 || EnemyInstanceCount != 11770)
            throw new InvalidDataException("Complete source closure requires 200 chapters/1985 stages/4021 monsters/11773 source slots, with 101 separately approved v3.");
    }

    public IReadOnlyList<BattleCombatant> Enemies(uint stageId) => _enemies[stageId].Select(actor => actor with { Hero = actor.Hero.Clone() }).ToArray();
    private static uint U(JsonElement row, string field) => row.GetProperty(field).GetUInt32();
    private static decimal Number(JsonElement row, string field) => row.GetProperty(field).ValueKind switch
    {
        JsonValueKind.Number => row.GetProperty(field).GetDecimal(),
        JsonValueKind.String => decimal.Parse(row.GetProperty(field).GetString()!, CultureInfo.InvariantCulture),
        _ => throw new InvalidDataException($"Source{field} is not a numeric literal.")
    };
    private static uint Ppm(JsonElement row, string field)
    {
        var scaled = Number(row, field) * 1_000_000m;
        if (scaled != decimal.Truncate(scaled)) throw new InvalidDataException($"Source{field} cannot be represented exactly in millionths.");
        return checked((uint)scaled);
    }
    private static long Scaled(decimal value, string field)
    {
        var scaled = value * 1_000_000m;
        if (scaled != decimal.Truncate(scaled)) throw new InvalidDataException($"Source{field} cannot be represented exactly in millionths.");
        return checked((long)scaled);
    }
    private static BattleSkillDefinition Numeric(JsonElement source, IReadOnlyDictionary<uint, JsonElement> results)
    {
        var id = U(source, "skillId");
        var raw = source.GetProperty("rawFields");
        var tier = U(raw, "SkillType");
        var groups = raw.GetProperty("SkillEffect").GetString()!.Split(';');
        if (tier is not (1 or 2) || U(raw, "grow") != 0 || U(raw, "Anger") != (tier == 1 ? 0 : 4) || groups.Length != 2 || groups[0] != (tier == 1 ? "100" : "101"))
            throw new InvalidDataException($"Skill{id} exact numeric source identity/type/anger chain changed.");
        var rage = results[tier == 1 ? 100u : 101u];
        if (U(rage, "effectype") != (tier == 1 ? 4 : 3) || U(rage, "selecttype") != 0 || Number(rage, "param1") != (tier == 1 ? 2 : 4))
            throw new InvalidDataException($"Skill{id} numeric source anger profile changed.");
        var ids = groups[1].Split('-').Select(uint.Parse).ToArray();
        var primary = results[ids[0]];
        var healing = U(primary, "effectype") == 2;
        var target = U(primary, "selecttype") switch
        {
            2 when !healing => new BattleTargetSpec(BattleTargetKind.EnemiesSingle, 1),
            4 when !healing => new(BattleTargetKind.EnemiesFront, 3),
            5 when !healing => new(BattleTargetKind.EnemiesBack, 3),
            6 when !healing => new(BattleTargetKind.EnemiesColumn, 2),
            7 when !healing && U(primary, "selectparam1") == 3 => new(BattleTargetKind.EnemiesRandom, 3),
            7 when healing && U(primary, "enemy") == 1 && U(primary, "selectparam1") == 6 => new(BattleTargetKind.AlliesAll, 6),
            _ => throw new InvalidDataException($"Skill{id} unsupported exact numeric primary target.")
        };
        if (U(primary, "trigger") != 100 || (healing ? ids[0] != 5040 : U(primary, "effectype") != 1 || U(primary, "enemy") != 0 || Number(primary, "param1") != 1))
            throw new InvalidDataException($"Skill{id} unsupported exact primary numeric fields.");
        int Percent(decimal value)
        {
            var percent = value * 100m;
            if (percent != decimal.Truncate(percent))
                throw new InvalidDataException($"Skill{id} fractional percentage is not representable.");
            return checked((int)percent);
        }
        long Flat(JsonElement row)
        {
            var value = Number(row, "param2");
            if (value != decimal.Truncate(value))
                throw new InvalidDataException($"Skill{id} fractional flat healing is not representable.");
            return checked((long)value);
        }
        var effects = new List<BattleSkillEffect>{new(healing?BattleSkillEffectKind.Heal:BattleSkillEffectKind.Damage,new(BattleTargetKind.MainTargets,0),0,
            Percent(Number(primary,healing?"param1":"param2")),healing?Flat(primary):0,100,0,BattleDurationSource.None,
            BattleSkillAttribute.None,0,0,0,BattleEffectBasis.SourceAttack,!healing,false,$"skillresult:{ids[0]}")};
        for (var index = 1; index < ids.Length; index++)
        {
            var key = ids[index];
            var effect = results[key];
            var chance = checked((int)U(effect, "trigger"));
            var duration = checked((int)U(effect, "lastround"));
            if (key is 5011 or 5028 && U(effect, "effectype") == 7 && U(effect, "selecttype") == 12 && duration == 1)
                effects.Add(new(BattleSkillEffectKind.Stun, new(BattleTargetKind.MainTargets, 0), 0, 0, 0, chance, 1, BattleDurationSource.SourceExplicit,
                    BattleSkillAttribute.None, 0, 0, 0, BattleEffectBasis.None, true, false, $"skillresult:{key}"));
            else if (key == 5034 && U(effect, "effectype") == 3 && U(effect, "selecttype") == 12 && Number(effect, "param1") == 1 && chance == 50)
                effects.Add(new(BattleSkillEffectKind.Anger, new(BattleTargetKind.MainTargets, 0), 0, 0, 0, 50, 0, BattleDurationSource.None,
                    BattleSkillAttribute.None, 0, -1, 0, BattleEffectBasis.None, true, false, "skillresult:5034"));
            else if (key == 5030 && U(effect, "effectype") == 2 && U(effect, "enemy") == 1 && U(effect, "selecttype") == 7 && U(effect, "selectparam1") == 6 && chance == 100)
                effects.Add(new(BattleSkillEffectKind.Heal, new(BattleTargetKind.AlliesAll, 6), 1, Percent(Number(effect, "param1")), Flat(effect), 100, 0, BattleDurationSource.None,
                    BattleSkillAttribute.None, 0, 0, 0, BattleEffectBasis.SourceAttack, false, false, "skillresult:5030; source healing coefficient and flat"));
            else if (key is 5021 or 5032 or 5037 && U(effect, "effectype") == 5 && U(effect, "enemy") == 1 && chance == 100 && duration == 2)
            {
                BattleSkillAttribute attribute;
                BattleTargetSpec propertyTarget;
                if (key == 5021 && U(effect, "selecttype") == 0 && Number(effect, "param1") == 6 && Number(effect, "param2") == 200 && Number(effect, "param3") == .3m && index + 1 < ids.Length && ids[index + 1] == 5022)
                {
                    var magic = results[5022];
                    if (U(magic, "effectype") != 5 || U(magic, "enemy") != 1 || U(magic, "selecttype") != 0 || U(magic, "trigger") != 100 || U(magic, "lastround") != 2 ||
                        Number(magic, "param1") != 7 || Number(magic, "param2") != 200 || Number(magic, "param3") != .3m)
                        throw new InvalidDataException($"Skill{id} unequal source physical/magic defense pair cannot be combined.");
                    attribute = BattleSkillAttribute.Defense;
                    propertyTarget = new(BattleTargetKind.Self, 1);
                    index++;
                }
                else if (key == 5032 && U(effect, "selecttype") == 7 && U(effect, "selectparam1") == 6 && Number(effect, "param1") == 11 && Number(effect, "param2") == 100)
                {
                    attribute = BattleSkillAttribute.AntiCritical;
                    propertyTarget = new(BattleTargetKind.AlliesAll, 6);
                }
                else if (key == 5037 && U(effect, "selecttype") == 0 && Number(effect, "param1") == 9 && Number(effect, "param2") == 100)
                {
                    attribute = BattleSkillAttribute.Dodge;
                    propertyTarget = new(BattleTargetKind.Self, 1);
                }
                else throw new InvalidDataException($"Skill{id} unsupported exact numeric property{key}.");
                effects.Add(new(BattleSkillEffectKind.Property, propertyTarget, 1, 0, 0, 100, 2, BattleDurationSource.SourceExplicit, attribute, Percent(Number(effect, "param3")), 0, 0,
                    BattleEffectBasis.None, false, false, $"skillresult:{key}; source-described percentage schema"));
            }
            else throw new InvalidDataException($"Skill{id} unsupported exact numeric child effect{key}.");
        }
        return new(id, tier, raw.GetProperty("skillname").GetString()!, raw.GetProperty("skilldesc").GetString()!, RuleVersion, "exact-source-numeric-chain", target, effects,
            0, 0, false, false, 0, ["Approved occupation1/3physical,2/4magic policy; source damage tags retained in provenance.",
                "Existing personal-edition targeting and damage engine; not recovered original-server adjudication."]);
    }
}
