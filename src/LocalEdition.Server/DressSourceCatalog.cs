using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;

namespace LocalEdition.Server;

public sealed class DressSourceCatalog
{
    public const string Folder = "dress-source-v1";
    public const string Version = Folder;
    public const string PolicyVersion = "personal-dress-execution-v1";
    public const string SourceSha256 = "9FB60F7D7681F41A14402C2EC1BBF7CDB100BFFEFF9061E0409616DD285CAFC4";
    public const string PolicySha256 = "39B0DBF0262BED36D46EB3256AFCCDEF739BF8E2AF965458EE54764D3AD99095";
    public const string ManifestSha256 = "BD5E2946096705947DAAC248623C82A09B11BE5AF18A84786F2B31B2038A6911";
    public const string BattleSourceSha256 = "674796864D3B7D5838C69ABA760AB2EF3229D00EC3EB1864170FF86088D31DA0";
    public const uint FeatureOpenLevel = 38;
    private readonly DressCatalog _data;
    private readonly Dictionary<uint, DressDefinition> _definitions;
    private readonly Dictionary<uint, uint> _breakthroughMaximums;
    public static DressSourceCatalog Shared { get; } = new();
    public DressCatalog Data => _data.Clone();
    public JsonElement BattleSource { get; }

    private DressSourceCatalog()
    {
        _data = DressCatalog.Parser.ParseFrom(Read("Dress.original.bytes", SourceSha256));
        _definitions = _data.Definitions.ToDictionary(row => row.DefinitionId);
        _breakthroughMaximums = _data.BreakthroughMaximums.ToDictionary(row => row.Quality, row => row.MaximumLevel);
        using var policy = JsonDocument.Parse(Read("Dress.policy.json", PolicySha256));
        using var battle = JsonDocument.Parse(Read("Dress.battle.json", BattleSourceSha256));
        BattleSource = battle.RootElement.Clone();
        var rules = policy.RootElement;
        if (_data.SchemaVersion != 1 || _data.SourceSha256.Length != 32 || _definitions.Count != 36 ||
            _data.StrengthenLevels.Count != 361 || _data.BreakthroughLevels.Count != 15 || _data.Skills.Count != 288 || _data.Sets.Count != 18 ||
            rules.GetProperty("policyVersion").GetString() != PolicyVersion || rules.GetProperty("featureOpenLevel").GetUInt32() != FeatureOpenLevel ||
            !rules.GetProperty("reset").GetProperty("removeOwnership").GetBoolean() ||
            rules.GetProperty("reset").GetProperty("returnActualStrengthenAndBreakthroughCosts").GetString() != "all" ||
            rules.GetProperty("duplicateActivation").GetProperty("grantConfiguredRepeatBox").GetUInt32() != 1)
            throw new InvalidDataException("Dress current Huanghun source closure or approved N06 policy differs.");
    }

    public DressDefinition Get(uint id) => _definitions[id].Clone();
    public uint BreakthroughMaximum(uint quality) => quality == 4 ? 0 : _breakthroughMaximums[quality];

    private static byte[] Read(string name, string expectedHash)
    {
        using var input = typeof(DressSourceCatalog).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException("The original dress source is not embedded: " + name);
        using var output = new MemoryStream();
        input.CopyTo(output);
        var bytes = output.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != expectedHash)
            throw new InvalidDataException("The frozen dress source identity differs: " + name);
        return bytes;
    }
}
