using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed partial class WonderlandCheckpointCatalog
{
    public IReadOnlyList<ResourceRewardSummary> Box4Rewards { get; }

    public IReadOnlyList<ResourceRewardSummary> RewardsForBox(uint id) => id switch
    {
        2 => BoxRewards,
        4 => Box4Rewards,
        8 => Box8Rewards,
        10 => Box10Rewards,
        _ => throw new InvalidDataException("Unsupported Wonderland permanent box identity.")
    };

    private (BattleSkillDefinition[] Definitions, ResourceRewardSummary[] Rewards) LoadExpansion(DungeonEnemyCatalog normal)
    {
        using var stream = typeof(WonderlandCheckpointCatalog).Assembly.GetManifestResourceStream("Wonderland.expansion.json")
            ?? throw new InvalidDataException("Embedded Wonderland checkpoint expansion is missing.");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer); var bytes = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != ExpansionSourceSha256)
            throw new InvalidDataException("Wonderland expansion embedded source SHA256 differs.");
        using var document = JsonDocument.Parse(bytes); var root = document.RootElement;
        ValidateExpansion(root, normal);
        var source = root.GetProperty("SourceFacts"); var defs = normal.Definitions.ToDictionary(row => row.Id);
        var monsters = source.GetProperty("monsters").EnumerateArray().ToDictionary(row => U(row, "monsterId"));
        foreach (var stage in source.GetProperty("checkpoints").EnumerateArray())
        {
            var id = U(stage, "checkpointId"); formations.Add(id, U(stage, "formationId"));
            enemies.Add(id, stage.GetProperty("slots").EnumerateArray().Select(slot =>
                Enemy(monsters[U(slot, "monsterId")], U(slot, "enginePosition"), defs)).ToArray());
        }
        return (source.GetProperty("skills").EnumerateArray().Select(row => defs[U(row, "skillId")]).ToArray(),
            source.GetProperty("box4").GetProperty("rawFields").GetProperty("Reward").EnumerateObject().Select(row =>
                new ResourceRewardSummary { RewardType = U(row.Value, "enctype"), DefinitionId = U(row.Value, "id"), Quantity = U(row.Value, "num") }).ToArray());
    }

    private static void ValidateExpansion(JsonElement root, DungeonEnemyCatalog normal)
    {
        Keys(root, "schema", "Version", "SourceFacts", "LocalPolicy");
        Need(S(root, "schema") == "wcp-source-v2" && S(root, "Version") == WonderlandCheckpointService.ExpansionVersion,
            "Unsupported Wonderland expansion schema/version.");
        var source = root.GetProperty("SourceFacts");
        Keys(source, "sourceBattleType", "regionId", "sourceRegionCheckpointCount", "sourceBoxThresholds", "unlock", "wire", "provenance", "checkpoints", "monsters", "skills", "box4");
        Need(U(source, "sourceBattleType") == 28 && U(source, "regionId") == 1 && U(source, "sourceRegionCheckpointCount") == 10 &&
            source.GetProperty("sourceBoxThresholds").EnumerateArray().Select(row => row.GetUInt32()).SequenceEqual(new uint[] { 2, 4, 8, 10 }),
            "Source full-region identity changed in the expansion.");
        var unlock = source.GetProperty("unlock");
        Need(U(unlock, "defineid") == 114 && U(unlock, "OpenLevel") == 60 && U(unlock, "VipLevel") == 0,
            "Expansion must retain source60/VIP0 unlock.");
        var policy = root.GetProperty("LocalPolicy");
        Keys(policy, "Version", "regionId", "checkpoints", "boxId", "unlockLevel", "vipBypass", "diamondCost", "staminaCost", "energyCost", "itemCost", "unlimitedFailedNextCheckpointRetries", "persistBattleHp", "battleRewards", "box4PermanentOnce", "wholeRegionCompleted", "explorationEnabled");
        Need(S(policy, "Version") == WonderlandCheckpointService.ExpansionVersion && U(policy, "regionId") == 1 && U(policy, "boxId") == 4 &&
            U(policy, "unlockLevel") == 60 && policy.GetProperty("checkpoints").EnumerateArray().Select(row => row.GetUInt32()).SequenceEqual(new uint[] { 3, 4 }) &&
            !B(policy, "vipBypass") && U(policy, "diamondCost") == 0 && U(policy, "staminaCost") == 0 && U(policy, "energyCost") == 0 && U(policy, "itemCost") == 0 &&
            B(policy, "unlimitedFailedNextCheckpointRetries") && !B(policy, "persistBattleHp") && policy.GetProperty("battleRewards").GetArrayLength() == 0 &&
            B(policy, "box4PermanentOnce") && !B(policy, "wholeRegionCompleted") && !B(policy, "explorationEnabled"), "Approved finite expansion policy differs.");
        var monsterIds = new uint[] { 501045, 501046, 501047, 501054, 501055, 501056 };
        var monsters = source.GetProperty("monsters").EnumerateArray().ToArray();
        Need(monsters.Select(row => U(row, "monsterId")).SequenceEqual(monsterIds), "Exact six expansion source Monster rows required.");
        var sourceOccupations = new Dictionary<uint, uint>
        {
            [501045] = 2, [501046] = 2, [501047] = 1,
            [501054] = 1, [501055] = 1, [501056] = 2
        };
        var skills = source.GetProperty("skills").EnumerateArray().ToArray();
        var skillIds = new uint[] { 3025, 3026, 5008, 5033, 6001, 6002, 6004, 6131, 6161, 6182 };
        Need(skills.Select(row => U(row, "skillId")).Order().SequenceEqual(skillIds) && skillIds.All(id => normal.Definitions.Any(row => row.Id == id)),
            "Exact ten existing executable skill definitions required; no substituted skill.");
        var skillMap = skills.ToDictionary(row => U(row, "skillId"));
        var rawKeys = new[] { "isboss", "scale", "faction", "skillsound", "occupation", "modelID", "hurtadd", "voiceid", "dodge", "color", "skilllist", "damsub", "mdef", "anger", "iconid", "atk", "def", "effect", "maxhp", "bothmark", "defineid", "skills", "hurtsub", "name", "hit", "anticrichance", "crichance", "maxanger", "damadd" };
        foreach (var monster in monsters)
        {
            Keys(monster, "monsterId", "sourceLine", "rawFields", "rawLiterals", "skillIds", "stats", "fusionBinding", "superCombinedActivation");
            var raw = monster.GetProperty("rawFields"); Keys(raw, rawKeys); Keys(monster.GetProperty("rawLiterals"), rawKeys);
            Need(U(raw, "defineid") == U(monster, "monsterId") && U(raw, "anger") == 4 && U(raw, "maxanger") == 1000 && U(raw, "bothmark") == 0 &&
                U(raw, "hurtadd") == 0 && U(raw, "damsub") == 0 && U(raw, "faction") == 0 && U(raw, "occupation") == sourceOccupations[U(monster, "monsterId")] && U(raw, "isboss") == 0,
                "Original expansion Monster identity/anger/category changed.");
            var stats = monster.GetProperty("stats"); Keys(stats, "maxhp", "atk", "def", "mdef");
            foreach (var name in new[] { "maxhp", "atk", "def", "mdef" })
                Need(stats.GetProperty(name).GetUInt64() == raw.GetProperty(name).GetUInt64() && stats.GetProperty(name).GetUInt64() > 0, "Expansion source Monster stat/literal differs: " + name);
            var active = monster.GetProperty("skillIds").EnumerateArray().Select(row => row.GetUInt32()).ToArray();
            var rawSkills = raw.GetProperty("skilllist").EnumerateObject().OrderBy(row => int.Parse(row.Name, CultureInfo.InvariantCulture)).Select(row => row.Value.GetUInt32());
            Need(active.SequenceEqual(rawSkills) && active.Length == 2 && active.Select(id => U(skillMap[id].GetProperty("rawFields"), "SkillType")).SequenceEqual(new uint[] { 1, 2 }),
                "Exact ordered two-skill expansion Monster binding differs.");
            var binding = monster.GetProperty("fusionBinding"); Keys(binding, "fusionIdentityId", "fusionPartnerIds", "policy", "witnessMonsterIds");
            Need(U(binding, "fusionIdentityId") == 0 && binding.GetProperty("fusionPartnerIds").GetArrayLength() == 0 && binding.GetProperty("witnessMonsterIds").GetArrayLength() == 0 &&
                S(binding, "policy") == "existing-ordinary-direct-source-bothmark" && S(monster, "superCombinedActivation") == "NotApplicable",
                "Expansion source must retain its actual two-skill direct binding.");
        }
        var stages = source.GetProperty("checkpoints").EnumerateArray().ToArray();
        Need(stages.Select(row => U(row, "checkpointId")).SequenceEqual(new uint[] { 3, 4 }), "Only source expansion checkpoints3/4 are supported.");
        foreach (var stage in stages)
        {
            Keys(stage, "checkpointId", "sourceLine", "rawFields", "rawLiterals", "formationId", "formationSourceLine", "formationFields", "formationLiterals", "slots");
            var id = U(stage, "checkpointId"); var raw = stage.GetProperty("rawFields"); var form = stage.GetProperty("formationFields");
            var formation = id == 3 ? 600349u : 600352u;
            Need(U(stage, "formationId") == formation && U(raw, "formationid") == formation && U(raw, "areaid") == 1 && U(raw, "level") == id && U(form, "defineid") == formation && U(form, "choosetype") == 0,
                "Actual expansion source formation/checkpoint binding changed.");
            var slots = stage.GetProperty("slots").EnumerateArray().ToArray(); Need(slots.Length == 6, "Every expansion formation requires six actual slots.");
            for (var i = 0; i < 6; i++)
            {
                Keys(slots[i], "sourcePosition", "enginePosition", "monsterId");
                Need(U(slots[i], "sourcePosition") == i && U(slots[i], "enginePosition") == i + 7 && U(slots[i], "monsterId") == U(form, "pos" + i) && monsterIds.Contains(U(slots[i], "monsterId")),
                    "Expansion source slot is duplicated, reordered or substituted.");
            }
        }
        var box = source.GetProperty("box4"); Keys(box, "sourceLine", "rawFields", "rawLiterals");
        var boxRaw = box.GetProperty("rawFields"); Keys(boxRaw, "defineid", "Reward");
        var rewards = boxRaw.GetProperty("Reward"); Keys(rewards, "1", "2");
        Need(U(boxRaw, "defineid") == 4 && U(rewards.GetProperty("1"), "enctype") == 4 && U(rewards.GetProperty("1"), "id") == 42269 && U(rewards.GetProperty("1"), "num") == 2 &&
            U(rewards.GetProperty("2"), "enctype") == 4 && U(rewards.GetProperty("2"), "id") == 40003 && U(rewards.GetProperty("2"), "num") == 5,
            "Original permanent box4 source reward changed.");
    }
}
