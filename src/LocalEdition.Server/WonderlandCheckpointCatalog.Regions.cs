using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed partial class WonderlandCheckpointCatalog
{
    public const string RegionsSourceSha256 = "8908E5B777C3ACE314F626721C7C9ACE8C040F5D51C0C3B904D14672D9DC9070";
    private readonly Dictionary<(uint Region, uint Box), ResourceRewardSummary[]> regionalBoxes = [];

    public IReadOnlyList<ResourceRewardSummary> RewardsForRegionBox(uint region, uint box) => region == 1 ? RewardsForBox(box) : regionalBoxes[(region, box)];
    internal static uint GlobalStage(uint region, uint checkpoint) => checked((region - 1) * 10 + checkpoint);

    private BattleSkillDefinition[] LoadRegions(DungeonEnemyCatalog normal)
    {
        using var stream = typeof(WonderlandCheckpointCatalog).Assembly.GetManifestResourceStream("Wonderland.regions.json")
            ?? throw new InvalidDataException("The complete region2..4 source is missing.");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer); var bytes = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != RegionsSourceSha256) throw new InvalidDataException("Region2..4 source SHA256 differs.");
        using var document = JsonDocument.Parse(bytes); var root = document.RootElement;
        Need(S(root, "schema") == "wcp-four-regions-source-v1" && S(root, "Version") == WonderlandCheckpointService.RegionsVersion &&
             S(root, "ExplorationVersion") == WonderlandCheckpointService.ExpandedExplorationVersion, "Unknown regional WCP/EXP schema.");
        var source = root.GetProperty("SourceFacts"); var regions = source.GetProperty("regions").EnumerateArray().ToArray();
        Need(regions.Select(row => U(row, "regionId")).SequenceEqual(new uint[] { 2, 3, 4 }) && U(source, "sourceBattleType") == 28,
             "Exactly three original Type28 regions required.");
        var monsters = source.GetProperty("monsters").EnumerateArray().ToDictionary(row => U(row, "monsterId"));
        var skills = source.GetProperty("skills").EnumerateArray().ToDictionary(row => U(row, "skillId"));
        var defs = normal.Definitions.ToDictionary(row => row.Id);
        Need(monsters.Count == 90 && skills.Count == 78 && skills.Keys.All(defs.ContainsKey), "Exact ninety source Monsters/seventy-eight compiled skills required.");
        foreach (var (mid, monster) in monsters)
        {
            var raw = monster.GetProperty("rawFields"); var stats = monster.GetProperty("stats");
            var active = monster.GetProperty("skillIds").EnumerateArray().Select(row => row.GetUInt32()).ToArray();
            var original = raw.GetProperty("skilllist").EnumerateObject().OrderBy(row => int.Parse(row.Name, CultureInfo.InvariantCulture)).Select(row => row.Value.GetUInt32());
            Need(U(raw, "defineid") == mid && active.Length is 2 or 3 && active.SequenceEqual(original) &&
                 active.Select(id => U(skills[id].GetProperty("rawFields"), "SkillType")).SequenceEqual(Enumerable.Range(1, active.Length).Select(n => (uint)n)) &&
                 U(raw, "occupation") is >= 1 and <= 4 && U(raw, "anger") == 4 && U(raw, "maxanger") == 1000 && S(monster, "superCombinedActivation") == "NotApplicable",
                 "Regional Monster identity, ordered active skills or occupation differs.");
            foreach (var field in new[] { "maxhp", "atk", "def", "mdef" })
                Need(stats.GetProperty(field).GetUInt64() > 0 && stats.GetProperty(field).GetUInt64() == raw.GetProperty(field).GetUInt64(), "Regional source stat differs: " + field);
            var binding = monster.GetProperty("fusionBinding"); var identity = U(binding, "fusionIdentityId");
            var partners = binding.GetProperty("fusionPartnerIds").EnumerateArray().Select(row => row.GetUInt32()).ToArray();
            if (active.Length == 2)
                Need(identity == U(raw, "bothmark") && partners.Length == 0 && S(binding, "policy") == "existing-ordinary-direct-source-bothmark", "Regional direct source binding differs.");
            else
            {
                var compose = skills[active[2]].GetProperty("rawFields").GetProperty("composeid").EnumerateObject().Select(row => row.Value.GetUInt32()).ToArray();
                Need(compose.Count(id => id == identity) == 1 && compose.Where(id => id != identity).SequenceEqual(partners) &&
                     binding.GetProperty("witnessMonsterIds").GetArrayLength() > 0, "Regional compose owner/witness binding differs.");
                if (mid is 501614 or 501812)
                    Need(S(binding, "policy") == "existing-ordinary-exact-first-three-tiers-owner-binding" &&
                         active.SequenceEqual(mid == 501614 ? new uint[] { 4038, 4039, 4040 } : new uint[] { 3043, 3044, 3045 }) &&
                         identity == (mid == 501614 ? 22011u : 21001u) && partners.SequenceEqual(mid == 501614 ? new uint[] { 22061 } : new uint[] { 21061 }),
                         "Only the approved two exact three-tier source identities may use their existing tier4 owner witnesses.");
                else Need(S(binding, "policy") == "existing-ordinary-whole-skill-sequence-owner-binding", "Unknown regional owner-binding policy.");
            }
        }
        foreach (var region in regions)
        {
            var id = U(region, "regionId"); var stages = region.GetProperty("checkpoints").EnumerateArray().ToArray();
            Need(stages.Select(row => U(row, "checkpointId")).SequenceEqual(Enumerable.Range(1, 10).Select(n => (uint)n)), "Each original region requires ten exact local checkpoints.");
            foreach (var stage in stages)
            {
                var local = U(stage, "checkpointId"); var global = GlobalStage(id, local); var formation = U(stage, "formationId");
                var raw = stage.GetProperty("rawFields"); var form = stage.GetProperty("formationFields"); var slots = stage.GetProperty("slots").EnumerateArray().ToArray();
                Need(U(raw, "areaid") == id && U(raw, "level") == local && U(raw, "formationid") == formation && U(form, "defineid") == formation && slots.Length == 6,
                     "Actual regional checkpoint/formation identity differs.");
                for (var i = 0; i < 6; i++) Need(U(slots[i], "sourcePosition") == i && U(slots[i], "enginePosition") == i + 7 &&
                    U(slots[i], "monsterId") == U(form, "pos" + i) && monsters.ContainsKey(U(slots[i], "monsterId")), "Regional source slot was reordered/substituted.");
                formations.Add(global, formation);
                enemies.Add(global, slots.Select(slot => Enemy(monsters[U(slot, "monsterId")], U(slot, "enginePosition"), defs)).ToArray());
            }
            var boxes = region.GetProperty("boxes").EnumerateArray().ToArray();
            Need(boxes.Select(row => U(row, "boxId")).SequenceEqual(new uint[] { 2, 4, 8, 10 }), "All four independent regional boxes required.");
            foreach (var box in boxes)
            {
                var threshold = U(box, "boxId"); var raw = box.GetProperty("rawFields");
                Need(U(raw, "defineid") == threshold, "Regional permanent box identity differs.");
                var rewards = raw.GetProperty("Reward").EnumerateObject().Select(row => new ResourceRewardSummary
                    { RewardType = U(row.Value, "enctype"), DefinitionId = U(row.Value, "id"), Quantity = U(row.Value, "num") }).ToArray();
                Need(rewards.Length == (threshold == 8 ? 3 : 2) && rewards.All(reward => reward.RewardType == 4 && reward.Quantity > 0), "Regional source box rewards are incomplete.");
                regionalBoxes.Add((id, threshold), rewards);
            }
        }
        return skills.Keys.Select(id => defs[id]).ToArray();
    }
}
