using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

// The source ID40684 belongs to a different native item. Keep its new identity explicit at the catalog boundary.
public sealed class EquipmentRefinementSource
{
    public const uint CrystalItemId = 60040684;
    public const string Version = "source-equipment-refinement-crystal-v1";
    public const string ManifestSha256 = "ED07E4CF280E153B3A7739074D774DB69E250EA26B722080EDF991D71EF55680";
    public ClientItemDefinition Definition { get; }
    public EquipmentRefineMaterialDefinition Material { get; }

    public EquipmentRefinementSource(string vendorDirectory)
    {
        var root = Path.Combine(vendorDirectory, "equipment-refinement-crystal-v1");
        var manifestBytes = File.ReadAllBytes(Path.Combine(root, "manifest.json"));
        if (Convert.ToHexString(SHA256.HashData(manifestBytes)) != ManifestSha256)
            throw new InvalidDataException("The independent source refinement-crystal manifest changed.");
        using var manifest = JsonDocument.Parse(manifestBytes);
        var outputs = manifest.RootElement.GetProperty("outputs");
        byte[] Read(string name)
        {
            var bytes = File.ReadAllBytes(Path.Combine(root, name));
            if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(outputs.GetProperty(name).GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Source refinement-crystal file changed: {name}.");
            return bytes;
        }
        Definition = JsonParser.Default.Parse<ClientItemDefinition>(System.Text.Encoding.UTF8.GetString(Read("CrystalDefinition.json")));
        Material = JsonParser.Default.Parse<EquipmentRefineMaterialDefinition>(System.Text.Encoding.UTF8.GetString(Read("RefineMaterial.json")));
        _ = Read("assets/icon/item/40027.png");
    }
}
