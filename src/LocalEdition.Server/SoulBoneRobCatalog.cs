using System.Security.Cryptography;
using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Formation.V1;

namespace LocalEdition.Server;

public sealed record SoulBoneRobNpc(uint DefinitionId, string Name, uint Level, uint FormationId);
public sealed record SoulBoneRobCard(uint SourceItemIndex, uint RewardType, uint DefinitionId, ulong Quantity, int Weight);
public sealed record SoulBoneRobCardPool(uint MinimumLevel, int WeightTotal, IReadOnlyList<SoulBoneRobCard> Rows,
    IReadOnlyList<uint> InactiveEmptyPlaceholders);

public sealed class SoulBoneRobCatalog
{
    public const string Version = "personal-soul-bone-rob-v1";
    public const string ManifestSha256 = "B71A0DE821675067F8BA8E9313B777B895071F2CA19224B962D34175D6AA434F";
    private readonly string _root;
    private readonly IReadOnlyDictionary<string, string> _outputs;
    private readonly JsonElement[] _npcMonsters;
    public SoulBoneCatalog SoulBones { get; }
    public IReadOnlyDictionary<uint, SoulBoneRobNpc> Npcs { get; }
    public IReadOnlyList<SoulBoneRobCardPool> CardPools { get; }
    public IReadOnlyDictionary<uint, SoulBoneAchievementDefinition> Achievements { get; }
    public IReadOnlyDictionary<uint, (uint DefinitionId, uint Quality)> Fragments { get; }

    public SoulBoneRobCatalog(string catalogRoot)
    {
        _root = Path.Combine(catalogRoot, "soul-bone-rob");
        using var manifest = JsonDocument.Parse(ReadVerified(Path.Combine(_root, "manifest.json"), ManifestSha256));
        _outputs = manifest.RootElement.GetProperty("outputs").EnumerateObject()
            .ToDictionary(row => row.Name, row => row.Value.GetString()!);
        ReadVerified(Path.Combine(_root, "source-audit.json"), _outputs["source-audit.json"]);
        using var document = JsonDocument.Parse(ReadVerified(Path.Combine(_root, "SoulBoneRobRules.json"), _outputs["SoulBoneRobRules.json"]));
        var root = document.RootElement;
        if (root.GetProperty("schemaVersion").GetUInt32() != 1 || root.GetProperty("ruleVersion").GetString() != Version)
            throw new InvalidDataException("Soul-bone rob catalog has an unknown source schema or approved rule version.");
        Npcs = root.GetProperty("robots").EnumerateArray().Select(row => new SoulBoneRobNpc(U(row, "definitionId"),
            row.GetProperty("name").GetString()!, U(row, "level"), U(row, "formationId"))).ToDictionary(row => row.DefinitionId);
        CardPools = root.GetProperty("cardPools").EnumerateArray().Select(row => new SoulBoneRobCardPool(U(row, "minimumLevel"),
            row.GetProperty("weightTotal").GetInt32(), row.GetProperty("rows").EnumerateArray().Select(card => new SoulBoneRobCard(
                U(card, "sourceItemIndex"), U(card, "rewardType"), U(card, "definitionId"), card.GetProperty("quantity").GetUInt64(),
                card.GetProperty("weight").GetInt32())).ToArray(),
            row.GetProperty("inactiveEmptyPlaceholders").EnumerateArray().Select(value => value.GetUInt32()).ToArray())).ToArray();
        var expected = new[] { (10u, 218, 10008), (30u, 238, 9975), (50u, 239, 10045), (80u, 239, 10017), (100u, 239, 10017) };
        if (Npcs.Count != 10 || Npcs.Values.Any(row => row.DefinitionId is < 1 or > 10 || row.Level != row.DefinitionId * 10 ||
            row.FormationId != 1 || string.IsNullOrWhiteSpace(row.Name)) || CardPools.Count != 5 ||
            !CardPools.Select(pool => (pool.MinimumLevel, pool.Rows.Count, pool.WeightTotal)).SequenceEqual(expected) ||
            CardPools.Any(pool => pool.Rows.Sum(row => row.Weight) != pool.WeightTotal || pool.Rows.Any(row => row.Weight <= 0 ||
                row.RewardType is not (4 or 52 or 95) || row.RewardType != 52 && row.Quantity == 0 || row.RewardType != 4 && row.DefinitionId != 0) ||
                pool.Rows.Select(row => row.SourceItemIndex).Distinct().Count() != pool.Rows.Count ||
                pool.InactiveEmptyPlaceholders.Intersect(pool.Rows.Select(row => row.SourceItemIndex)).Any()))
            throw new InvalidDataException("Soul-bone rob source must preserve all ten NPCs and all1173 active card branches.");
        SoulBones = new(catalogRoot);
        Achievements = SoulBones.Source.Achievements.ToDictionary(row => row.DefinitionId);
        if (Achievements.Count != 92 || !Achievements.Keys.Order().SequenceEqual(AchievementIds()))
            throw new InvalidDataException("Soul-bone achievements require the exact92 source definitions.");
        Fragments = SoulBones.ComposeRules.Values.SelectMany(rule => rule.FragmentItemIds.Select(id =>
            (Id: id, Target: rule.SoulBoneDefinitionId, Quality: SoulBones.Definitions[rule.SoulBoneDefinitionId].Quality)))
            .ToDictionary(row => row.Id, row => (row.Target, row.Quality));
        var rewards = new AcquisitionRewards(catalogRoot);
        rewards.Validate(CardPools.SelectMany(pool => pool.Rows).Select(row => new ResourceRewardSummary
            { RewardType = row.RewardType, DefinitionId = row.DefinitionId, Quantity = row.Quantity == 0 ? 500uL : row.Quantity }));
        rewards.Validate(Achievements.Values.SelectMany(row => row.Rewards).Select(row => new ResourceRewardSummary
            { RewardType = row.RewardType, DefinitionId = row.DefinitionId, Quantity = row.Quantity }));
        // Normal stage101 intentionally retains its separate v3 contract. NPC robbery explicitly
        // consumes the audited source-only three-slot formation, never that normal-stage exception.
        using var enemySource = JsonDocument.Parse(ReadVerified(Path.Combine(catalogRoot, "BanxiaDungeonEnemies.json"),
            "66632739F2EFA5EC11E742DDB71E62CE3F157E323786DF77B64104508EC621E8"));
        var stage = enemySource.RootElement.GetProperty("stages").EnumerateArray().Single(row => U(row, "stageId") == 101);
        var formation = stage.GetProperty("formations").EnumerateArray().Single();
        if (U(formation, "teamId") != 1 || !formation.GetProperty("slots").EnumerateArray().Select(row => U(row, "monsterId"))
            .SequenceEqual(new uint[] { 10001, 11570, 10001, 0, 0, 0 }))
            throw new InvalidDataException("Source-only soul-bone NPC formation must preserve the exact original three slots.");
        var monsters = enemySource.RootElement.GetProperty("monsters").EnumerateArray().ToDictionary(row => U(row, "monsterId"));
        _npcMonsters = new uint[] { 10001, 11570, 10001 }.Select(id => monsters[id].Clone()).ToArray();
    }

    public void ValidateSource()
    {
        ReadVerified(Path.Combine(_root, "manifest.json"), ManifestSha256);
        foreach (var output in _outputs) ReadVerified(Path.Combine(_root, output.Key), output.Value);
    }

    public SoulBoneRobCardPool Pool(uint playerLevel) => CardPools.Last(row => row.MinimumLevel <= playerLevel);
    public IReadOnlyList<BattleCombatant> CreateNpcEnemies(DungeonEnemyCatalog skills, uint npcLevel)
    {
        if (npcLevel is < 10 or > 100 || npcLevel % 10 != 0)
            throw new InvalidDataException("Soul-bone NPC level is absent from the exact ten-row source table.");
        var definitions = skills.Definitions.ToDictionary(row => row.Id);
        return _npcMonsters.Select((source, index) =>
        {
            var id = U(source, "monsterId"); var raw = source.GetProperty("rawFields"); var stats = source.GetProperty("stats");
            var ids = source.GetProperty("skillIds").EnumerateArray().Select(value => value.GetUInt32()).ToArray();
            if (!ids.SequenceEqual(index == 1 ? new uint[] { 4019, 4020 } : new uint[] { 6001, 6101 }) ||
                U(raw, "anger") != 1 || U(raw, "maxanger") != 1000 || U(raw, "occupation") != 1)
                throw new InvalidDataException("Source-only robbery NPC skills or rage/occupation contract changed.");
            var hero = new HeroSummary { HeroInstanceId = checked((ulong)index + 7), HeroDefinitionId = id, Level = npcLevel,
                DestinyLevel = 1, Health = checked(stats.GetProperty("maxhp").GetUInt64() * npcLevel),
                Attack = checked(stats.GetProperty("atk").GetUInt64() * npcLevel),
                PhysicalDefense = checked(stats.GetProperty("def").GetUInt64() * npcLevel),
                MagicDefense = checked(stats.GetProperty("mdef").GetUInt64() * npcLevel),
                DodgePartsPerMillion = SourcePpm(raw, "dodge"), CriticalChancePartsPerMillion = SourcePpm(raw, "crichance"),
                AntiCriticalChancePartsPerMillion = SourcePpm(raw, "anticrichance"), DamageAddPartsPerMillion = SourcePpm(raw, "damadd"),
                DamageReducePartsPerMillion = SourcePpm(raw, "hurtsub"), AdvancedAttributesConfirmed = true };
            var set = new BattlePartnerSkillSet(id, U(raw, "faction"), true, [], definitions[ids[0]], definitions[ids[1]], null);
            return new BattleCombatant(hero, checked((uint)index + 7), U(raw, "faction"), U(raw, "modelID"), U(raw, "color"),
                true, set, 1, 0, new(1000, 4, 2), checked((long)((SourceNumber(raw, "hit") - 1m) * 1000000m)),
                U(raw, "bothmark")) { SuperCombinedActivation = BattleSuperCombinedActivation.NotApplicable };
        }).ToArray();
    }
    private static uint SourcePpm(JsonElement raw, string key) => checked((uint)(SourceNumber(raw, key) * 1000000m));
    private static decimal SourceNumber(JsonElement raw, string key) => raw.GetProperty(key).ValueKind switch
    {
        JsonValueKind.Number => raw.GetProperty(key).GetDecimal(),
        JsonValueKind.String => decimal.Parse(raw.GetProperty(key).GetString()!, CultureInfo.InvariantCulture),
        _ => throw new InvalidDataException($"Source NPC field{key} is not an audited numeric literal.")
    };
    public static uint SuccessBasisPoints(uint quality) => quality switch
    { 3 => 6500, 4 => 2000, 5 => 1200, 6 => 200, 7 => 50, _ => throw new InvalidDataException("This source quality has no approved robbery chance.") };
    public static uint PlayerSuccessBasisPoints(uint quality) => quality switch
    { 3 => 7000, 4 => 4000, 5 => 2500, 6 => 200, 7 => 50, _ => throw new InvalidDataException("This source quality has no approved real-player robbery chance.") };
    public static uint[] AchievementIds() => Enumerable.Range(101001, 25).Concat(Enumerable.Range(102001, 22))
        .Concat(Enumerable.Range(103001, 21)).Concat(Enumerable.Range(104001, 24)).Select(value => (uint)value).ToArray();
    private static uint U(JsonElement value, string key) => value.GetProperty(key).GetUInt32();
    private static byte[] ReadVerified(string path, string expected)
    {
        var bytes = File.ReadAllBytes(path);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Soul-bone rob source SHA-256 mismatch: {path}.");
        return bytes;
    }
}
