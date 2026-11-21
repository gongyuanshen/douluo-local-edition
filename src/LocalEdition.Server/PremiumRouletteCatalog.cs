using System.Text.Json;

namespace LocalEdition.Server;

internal sealed record PremiumRoulettePrize(uint Slot, int Weight, bool Announce, SignInReward Reward);

internal sealed record PremiumRoulettePool(uint MinimumLevel, uint MaximumLevel, int TotalWeight, PremiumRoulettePrize[] Slots)
{
    internal PremiumRoulettePrize Select(int roll)
    {
        if (roll < 0 || roll >= TotalWeight) throw new InvalidDataException("Premium roulette roll is outside the exact source weight range.");
        foreach (var prize in Slots)
        {
            if (roll < prize.Weight) return prize;
            roll -= prize.Weight;
        }
        throw new InvalidDataException("Premium roulette source weights did not cover their published range.");
    }
}

internal sealed class PremiumRouletteCatalog
{
    internal const string SourceSha256 = "A74C068B1670AD18A290F12AA92CB3F7F4A1496C898AB470BBEFA53FDFF74B8F";
    internal const uint TicketId = 40445;
    internal const ulong TicketCost = 1;
    internal static PremiumRouletteCatalog Shared { get; } = new();
    internal PremiumRoulettePool[] Pools { get; }

    private PremiumRouletteCatalog()
    {
        using var stream = typeof(PremiumRouletteCatalog).Assembly.GetManifestResourceStream("PremiumRoulette.source.json")
            ?? throw new InvalidDataException("Premium roulette source catalog was not embedded.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != SourceSha256)
            throw new InvalidDataException("Premium roulette source catalog does not match the audited Banxia rows.");
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (root.GetProperty("rule").GetString() != PremiumRouletteService.Version || root.GetProperty("ticketItemId").GetUInt32() != TicketId ||
            root.GetProperty("ticketCost").GetUInt64() != TicketCost ||
            !root.GetProperty("weekdays").EnumerateArray().Select(day => day.GetInt32()).SequenceEqual(Enumerable.Range(1, 5)))
            throw new InvalidDataException("Premium roulette source identity, cost or weekday schedule differs.");

        Pools = root.GetProperty("pools").EnumerateArray().Select(pool => new PremiumRoulettePool(pool.GetProperty("minimumLevel").GetUInt32(),
            pool.GetProperty("maximumLevel").GetUInt32(), pool.GetProperty("weightTotal").GetInt32(),
            pool.GetProperty("slots").EnumerateArray().Select(ReadPrize).ToArray())).ToArray();
        if (!Pools.Select(pool => (pool.MinimumLevel, pool.MaximumLevel, pool.TotalWeight)).SequenceEqual(
                new[] { (1u, 49u, 9350), (50u, 180u, 9500) }) ||
            Pools.Any(pool => !pool.Slots.Select(prize => prize.Slot).SequenceEqual(Enumerable.Range(1, 8).Select(slot => (uint)slot)) ||
                pool.Slots.Sum(prize => prize.Weight) != pool.TotalWeight))
            throw new InvalidDataException("Premium roulette level bands, original slots or total weights differ.");
    }

    internal PremiumRoulettePool ForLevel(uint level) => Pools.Single(pool => level >= pool.MinimumLevel && level <= pool.MaximumLevel);

    private static PremiumRoulettePrize ReadPrize(JsonElement value)
    {
        var source = value.GetProperty("sourceRewardType").GetUInt32();
        var target = value.GetProperty("rewardType").GetUInt32();
        var currency = value.GetProperty("currencyId").GetUInt32();
        var item = value.GetProperty("definitionId").GetUInt32();
        var quantity = value.GetProperty("quantity").GetUInt64();
        var weight = value.GetProperty("weight").GetInt32();
        var announce = value.GetProperty("record").GetInt32();
        var expectedCurrency = source switch
        {
            4 => 0u, 51 => 3u, 52 => 2u, 58 or 61 => source,
            _ => throw new InvalidDataException("Premium roulette source reward has no audited target currency or item mapping.")
        };
        if (target != (source == 51 ? 95 : source) || currency != expectedCurrency ||
            (source == 4 ? item == 0 || item == TicketId : item != 0) || quantity == 0 || weight <= 0 || announce is not (0 or 1))
            throw new InvalidDataException("Premium roulette source prize has an invalid target mapping, weight or announcement flag.");
        return new(value.GetProperty("slot").GetUInt32(), weight, announce == 1, new(target, item, quantity, currency));
    }
}
