using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed class BanxiaShopCatalog
{
    public const string Version = "banxia-shop-v1";
    public const string ManifestSha256 = "2183A881D5E4F5E031518A9C28B88222DBA5217F56414384EA6D03E081FF43DC";
    public ulong[] Prices { get; }
    private readonly uint[] _maximumByVip;

    public BanxiaShopCatalog(string catalogRoot)
    {
        var bytes = File.ReadAllBytes(Path.Combine(catalogRoot, "banxia-shop", "manifest.json"));
        if (Convert.ToHexString(SHA256.HashData(bytes)) != ManifestSha256)
            throw new InvalidDataException("Banxia energy shop catalog does not match its frozen source.");
        using var source = JsonDocument.Parse(bytes);
        Prices = source.RootElement.GetProperty("prices").EnumerateArray().Select(row => row.GetUInt64()).ToArray();
        _maximumByVip = source.RootElement.GetProperty("maximumByVip").EnumerateArray().Select(row => row.GetUInt32()).ToArray();
    }

    internal ReadOnlySpan<uint> MaximumByVip => _maximumByVip;
    public uint MaximumPurchases(uint vip) => _maximumByVip[vip];

    public static void ValidateOperationSource(string? version, string? sourceSha256)
    {
        // Existing operations predate this separate energy-shop source contract.
        if (version is null && sourceSha256 is null) return;
        if (version != Version || sourceSha256 != ManifestSha256)
            throw new InvalidDataException("Committed shop operation has an unknown or incomplete rules source.");
    }
}
