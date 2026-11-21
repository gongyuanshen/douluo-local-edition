using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Formation.V1;

namespace LocalEdition.Server;

public sealed record GroupDupStageRule(uint Id, uint Day, uint Difficulty, string Name, uint FormationId,
    ulong RecommendedPower, uint Score, uint SoulCrystals, uint BoxDefinitionId, uint BoxQuantity,
    uint BossIconId, string Description, string BattleBackground, uint Quality, uint DisplayModelId,
    string DifficultyText, string SoulMasterText, bool FirstClearRefundsAttempt);

public sealed class GroupDupCatalog
{
    public const string Version = "group-dup-local-v1";
    public const string SourceSha256 = "699971C8B9FB4D7E136D5808FB8BE5C81792D898F66821CFDE8BD23B5E38F59E";
    private readonly Dictionary<uint, BattleCombatant[]> enemies = [];

    public IReadOnlyDictionary<uint, GroupDupStageRule> Stages { get; }
    public IReadOnlyList<BattleSkillDefinition> Definitions { get; }

    public GroupDupCatalog(string catalogRoot) : this(new DungeonEnemyCatalog(catalogRoot)) { }

    public GroupDupCatalog(DungeonEnemyCatalog normal)
    {
        using var stream = typeof(GroupDupCatalog).Assembly.GetManifestResourceStream("GroupDup.source.json")
            ?? throw new InvalidDataException("Embedded GroupDup source is missing.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != SourceSha256)
            throw new InvalidDataException("GroupDup source SHA-256 differs.");
        using var document = JsonDocument.Parse(bytes);
        var source = document.RootElement;
        if (U(source, "schemaVersion") != 1 || Text(source, "version") != "group-dup-source-v1")
            throw new InvalidDataException("Unsupported GroupDup source schema.");

        var normalDefinitions = normal.Definitions.ToDictionary(row => row.Id);
        var definitions = source.GetProperty("skills").EnumerateArray().Select(row => normalDefinitions[U(row, "skillId")]).ToDictionary(row => row.Id);
        Definitions = Array.AsReadOnly(definitions.Values.ToArray());
        var monsters = source.GetProperty("monsters").EnumerateArray().ToDictionary(row => U(row, "monsterId"));
        var background = Text(source, "battleBackground");
        var stages = new Dictionary<uint, GroupDupStageRule>();
        foreach (var stage in source.GetProperty("stages").EnumerateArray())
        {
            var id = U(stage, "stageId");
            var raw = stage.GetProperty("rawFields");
            var box = raw.GetProperty("item").GetProperty("1");
            var currency = raw.GetProperty("item").GetProperty("2");
            var day = U(raw, "week");
            var difficulty = U(raw, "difficult");
            if (day is < 1 or > 7 || difficulty is < 1 or > 20 || id != (day - 1) * 20 + difficulty ||
                U(raw, "defineid") != id || U(raw, "first") != 1 || U(box, "RewardType") != 4 ||
                U(currency, "RewardType") != 87 || U(currency, "DefineID") != 0 || U(currency, "Count") != U(raw, "currency"))
                throw new InvalidDataException($"GroupDup stage{id} source identity or reward types differ.");
            stages.Add(id, new(id, day, difficulty, Text(raw, "name"), U(raw, "MonsterFormation"),
                ulong.Parse(Text(raw, "power"), CultureInfo.InvariantCulture), U(raw, "integral"), U(raw, "currency"),
                U(box, "DefineID"), U(box, "Count"), U(raw, "heroicon"), Text(raw, "Characteristics"), background,
                U(raw, "color"), U(raw, "show"), Text(raw, "difdes"), Text(raw, "hunshi"), U(raw, "first") == 1));
            var slots = stage.GetProperty("slots").EnumerateArray().Select(row => row.GetUInt32()).ToArray();
            if (slots.Length != 6) throw new InvalidDataException($"GroupDup stage{id} requires six source slots.");
            enemies.Add(id, slots.Select((monsterId, index) => Enemy(monsters[monsterId], (uint)index + 7, definitions)).ToArray());
        }
        if (stages.Count != 140 || monsters.Count != 160 || definitions.Count != 16 || stages.Values.Select(row => row.FormationId).Distinct().Count() != 140)
            throw new InvalidDataException("Incomplete GroupDup source closure.");
        Stages = new ReadOnlyDictionary<uint, GroupDupStageRule>(stages);
    }

    public GroupDupStageRule Stage(uint id) => Stages[id];

    public IReadOnlyList<BattleCombatant> CreateEnemies(uint stageId) =>
        enemies[stageId].Select(row => row with { Hero = row.Hero.Clone() }).ToArray();

    private static BattleCombatant Enemy(JsonElement monster, uint position, IReadOnlyDictionary<uint, BattleSkillDefinition> definitions)
    {
        var id = U(monster, "monsterId");
        var raw = monster.GetProperty("rawFields");
        var stats = monster.GetProperty("stats");
        var active = monster.GetProperty("skillIds").EnumerateArray().Select(row => definitions[row.GetUInt32()]).ToArray();
        if (active.Length != 2 || active[0].Tier != 1 || active[1].Tier != 2 || U(raw, "maxanger") != 1000 ||
            U(raw, "anger") != 4 || U(raw, "bothmark") != 0 || U(raw, "hurtadd") != 0 || U(raw, "damsub") != 0)
            throw new InvalidDataException($"GroupDup monster{id} has unreviewed active skills or stats.");
        var physical = U(raw, "occupation") switch
        {
            1 or 3 => true,
            2 => false,
            _ => throw new InvalidDataException($"GroupDup monster{id} has an unknown damage category.")
        };
        uint Ppm(string field) => checked((uint)Scaled(Number(raw, field), field));
        var hero = new HeroSummary
        {
            HeroInstanceId = position,
            HeroDefinitionId = id,
            Level = 1,
            DestinyLevel = 1,
            Health = stats.GetProperty("maxhp").GetUInt64(),
            Attack = stats.GetProperty("atk").GetUInt64(),
            PhysicalDefense = stats.GetProperty("def").GetUInt64(),
            MagicDefense = stats.GetProperty("mdef").GetUInt64(),
            DodgePartsPerMillion = Ppm("dodge"),
            CriticalChancePartsPerMillion = Ppm("crichance"),
            AntiCriticalChancePartsPerMillion = Ppm("anticrichance"),
            DamageAddPartsPerMillion = Ppm("damadd"),
            DamageReducePartsPerMillion = Ppm("hurtsub"),
            AdvancedAttributesConfirmed = true
        };
        var faction = U(raw, "faction");
        var skills = new BattlePartnerSkillSet(id, faction, physical, [], active[0], active[1], null);
        return new(hero, position, faction, U(raw, "modelID"), U(raw, "color"), physical, skills,
            checked((int)U(raw, "anger")), 0, new(1000, 4, 2), Scaled(Number(raw, "hit") - 1m, "hit"), U(raw, "bothmark"), U(raw, "isboss") == 1)
        { SuperCombinedActivation = BattleSuperCombinedActivation.NotApplicable };
    }

    private static uint U(JsonElement row, string field) => row.GetProperty(field).GetUInt32();
    private static string Text(JsonElement row, string field) => row.GetProperty(field).GetString()
        ?? throw new InvalidDataException($"GroupDup source{field} is null.");
    private static decimal Number(JsonElement row, string field) => row.GetProperty(field).ValueKind == JsonValueKind.String
        ? decimal.Parse(Text(row, field), CultureInfo.InvariantCulture) : row.GetProperty(field).GetDecimal();
    private static long Scaled(decimal value, string field)
    {
        var scaled = value * 1_000_000m;
        if (scaled != decimal.Truncate(scaled)) throw new InvalidDataException($"GroupDup source{field} cannot be represented exactly in millionths.");
        return checked((long)scaled);
    }
}
