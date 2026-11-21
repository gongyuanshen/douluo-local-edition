using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;

namespace LocalEdition.Server;

public static class WonderlandProtectionItemCatalog
{
    public const string SourceSha256 = "7EE1BE28244288037AB47D9896EF6043915D08138B249BBB5D5DA4AC0DFA96EC";
    internal static void AppendItems(ClientItemCatalog catalog)
    {
        using var stream = typeof(WonderlandProtectionItemCatalog).Assembly.GetManifestResourceStream("Wonderland.protection-items.json")
            ?? throw new InvalidDataException("The actual Wonderland protection-item source is missing.");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer); var bytes = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != SourceSha256) throw new InvalidDataException("The protection-item source SHA256 differs.");
        using var document = JsonDocument.Parse(bytes);
        var definitions = document.RootElement.GetProperty("definitions").EnumerateArray().Select(row => ClientItemDefinition.Parser.ParseJson(row.GetRawText())).ToArray();
        if (!definitions.Select(row => row.DefinitionId).SequenceEqual(new uint[] { 42260, 42261, 42262 })) throw new InvalidDataException("Protection definitions are not the exact three source items.");
        for (var i = 0; i < definitions.Length; i++)
        {
            var row = definitions[i];
            if (row.Quality != 4 + i || row.SellPrice != (i == 2 ? 3uL : 25uL) || row.IconAssetId != (i == 2 ? 13912831875094611747uL : 9713897859589527456uL) ||
                row.UseMode != ItemUseMode.None || row.QuickUseType != 0 || catalog.Definitions.Any(existing => existing.DefinitionId == row.DefinitionId))
                throw new InvalidDataException("Protection identity, source visual or explicit-only usage differs/collides.");
            catalog.Definitions.Add(row);
        }
    }
}
