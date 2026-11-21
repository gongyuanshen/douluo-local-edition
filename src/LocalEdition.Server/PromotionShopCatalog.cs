using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Shop.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class PromotionShopCatalog
{
    public const string Version = "banxia-promotion-shop-v1";
    public const string SourceSha256 = "3299B621CD141219C1EDC874195EEBAD64D88EFB914F199E2388178A012CA944";
    public IReadOnlyList<NormalShopOffer> Offers { get; }

    public PromotionShopCatalog(string catalogRoot)
    {
        var root=Path.Combine(Path.GetFullPath(catalogRoot),"promotion-shop-v1");
        using var manifest=JsonDocument.Parse(Read(root,"manifest.json",SourceSha256));
        using var rules=JsonDocument.Parse(Read(root,"SourceRules.json",manifest.RootElement.GetProperty("outputs").GetProperty("SourceRules.json").GetString()!));
        Offers=rules.RootElement.GetProperty("shopOffers").EnumerateArray().Select(row=>new NormalShopOffer(
            JsonParser.Default.Parse<ShopRuntimeOffer>(row.GetRawText()),[],[],Version,SourceSha256)).ToArray();
    }

    private static byte[] Read(string root,string name,string expected)
    {
        var bytes=File.ReadAllBytes(Path.Combine(root,name));
        if(Convert.ToHexString(SHA256.HashData(bytes))!=expected)
            throw new InvalidDataException("Promotion shop frozen Banxia source differs: "+name);
        return bytes;
    }
}
