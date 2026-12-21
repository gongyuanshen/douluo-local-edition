using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocalEdition.Server;

public enum PartnerTalentTarget { Self, Allies, Good, Evil, Beast, Neutral }
public sealed record PartnerTalentEffect(uint TalentId, PartnerTalentTarget Target, string Attribute, decimal Value);
public sealed record PartnerTalentRow(uint Id, string Name, string Description, uint RequiredBreakthrough,
    bool PreviewOnly, IReadOnlyList<PartnerTalentEffect> Effects);

public sealed class PartnerTalentCatalog
{
    private static readonly Regex DescriptionPattern = new(
        @"\A(?:开启超融合技！)?(?<scope>全体友军|所有(?:善良|邪恶|兽族|中立)魂师)?(?:" +
        @"(?<flatstat>攻击|生命值?|防御)\+(?<flat>[0-9]+)|" +
        @"(?<percentstat>攻击|生命|防御|伤害|受伤减免|暴击率|闪避率|命中率|抗[暴爆]率)提高(?<percent>[0-9]+)%|" +
        @"对(?<enemy>善良|邪恶|兽族|中立)敌人的伤害提高(?<damage>[0-9]+)%|" +
        @"初始怒气增加(?<rage>[0-9]+)|每回合自动恢复(?<perturn>[0-9]+)点怒气)" +
        @"\(神环\+(?<level>[1-9]|1[0-8])激活\)\z", RegexOptions.CultureInvariant);
    private readonly Dictionary<uint, PartnerTalentRow> _talents;
    private readonly Dictionary<uint, PartnerTalentRow> _rainbowTalents;
    public IReadOnlyCollection<PartnerTalentRow> Talents => _talents.Values;
    public IReadOnlyCollection<PartnerTalentRow> RainbowTalents => _rainbowTalents.Values;
    public int CommittedTalentCount { get; }

    // HeroGrowth has already verified the exact development-document hash before this conversion.
    internal PartnerTalentCatalog(JsonElement development) : this(development, SoulSpiritCatalog.Shared) {}

    internal PartnerTalentCatalog(JsonElement development, SoulSpiritCatalog soulSpirit)
    {
        var colors = development.GetProperty("partnerFragmentComposeRules").EnumerateArray()
            .Where(row => row.GetProperty("requiredCount").GetUInt32() > 0)
            .Select(row => row.GetProperty("color").GetUInt32()).ToHashSet();
        var partners = development.GetProperty("partners").EnumerateArray().Where(row =>
            DivinitySourceCatalog.IsProtagonistDefinition(row.GetProperty("definitionId").GetUInt32()) ||
            !row.GetProperty("isStarter").GetBoolean() &&
            (row.GetProperty("fragmentDefinitionId").GetUInt32() > 0 && colors.Contains(row.GetProperty("color").GetUInt32()) ||
             row.GetProperty("color").GetUInt32() == 2 && row.GetProperty("experienceType").GetUInt32() == 0)).ToArray();
        var groups = partners.SelectMany(row => row.GetProperty("color").GetUInt32() == 5
            ? new[] { row.GetProperty("talentIds"), row.GetProperty("upgradedTalentIds") }
            : new[] { row.GetProperty("talentIds") }).Select(group => group.EnumerateArray()
                .Select(value => value.GetUInt32()).ToArray()).ToArray();
        groups = groups.Concat(soulSpirit.Partners.Values.Select(row => row.Talents)).ToArray();
        var allIds = groups.SelectMany(ids => ids).ToHashSet();
        var source = development.GetProperty("talents").EnumerateArray().ToDictionary(row => row.GetProperty("definitionId").GetUInt32());
        _talents = allIds.Order().ToDictionary(id => id, id => Parse(source[id], false));
        CommittedTalentCount = allIds.Count;
        foreach (var ids in groups)
            for (var index = 0; index < ids.Length; index++)
                if (_talents[ids[index]].RequiredBreakthrough != index + 1)
                    throw new InvalidDataException($"Talent {ids[index]} activation text disagrees with its source slot {index + 1}: {_talents[ids[index]].Description}");

        var goldMale = partners.Single(row => row.GetProperty("definitionId").GetUInt32() == 20007)
            .GetProperty("talentIds").EnumerateArray().Select(value => value.GetUInt32()).ToArray();
        var goldFemale = partners.Single(row => row.GetProperty("definitionId").GetUInt32() == 20107)
            .GetProperty("talentIds").EnumerateArray().Select(value => value.GetUInt32()).ToArray();
        if (goldMale.Length != 18 || !goldMale.SequenceEqual(goldFemale))
            throw new InvalidDataException("Quality 7 protagonist talent IDs must match and cover all 18 rings.");
        var auras = DivinitySourceCatalog.RainbowAuras;
        _rainbowTalents = new Dictionary<uint, PartnerTalentRow>(36);
        for (var i = 0; i < 18; i++)
        {
            var ring = (uint)(i + 1);
            var defRing = auras.DefenseAuras[i];
            var atkRing = auras.AttackAuras[i];
            var defId = DivinitySourceCatalog.RainbowTalentId(goldMale[i], offensive: false);
            var atkId = DivinitySourceCatalog.RainbowTalentId(goldMale[i], offensive: true);
            var defRow = ParseText(defId, defRing.Name, $"{defRing.Description}(神环+{ring}激活)", false);
            var atkRow = ParseText(atkId, atkRing.Name, $"{atkRing.Description}(神环+{ring}激活)", false);
            if (defRow.RequiredBreakthrough != ring || atkRow.RequiredBreakthrough != ring)
                throw new InvalidDataException($"Rainbow protagonist aura ring {ring} disagrees with its activation level.");
            _rainbowTalents.Add(defId, defRow);
            _rainbowTalents.Add(atkId, atkRow);
        }
    }

    public PartnerTalentRow Talent(uint id) => _talents.TryGetValue(id, out var row) ? row : _rainbowTalents[id];

    public IReadOnlyList<PartnerTalentEffect> Effects(IEnumerable<uint> unlockedTalentIds) =>
        unlockedTalentIds.SelectMany(id => Talent(id).Effects).ToArray();

    internal static bool AppliesTo(PartnerTalentEffect effect, uint faction, bool isOwner) => effect.Target switch
    {
        PartnerTalentTarget.Self => isOwner,
        PartnerTalentTarget.Allies => true,
        PartnerTalentTarget.Good => faction == 1,
        PartnerTalentTarget.Evil => faction == 2,
        PartnerTalentTarget.Beast => faction == 3,
        PartnerTalentTarget.Neutral => faction == 4,
        _ => throw new InvalidDataException($"Talent {effect.TalentId} has an unknown target {effect.Target}.")
    };

    internal static readonly string[] StatKeys =
    [
        "atk", "maxhp", "def", "mdef", "atkpercent", "maxhppercent", "defpercent", "mdefpercent",
        "crichance", "damadd", "anticrichance", "hurtsub", "hit", "dodge", "pvpdamadd", "pvpdamsub",
        "damaddshan", "hurtsubshan", "damaddshou", "hurtsubshou", "damadde", "hurtsube", "damaddzhongli", "hurtsubzhongli"
    ];
    internal static readonly IReadOnlyDictionary<string, decimal> ZeroAttributes = CreateZeroAttributes();
    internal static Dictionary<string, decimal> CreateZeroAttributes()
    {
        var attributes = new Dictionary<string, decimal>(StatKeys.Length, StringComparer.Ordinal);
        foreach (var key in StatKeys) attributes[key] = 0m;
        return attributes;
    }

    public IReadOnlyDictionary<string, decimal> Sum(IEnumerable<uint> unlockedTalentIds, uint ownerFaction)
    {
        if (ownerFaction > 4)
            throw new ArgumentOutOfRangeException(nameof(ownerFaction), "Source faction must be zero through four.");
        var attributes = CreateZeroAttributes();
        foreach (var id in unlockedTalentIds)
            foreach (var effect in Talent(id).Effects)
            {
                var applies = AppliesTo(effect, ownerFaction, isOwner: true);
                // Approved inventory-panel scope: keep battle events in Effects, without pretending to execute them.
                if (applies && effect.Attribute is not ("initialrage" or "rageperturn"))
                    attributes[effect.Attribute] += effect.Value;
            }
        return attributes;
    }

    private static PartnerTalentRow Parse(JsonElement row, bool previewOnly)
    {
        var id = row.GetProperty("definitionId").GetUInt32();
        var description = row.GetProperty("description").GetString()!;
        // Explicitly approved Banxia field mapping:56070 addanger=1; original ambiguous100% text is retained in the pinned source package.
        if (id == 56070) description = "每回合自动恢复1点怒气(神环+9激活)";
        return ParseText(id, row.GetProperty("name").GetString()!, description, previewOnly);
    }

    private static PartnerTalentRow ParseText(uint id, string name, string description, bool previewOnly)
    {
        var match = DescriptionPattern.Match(description);
        if (!match.Success) throw new InvalidDataException($"Talent {id} has an unsupported source description: {description}");
        var target = match.Groups["scope"].Value switch
        {
            "" => PartnerTalentTarget.Self,
            "全体友军" => PartnerTalentTarget.Allies,
            "所有善良魂师" => PartnerTalentTarget.Good,
            "所有邪恶魂师" => PartnerTalentTarget.Evil,
            "所有兽族魂师" => PartnerTalentTarget.Beast,
            "所有中立魂师" => PartnerTalentTarget.Neutral,
            _ => throw new InvalidDataException($"Talent {id} has an unsupported target: {description}")
        };
        decimal Number(string group) => decimal.Parse(match.Groups[group].Value, NumberStyles.None, CultureInfo.InvariantCulture);
        string[] attributes;
        decimal amount;
        if (match.Groups["flat"].Success)
        {
            attributes = match.Groups["flatstat"].Value switch
            {
                "攻击" => ["atk"], "生命" or "生命值" => ["maxhp"], "防御" => ["def", "mdef"],
                _ => throw new InvalidDataException($"Talent {id} has an unsupported flat attribute: {description}")
            };
            amount = Number("flat");
        }
        else if (match.Groups["percent"].Success)
        {
            attributes = match.Groups["percentstat"].Value switch
            {
                "攻击" => ["atkpercent"], "生命" => ["maxhppercent"], "防御" => ["defpercent", "mdefpercent"],
                "伤害" => ["damadd"], "受伤减免" => ["hurtsub"], "暴击率" => ["crichance"],
                "闪避率" => ["dodge"], "命中率" => ["hit"], "抗暴率" or "抗爆率" => ["anticrichance"],
                _ => throw new InvalidDataException($"Talent {id} has an unsupported percentage attribute: {description}")
            };
            amount = Number("percent") / 100m;
        }
        else if (match.Groups["damage"].Success)
        {
            attributes = match.Groups["enemy"].Value switch
            {
                "善良" => ["damaddshan"], "邪恶" => ["damadde"], "兽族" => ["damaddshou"], "中立" => ["damaddzhongli"],
                _ => throw new InvalidDataException($"Talent {id} has an unsupported enemy faction: {description}")
            };
            amount = Number("damage") / 100m;
        }
        else if (match.Groups["rage"].Success)
        {
            attributes = ["initialrage"];
            amount = Number("rage");
        }
        else if (match.Groups["perturn"].Success)
        {
            attributes = ["rageperturn"];
            amount = Number("perturn");
        }
        else throw new InvalidDataException($"Talent {id} has no mapped effect: {description}");
        return new PartnerTalentRow(id, name, description,
            uint.Parse(match.Groups["level"].Value, NumberStyles.None, CultureInfo.InvariantCulture), previewOnly,
            attributes.Select(attribute => new PartnerTalentEffect(id, target, attribute, amount)).ToArray());
    }
}
