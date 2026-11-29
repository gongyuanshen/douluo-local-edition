using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed class BanxiaResourceCatalog
{
    public const string Version = "banxia-resources-v1";
    public const string ManifestSha256 = "DC8EB64E07D9657F00C6C47D8A4E7E76DA33425B88F38C8E7A501AAA41E6C45F";
    public string SourceSha256 => ManifestSha256;
    private readonly Dictionary<string, byte[]> _catalogs;
    private readonly Dictionary<uint, uint> _attemptMaximum;
    private readonly Dictionary<uint, uint> _staminaMaximum;
    private readonly uint[] _attemptPrices;

    public BanxiaResourceCatalog(string catalogRoot)
    {
        var root = Path.Combine(Path.GetFullPath(catalogRoot), "banxia");
        var manifestBytes = ReadVerified(root, "manifest.json", ManifestSha256);
        using var manifest = JsonDocument.Parse(manifestBytes);
        var data = manifest.RootElement;
        _catalogs = data.GetProperty("outputs").EnumerateObject().ToDictionary(
            row => row.Name, row => ReadVerified(root, row.Name, row.Value.GetString()!));
        _attemptMaximum = data.GetProperty("attemptPurchases").GetProperty("maximumByVip").EnumerateArray()
            .Select((row, index) => (Vip: (uint)index, Maximum: row.GetUInt32())).ToDictionary(row => row.Vip, row => row.Maximum);
        _staminaMaximum = data.GetProperty("staminaPurchases").GetProperty("maximumByVip").EnumerateArray()
            .Select((row, index) => (Vip: (uint)index, Maximum: row.GetUInt32())).ToDictionary(row => row.Vip, row => row.Maximum);
        _attemptPrices = data.GetProperty("attemptPurchases").GetProperty("prices").EnumerateArray().Select(row => row.GetUInt32()).ToArray();
    }

    public byte[] ReadCatalog(string name) => _catalogs[name];
    public uint AttemptMaximumPurchases(uint vip) => _attemptMaximum.TryGetValue(vip, out var maximum)
        ? maximum : throw new InvalidDataException($"Normal dungeon attempt catalog {Version} has no purchase limit for VIP {vip}.");
    internal int StaminaVipTierCount => _staminaMaximum.Count;
    public uint StaminaMaximumPurchases(uint vip) => _staminaMaximum[vip];
    // Banxia ChapterDataPool explicitly keeps the final BuyCost for later reset purchases.
    public uint AttemptPrice(uint purchasedCount) => _attemptPrices[Math.Min(purchasedCount, (uint)_attemptPrices.Length - 1)];

    private static byte[] ReadVerified(string root, string name, string expectedSha256)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root, name));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Banxia resource {name} does not match the frozen {Version} source.");
        return bytes;
    }
}
