using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DLHH.Protocol.Formation.V1;

namespace LocalEdition.Server;

public sealed class PartnerBattleCatalog
{
    public const string RuleVersion = "personal-pve-101-v3";
    private readonly Dictionary<(uint Definition, uint Destiny, bool Ascended), BattlePartnerSkillSet> _sets = [];
    private readonly Dictionary<uint, AppearanceSource> _appearance = [];
    private readonly Dictionary<(uint Definition,uint Destiny), BattlePartnerSkillSet> _goldSets = [];
    private readonly SoulSpiritCatalog _soulSpirit;
    private readonly Dictionary<uint, AppearanceSource> _starterAppearance = [];
    private readonly HashSet<uint> _ascension = [];
    private readonly List<BattleSkillDefinition> _definitions = [];
    public IReadOnlyList<BattleSkillDefinition> Definitions => _definitions.AsReadOnly();
    public int PartnerCount => _appearance.Count;
    public int BaseUniqueSkillCount { get; }
    public int FengshenPartnerCount => _ascension.Count;

    // HeroGrowth verifies both complete source documents before calling here.
    internal PartnerBattleCatalog(JsonElement formation, JsonElement development) : this(formation, development, SoulSpiritCatalog.Shared) {}

    internal PartnerBattleCatalog(JsonElement formation, JsonElement development, SoulSpiritCatalog soulSpirit)
    {
        _soulSpirit=soulSpirit;
        var colors = development.GetProperty("partnerFragmentComposeRules").EnumerateArray()
            .Where(row => row.GetProperty("requiredCount").GetUInt32() > 0)
            .Select(row => row.GetProperty("color").GetUInt32()).ToHashSet();
        var formations = formation.GetProperty("partners").EnumerateArray()
            .ToDictionary(row => row.GetProperty("definitionId").GetUInt32());
        foreach (var id in DivinitySourceCatalog.ProtagonistDefinitions)
        {
            var source = formations[DivinitySourceCatalog.GrowthFallbackDefinition(id)];
            var color = DivinitySourceCatalog.IsRainbowProtagonistDefinition(id)
                ? DivinitySourceCatalog.RainbowProtagonistQuality
                : source.GetProperty("color").GetUInt32();
            _starterAppearance.Add(id, new(color, source.GetProperty("modelId").GetUInt32(),
                source.GetProperty("upModelId").GetUInt32(), Values(source, "breakthroughModels")));
        }
        var evolution = development.GetProperty("evolutionSkills").EnumerateArray()
            .ToDictionary(row => row.GetProperty("skillId").GetUInt32());
        var baseIds = new HashSet<uint>();
        foreach (var source in development.GetProperty("partners").EnumerateArray().Where(row =>
            !row.GetProperty("isStarter").GetBoolean() && (row.GetProperty("color").GetUInt32() == 2 && row.GetProperty("experienceType").GetUInt32() == 0 ||
            row.GetProperty("fragmentDefinitionId").GetUInt32() > 0 && colors.Contains(row.GetProperty("color").GetUInt32()))))
        {
            var id = source.GetProperty("definitionId").GetUInt32();
            var f = formations[id];
            var color = source.GetProperty("color").GetUInt32();
            var faction = f.GetProperty("faction").GetUInt32();
            var occupation = f.GetProperty("occupation").GetUInt32();
            var physical = occupation switch { 1 or 3 => true, 2 or 4 => false,
                _ => throw new InvalidDataException($"Partner {id} has an unknown source occupation {occupation}.") };
            _appearance.Add(id, new(color, f.GetProperty("modelId").GetUInt32(),
                f.GetProperty("upModelId").GetUInt32(), Values(f, "breakthroughModels")));
            var ids = Values(source, "skillIds");
            var tiers = Values(source, "skillTypes");
            if (!ids.SequenceEqual(Values(f, "skillIds")) || ids.Length != tiers.Length)
                throw new InvalidDataException($"Partner {id} source skill identities or tiers disagree.");
            baseIds.UnionWith(ids);
            var fusion = Values(f, "fusionPartnerIds");
            var levelRows = f.GetProperty("skillDescriptionLevels").EnumerateArray()
                .ToDictionary(row => row.GetProperty("destinyLevel").GetUInt32());
            var ascension = color is 5 or 6 && source.GetProperty("featureOpen")[6].GetUInt32() != 0;
            if (ascension) _ascension.Add(id);
            for (uint level = 1; level <= 18; level++)
            {
                var descriptions = levelRows[level].GetProperty("descriptions").EnumerateArray().Select(row => row.GetString()!).ToArray();
                var own = new Dictionary<uint, BattleSkillDefinition>();
                for (var index = 0; index < ids.Length; index++)
                {
                    var skill = Parse(ids[index], tiers[index], descriptions[index], "base-source-level");
                    if (skill.Name != source.GetProperty("skillNames")[index].GetString())
                        throw new InvalidDataException($"Skill {ids[index]} source ID/name correspondence changed: {descriptions[index]}");
                    own.Add(tiers[index], skill);
                    _definitions.Add(skill);
                }
                // Trailing descriptions belong to the named other caster and are
                // not entries in skillIds. Do not manufacture abilities from them.
                _sets.Add((id, level, false), new(id, faction, physical, fusion, own[1], own[2],
                    own.TryGetValue(3, out var combined) ? combined : null) { SuperCombined = own.GetValueOrDefault(4u) });
                if (!ascension) continue;
                var upgraded = new Dictionary<uint, BattleSkillDefinition>();
                foreach (var preview in source.GetProperty("fengshenPreviewSkills").EnumerateArray())
                {
                    var skillId = preview.GetProperty("skillId").GetUInt32();
                    var tier = preview.GetProperty("skillType").GetUInt32();
                    string description, policy;
                    if (evolution.TryGetValue(skillId, out var exact))
                    {
                        if (exact.GetProperty("skillType").GetUInt32() != tier)
                            throw new InvalidDataException($"Fengshen skill {skillId} has conflicting exact-ID tiers.");
                        var rows = exact.GetProperty("descriptions").EnumerateArray().ToArray();
                        var key = tier == 1 ? 0u : level;
                        description = rows.Single(row => row.GetProperty("level").GetUInt32() == key).GetProperty("description").GetString()!;
                        policy = tier == 1 ? "exact-id-evolution-static" : "exact-id-evolution-level";
                    }
                    else
                    {
                        var rows = preview.GetProperty("descriptions").EnumerateArray().ToArray();
                        if (rows.Length != (tier == 4 ? 18 : 1))
                            throw new InvalidDataException($"Fengshen skill {skillId} has unreviewed description coverage.");
                        description = rows[tier == 4 ? checked((int)level - 1) : 0].GetString()!;
                        policy = tier == 4 ? "fengshen-preview-source-level" : "approved-fengshen-lv1-constant";
                    }
                    var skill = Parse(skillId, tier, description, policy);
                    _definitions.Add(skill);
                    // A super-combo is unlocked only for an existing active combo owner.
                    // Preview helper descriptions do not grant a caster identity.
                    if (own.ContainsKey(tier) || tier == 4 && own.ContainsKey(3)) upgraded.Add(tier, skill);
                }
                _sets.Add((id, level, true), new(id, faction, physical, fusion, upgraded[1], upgraded[2],
                    own.ContainsKey(3) ? upgraded[3] : null) { SuperCombined = upgraded.GetValueOrDefault(4u) });
            }
        }
        foreach(var partner in soulSpirit.Partners.Values)
        {
            var f=formations[partner.Definition];var baseSet=_sets[(partner.Definition,1,false)];
            for(uint level=1;level<=18;level++)
            {
                var own=new Dictionary<uint,BattleSkillDefinition>();
                foreach(var id in partner.Skills)
                {
                    var exact=evolution[id];var tier=exact.GetProperty("skillType").GetUInt32();
                    var text=exact.GetProperty("descriptions").EnumerateArray().Single(row=>row.GetProperty("level").GetUInt32()==(tier==1?0:level)).GetProperty("description").GetString()!;
                    var skill=Parse(id,tier,text,"approved-banxia-gold-exact-evolution");own.Add(tier,skill);_definitions.Add(skill);
                }
                _goldSets.Add((partner.Definition,level),new(partner.Definition,baseSet.Faction,baseSet.PhysicalDamage,Values(f,"fusionPartnerIds"),own[1],own[2],own.GetValueOrDefault(3u)){SuperCombined=own.GetValueOrDefault(4u)});
            }
        }
        BaseUniqueSkillCount = baseIds.Count;
        if (PartnerCount != 209 || BaseUniqueSkillCount != 229 || FengshenPartnerCount != 44)
            throw new InvalidDataException("Partner battle source coverage changed from the reviewed209/229/44 catalog.");
    }

    public BattlePartnerSkillSet For(HeroSummary hero)
    {
        var skills = hero.GoldAdvanced ? _goldSets[(hero.HeroDefinitionId,hero.DestinyLevel)] : Get(hero.HeroDefinitionId, hero.DestinyLevel, hero.AscensionLevel);
        return hero.BreakthroughLevel >= 10 ? skills : skills with { SuperCombined = null };
    }
    public BattlePartnerSkillSet Get(uint definitionId, uint destinyLevel, uint ascensionLevel) =>
        _sets[(definitionId, destinyLevel, _ascension.Contains(definitionId) && ascensionLevel >= 12)];

    public BattlePartnerAppearance Appearance(uint definitionId, uint breakthroughLevel, uint ascensionLevel, bool goldAdvanced = false)
    {
        if(goldAdvanced)return new(_soulSpirit.Partners[definitionId].Model,7);
        var source = DivinitySourceCatalog.IsProtagonistDefinition(definitionId) ? _starterAppearance[definitionId] : _appearance[definitionId];
        var upgraded = source.Color == 5 && ascensionLevel >= 12;
        var model = upgraded ? source.UpModel : breakthroughLevel == 0 ? source.Model : source.BreakthroughModels[checked((int)breakthroughLevel - 1)];
        return new(model, upgraded ? 6u : source.Color);
    }

    private static uint[] Values(JsonElement row, string name) => row.GetProperty(name).EnumerateArray().Select(value => value.GetUInt32()).ToArray();
    private sealed record AppearanceSource(uint Color, uint Model, uint UpModel, uint[] BreakthroughModels);

    internal static BattleSkillDefinition CompileSource(uint id, uint tier, string source, string policy) =>
        Parse(id, tier, source, policy);

    private static BattleSkillDefinition Parse(uint id, uint tier, string source, string policy)
    {
        InvalidDataException Unknown(string clause) => new($"Skill {id}, tier {tier}, has unmapped source clause '{clause}' in: {source}");
        var title = Regex.Match(source, @"^\[(?<name>[^\]]+)\]");
        if (!title.Success) throw Unknown(source);
        var name = Regex.Replace(title.Groups["name"].Value, @"\s+Lv\.\d+$", "");
        foreach (Match activation in Regex.Matches(source, "【(?<text>[^】]+)】"))
            if (!Regex.IsMatch(activation.Groups["text"].Value, @"^与[^【】]+共同出战可触发(?:，由[^【】]+发动|，魂环\+10激活)?$"))
                throw Unknown(activation.Value);
        var body = source[title.Length..].Normalize(NormalizationForm.FormKC);
        body = Regex.Replace(body, @"\s+|\(神赐加成\d+%\)|【[^】]+】", "");
        body = body.Replace("的概率", "概率", StringComparison.Ordinal)
            .Replace("随机一", "随机1", StringComparison.Ordinal).Replace("随机二", "随机2", StringComparison.Ordinal)
            .Replace("随机三", "随机3", StringComparison.Ordinal).Replace("随机四", "随机4", StringComparison.Ordinal);
        var clauses = body.Split([',', ';', '。'], StringSplitOptions.RemoveEmptyEntries);
        if (clauses.Length == 0) throw Unknown(source);
        var effects = new List<BattleSkillEffect>();
        var pending = new List<int>();
        var decisions = new List<string>();
        int hit = 0, critical = 0, healingCritical = 0, group = 0;
        bool guaranteedHit = false, guaranteedCritical = false;
        var primary = MainTarget(clauses[0], out var percent, out var flat, out var healing);
        if (primary is null) throw Unknown(clauses[0]);
        var currentTarget = new BattleTargetSpec(BattleTargetKind.MainTargets, 0);
        var currentGroup = 0;
        var enemyPrimary = primary.Kind.ToString().StartsWith("Enemies", StringComparison.Ordinal);

        void Add(BattleSkillEffectKind kind, string clause, int amount = 0, long fixedAmount = 0, int chance = 100,
            BattleSkillAttribute attribute = BattleSkillAttribute.None, int attributePercent = 0,
            int anger = 0, int threshold = 0, BattleEffectBasis basis = BattleEffectBasis.None, bool permanentDot = false)
        {
            var status = kind is BattleSkillEffectKind.Stun or BattleSkillEffectKind.Burn or BattleSkillEffectKind.Poison or
                BattleSkillEffectKind.Freeze or BattleSkillEffectKind.HealOverTime or BattleSkillEffectKind.Property or
                BattleSkillEffectKind.Invincible or BattleSkillEffectKind.Immunity;
            // A duration belongs to its immediately preceding status clause.
            // Coordinated properties (and the same-target immunity clause) share
            // that duration; an earlier stun does not borrow a following DOT's.
            if (status && pending.Count > 0 && !(kind is BattleSkillEffectKind.Property or BattleSkillEffectKind.Immunity &&
                pending.All(i => effects[i].Kind == BattleSkillEffectKind.Property && effects[i].Target == currentTarget)))
                pending.Clear();
            var requiresHit = currentTarget.Kind == BattleTargetKind.MainTargets && enemyPrimary;
            effects.Add(new(kind, currentTarget, currentGroup, amount, fixedAmount, chance,
                status ? 1 : 0, status ? BattleDurationSource.ApprovedOneOpportunity : BattleDurationSource.None,
                attribute, attributePercent, anger, threshold, basis, requiresHit, permanentDot, clause));
            if (status) pending.Add(effects.Count - 1);
        }
        Add(healing ? BattleSkillEffectKind.Heal : BattleSkillEffectKind.Damage, clauses[0], percent, flat, basis: BattleEffectBasis.SourceAttack);
        for (var index = 1; index < clauses.Length; index++)
        {
            var original = clauses[index];
            var clause = original;
            var duration = Regex.Match(clause, @"^持续(?<n>\d+)(?:个)?回合$");
            if (duration.Success)
            {
                if (pending.Count == 0) throw Unknown(original);
                foreach (var effectIndex in pending)
                    effects[effectIndex] = effects[effectIndex] with { Duration = Number(duration, "n"), DurationSource = BattleDurationSource.SourceExplicit };
                pending.Clear();
                continue;
            }
            if (clause.StartsWith("本次攻击", StringComparison.Ordinal))
            {
                var modifier = clause.Replace("本次攻击的", "", StringComparison.Ordinal).Replace("本次攻击", "", StringComparison.Ordinal);
                if (modifier is "必定命中必定暴击" or "必命中、暴击") { guaranteedHit = guaranteedCritical = true; continue; }
                if (modifier == "必命中") { guaranteedHit = true; continue; }
                var m = Regex.Match(modifier, @"^(?<s>命中率和暴击率|命中率|暴击率)(?:上升|提高|额外提升)(?<n>\d+)%$");
                if (!m.Success) throw Unknown(original);
                if (m.Groups["s"].Value.Contains("命中", StringComparison.Ordinal)) hit = Number(m, "n");
                if (m.Groups["s"].Value.Contains("暴击", StringComparison.Ordinal)) critical = Number(m, "n");
                continue;
            }
            if (clause == "必暴击") { guaranteedCritical = true; continue; }
            var healCritical = Regex.Match(clause, @"^本次治疗暴击率提高(?<n>\d+)%$");
            if (healCritical.Success)
            {
                healingCritical = Number(healCritical, "n");
                decisions.Add("approved-source-specific-healing-critical-exception:caster-critical-plus-source-bonus;150-percent;no-ally-anti-critical");
                continue;
            }
            var extra = Regex.Match(clause, @"^生命低于(?<threshold>\d+)%的友军获得额外治疗\[(?<n>\d+)%\]$");
            if (extra.Success)
            {
                var primaryEffect = effects[0];
                if (primaryEffect.Kind != BattleSkillEffectKind.Heal)
                    throw new InvalidDataException($"Skill {id}, tier {tier}, has extra healing without primary healing on the same targets: {source}");
                currentTarget = primaryEffect.Target; currentGroup = primaryEffect.TargetGroup;
                Add(BattleSkillEffectKind.ExtraHealing, original, Number(extra, "n"), threshold: Number(extra, "threshold"), basis: BattleEffectBasis.PrimaryHealing);
                continue;
            }
            var repeat = Regex.Match(clause, @"^如果命中敌人(?<chance>\d+)%概率再次造成等量额外伤害$");
            if (repeat.Success)
            {
                currentTarget = new(BattleTargetKind.MainTargetsOrNext, 1); currentGroup = 0;
                Add(BattleSkillEffectKind.RepeatDamage, original, 100, chance: Number(repeat, "chance"), basis: BattleEffectBasis.PreviousTheoreticalDamage);
                continue;
            }
            if (clause == "如果目标死亡对新的目标造成伤害")
            {
                if (effects[^1].Kind != BattleSkillEffectKind.RepeatDamage) throw Unknown(original);
                effects[^1] = effects[^1] with { SourceClause = effects[^1].SourceClause + "，" + original };
                continue;
            }
            var life = Regex.Match(clause, @"^攻击时自身恢复本次攻击造成伤害(?<n>\d+)%的生命$");
            if (life.Success)
            {
                currentTarget = new(BattleTargetKind.Self, 1); currentGroup = ++group;
                Add(BattleSkillEffectKind.Lifesteal, original, Number(life, "n"), basis: BattleEffectBasis.ActualHpLoss);
                continue;
            }
            if (clause == "清除全体友军所有不利状态")
            {
                currentTarget = new(BattleTargetKind.AlliesAll, 0); currentGroup = ++group;
                Add(BattleSkillEffectKind.ClearDebuffs, original); continue;
            }
            clause = Regex.Replace(clause, @"^(?:并且|并|同时)", "");
            var target = PrefixTarget(ref clause);
            if (target is not null) { currentTarget = target; currentGroup = target.Kind == BattleTargetKind.MainTargets ? 0 : ++group; }
            int chance = 100;
            var probability = Regex.Match(clause, @"^(?<n>\d+)%概率");
            if (probability.Success) { chance = Number(probability, "n"); clause = clause[probability.Length..]; }
            if (clause.StartsWith("有", StringComparison.Ordinal))
            {
                probability = Regex.Match(clause, @"^有(?<n>\d+)%概率");
                if (!probability.Success) throw Unknown(original);
                chance = Number(probability, "n"); clause = clause[probability.Length..];
            }
            var anger = Regex.Match(clause, @"^(?<mode>减少|增加|恢复|降低)(?<self>自身)?(?<target>目标|敌人)?(?<n>\d+)点怒气$");
            if (anger.Success)
            {
                if (anger.Groups["self"].Success) { currentTarget = new(BattleTargetKind.Self, 1); currentGroup = ++group; }
                else if (anger.Groups["target"].Success) { currentTarget = new(BattleTargetKind.MainTargets, 0); currentGroup = 0; }
                var sign = anger.Groups["mode"].Value is "减少" or "降低" ? -1 : 1;
                Add(BattleSkillEffectKind.Anger, original, chance: chance, anger: sign * Number(anger, "n")); continue;
            }
            if (clause is "眩晕" or "造成眩晕") { Add(BattleSkillEffectKind.Stun, original, chance: chance); continue; }
            if (clause == "获得无敌效果") { Add(BattleSkillEffectKind.Invincible, original, chance: chance); continue; }
            if (clause == "免疫所有减益状态") { Add(BattleSkillEffectKind.Immunity, original, chance: chance); continue; }
            if (clause == "清除对方所有增益状态") { Add(BattleSkillEffectKind.DispelBuffs, original, chance: chance); continue; }
            if (clause == "清除所有不利状态") { Add(BattleSkillEffectKind.ClearDebuffs, original, chance: chance); continue; }
            if (clause == "清除灼烧、冻伤和中毒效果") { Add(BattleSkillEffectKind.ClearDamageOverTime, original, chance: chance); continue; }
            var dot = Regex.Match(clause, @"^(?:受到|造成)(?<fixed>不可被清除的|不可被消除的(?=冻伤效果))?(?<kind>灼烧|冻伤|中毒)效果[\[(](?<n>\d+)%[\])]$");
            if (dot.Success)
            {
                var kind = dot.Groups["kind"].Value switch { "灼烧" => BattleSkillEffectKind.Burn, "冻伤" => BattleSkillEffectKind.Freeze, "中毒" => BattleSkillEffectKind.Poison, _ => throw Unknown(original) };
                Add(kind, original, Number(dot, "n"), chance: chance, basis: BattleEffectBasis.SourceAttack, permanentDot: dot.Groups["fixed"].Success); continue;
            }
            var hot = Regex.Match(clause, @"^每回合恢复生命\[(?<n>\d+)%\]$");
            if (hot.Success) { Add(BattleSkillEffectKind.HealOverTime, original, Number(hot, "n"), chance: chance, basis: BattleEffectBasis.SourceAttack); continue; }
            var heal = Regex.Match(clause, @"^获得(?<n>\d+)%(?:\+(?<flat>\d+))?(?:的治疗|治疗效果)$");
            if (heal.Success) { Add(BattleSkillEffectKind.Heal, original, Number(heal, "n"), heal.Groups["flat"].Success ? Number(heal, "flat") : 0, chance: chance, basis: BattleEffectBasis.SourceAttack); continue; }
            var extraHeal = Regex.Match(clause, @"^额外恢复生命\[(?<n>\d+)%\]$");
            if (extraHeal.Success) { Add(BattleSkillEffectKind.Heal, original, Number(extraHeal, "n"), chance: chance, basis: BattleEffectBasis.SourceAttack); continue; }
            var extraDamage = Regex.Match(clause, @"^(?:受到额外伤害\[(?<a>\d+)%\]|造成额外(?<b>\d+)%的伤害)$");
            if (extraDamage.Success) { Add(BattleSkillEffectKind.AdditionalDamage, original, Number(extraDamage, extraDamage.Groups["a"].Success ? "a" : "b"), chance: chance, basis: BattleEffectBasis.SourceAttack); continue; }
            var property = Regex.Match(clause, @"^(?<stat>伤害加成与受伤减免|伤害和命中率|受到的伤害|受到伤害|伤害|攻击力|攻击|防御|命中率|命中|暴击率|暴击|抗暴率|闪避率|闪避)(?<direction>提高|增加|降低|减少)(?<n>\d+)%$");
            if (property.Success)
            {
                var stat = property.Groups["stat"].Value;
                var sign = property.Groups["direction"].Value is "降低" or "减少" ? -1 : 1;
                var value = Number(property, "n") * sign;
                var attributes = stat switch
                {
                    "伤害加成与受伤减免" => new[] { BattleSkillAttribute.DamageAdd, BattleSkillAttribute.DamageReduce },
                    "伤害和命中率" => [BattleSkillAttribute.DamageAdd, BattleSkillAttribute.Hit],
                    "受到的伤害" or "受到伤害" => [BattleSkillAttribute.DamageReduce],
                    "伤害" => [BattleSkillAttribute.DamageAdd], "攻击力" or "攻击" => [BattleSkillAttribute.Attack],
                    "防御" => [BattleSkillAttribute.Defense], "命中率" or "命中" => [BattleSkillAttribute.Hit],
                    "暴击率" or "暴击" => [BattleSkillAttribute.Critical], "抗暴率" => [BattleSkillAttribute.AntiCritical],
                    "闪避率" or "闪避" => [BattleSkillAttribute.Dodge], _ => throw Unknown(original)
                };
                if (stat is "受到的伤害" or "受到伤害") value = -value;
                foreach (var attribute in attributes) Add(BattleSkillEffectKind.Property, original, chance: chance, attribute: attribute, attributePercent: value);
                continue;
            }
            var reverseAttack = Regex.Match(clause, @"^降低(?:目标)?(?<n>\d+)%攻击(?:力)?$");
            if (reverseAttack.Success)
            {
                currentTarget = new(BattleTargetKind.MainTargets, 0); currentGroup = 0;
                Add(BattleSkillEffectKind.Property, original, chance: chance, attribute: BattleSkillAttribute.Attack, attributePercent: -Number(reverseAttack, "n")); continue;
            }
            throw Unknown(original);
        }
        foreach (var effect in effects.Where(effect => effect.DurationSource == BattleDurationSource.ApprovedOneOpportunity))
            decisions.Add($"approved-unspecified-duration-one-opportunity:{effect.Kind}:{effect.SourceClause}");
        if (effects.Any(effect => effect.ChancePercent is < 0 or > 100 || effect.Duration < 0))
            throw Unknown("source probability or duration is outside its approved domain");
        if (policy == "approved-fengshen-lv1-constant") decisions.Add("approved-no-exact-level-source-use-preview-lv1-for-all-destiny-levels");
        return new(id, tier, name, source, RuleVersion, policy, primary, effects.AsReadOnly(), hit, critical,
            guaranteedHit, guaranteedCritical, healingCritical, decisions.AsReadOnly());
    }

    private static int Number(Match match, string group) => int.Parse(match.Groups[group].Value, NumberStyles.None, CultureInfo.InvariantCulture);

    private static BattleTargetSpec? MainTarget(string clause, out int percent, out long flat, out bool healing)
    {
        percent = 0; flat = 0; healing = false;
        var damage = Regex.Match(clause, @"^对(?<target>单个敌人|前排敌人|后排敌人|后排单个敌人|一列敌人|所有敌人|(?:敌方)?随机[34](?:个敌人|人)|敌人及其相邻位置|生命最少的一个敌人|目标和随机另一个敌人)造成(?<n>\d+)%的伤害$");
        if (damage.Success)
        {
            percent = Number(damage, "n");
            return damage.Groups["target"].Value switch
            {
                "单个敌人" => new(BattleTargetKind.EnemiesSingle, 1), "前排敌人" => new(BattleTargetKind.EnemiesFront, 0),
                "后排敌人" => new(BattleTargetKind.EnemiesBack, 0), "后排单个敌人" => new(BattleTargetKind.EnemiesBackSingle, 1),
                "一列敌人" => new(BattleTargetKind.EnemiesColumn, 0), "所有敌人" => new(BattleTargetKind.EnemiesAll, 0),
                "敌人及其相邻位置" => new(BattleTargetKind.EnemiesAdjacent, 0), "生命最少的一个敌人" => new(BattleTargetKind.EnemiesLowest, 1),
                "目标和随机另一个敌人" => new(BattleTargetKind.EnemiesMainAndRandom, 2),
                "随机3个敌人" or "敌方随机3人" => new(BattleTargetKind.EnemiesRandom, 3),
                "随机4个敌人" or "敌方随机4人" => new(BattleTargetKind.EnemiesRandom, 4),
                _ => throw new InvalidDataException("Unknown matched target: " + clause)
            };
        }
        var heal = Regex.Match(clause, @"^(?:使|对)(?<target>一个生命值最少的友军|全体友军)(?:获得|造成)(?<n>\d+)%(?:\+(?<flat>\d+))?的(?:恢复|治疗)$");
        if (!heal.Success) return null;
        percent = Number(heal, "n"); flat = heal.Groups["flat"].Success ? Number(heal, "flat") : 0; healing = true;
        return heal.Groups["target"].Value == "全体友军" ? new(BattleTargetKind.AlliesAll, 0) : new(BattleTargetKind.AlliesLowest, 1);
    }

    private static BattleTargetSpec? PrefixTarget(ref string clause)
    {
        var match = Regex.Match(clause, @"^(?<all>全体友军|我方全体(?:魂师|灵师)|我方全体|我方所有(?:魂师|灵师))|^(?<random>我方随机(?<n>\d+)(?:个武将|人))|^(?<lowest>对我方生命最少的(?<low>\d+)名魂师)|^(?<enemyLowest>敌方生命最少的敌人)|^(?<self>自身)|^(?<enemy>敌人|受击方)");
        if (!match.Success) return null;
        clause = clause[match.Length..];
        if (match.Groups["all"].Success) return new(BattleTargetKind.AlliesAll, 0);
        if (match.Groups["random"].Success) return new(BattleTargetKind.AlliesRandom, Number(match, "n"));
        if (match.Groups["lowest"].Success) return new(BattleTargetKind.AlliesLowest, Number(match, "low"));
        if (match.Groups["enemyLowest"].Success) return new(BattleTargetKind.EnemiesLowest, 1);
        if (match.Groups["self"].Success) return new(BattleTargetKind.Self, 1);
        return new(BattleTargetKind.MainTargets, 0);
    }
}
