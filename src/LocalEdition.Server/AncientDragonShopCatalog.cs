using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

internal static class AncientDragonShopCatalog
{
    internal const string Version = "ancient-dragon-store-local-v1";
    internal const string SourceSha256 = "DC6397D1431C81576F422433272FDA2BA7ADE783B91F3D7DA6D466A75C90A468";

    internal static bool IsOffer(uint id) => id is >= 1020001 and <= 1020008;

    internal static bool IsOpen(EnterWorldResponse world, DateTimeOffset now)
    {
        var catalog = DragonTreasureCatalog.Shared;
        var profile = world.Profile.Baseline;
        var window = catalog.ResolveWindow(now);
        return profile.Role.Level >= catalog.MinimumPlayerLevel && profile.VipLevel >= catalog.MinimumVipLevel &&
            (window.ActionOpen || window.SettlementOpen);
    }

    internal static ShopRuntimeOffer[] Load(string sourcePath)
    {
        var bytes = File.ReadAllBytes(sourcePath);
        if (!Hh6SoulCoreShopCatalog.IsAcceptedShopCatalogSha256(FormationReceiptPolicy.Hash(bytes)))
            throw new InvalidDataException("Ancient-dragon shop catalog differs from the frozen Huanghun source.");
        var rows = ShopCatalog.Parser.ParseFrom(bytes).Offers.Where(x => x.OriginalShopType == 20).OrderBy(x => x.OfferId).ToArray();
        if (!rows.Select(x => x.OfferId).SequenceEqual(Enumerable.Range(1020001, 8).Select(x => (uint)x)))
            throw new InvalidDataException("Ancient-dragon shop requires the eight original offer IDs.");
        return rows.Select(row =>
        {
            var offer = new ShopRuntimeOffer
            {
                OfferId = row.OfferId, Reward = row.Reward.Clone(), ShopKey = row.ShopKey,
                OriginalShopType = row.OriginalShopType, Tab = row.Tab, SortWeight = row.SortWeight,
                MinimumPlayerLevel = row.MinimumPlayerLevel, Condition = row.Condition,
                DailyLimit = row.DailyLimit, TotalLimit = row.TotalLimit
            };
            offer.Costs.Add(row.Costs.Select(x => x.Clone()));
            return offer;
        }).ToArray();
    }
}
