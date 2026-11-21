using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed partial class WonderlandCheckpointCatalog
{
    public const string ContinuationSourceSha256 = "09A542BF120E21640F9B6F960E80CB91ED1D0D8A1BD4FF7982015ACA72D23A38";

    private BattleSkillDefinition[] LoadContinuation(DungeonEnemyCatalog normal)
    {
        using var stream = typeof(WonderlandCheckpointCatalog).Assembly.GetManifestResourceStream("Wonderland.continuation.json")
            ?? throw new InvalidDataException("Embedded Wonderland checkpoint continuation is missing.");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer); var bytes = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != ContinuationSourceSha256)
            throw new InvalidDataException("Wonderland continuation embedded source SHA256 differs.");
        using var document = JsonDocument.Parse(bytes); var root = document.RootElement;
        ValidateContinuation(root, normal);
        var source = root.GetProperty("SourceFacts"); var defs = normal.Definitions.ToDictionary(row => row.Id);
        var monsters = source.GetProperty("monsters").EnumerateArray().ToDictionary(row => U(row, "monsterId"));
        foreach (var stage in source.GetProperty("checkpoints").EnumerateArray())
        {
            var id = U(stage, "checkpointId"); formations.Add(id, U(stage, "formationId"));
            enemies.Add(id, stage.GetProperty("slots").EnumerateArray().Select(slot =>
                Enemy(monsters[U(slot, "monsterId")], U(slot, "enginePosition"), defs)).ToArray());
        }
        return source.GetProperty("skills").EnumerateArray().Select(row => defs[U(row, "skillId")]).ToArray();
    }

    private static void ValidateContinuation(JsonElement root, DungeonEnemyCatalog normal)
    {
        Keys(root, "schema", "Version", "SourceFacts", "LocalPolicy");
        Need(S(root, "schema") == "wcp-source-v3" && S(root, "Version") == WonderlandCheckpointService.ContinuationVersion,
            "Unsupported Wonderland continuation schema/version.");
        var source = root.GetProperty("SourceFacts");
        Keys(source, "sourceBattleType", "regionId", "sourceRegionCheckpointCount", "sourceBoxThresholds", "unlock", "wire", "provenance", "checkpoints", "monsters", "skills");
        Need(U(source, "sourceBattleType") == 28 && U(source, "regionId") == 1 && U(source, "sourceRegionCheckpointCount") == 10 &&
            source.GetProperty("sourceBoxThresholds").EnumerateArray().Select(row => row.GetUInt32()).SequenceEqual(new uint[] { 2, 4, 8, 10 }),
            "Continuation changed the actual full-region identity.");
        var unlock = source.GetProperty("unlock");
        Need(U(unlock, "defineid") == 114 && U(unlock, "OpenLevel") == 60 && U(unlock, "VipLevel") == 0, "Continuation must retain source60/VIP0 unlock.");
        var policy = root.GetProperty("LocalPolicy");
        Keys(policy, "Version", "regionId", "checkpoints", "permanentBoxIds", "unlockLevel", "vipBypass", "diamondCost", "staminaCost", "energyCost", "itemCost", "unlimitedFailedNextCheckpointRetries", "persistBattleHp", "battleRewards", "wholeRegionCompleted", "explorationEnabled");
        Need(S(policy, "Version") == WonderlandCheckpointService.ContinuationVersion && U(policy, "regionId") == 1 && U(policy, "unlockLevel") == 60 &&
            policy.GetProperty("checkpoints").EnumerateArray().Select(row => row.GetUInt32()).SequenceEqual(new uint[] { 5, 6 }) &&
            policy.GetProperty("permanentBoxIds").EnumerateArray().Select(row => row.GetUInt32()).SequenceEqual(new uint[] { 2, 4 }) &&
            !B(policy, "vipBypass") && U(policy, "diamondCost") == 0 && U(policy, "staminaCost") == 0 && U(policy, "energyCost") == 0 && U(policy, "itemCost") == 0 &&
            B(policy, "unlimitedFailedNextCheckpointRetries") && !B(policy, "persistBattleHp") && policy.GetProperty("battleRewards").GetArrayLength() == 0 &&
            !B(policy, "wholeRegionCompleted") && !B(policy, "explorationEnabled"), "Approved finite continuation policy differs.");
        var monsterIds = new uint[] { 501063, 501064, 501065, 501072, 501073, 501074 };
        var monsters = source.GetProperty("monsters").EnumerateArray().ToArray();
        Need(monsters.Select(row => U(row, "monsterId")).SequenceEqual(monsterIds), "Exact six continuation Monster rows required.");
        var occupations = new Dictionary<uint, uint> { [501063] = 2, [501064] = 2, [501065] = 2, [501072] = 2, [501073] = 1, [501074] = 3 };
        var skills = source.GetProperty("skills").EnumerateArray().ToArray();
        var skillIds = new uint[] { 3037, 3038, 3039, 5009, 5034, 6001, 6003, 6004, 6121, 6141, 6182 };
        Need(skills.Select(row => U(row, "skillId")).SequenceEqual(skillIds) && skillIds.All(id => normal.Definitions.Any(row => row.Id == id)),
            "Exact eleven existing compiled continuation skills required.");
        var skillMap = skills.ToDictionary(row => U(row, "skillId"));
        var rawKeys = new[] { "isboss", "scale", "faction", "skillsound", "occupation", "modelID", "hurtadd", "voiceid", "dodge", "color", "skilllist", "damsub", "mdef", "anger", "iconid", "atk", "def", "effect", "maxhp", "bothmark", "defineid", "skills", "hurtsub", "name", "hit", "anticrichance", "crichance", "maxanger", "damadd" };
        foreach (var monster in monsters)
        {
            Keys(monster, "monsterId", "sourceLine", "rawFields", "rawLiterals", "skillIds", "stats", "fusionBinding", "superCombinedActivation");
            var mid = U(monster, "monsterId"); var raw = monster.GetProperty("rawFields"); Keys(raw, rawKeys); Keys(monster.GetProperty("rawLiterals"), rawKeys);
            Need(U(raw, "defineid") == mid && U(raw, "occupation") == occupations[mid] && U(raw, "anger") == 4 && U(raw, "maxanger") == 1000 &&
                U(raw, "bothmark") == 0 && U(raw, "hurtadd") == 0 && U(raw, "damsub") == 0 && U(raw, "faction") == 0 && U(raw, "isboss") == 0,
                "Continuation Monster source identity/anger/category changed.");
            var stats = monster.GetProperty("stats"); Keys(stats, "maxhp", "atk", "def", "mdef");
            foreach (var name in new[] { "maxhp", "atk", "def", "mdef" })
                Need(stats.GetProperty(name).GetUInt64() == raw.GetProperty(name).GetUInt64() && stats.GetProperty(name).GetUInt64() > 0, "Continuation stat projection differs: " + name);
            var active = monster.GetProperty("skillIds").EnumerateArray().Select(row => row.GetUInt32()).ToArray();
            var rawSkills = raw.GetProperty("skilllist").EnumerateObject().OrderBy(row => int.Parse(row.Name, CultureInfo.InvariantCulture)).Select(row => row.Value.GetUInt32());
            Need(active.SequenceEqual(rawSkills) && active.Length == (mid == 501074 ? 3 : 2) &&
                active.Select(id => U(skillMap[id].GetProperty("rawFields"), "SkillType")).SequenceEqual(Enumerable.Range(1, active.Length).Select(n => (uint)n)),
                "Continuation complete ordered active skill sequence differs.");
            var binding = monster.GetProperty("fusionBinding"); Keys(binding, "fusionIdentityId", "fusionPartnerIds", "policy", "witnessMonsterIds");
            var partners = binding.GetProperty("fusionPartnerIds").EnumerateArray().Select(row => row.GetUInt32()).ToArray();
            var witnesses = binding.GetProperty("witnessMonsterIds").EnumerateArray().Select(row => row.GetUInt32()).ToArray();
            if (active.Length == 2)
                Need(U(binding, "fusionIdentityId") == 0 && partners.Length == 0 && witnesses.Length == 0 && S(binding, "policy") == "existing-ordinary-direct-source-bothmark",
                    "Continuation two-skill direct source identity differs.");
            else
            {
                var compose = skillMap[active[2]].GetProperty("rawFields").GetProperty("composeid").EnumerateObject().Select(row => row.Value.GetUInt32());
                Need(active.SequenceEqual(new uint[] { 3037, 3038, 3039 }) && U(binding, "fusionIdentityId") == 21181 && partners.SequenceEqual(new uint[] { 21141 }) &&
                    compose.SequenceEqual(new uint[] { 21181, 21141 }) && witnesses.SequenceEqual(new uint[] { 10235, 11612, 13473 }) &&
                    S(binding, "policy") == "existing-ordinary-whole-skill-sequence-owner-binding", "Continuation existing whole-sequence compose owner binding differs.");
            }
            Need(S(monster, "superCombinedActivation") == "NotApplicable", "Continuation has no fourth-tier actor.");
        }
        var stages = source.GetProperty("checkpoints").EnumerateArray().ToArray();
        Need(stages.Select(row => U(row, "checkpointId")).SequenceEqual(new uint[] { 5, 6 }), "Only source continuation checkpoints5/6 are supported.");
        foreach (var stage in stages)
        {
            Keys(stage, "checkpointId", "sourceLine", "rawFields", "rawLiterals", "formationId", "formationSourceLine", "formationFields", "formationLiterals", "slots");
            var id = U(stage, "checkpointId"); var raw = stage.GetProperty("rawFields"); var form = stage.GetProperty("formationFields");
            var formation = id == 5 ? 600355u : 600358u;
            Need(U(stage, "formationId") == formation && U(raw, "formationid") == formation && U(raw, "areaid") == 1 && U(raw, "level") == id && U(form, "defineid") == formation && U(form, "choosetype") == 0,
                "Continuation source formation/checkpoint binding changed.");
            var slots = stage.GetProperty("slots").EnumerateArray().ToArray(); Need(slots.Length == 6, "Each continuation formation requires six slots.");
            for (var i = 0; i < 6; i++)
            {
                Keys(slots[i], "sourcePosition", "enginePosition", "monsterId");
                Need(U(slots[i], "sourcePosition") == i && U(slots[i], "enginePosition") == i + 7 && U(slots[i], "monsterId") == U(form, "pos" + i) && monsterIds.Contains(U(slots[i], "monsterId")),
                    "Continuation source slot is duplicated, reordered or substituted.");
            }
        }
    }
}
