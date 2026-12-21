using System.Security.Cryptography;

namespace LocalEdition.Server;

public static class Hh6SoulCoreShopCatalog
{
    public const string LegacyShopCatalogSha256 = "DC6397D1431C81576F422433272FDA2BA7ADE783B91F3D7DA6D466A75C90A468";
    public const string ExtendedShopCatalogSha256 = "A15B1E80382BD56F6B10C3134A98F0E81D2D258189ECED4611F97F2A746A120A";

    public static bool IsAcceptedShopCatalogSha256(string sha256) =>
        sha256.Equals(ExtendedShopCatalogSha256, StringComparison.OrdinalIgnoreCase) ||
        sha256.Equals(LegacyShopCatalogSha256, StringComparison.OrdinalIgnoreCase);

    public static byte[] ReadVerifiedShopCatalog(string catalogRoot)
    {
        var path = Path.Combine(Path.GetFullPath(catalogRoot), "ShopCatalog.bytes");
        var bytes = File.ReadAllBytes(path);
        var sha = Convert.ToHexString(SHA256.HashData(bytes));
        if (!IsAcceptedShopCatalogSha256(sha))
            throw new InvalidDataException($"ShopCatalog.bytes SHA256 {sha} does not match the verified legacy or H2-extended catalog.");
        return bytes;
    }
}
