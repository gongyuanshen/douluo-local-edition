using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;

namespace LocalEdition.Server;

public static class WonderlandMediumResourcePackCatalog
{
    public const string PackageName = "wonderland-medium-pack";
    public const string Version = "wonderland-medium-resource-pack-v1";
    public const string SourceSha256 = "5D4BF11F7864C88F11D593A378698B7D5E96E1FF7CB17551C725AEEDA4B99DA9";
    public const uint ItemId = 42270;

    internal static byte[] ReadSource()
    {
        using var stream = typeof(WonderlandMediumResourcePackCatalog).Assembly.GetManifestResourceStream("RemainingInventory." + PackageName + ".json")
            ?? throw new InvalidDataException("The complete Wonderland medium resource-pack source is missing.");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer); var bytes = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != SourceSha256)
            throw new InvalidDataException("Wonderland medium resource-pack source SHA256 differs.");
        return bytes;
    }

    internal static ClientItemDefinition Definition()
    {
        using var document = JsonDocument.Parse(ReadSource()); var root = document.RootElement;
        if (root.GetProperty("ruleVersion").GetString() != Version || root.GetProperty("definitions").GetArrayLength() != 1 ||
            root.GetProperty("randomBoxes").GetArrayLength() != 0 || root.GetProperty("boxes").GetArrayLength() != 1)
            throw new InvalidDataException("Wonderland42270 requires its one fixed source definition and no random pool.");
        var item = ClientItemDefinition.Parser.ParseJson(root.GetProperty("definitions")[0].GetRawText());
        if (item.DefinitionId != ItemId || item.Quality != 5 || item.IconAssetId != 2486860578248110274uL ||
            item.UseMode != ItemUseMode.GrantAll || item.QuickUseType != 0 || item.SellPrice != 5000)
            throw new InvalidDataException("Wonderland42270 identity, visual or fixed-use mode changed.");
        return item;
    }

    internal static void AppendItems(ClientItemCatalog catalog)
    {
        if (catalog.Definitions.Any(row => row.DefinitionId == ItemId))
            throw new InvalidDataException("The explicit Wonderland42270 extension collides with an existing item definition.");
        catalog.Definitions.Add(Definition());
    }
}
