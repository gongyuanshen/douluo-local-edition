using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Task.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record SeaTrialStage(uint Id, uint ChapterId, uint ChapterOrder, uint Order, uint? PreviousStageId,
    string DisplayName, IReadOnlyList<ResourceRewardSummary> Targets);
public sealed record SeaTrialShopProduct(uint Id, uint ChapterId, ulong OriginalPrice, ulong Price,
    uint DiscountBasisPoints, ResourceRewardSummary Reward);
public sealed record SeaTrialAchievement(uint Id, uint ChapterOrder, uint NextId, TaskDefinition Definition, IReadOnlyList<ResourceRewardSummary> Rewards);

public sealed class SeaTrialCatalog
{
    public const string Version = "sea-trial-local-round1-v1";
    public const string ManifestSha256 = "3169D9E8469A024476453D2645176B44D04A411149BB9C90AB64C586E540BF63";
    private readonly Dictionary<uint, BattleCombatant[]> _enemies = [];
    public IReadOnlyList<SeaTrialStage> Stages { get; }
    public IReadOnlyList<SeaTrialShopProduct> Products { get; }
    public IReadOnlyList<SeaTrialAchievement> Achievements { get; }
    public IReadOnlyDictionary<uint, ResourceRewardSummary> Boxes { get; }
    public IReadOnlyList<BattleSkillDefinition> Definitions { get; }

    public SeaTrialCatalog(string catalogRoot, DungeonEnemyCatalog normal)
    {
        var directory = Path.Combine(catalogRoot, "sea-trial-round1-v1");
        using var manifest = JsonDocument.Parse(Read(directory, "manifest.json", ManifestSha256));
        if (manifest.RootElement.GetProperty("version").GetString() != Version)
            throw new InvalidDataException("Unknown approved sea-trial execution source version.");
        var sources = manifest.RootElement.GetProperty("files").EnumerateArray().ToDictionary(
            row => row.GetProperty("path").GetString()!, row => Read(directory, row.GetProperty("path").GetString()!, row.GetProperty("sha256").GetString()!));
        if (sources.Count != 13) throw new InvalidDataException("Sea-trial execution requires the complete source, UTF8 task definitions and exact growth-one bindings.");
        using var stages = JsonDocument.Parse(sources["stages-all64.json"]);
        using var formations = JsonDocument.Parse(sources["enemy-formations-all64.json"]);
        using var monsters = JsonDocument.Parse(sources["enemy-monsters-all192.json"]);
        using var skills = JsonDocument.Parse(sources["enemy-skills-all118.json"]);
        using var effects = JsonDocument.Parse(sources["source-skill-effects-complete-table.json"]);
        using var products = JsonDocument.Parse(sources["shop-offers-all22.json"]);
        using var achievements = JsonDocument.Parse(sources["achievements-all8.json"]);
        using var boxes = JsonDocument.Parse(sources["checkpoint-boxes-all8.json"]);
        using var growthBindings = JsonDocument.Parse(sources["source-selected-growth-bindings.json"]);
        using var taskDefinitions = JsonDocument.Parse(sources["achievement-task-definitions.json"]);
        var tasks = taskDefinitions.RootElement.GetProperty("definitions").EnumerateArray()
            .Select(row=>JsonParser.Default.Parse<TaskDefinition>(row.GetRawText())).ToDictionary(row=>row.DefinitionId);
        var sourceGrowth = growthBindings.RootElement.GetProperty("rows").EnumerateArray().ToDictionary(row => U(row,"id"));
        var effectRows = effects.RootElement;
        if (effectRows.GetProperty("100").GetProperty("effectype").GetUInt32() != 4 || effectRows.GetProperty("100").GetProperty("param1").GetString() != "2" ||
            effectRows.GetProperty("101").GetProperty("effectype").GetUInt32() != 3 || effectRows.GetProperty("101").GetProperty("param1").GetString() != "4" ||
            effectRows.GetProperty("5601").GetProperty("param1").GetString() != "3" || effectRows.GetProperty("5603").GetProperty("param1").GetString() != "7")
            throw new InvalidDataException("Trial source normal rage, ultimate cost or passive immunity binding changed.");
        var definitions = normal.Definitions.ToDictionary(row => row.Id);
        var active = new Dictionary<uint, BattleSkillDefinition>();
        foreach (var property in skills.RootElement.EnumerateObject())
        {
            var row = property.Value;
            var id = row.GetProperty("defineid").GetUInt32();
            var tier = row.GetProperty("SkillType").GetUInt32();
            if (tier == 0)
            {
                if (id is not (6601 or 6603) || row.GetProperty("SkillEffect").GetString() != (id == 6601 ? "5601" : "5603"))
                    throw new InvalidDataException("Trial source has an unknown passive skill.");
                continue;
            }
            BattleSkillDefinition definition;
            if (id is 4009 or 5015 or 5031)
            {
                var binding = sourceGrowth[id];
                if (row.GetProperty("grow").GetUInt32() != 1 || U(binding,"sourceLevel") != 1 || U(binding,"tier") != tier)
                    throw new InvalidDataException("Explicit trial growth-one skill binding changed.");
                definition = PartnerBattleCatalog.CompileSource(id, tier,
                    binding.GetProperty("sourceDescription").GetString()!, "sea-trial-source-growth1") with { RuleVersion = Version };
            }
            else definition = definitions[id];
            if (tier is not (1 or 2) || definition.Tier != tier)
                throw new InvalidDataException("Trial active skill tier differs from its source.");
            active.Add(id, definition);
        }
        Definitions = active.Values.OrderBy(row => row.Id).ToArray();
        var baseStages = stages.RootElement.EnumerateArray().Select(row => new SeaTrialStage(U(row,"stageId"), U(row,"chapterId"), U(row,"chapterOrder"), U(row,"stageOrder"),
            row.GetProperty("previousStageId").ValueKind == JsonValueKind.Null ? null : U(row,"previousStageId"), row.GetProperty("displayName").GetString()!,
            row.GetProperty("targets").EnumerateArray().Select(target => Reward(target.GetProperty("reward"))).ToArray())).ToArray();
        foreach (var stage in stages.RootElement.EnumerateArray())
        {
            var formation = formations.RootElement.GetProperty(U(stage,"sourceFormationId").ToString(CultureInfo.InvariantCulture));
            var actors = new List<BattleCombatant>();
            for (var index = 0; index < 6; index++)
            {
                var id = U(formation,"pos" + index);
                var source = monsters.RootElement.GetProperty(id.ToString(CultureInfo.InvariantCulture));
                var skillIds = source.GetProperty("skilllist");
                var occupation = U(source,"occupation");
                var physical = occupation switch { 1 or 3 => true, 2 or 4 => false, _ => throw new InvalidDataException("Unmapped source trial occupation.") };
                if (U(skillIds,"3") != 6601 || U(skillIds,"4") != 6603 || U(source,"bothmark") != 0 || U(source,"isboss") != 0 || U(source,"maxanger") != 1000)
                    throw new InvalidDataException("Trial source passive, fusion, boss or anger schema changed.");
                var hero = new HeroSummary
                {
                    HeroInstanceId = checked((ulong)index + 7), HeroDefinitionId = id, Level = 1, DestinyLevel = 1,
                    Health = source.GetProperty("maxhp").GetUInt64(), Attack = source.GetProperty("atk").GetUInt64(),
                    PhysicalDefense = source.GetProperty("def").GetUInt64(), MagicDefense = source.GetProperty("mdef").GetUInt64(),
                    DodgePartsPerMillion = Ppm(source,"dodge"), CriticalChancePartsPerMillion = Ppm(source,"crichance"), AntiCriticalChancePartsPerMillion = Ppm(source,"anticrichance"),
                    DamageAddPartsPerMillion = Ppm(source,"damadd"), DamageReducePartsPerMillion = Ppm(source,"hurtsub"), AdvancedAttributesConfirmed = true
                };
                var set = new BattlePartnerSkillSet(id, U(source,"faction"), physical, [], active[U(skillIds,"1")], active[U(skillIds,"2")], null);
                actors.Add(new(hero, checked((uint)index + 7), U(source,"faction"), U(source,"modelID"), U(source,"color"), physical, set, checked((int)U(source,"anger")), 0,
                    new(1000,4,2), checked((long)((source.GetProperty("hit").GetDecimal() - 1m) * 1_000_000m)), 0)
                    { SuperCombinedActivation = BattleSuperCombinedActivation.NotApplicable, EffectImmunities = [BattleEffectType.DecreaseAnger, BattleEffectType.Stun] });
            }
            _enemies.Add(U(stage,"stageId"), actors.ToArray());
        }
        Products = products.RootElement.EnumerateArray().Select(row => new SeaTrialShopProduct(U(row,"productId"), U(row,"chapterId"), row.GetProperty("originalPrice").GetUInt64(),
            row.GetProperty("diamondCost").GetUInt64(), checked((uint)(row.GetProperty("discount").GetDecimal() * 10000m)), Reward(row.GetProperty("rewards").EnumerateArray().Single()))).ToArray();
        Achievements = achievements.RootElement.EnumerateArray().Select(row => new SeaTrialAchievement(U(row,"definitionId"), U(row,"chapterOrder"), U(row,"sourceNextId"),tasks[U(row,"definitionId")],
            row.GetProperty("rewards").EnumerateArray().Select(Reward).ToArray())).ToArray();
        if(tasks.Count!=8||Achievements.Any(row=>row.Definition.GroupType!=3||row.Definition.Target!=row.ChapterOrder||row.Definition.NextDefinitionId!=row.NextId))
            throw new InvalidDataException("Trial source task group/target/order changed.");
        Boxes = boxes.RootElement.EnumerateArray().ToDictionary(row => U(row,"stageId"), row => Reward(row.GetProperty("rewards").EnumerateArray().Single()));
        if (baseStages.Length != 64 || baseStages.Select(row => row.ChapterId).Distinct().Count() != 8 || Products.Count != 22 || Achievements.Count != 8 || Boxes.Count != 8 || active.Count != 116 ||
            monsters.RootElement.EnumerateObject().Count() != 192 || baseStages.Any(row => row.Targets.Count != 3))
            throw new InvalidDataException("Sea-trial full source closure changed.");
        var chapter9Stages = new List<SeaTrialStage>(SeaTrialChapter9Extension.Specs.Count);
        foreach (var spec in SeaTrialChapter9Extension.Specs)
        {
            chapter9Stages.Add(new SeaTrialStage(spec.StageId, spec.ChapterId, spec.ChapterOrder, spec.StageOrder,
                spec.PreviousStageId, spec.DisplayName, spec.Targets.Select(target => target.Clone()).ToArray()));
            _enemies.Add(spec.StageId, SeaTrialChapter9Extension.ScaleEnemies(spec, _enemies[spec.TemplateStageId]).ToArray());
        }
        Stages = baseStages.Concat(chapter9Stages).ToArray();
        new AcquisitionRewards(catalogRoot).Validate(Stages.SelectMany(row => row.Targets).Concat(Products.Select(row => row.Reward)).Concat(Achievements.SelectMany(row => row.Rewards)).Concat(Boxes.Values));
    }

    public IReadOnlyList<BattleCombatant> Enemies(uint stageId) => _enemies[stageId].Select(actor => actor with { Hero = actor.Hero.Clone() }).ToArray();
    private static uint U(JsonElement row, string key) => row.GetProperty(key).GetUInt32();
    private static uint Ppm(JsonElement row, string key) => checked((uint)(row.GetProperty(key).GetDecimal() * 1_000_000m));
    private static ResourceRewardSummary Reward(JsonElement row) => new() { RewardType = U(row,"sourceRewardType") == 51 ? 95 : U(row,"sourceRewardType"), DefinitionId = U(row,"definitionId"), Quantity = row.GetProperty("quantity").GetUInt64() };
    private static byte[] Read(string directory, string name, string expected)
    {
        var bytes = File.ReadAllBytes(Path.Combine(directory, name));
        if (Convert.ToHexString(SHA256.HashData(bytes)) != expected)
            throw new InvalidDataException("Sea-trial source SHA mismatch: " + name);
        return bytes;
    }
}
