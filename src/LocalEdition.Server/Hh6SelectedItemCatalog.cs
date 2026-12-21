using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class Hh6SelectedItemCatalog
{
    public const string Version = "hh6-selected-items-v1";
    public const string Folder = "hh6-selected-items-v1";
    public const string LegacyBaseItemCatalogSha256 = "B3781DFC29DACDE1F9D2429D7D8DE9301633D2CBE1E76221F3635B6FA22B1D88";
    public const string ExtendedServerItemCatalogSha256 = "7ED654416C32CC96F431D989A22A8E5155E370EDA30A2A181C9592C4E9703D78";
    public const string ManifestSha256 = "48C409B2DD83C02FD964B4D34C49355120D099A5DF9623D6B76F99E834AF0F3A";
    public const int ExpectedItemCount = 39;

    public IReadOnlyList<ClientItemDefinition> Definitions { get; }

    public static bool IsAcceptedServerItemCatalogSha256(string sha256) =>
        sha256.Equals(LegacyBaseItemCatalogSha256, StringComparison.OrdinalIgnoreCase) ||
        sha256.Equals(ExtendedServerItemCatalogSha256, StringComparison.OrdinalIgnoreCase);

    public Hh6SelectedItemCatalog(string catalogRoot)
    {
        var root = Path.Combine(Path.GetFullPath(catalogRoot), Folder);
        var manifestBytes = File.ReadAllBytes(Path.Combine(root, "manifest.json"));
        Verify(manifestBytes, ManifestSha256, "manifest.json");
        using var manifest = JsonDocument.Parse(manifestBytes);
        if (manifest.RootElement.GetProperty("ruleVersion").GetString() != Version)
            throw new InvalidDataException("Unknown hh6-selected-items source version.");
        var expectedDefsSha = manifest.RootElement.GetProperty("outputs").GetProperty("ItemDefinitions.json").GetString()!;
        var defsBytes = File.ReadAllBytes(Path.Combine(root, "ItemDefinitions.json"));
        Verify(defsBytes, expectedDefsSha, "ItemDefinitions.json");
        using var doc = JsonDocument.Parse(defsBytes);
        Definitions = doc.RootElement.EnumerateArray()
            .Select(row => JsonParser.Default.Parse<ClientItemDefinition>(row.GetRawText()))
            .ToArray();
        if (Definitions.Count != ExpectedItemCount ||
            Definitions.Select(row => row.DefinitionId).Distinct().Count() != ExpectedItemCount)
            throw new InvalidDataException($"Expected {ExpectedItemCount} distinct HH6 selected item definitions.");
    }

    public void AppendItems(ClientItemCatalog catalog)
    {
        foreach (var definition in Definitions)
        {
            if (catalog.Definitions.Any(row => row.DefinitionId == definition.DefinitionId))
                throw new InvalidDataException("An HH6 selected item definition collides with an existing item: " + definition.DefinitionId);
            catalog.Definitions.Add(definition.Clone());
        }
    }

    private static void Verify(byte[] bytes, string expected, string name)
    {
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("HH6 selected items source differs from its pinned manifest: " + name);
    }
}
