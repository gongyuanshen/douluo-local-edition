using System.Text.Json;

namespace LocalEdition.Server;

internal sealed class WeekendRouletteCatalog
{
    internal const string SourceSha256 = "A0849FA1FF431BFAA9BCBEA4048302990E9A911A56CE45A906B37D89A55DB821";
    internal static WeekendRouletteCatalog Shared { get; } = new();
    internal PremiumRoulettePool[] Pools { get; }
    internal ulong[] RechargeThresholds { get; }

    private WeekendRouletteCatalog()
    {
        using var stream = typeof(WeekendRouletteCatalog).Assembly.GetManifestResourceStream("WeekendRoulette.source.json")
            ?? throw new InvalidDataException("Weekend roulette source catalog was not embedded.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != SourceSha256)
            throw new InvalidDataException("Weekend roulette catalog differs from its exact Banxia source rows.");
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        var rows = root.GetProperty("pools").EnumerateArray().ToArray();
        if (root.GetProperty("rule").GetString() != PremiumRouletteService.WeekendVersion ||
            root.GetProperty("timezone").GetString() != "UTC+8" || root.GetProperty("freeTier").GetUInt32() != 1 ||
            !rows.Select(row => row.GetProperty("id").GetUInt32()).SequenceEqual(new uint[] { 1, 2, 3, 4 }))
            throw new InvalidDataException("Weekend roulette source identity, timezone or tier order differs.");
        RechargeThresholds = rows.Select(row => row.GetProperty("rechargeThresholdFen").GetUInt64()).ToArray();
        Pools = rows.Select(row => new PremiumRoulettePool(1, 180, row.GetProperty("weightTotal").GetInt32(),
            row.GetProperty("slots").EnumerateArray().Select(Prize).ToArray())).ToArray();
        if (!RechargeThresholds.SequenceEqual(new ulong[] { 0, 600, 3600, 8600 }) ||
            !Pools.Select(pool => pool.TotalWeight).SequenceEqual(new[] { 10100, 10300, 9900, 9900 }) ||
            Pools.Any(pool => pool.Slots.Sum(prize => prize.Weight) != pool.TotalWeight ||
                !pool.Slots.Select(prize => prize.Slot).SequenceEqual(Enumerable.Range(1, 8).Select(i => (uint)i))))
            throw new InvalidDataException("Weekend roulette tiers, exact slots or unnormalized weights differ.");
    }

    private static PremiumRoulettePrize Prize(JsonElement row)
    {
        var source = row.GetProperty("sourceRewardType").GetUInt32();
        var target = row.GetProperty("rewardType").GetUInt32();
        var item = row.GetProperty("definitionId").GetUInt32();
        var currency = row.GetProperty("currencyId").GetUInt32();
        var quantity = row.GetProperty("quantity").GetUInt64();
        var weight = row.GetProperty("weight").GetInt32();
        var record = row.GetProperty("record").GetUInt32();
        if (source is not (4 or 51 or 52) || target != (source == 51 ? 95 : source) ||
            currency != (source == 51 ? 3u : source == 52 ? 2u : 0u) ||
            (source == 4 ? item is not (40002 or 40003 or 40048 or 40049) : item != 0) ||
            quantity == 0 || weight <= 0 || record > 1)
            throw new InvalidDataException("Weekend roulette prize has an invalid exact resource mapping.");
        return new(row.GetProperty("slot").GetUInt32(), weight, record == 1, new(target, item, quantity, currency));
    }
}
