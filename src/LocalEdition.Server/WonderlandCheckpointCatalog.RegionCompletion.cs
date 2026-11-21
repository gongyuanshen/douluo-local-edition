using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed partial class WonderlandCheckpointCatalog
{
    public const string RegionCompletionSourceSha256 = "DE29D8ADD49B8890494B9CE7751C7BB9F02B0096B50B98A0EF4DF4C559AB4008";

    public IReadOnlyList<ResourceRewardSummary> Box8Rewards { get; }
    public IReadOnlyList<ResourceRewardSummary> Box10Rewards { get; }

    private (BattleSkillDefinition[] Definitions, ResourceRewardSummary[] Box8, ResourceRewardSummary[] Box10) LoadRegionCompletion(DungeonEnemyCatalog normal)
    {
        using var stream = typeof(WonderlandCheckpointCatalog).Assembly.GetManifestResourceStream("Wonderland.region1completion.json")
            ?? throw new InvalidDataException("Embedded Wonderland checkpoint region1 completion is missing.");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer); var bytes = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != RegionCompletionSourceSha256)
            throw new InvalidDataException("Wonderland region1 completion embedded source SHA256 differs.");
        using var document = JsonDocument.Parse(bytes); var root = document.RootElement;
        ValidateRegionCompletion(root, normal);
        var source = root.GetProperty("SourceFacts"); var defs = normal.Definitions.ToDictionary(row => row.Id);
        var monsters = source.GetProperty("monsters").EnumerateArray().ToDictionary(row => U(row, "monsterId"));
        foreach (var stage in source.GetProperty("checkpoints").EnumerateArray())
        {
            var id = U(stage, "checkpointId"); formations.Add(id, U(stage, "formationId"));
            enemies.Add(id, stage.GetProperty("slots").EnumerateArray().Select(slot =>
                Enemy(monsters[U(slot, "monsterId")], U(slot, "enginePosition"), defs)).ToArray());
        }
        ResourceRewardSummary[] Box(string field) => source.GetProperty(field).GetProperty("rawFields").GetProperty("Reward").EnumerateObject().Select(row =>
            new ResourceRewardSummary { RewardType = U(row.Value, "enctype"), DefinitionId = U(row.Value, "id"), Quantity = U(row.Value, "num") }).ToArray();
        return (source.GetProperty("skills").EnumerateArray().Select(row => defs[U(row, "skillId")]).ToArray(), Box("box8"), Box("box10"));
    }

    private static void ValidateRegionCompletion(JsonElement root, DungeonEnemyCatalog normal)
    {
        Keys(root, "schema", "Version", "SourceFacts", "LocalPolicy");
        Need(S(root, "schema") == "wcp-source-v4" && S(root, "Version") == WonderlandCheckpointService.RegionCompletionVersion,
            "Unsupported Wonderland region1 completion schema/version.");
        var source = root.GetProperty("SourceFacts");
        Keys(source, "sourceBattleType", "regionId", "sourceRegionCheckpointCount", "sourceBoxThresholds", "unlock", "wire", "provenance", "checkpoints", "monsters", "skills", "box8", "box10", "regionCompletion");
        Need(U(source, "sourceBattleType") == 28 && U(source, "regionId") == 1 && U(source, "sourceRegionCheckpointCount") == 10 &&
            source.GetProperty("sourceBoxThresholds").EnumerateArray().Select(row => row.GetUInt32()).SequenceEqual(new uint[] { 2, 4, 8, 10 }),
            "Region1 completion changed the actual full-region identity.");
        var unlock = source.GetProperty("unlock");
        Need(U(unlock, "defineid") == 114 && U(unlock, "OpenLevel") == 60 && U(unlock, "VipLevel") == 0, "Region1 completion must retain source60/VIP0 unlock.");
        var policy = root.GetProperty("LocalPolicy");
        Keys(policy, "Version", "regionId", "checkpoints", "permanentBoxIds", "unlockLevel", "vipBypass", "diamondCost", "staminaCost", "energyCost", "itemCost", "unlimitedFailedNextCheckpointRetries", "persistBattleHp", "battleRewards", "regionCompletionRequiresAllCheckpointsAndBoxes", "explorationEnabled");
        Need(S(policy, "Version") == WonderlandCheckpointService.RegionCompletionVersion && U(policy, "regionId") == 1 && U(policy, "unlockLevel") == 60 &&
            policy.GetProperty("checkpoints").EnumerateArray().Select(row => row.GetUInt32()).SequenceEqual(new uint[] { 7, 8, 9, 10 }) &&
            policy.GetProperty("permanentBoxIds").EnumerateArray().Select(row => row.GetUInt32()).SequenceEqual(new uint[] { 2, 4, 8, 10 }) &&
            !B(policy, "vipBypass") && U(policy, "diamondCost") == 0 && U(policy, "staminaCost") == 0 && U(policy, "energyCost") == 0 && U(policy, "itemCost") == 0 &&
            B(policy, "unlimitedFailedNextCheckpointRetries") && !B(policy, "persistBattleHp") && policy.GetProperty("battleRewards").GetArrayLength() == 0 &&
            B(policy, "regionCompletionRequiresAllCheckpointsAndBoxes") && !B(policy, "explorationEnabled"), "Approved finite region1 completion policy differs.");
        var monsterIds = new uint[] { 501081, 501082, 501083, 501090, 501091, 501092, 501099, 501100, 501101, 501108, 501109, 501110 };
        var monsters = source.GetProperty("monsters").EnumerateArray().ToArray();
        Need(monsters.Select(row => U(row, "monsterId")).SequenceEqual(monsterIds), "Exact twelve region1 completion Monster rows required.");
        var occupations = new Dictionary<uint, uint> { [501081] = 1, [501082] = 1, [501083] = 2, [501090] = 2, [501091] = 1, [501092] = 2, [501099] = 2, [501100] = 2, [501101] = 2, [501108] = 2, [501109] = 2, [501110] = 1 };
        var skills = source.GetProperty("skills").EnumerateArray().ToArray();
        var skillIds = new uint[] { 1021, 1022, 1023, 1038, 1039, 5007, 5008, 5020, 5033, 6001, 6002, 6003, 6004, 6111, 6121, 6151, 6171, 6181, 6182 };
        Need(skills.Select(row => U(row, "skillId")).SequenceEqual(skillIds) && skillIds.All(id => normal.Definitions.Any(row => row.Id == id)),
            "Exact nineteen existing compiled region1 completion skills required.");
        var skillMap = skills.ToDictionary(row => U(row, "skillId"));
        var rawKeys = new[] { "isboss", "scale", "faction", "skillsound", "occupation", "modelID", "hurtadd", "voiceid", "dodge", "color", "skilllist", "damsub", "mdef", "anger", "iconid", "atk", "def", "effect", "maxhp", "bothmark", "defineid", "skills", "hurtsub", "name", "hit", "anticrichance", "crichance", "maxanger", "damadd" };
        foreach (var monster in monsters)
        {
            Keys(monster, "monsterId", "sourceLine", "rawFields", "rawLiterals", "skillIds", "stats", "fusionBinding", "superCombinedActivation");
            var mid = U(monster, "monsterId"); var raw = monster.GetProperty("rawFields"); Keys(raw, rawKeys); Keys(monster.GetProperty("rawLiterals"), rawKeys);
            Need(U(raw, "defineid") == mid && U(raw, "occupation") == occupations[mid] && U(raw, "anger") == 4 && U(raw, "maxanger") == 1000 &&
                U(raw, "bothmark") == 0 && U(raw, "hurtadd") == 0 && U(raw, "damsub") == 0 && U(raw, "faction") == 0 && U(raw, "isboss") == 0,
                "Region1 completion Monster source identity/anger/category changed.");
            var stats = monster.GetProperty("stats"); Keys(stats, "maxhp", "atk", "def", "mdef");
            foreach (var name in new[] { "maxhp", "atk", "def", "mdef" })
                Need(stats.GetProperty(name).GetUInt64() == raw.GetProperty(name).GetUInt64() && stats.GetProperty(name).GetUInt64() > 0, "Region1 completion stat projection differs: " + name);
            var active = monster.GetProperty("skillIds").EnumerateArray().Select(row => row.GetUInt32()).ToArray();
            var rawSkills = raw.GetProperty("skilllist").EnumerateObject().OrderBy(row => int.Parse(row.Name, CultureInfo.InvariantCulture)).Select(row => row.Value.GetUInt32());
            Need(active.SequenceEqual(rawSkills) && active.Length == (mid == 501083 ? 3 : 2) &&
                active.Select(id => U(skillMap[id].GetProperty("rawFields"), "SkillType")).SequenceEqual(Enumerable.Range(1, active.Length).Select(n => (uint)n)),
                "Region1 completion complete ordered active skill sequence differs.");
            var binding = monster.GetProperty("fusionBinding"); Keys(binding, "fusionIdentityId", "fusionPartnerIds", "policy", "witnessMonsterIds");
            var partners = binding.GetProperty("fusionPartnerIds").EnumerateArray().Select(row => row.GetUInt32()).ToArray();
            var witnesses = binding.GetProperty("witnessMonsterIds").EnumerateArray().Select(row => row.GetUInt32()).ToArray();
            if (active.Length == 2)
                Need(U(binding, "fusionIdentityId") == 0 && partners.Length == 0 && witnesses.Length == 0 && S(binding, "policy") == "existing-ordinary-direct-source-bothmark",
                    "Region1 completion two-skill direct source identity differs.");
            else
            {
                var compose = skillMap[active[2]].GetProperty("rawFields").GetProperty("composeid").EnumerateObject().Select(row => row.Value.GetUInt32());
                Need(active.SequenceEqual(new uint[] { 1021, 1022, 1023 }) && U(binding, "fusionIdentityId") == 23111 && partners.SequenceEqual(new uint[] { 23141 }) &&
                    compose.SequenceEqual(new uint[] { 23111, 23141 }) && witnesses.SequenceEqual(new uint[] { 12180, 12339, 12770, 13041, 13284, 13874 }) &&
                    S(binding, "policy") == "existing-ordinary-whole-skill-sequence-owner-binding", "Region1 completion existing whole-sequence compose owner binding differs.");
            }
            Need(S(monster, "superCombinedActivation") == "NotApplicable", "Region1 completion has no fourth-tier actor.");
        }
        var stages = source.GetProperty("checkpoints").EnumerateArray().ToArray();
        Need(stages.Select(row => U(row, "checkpointId")).SequenceEqual(new uint[] { 7, 8, 9, 10 }), "Only source region1 completion checkpoints7..10 are supported.");
        foreach (var stage in stages)
        {
            Keys(stage, "checkpointId", "sourceLine", "rawFields", "rawLiterals", "formationId", "formationSourceLine", "formationFields", "formationLiterals", "slots");
            var id = U(stage, "checkpointId"); var raw = stage.GetProperty("rawFields"); var form = stage.GetProperty("formationFields");
            var formation = id switch { 7 => 600361u, 8 => 600364u, 9 => 600367u, 10 => 600370u, _ => throw new InvalidDataException("Unknown source completion checkpoint.") };
            Need(U(stage, "formationId") == formation && U(raw, "formationid") == formation && U(raw, "areaid") == 1 && U(raw, "level") == id && U(form, "defineid") == formation && U(form, "choosetype") == 0,
                "Region1 completion source formation/checkpoint binding changed.");
            var slots = stage.GetProperty("slots").EnumerateArray().ToArray(); Need(slots.Length == 6, "Each region1 completion formation requires six slots.");
            for (var i = 0; i < 6; i++)
            {
                Keys(slots[i], "sourcePosition", "enginePosition", "monsterId");
                Need(U(slots[i], "sourcePosition") == i && U(slots[i], "enginePosition") == i + 7 && U(slots[i], "monsterId") == U(form, "pos" + i) && monsterIds.Contains(U(slots[i], "monsterId")),
                    "Region1 completion source slot is duplicated, reordered or substituted.");
            }
        }
        foreach (var id in new uint[] { 8, 10 })
        {
            var box = source.GetProperty("box" + id); Keys(box, "sourceLine", "rawFields", "rawLiterals");
            var raw = box.GetProperty("rawFields"); Keys(raw, "defineid", "Reward"); Need(U(raw, "defineid") == id, "Source completion box identity differs.");
            var rewards = raw.GetProperty("Reward"); Keys(rewards, id == 8 ? new[] { "1", "2", "3" } : new[] { "1", "2" });
            var expected = id == 8 ? new (uint Id, uint Quantity)[] { (42270, 1), (40003, 5), (40002, 5) }
                : new (uint Id, uint Quantity)[] { (42270, 1), (42266, 1000) };
            for (var i = 0; i < expected.Length; i++)
            {
                var reward = rewards.GetProperty((i + 1).ToString(CultureInfo.InvariantCulture)); Keys(reward, "id", "enctype", "num");
                Need(U(reward, "enctype") == 4 && U(reward, "id") == expected[i].Id && U(reward, "num") == expected[i].Quantity, "Actual box8/10 source reward differs.");
            }
        }
        var completion = source.GetProperty("regionCompletion"); Keys(completion, "help81", "checkpointUi", "requiredCompleted", "requiredClaimedBoxIds");
        Need(U(completion, "requiredCompleted") == 10 && completion.GetProperty("requiredClaimedBoxIds").EnumerateArray().Select(row => row.GetUInt32()).SequenceEqual(new uint[] { 2, 4, 8, 10 }),
            "Actual help81/UI full-region completion requires all ten enemies and all four permanent boxes.");
    }
}
