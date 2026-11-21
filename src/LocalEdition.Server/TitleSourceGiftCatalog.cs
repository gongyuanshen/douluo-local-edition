using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class TitleSourceGiftCatalog
{
    public const string LegacyVersion="personal-title-source-gifts-v1";
    public const string LegacyFolder="title-source-gifts";
    public const string LegacyManifestSha256="90CE4AC605AC8936A3AD99E94A340E57CD28CE284B71BFAF4108ACFB8B2CC730";
    public const string Version="personal-title-source-gifts-v2";
    public const string Folder="title-source-gifts-v2";
    public const string ManifestSha256="FEE41371D9C1141F3832FB0F5CC7502C686308CB6E5F32CDC880A5465CC3DCEA";
    public IReadOnlyList<ClientItemDefinition> Definitions{get;}

    public TitleSourceGiftCatalog(string catalogRoot)
    {
        var root=Path.Combine(catalogRoot,Folder);
        var manifestBytes=File.ReadAllBytes(Path.Combine(root,"manifest.json"));
        Verify(manifestBytes,ManifestSha256,"manifest.json");
        using var manifest=JsonDocument.Parse(manifestBytes);
        if(manifest.RootElement.GetProperty("ruleVersion").GetString()!=Version)
            throw new InvalidDataException("Title gift source version differs from the approved package.");
        foreach(var file in manifest.RootElement.GetProperty("outputs").EnumerateObject())
            Verify(File.ReadAllBytes(Path.Combine(root,file.Name)),file.Value.GetString()!,file.Name);
        using var definitions=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root,"ItemDefinitions.json")));
        Definitions=definitions.RootElement.EnumerateArray().Select(row=>JsonParser.Default.Parse<ClientItemDefinition>(row.GetRawText())).ToArray();
        if(!Definitions.Select(row=>row.DefinitionId).SequenceEqual(new uint[]{950101,950102,950103,950104,950105,950204,950205}) ||
            Definitions.Any(row=>row.Category!=ItemCategory.General || row.SellPrice!=0 || row.Quality!=7 || row.QuickUseType!=0 ||
                row.UseMode!=(row.DefinitionId<=950105?ItemUseMode.GrantAll:ItemUseMode.None)))
            throw new InvalidDataException("Title gift item metadata differs from the seven approved definitions.");
    }

    public void AppendItems(ClientItemCatalog catalog)
    {
        foreach(var definition in Definitions)
        {
            var template=catalog.Definitions.Single(row=>row.DefinitionId==(definition.DefinitionId<=950105?40463u:52003u));
            if(definition.IconAssetId!=template.IconAssetId)
                throw new InvalidDataException("Title gift icon differs from its actual retained original resource: "+definition.DefinitionId);
            if(catalog.Definitions.Any(row=>row.DefinitionId==definition.DefinitionId))
                throw new InvalidDataException("A title gift definition collides with a retained item: "+definition.DefinitionId);
            catalog.Definitions.Add(definition.Clone());
        }
    }

    private static void Verify(byte[] bytes,string expected,string name)
    {
        if(Convert.ToHexString(SHA256.HashData(bytes))!=expected)
            throw new InvalidDataException("Title gift source differs from its pinned approved manifest: "+name);
    }
}
