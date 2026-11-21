using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

internal sealed class WonderlandExplorationCatalog
{
    internal const string Version = "EXP-local-v1";
    internal const string SourceSha256 = "57C27441F9393279BA0A3BF3F97FB9EA8AB9BA5F29450D010327D1D9F545F578";
    internal const long DurationMs = 7_200_000;
    internal const long AltarUnitMs = 1_800_000;
    internal readonly Dictionary<uint, JsonElement> Explore;
    internal readonly Dictionary<uint, JsonElement> Camp;
    internal readonly Dictionary<uint, JsonElement> Altar;

    internal WonderlandExplorationCatalog()
    {
        using var stream = typeof(WonderlandExplorationCatalog).Assembly.GetManifestResourceStream("Wonderland.exploration.json")
            ?? throw new InvalidDataException("The approved EXP-local-v1 source is missing.");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer); var bytes = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != SourceSha256)
            throw new InvalidDataException("The approved EXP-local-v1 source SHA256 differs.");
        using var document = JsonDocument.Parse(bytes); var root = document.RootElement;
        if (root.GetProperty("schema").GetString() != Version || root.GetProperty("Version").GetString() != Version)
            throw new InvalidDataException("Unknown exploration source schema/version.");
        var tables = root.GetProperty("SourceFacts").GetProperty("tables");
        Dictionary<uint, JsonElement> Rows(string name, uint count)
        {
            var rows = tables.GetProperty(name).EnumerateArray().ToArray();
            if (!rows.Select(row => row.GetProperty("id").GetUInt32()).SequenceEqual(Enumerable.Range(1, (int)count).Select(id => (uint)id)))
                throw new InvalidDataException("Incomplete or reordered exploration source table: " + name);
            return rows.ToDictionary(row => row.GetProperty("id").GetUInt32(), row => row.GetProperty("rawFields").Clone());
        }
        Explore = Rows("explore", 4); Camp = Rows("camp", 6); Altar = Rows("altar", 4);
        var policy = root.GetProperty("LocalPolicy");
        if (policy.GetProperty("Version").GetString() != Version || policy.GetProperty("originalBackendPolicyRecovered").GetBoolean() ||
            policy.GetProperty("expedition").GetProperty("durationSeconds").GetUInt32() != 7200 ||
            policy.GetProperty("altar").GetProperty("maximumUnits").GetUInt32() != 4 ||
            !policy.GetProperty("experts").GetProperty("capacityByCampLevel").EnumerateArray().Select(row => row.GetUInt32()).SequenceEqual(new uint[] { 5, 8, 11, 14, 17, 20 }))
            throw new InvalidDataException("The exact approved EXP-local-v1 local policy differs.");
        foreach (var (id, row) in Explore)
        {
            var cost = Rewards(row, "Consume"); var rewards = Rewards(row, "Reward");
            if (U(row, "defined") != id || U(row, "Schedule") != 500 || cost.Length != 1 || cost[0].RewardType != 4 || cost[0].DefinitionId != 40002 ||
                rewards.Length != 4 || !rewards.Select(reward => reward.RewardType).SequenceEqual(new uint[] { 1095, 1096, 1097, 4 }) ||
                rewards[3].DefinitionId != 42266 || GatherSlots(id).Length != (id == 1 ? 18 : 21))
                throw new InvalidDataException("Actual four-region costs/rewards/candidate slots differ.");
        }
    }

    internal static uint U(JsonElement row, string name) => row.GetProperty(name).GetUInt32();
    internal static ResourceRewardSummary[] Rewards(JsonElement row, string name) => row.GetProperty(name).EnumerateObject()
        .OrderBy(property => int.Parse(property.Name, System.Globalization.CultureInfo.InvariantCulture)).Select(property =>
        {
            var raw = property.Value; var type = U(raw, "enctype");
            return new ResourceRewardSummary
            {
                RewardType = type switch { 4 => 4u, 95 => 1095u, 96 => 1096u, 97 => 1097u, _ => throw new InvalidDataException("Unknown exploration resource source type.") },
                DefinitionId = U(raw, "id"), Quantity = U(raw, "num")
            };
        }).ToArray();
    internal uint[] GatherSlots(uint region) => Explore[region].GetProperty("Gatherinfo").EnumerateObject()
        .OrderBy(property => int.Parse(property.Name, System.Globalization.CultureInfo.InvariantCulture)).Select(property => property.Value.GetUInt32()).ToArray();
    internal ResourceRewardSummary[] AltarRewards(IEnumerable<uint> levels)
    {
        var amounts = new ulong[3];
        foreach (var level in levels)
            for (var i = 0; i < 3; i++)
                amounts[i] = checked(amounts[i] + Rewards(Altar[level].GetProperty((i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)), "Output").Single().Quantity);
        return amounts[0] == 0 ? [] : Enumerable.Range(0, 3).Select(i => new ResourceRewardSummary { RewardType = (uint)(1095 + i), Quantity = amounts[i] }).ToArray();
    }
}
