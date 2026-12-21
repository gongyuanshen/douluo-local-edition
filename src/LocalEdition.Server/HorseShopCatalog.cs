using System.Security.Cryptography;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Shop.V1;

namespace LocalEdition.Server;

public sealed class HorseShopCatalog
{
    public const string Version = "personal-horse-exchange-source-v1";
    public const string SourceSha256 = "DC6397D1431C81576F422433272FDA2BA7ADE783B91F3D7DA6D466A75C90A468";
    public IReadOnlyList<NormalShopOffer> Offers { get; }

    public HorseShopCatalog(string catalogRoot)
    {
        var bytes = File.ReadAllBytes(Path.Combine(Path.GetFullPath(catalogRoot), "ShopCatalog.bytes"));
        if (!Hh6SoulCoreShopCatalog.IsAcceptedShopCatalogSha256(Convert.ToHexString(SHA256.HashData(bytes))))
            throw new InvalidDataException("Horse exchange catalog differs from the approved original APK source.");
        var cold = ShopCatalog.Parser.ParseFrom(bytes);
        Offers = new uint[] { 1018001, 1018002, 1018003 }.Select(id =>
        {
            var source = cold.Offers.Single(row => row.OfferId == id);
            var runtime = new ShopRuntimeOffer
            {
                OfferId = source.OfferId, Reward = source.Reward.Clone(), Enabled = true,
                ShopKey = source.ShopKey, OriginalShopType = source.OriginalShopType, Tab = source.Tab,
                SortWeight = source.SortWeight, MinimumPlayerLevel = source.MinimumPlayerLevel,
                Condition = source.Condition, DailyLimit = source.DailyLimit, TotalLimit = source.TotalLimit
            };
            runtime.Costs.Add(source.Costs.Select(row => row.Clone()));
            return new NormalShopOffer(runtime, [], [], Version, SourceSha256);
        }).ToArray();
    }
}
