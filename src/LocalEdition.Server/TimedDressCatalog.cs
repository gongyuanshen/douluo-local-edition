using System.Text.Json;

namespace LocalEdition.Server;

public sealed record TimedDressCard(uint CommodityId, uint DressId, uint Quality, ulong DurationSeconds, ulong DiamondPrice, uint OfferId);

public static class TimedDressCatalog
{
    public static IReadOnlyList<TimedDressCard> Cards { get; } = Load();
    public static TimedDressCard Card(uint commodity) => Cards.Single(x => x.CommodityId == commodity);
    private static IReadOnlyList<TimedDressCard> Load()
    {
        using var source = typeof(TimedDressCatalog).Assembly.GetManifestResourceStream("TimedDress.source.json")
            ?? throw new InvalidDataException("Timed dress source is not embedded.");
        using var buffer = new MemoryStream(); source.CopyTo(buffer); var bytes = buffer.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != DressTimedWireSchema.SourceSha256) throw new InvalidDataException("Timed dress source SHA differs.");
        using var document = JsonDocument.Parse(bytes); var rules = document.RootElement;
        if (rules.GetProperty("version").GetString() != DressTimedWireSchema.Version || rules.GetProperty("ownerLevel").GetUInt32() != 38 ||
            rules.GetProperty("vipLevel").GetUInt32() != 0 || rules.GetProperty("currencyRewardType").GetUInt32() != 95 ||
            rules.GetProperty("currencyId").GetUInt32() != 3 || rules.GetProperty("dailyLimit").GetUInt32() != 1 ||
            rules.GetProperty("totalLimit").GetUInt32() != 0 || rules.GetProperty("purchaseQuantity").GetUInt32() != 1 ||
            rules.GetProperty("dayTimeZone").GetString() != "UTC+08:00") throw new InvalidDataException("Timed dress local supply policy differs.");
        var cards = rules.GetProperty("cards").EnumerateArray().Select(x => new TimedDressCard(x.GetProperty("commodityId").GetUInt32(),
            x.GetProperty("dressId").GetUInt32(), x.GetProperty("quality").GetUInt32(), x.GetProperty("durationSeconds").GetUInt64(),
            x.GetProperty("diamondPrice").GetUInt64(), x.GetProperty("offerId").GetUInt32())).ToArray();
        if (cards.Length != 37 || cards.Select(x => x.CommodityId).Distinct().Count() != 37) throw new InvalidDataException("Timed dress requires exactly thirty-seven unique cards.");
        foreach (var card in cards)
        {
            var definition = DressSourceCatalog.Shared.Get(card.DressId);
            if (definition.Quality != card.Quality || card.OfferId != 63000000u + card.CommodityId ||
                card.DurationSeconds != (card.CommodityId == 40605 ? 864000ul : 604800ul) ||
                card.DiamondPrice != (card.CommodityId == 40605 ? 1200ul : card.Quality switch { 4 => 100ul, 5 => 200ul, 6 => 400ul, 7 => 800ul, 8 => 1600ul, _ => throw new InvalidDataException("Unknown timed dress quality.") }))
                throw new InvalidDataException("Timed dress exact mapping, duration or price differs.");
        }
        return Array.AsReadOnly(cards);
    }
}
