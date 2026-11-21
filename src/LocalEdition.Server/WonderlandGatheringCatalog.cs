using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

internal sealed class WonderlandGatheringCatalog
{
    internal const string Version = "GATH-local-v1";
    internal const string SourceSha256 = WonderlandExplorationCatalog.SourceSha256;
    internal const long UnitMs = 1_800_000;
    internal const long ConfirmationMs = 60_000;
    internal readonly Dictionary<uint, JsonElement> Gather;
    internal readonly Dictionary<uint, JsonElement> Defend;

    internal WonderlandGatheringCatalog()
    {
        using var stream = typeof(WonderlandGatheringCatalog).Assembly.GetManifestResourceStream("Wonderland.exploration.json")
            ?? throw new InvalidDataException("Gathering requires the approved EXP source resource.");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer); var bytes = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != SourceSha256)
            throw new InvalidDataException("Gathering EXP-local-v1 source SHA256 differs.");
        using var document = JsonDocument.Parse(bytes); var root = document.RootElement;
        if (root.GetProperty("schema").GetString() != WonderlandExplorationCatalog.Version)
            throw new InvalidDataException("Gathering source schema differs.");
        var tables = root.GetProperty("SourceFacts").GetProperty("tables");
        Dictionary<uint, JsonElement> Rows(string name, int count)
        {
            var rows = tables.GetProperty(name).EnumerateArray().ToArray();
            if (!rows.Select(row => row.GetProperty("id").GetUInt32()).SequenceEqual(Enumerable.Range(1, count).Select(id => (uint)id)))
                throw new InvalidDataException("Gathering source table is incomplete: " + name);
            return rows.ToDictionary(row => row.GetProperty("id").GetUInt32(), row => row.GetProperty("rawFields").Clone());
        }
        Gather = Rows("gather", 9); Defend = Rows("defend", 3);
        foreach (var (id, row) in Gather)
        {
            var tier = (id - 1) % 3;
            var cost = Cost(id); var output = Output(id);
            if (WonderlandExplorationCatalog.U(row, "defined") != id || WonderlandExplorationCatalog.U(row, "Explorer") != 1 ||
                MaxUnits(id) != new uint[] { 2, 4, 8 }[tier] || cost.RewardType != 4 || cost.DefinitionId != 40003 || cost.Quantity != 3 + tier ||
                output.RewardType != 1095 + (id - 1) / 3 || output.DefinitionId != 0 ||
                output.Quantity != (id <= 6 ? new ulong[] { 10, 15, 20 }[tier] : new ulong[] { 6, 8, 10 }[tier]))
                throw new InvalidDataException("Gathering exact source duration/cost/expert/output differs.");
        }
        foreach (var (id, row) in Defend)
            if (WonderlandExplorationCatalog.U(row, "defined") != id || WonderlandExplorationCatalog.U(row, "itemid") != 42259 + id ||
                WonderlandExplorationCatalog.U(row, "Consume") != id * 3600)
                throw new InvalidDataException("Gathering exact source protection item/duration differs.");
    }

    internal uint MaxUnits(uint id) => checked(WonderlandExplorationCatalog.U(Gather[id], "Time") / 1800);
    internal ResourceRewardSummary Cost(uint id) => WonderlandExplorationCatalog.Rewards(Gather[id], "Consume").Single();
    internal ResourceRewardSummary Output(uint id) => WonderlandExplorationCatalog.Rewards(Gather[id], "Output").Single();
    internal uint ProtectionItem(uint id) => WonderlandExplorationCatalog.U(Defend[id], "itemid");
    internal long ProtectionMs(uint id) => checked((long)WonderlandExplorationCatalog.U(Defend[id], "Consume") * 1000);
    internal string Name(uint id) => Gather[id].GetProperty("Name").GetString()!;
}
