using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed record GuildDungeonChapterRule(uint Id, string Name, uint MinimumGuildLevel, ulong ContributionMin,
    ulong ContributionMax, ulong LastHitContribution, ulong Experience, string BattleBackground);

public sealed record GuildDungeonTreasureTier(uint Tier, ResourceRewardSummary Reward, uint Inventory);

public sealed class GuildDungeonCatalog
{
    public const string Version = "local-guild-dungeon-v1";
    public const string SourceSha256 = "CCC9B58DD51D631C414C0DCE1681710723591169736480ADE51B3304B51B81C2";
    private readonly Dictionary<(uint Chapter, uint Group), BattleCombatant[]> enemies = [];
    private readonly Dictionary<(uint Chapter, uint Group), ulong[]> maximumHp = [];
    private readonly Dictionary<uint, string> cityIcons = [];
    private readonly Dictionary<uint, ResourceRewardSummary[]> completionRewards = [];
    private readonly Dictionary<(uint Chapter,uint Group), GuildDungeonTreasureTier[]> treasurePools = [];
    private readonly Dictionary<(uint Chapter, uint Group), uint> formationIds = [];
    private readonly uint[] prices;
    private readonly Dictionary<uint, uint> vipPurchases;
    public IReadOnlyDictionary<uint, GuildDungeonChapterRule> Chapters { get; }
    public IReadOnlyList<BattleSkillDefinition> Definitions { get; }

    public GuildDungeonCatalog(string catalogRoot)
    {
        using var stream = typeof(GuildDungeonCatalog).Assembly.GetManifestResourceStream("Guild.dungeon.json")
            ?? throw new InvalidDataException("Embedded guild dungeon source is missing.");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer); var bytes = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != SourceSha256) throw new InvalidDataException("Guild dungeon source SHA-256 differs.");
        using var document = JsonDocument.Parse(bytes); var source = document.RootElement;
        if (U(source, "schemaVersion") != 1 || source.GetProperty("version").GetString() != "guild-dungeon-source-v1")
            throw new InvalidDataException("Unsupported guild dungeon source schema.");
        var normal = new DungeonEnemyCatalog(catalogRoot).Definitions.ToDictionary(row => row.Id);
        var sourceSkills = source.GetProperty("skills").EnumerateArray().ToDictionary(row => U(row, "skillId"));
        Definitions = Array.AsReadOnly(source.GetProperty("existingSkillBindings").EnumerateArray()
            .Where(row => row.GetProperty("kind").GetString() != "passive").Select(row => normal[U(row, "skillId")] with { RuleVersion = Version }).ToArray());
        var definitions = Definitions.ToDictionary(row => row.Id);
        var effects = source.GetProperty("skillResults").EnumerateArray().ToDictionary(row => U(row, "effectId"), row => row.GetProperty("rawFields"));
        var passive = sourceSkills[9306].GetProperty("rawFields"); var lethal = effects[9412];
        if (U(passive, "SkillType") != 0 || passive.GetProperty("SkillEffect").GetString() != "9412" ||
            U(lethal, "effectype") != 13 || Number(lethal, "param1") != 26 || U(lethal, "lastround") != 0)
            throw new InvalidDataException("Guild passive9306 source lethal immunity differs.");
        var monsters = source.GetProperty("monsters").EnumerateArray().ToDictionary(row => U(row, "monsterId"));
        var rules = source.GetProperty("sourceClientRules");
        prices = rules.GetProperty("purchasePrices").EnumerateArray().Select(row => row.GetUInt32()).ToArray();
        vipPurchases = rules.GetProperty("vipPurchaseLimits").EnumerateArray().ToDictionary(row => U(row, "vipLevel"), row => U(row, "maximumPurchases"));
        var chapters = new Dictionary<uint, GuildDungeonChapterRule>(); var noRageMonsters = new HashSet<uint>();
        foreach (var chapter in source.GetProperty("chapters").EnumerateArray())
        {
            var id = U(chapter, "chapterId"); var rawChapter = chapter.GetProperty("rawFields");
            cityIcons.Add(id, rawChapter.GetProperty("cityicon").GetString()!);
            var windup = rawChapter.GetProperty("windup");
            if (windup.EnumerateObject().Count() != 3) throw new InvalidDataException("Guild chapter must retain exactly three source windup rewards.");
            completionRewards.Add(id, Enumerable.Range(1, 3).Select(index =>
            {
                var row = windup.GetProperty(index.ToString(CultureInfo.InvariantCulture));
                return new ResourceRewardSummary { RewardType = U(row, "1"), DefinitionId = U(row, "2"), Quantity = Whole(row, "3") };
            }).ToArray());
            chapters.Add(id, new(id, rawChapter.GetProperty("cityname").GetString()!, U(chapter, "requiredGuildLevel"),
                Whole(chapter, "attackContributionMin"), Whole(chapter, "attackContributionMax"), Whole(chapter, "lastHitContribution"),
                Whole(chapter, "killGuildExperience"), rules.GetProperty("battleBackground").GetString()!));
            foreach (var group in chapter.GetProperty("groups").EnumerateArray())
            {
                var key = (id, U(group, "group"));
                var pool = rawChapter.GetProperty("item" + key.Item2.ToString(CultureInfo.InvariantCulture));
                if (pool.EnumerateObject().Count() != 5) throw new InvalidDataException("Guild treasure pool must retain five source tiers.");
                var tiers = Enumerable.Range(1,5).Select(index =>
                {
                    var row = pool.GetProperty(index.ToString(CultureInfo.InvariantCulture));
                    return new GuildDungeonTreasureTier((uint)index,new ResourceRewardSummary { RewardType=U(row,"1"),DefinitionId=U(row,"2"),Quantity=Whole(row,"3") },U(row,"4"));
                }).ToArray();
                if (!tiers.Select(row=>row.Inventory).SequenceEqual([1u,2u,5u,10u,30u])) throw new InvalidDataException("Guild treasure source inventory must be1/2/5/10/30.");
                if (tiers.Select(row=>(row.Reward.RewardType,row.Reward.DefinitionId,row.Reward.Quantity)).Distinct().Count()!=5) throw new InvalidDataException("Treasure native consumer requires five unique exact reward tuples.");
                treasurePools.Add(key,tiers);
                formationIds.Add(key, U(group, "formationId"));
                var slots = group.GetProperty("slots").EnumerateArray().Select(row => row.GetUInt32()).ToArray();
                if (slots.Length != 6 || key.Item2 is < 1 or > 4) throw new InvalidDataException("Guild group lost its source positions.");
                var actors = new List<BattleCombatant>(); var hp = new ulong[6];
                for (var index = 0; index < slots.Length; index++)
                {
                    var mid = slots[index]; if (mid == 0) continue;
                    var monster = monsters[mid]; var raw = monster.GetProperty("rawFields"); var stats = monster.GetProperty("stats");
                    var active = monster.GetProperty("activeSkillIds").EnumerateArray().Select(row => row.GetUInt32()).ToArray();
                    if (active.Length != 2 || definitions[active[0]].Tier != 1 || definitions[active[1]].Tier != 2 ||
                        !monster.GetProperty("passiveSkillIds").EnumerateArray().Select(row => row.GetUInt32()).SequenceEqual([9306u]))
                        throw new InvalidDataException($"Guild monster{mid} source active/passive binding differs.");
                    var physical = U(raw, "occupation") switch { 1 or 3 => true, 2 or 4 => false,
                        _ => throw new InvalidDataException($"Guild monster{mid} source damage category is unknown.") };
                    var rage = U(raw, "maxanger") switch { 1000 => new BattleRageProfile(1000, 4, 2), 0 when U(raw, "anger") == 0 => new(0, 0, 0),
                        _ => throw new InvalidDataException($"Guild monster{mid} source rage profile is unknown.") };
                    if (rage.MaximumAnger == 0) noRageMonsters.Add(mid);
                    uint Ppm(string field) => checked((uint)Scaled(Number(raw, field), field));
                    var hero = new HeroSummary { HeroInstanceId = checked((ulong)index + 7), HeroDefinitionId = mid, Level = 1, DestinyLevel = 1,
                        Health = Whole(stats, "maxhp"), Attack = Whole(stats, "atk"), PhysicalDefense = Whole(stats, "def"), MagicDefense = Whole(stats, "mdef"),
                        DodgePartsPerMillion = Ppm("dodge"), CriticalChancePartsPerMillion = Ppm("crichance"), AntiCriticalChancePartsPerMillion = Ppm("anticrichance"),
                        DamageAddPartsPerMillion = Ppm("damadd"), DamageReducePartsPerMillion = Ppm("hurtsub"), AdvancedAttributesConfirmed = true };
                    var skills = new BattlePartnerSkillSet(mid, U(raw, "faction"), physical, [], definitions[active[0]], definitions[active[1]], null);
                    actors.Add(new(hero, checked((uint)index + 7), U(raw, "faction"), U(raw, "modelID"), U(raw, "color"), physical, skills,
                        checked((int)U(raw, "anger")), 0, rage, Scaled(Number(raw, "hit") - 1, "hit"), U(raw, "bothmark"), U(raw, "isboss") == 1)
                        { EffectImmunities = [BattleEffectType.Lethal], SuperCombinedActivation = BattleSuperCombinedActivation.NotApplicable });
                    hp[index] = hero.Health;
                }
                if (hp.Aggregate(0UL, (sum, value) => checked(sum + value)) != Whole(group, "maximumHp"))
                    throw new InvalidDataException("Guild source group maximum HP differs from actual source actors.");
                enemies.Add(key, actors.ToArray()); maximumHp.Add(key, hp);
            }
        }
        if (chapters.Count != 90 || enemies.Count != 360 || enemies.Values.Sum(rows => rows.Length) != 2160 || monsters.Count != 1280 ||
            Definitions.Count != 31 || sourceSkills.Count != 32 || noRageMonsters.Count != 320 || prices.Length != 40 || vipPurchases.Count != 21)
            throw new InvalidDataException("Incomplete guild dungeon source closure.");
        Chapters = new ReadOnlyDictionary<uint, GuildDungeonChapterRule>(chapters);
    }

    public GuildDungeonChapterRule Chapter(uint id) => Chapters[id];
    public IReadOnlyList<ResourceRewardSummary> CompletionRewards(uint chapter) =>
        Array.AsReadOnly(completionRewards[chapter].Select(row => row.Clone()).ToArray());
    public IReadOnlyList<GuildDungeonTreasureTier> TreasurePool(uint chapter,uint group) =>
        Array.AsReadOnly(treasurePools[(chapter,group)].Select(row=>row with { Reward=row.Reward.Clone() }).ToArray());
    public string CityIcon(uint chapter) => cityIcons[chapter];
    public uint FormationId(uint chapter, uint group) => formationIds[(chapter, group)];
    public ulong EnemyPower(uint chapter, uint group) => enemies[(chapter, group)].Aggregate(0UL,
        (sum, actor) => checked(sum + HeroCombatPower.Calculate(actor.Hero)));
    public uint PurchasePrice(uint zeroBased) => prices[checked((int)zeroBased)];
    public uint MaximumPurchases(uint vip) => vipPurchases[vip];
    public ulong[] MaximumHp(uint chapter, uint group)
    {
        if (group is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(group));
        return maximumHp[(chapter, group)].ToArray();
    }
    public IReadOnlyList<BattleCombatant> CreateEnemies(uint chapter, uint group, IReadOnlyList<ulong> hp)
    {
        var maximum = MaximumHp(chapter, group);
        if (hp.Count != 6 || hp.Where((value, index) => value > maximum[index]).Any())
            throw new InvalidDataException("Guild current HP must preserve six slots within their exact source maximums.");
        return enemies[(chapter, group)].Select(row => row with { Hero = row.Hero.Clone(), InitialCurrentHp = hp[checked((int)row.Position - 7)] }).ToArray();
    }
    private static uint U(JsonElement row, string field) => row.GetProperty(field).GetUInt32();
    private static ulong Whole(JsonElement row, string field) => row.GetProperty(field).GetUInt64();
    private static decimal Number(JsonElement row, string field) => row.GetProperty(field).ValueKind == JsonValueKind.String
        ? decimal.Parse(row.GetProperty(field).GetString()!, CultureInfo.InvariantCulture) : row.GetProperty(field).GetDecimal();
    private static long Scaled(decimal value, string field)
    {
        var scaled = value * 1_000_000m;
        if (scaled != decimal.Truncate(scaled)) throw new InvalidDataException($"Guild source{field} cannot be represented exactly in millionths.");
        return checked((long)scaled);
    }
}
