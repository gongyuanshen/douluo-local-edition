using System.Text.Json;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.PartnerDevelopment.V1;

namespace LocalEdition.Server;

public sealed record CultivationCost(uint ItemId, ulong Quantity);
public sealed record SoulCultivationRow(uint Position, uint Level, uint AddExperience, uint MaxExperience,
    int[] CriticalWeights, IReadOnlyList<CultivationCost> Costs, IReadOnlyDictionary<string, decimal> AddValue,
    IReadOnlyDictionary<string, decimal> MaxValueTotal, int RandomWeight);
public sealed record DestinyThreshold(uint Threshold, decimal Probability);
public sealed record DestinyCultivationRow(uint Level, uint ItemId, ulong ItemCost, uint MaxExperience,
    IReadOnlyList<DestinyThreshold> DirectUpgrade);

public sealed class CultivationCatalog
{
    internal const uint MaximumLevel = 7, LegacyMaximumLevel = 5, GridCount = 5;
    internal const string LevelSource = "D08968F36F659C9B7C3EA606D040D9BD54702430DFC620AF9456FA6A9A014627";
    private readonly Dictionary<(uint Position, uint Level), SoulCultivationRow> _stars;
    private readonly Dictionary<(uint Type, uint Level), SoulCultivationRow> _grids;
    private readonly Dictionary<uint, DestinyCultivationRow> _destiny;
    public IReadOnlyList<(uint Type, int Weight)> SoulGridTypeWeights { get; }

    // The only caller supplies the development document after HeroGrowth verifies its exact source hash.
    internal CultivationCatalog(JsonElement development)
    {
        // The base catalog stays byte-for-byte intact for existing receipts and other growth systems.
        using var stream = typeof(CultivationCatalog).Assembly.GetManifestResourceStream("SoulLevels.v2.json")
            ?? throw new InvalidDataException("Missing soul level 6-7 source.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        if (FormationReceiptPolicy.Hash(bytes) != LevelSource)
            throw new InvalidDataException("Soul level 6-7 source hash mismatch.");
        using var extension = JsonDocument.Parse(bytes);
        _stars = development.GetProperty("soulStarLevels").EnumerateArray()
            .Concat(extension.RootElement.GetProperty("soulStarLevels").EnumerateArray())
            .Select(row => SoulRow(row, randomWeight: 0)).ToDictionary(row => (row.Position, row.Level));
        _grids = development.GetProperty("soulGridLevels").EnumerateArray()
            .Concat(extension.RootElement.GetProperty("soulGridLevels").EnumerateArray())
            .Select(row => SoulRow(row, row.GetProperty("randomWeight").GetInt32()))
            .ToDictionary(row => (row.Position, row.Level));
        if (_stars.Count != 7 * MaximumLevel || _grids.Count != 20 * MaximumLevel)
            throw new InvalidDataException("Soul cultivation requires 49 star rows and 140 grid rows.");
        SoulGridTypeWeights = _grids.Values.Where(row => row.Level == 1).OrderBy(row => row.Position)
            .Select(row => (row.Position, row.RandomWeight)).ToArray();
        _destiny = development.GetProperty("destinyLevels").EnumerateArray()
            .Where(row => row.GetProperty("level").GetUInt32() is >= 1 and <= 18)
            .Select(row => new DestinyCultivationRow(row.GetProperty("level").GetUInt32(),
                row.GetProperty("itemId").GetUInt32(), row.GetProperty("itemCost").GetUInt64(),
                row.GetProperty("maxExperience").GetUInt32(), row.GetProperty("directUpgrade").EnumerateArray()
                    .Select(value => new DestinyThreshold(value.GetProperty("threshold").GetUInt32(),
                        value.GetProperty("probability").GetDecimal())).ToArray()))
            .ToDictionary(row => row.Level);
    }

    public SoulCultivationRow SoulStar(uint position, uint level) => _stars[(position, level)];
    public SoulCultivationRow SoulGrid(uint type, uint level) => _grids[(type, level)];
    public DestinyCultivationRow Destiny(uint currentLevel) => _destiny[currentLevel];

    public void Validate(PartnerDevelopmentState state, HeroSummary hero)
    {
        ValidateShape(state, hero);
        if (hero.DestinyLevel < 18 && hero.DestinyProgress >= Destiny(hero.DestinyLevel).MaxExperience)
            throw new InvalidDataException("Saved destiny progress is outside its current source-table level.");
        foreach (var star in state.SoulStars)
            if (star.Level < MaximumLevel && star.Experience >= SoulStar(star.Position, star.Level + 1).MaxExperience)
                throw new InvalidDataException($"Saved soul-star EXP cursor is outside its next source-table level at position {star.Position}.");
        foreach (var grid in state.SoulGrids)
            if (grid.Level < MaximumLevel && grid.Experience >= SoulGrid(grid.Type, grid.Level + 1).MaxExperience)
                throw new InvalidDataException($"Saved soul-grid EXP cursor is outside its next source-table level at position {grid.Position}.");
    }

    // Snapshot parsing has no filesystem/catalog dependency. The same structural contract is reused at service entry.
    internal static void ValidateShape(PartnerDevelopmentState state, HeroSummary hero, uint maximum = MaximumLevel)
    {
        if (state.HeroInstanceId != hero.HeroInstanceId)
            throw new InvalidDataException("Saved cultivation state belongs to another hero.");
        if (hero.DestinyLevel is < 1 or > 18 || hero.DestinyLevel == 18 && hero.DestinyProgress != 0)
            throw new InvalidDataException("Saved destiny level or progress cursor is invalid.");
        if (state.SoulStars.Count == 0)
        {
            if (state.SoulGrids.Count != 0)
                throw new InvalidDataException("Saved soul grids exist without the seven unlocking stars.");
            return;
        }
        if (state.SoulStars.Count != 7 || state.SoulStars.Any(star => star.Position is < 1 or > 7) ||
            state.SoulStars.Select(star => star.Position).Distinct().Count() != 7)
            throw new InvalidDataException("Saved soul stars must contain each position 1 through 7 exactly once.");
        foreach (var star in state.SoulStars)
        {
            if (star.Level > maximum || star.Level == maximum && star.Experience != 0)
                throw new InvalidDataException($"Saved soul-star level or EXP cursor is invalid at position {star.Position}.");
        }
        var minimum = state.SoulStars.Min(star => star.Level);
        if (state.SoulStars.Max(star => star.Level) > minimum + 1)
            throw new InvalidDataException("Saved soul-star levels violate the sequential seven-star advancement rule.");
        // EXP carried over by an approved upgrade remains valid even while this star is above the minimum.
        var unlocked = Math.Min(minimum, GridCount);
        if (state.SoulGrids.Count != unlocked || state.SoulGrids.Any(grid => grid.Position < 1 || grid.Position > unlocked) ||
            state.SoulGrids.Select(grid => grid.Position).Distinct().Count() != state.SoulGrids.Count)
            throw new InvalidDataException("Saved soul grids do not match the contiguous positions unlocked by all seven stars.");
        foreach (var grid in state.SoulGrids)
        {
            if (grid.Type is < 1 or > 20 || grid.Level > maximum || grid.Level == maximum && grid.Experience != 0)
                throw new InvalidDataException($"Saved soul-grid type, level or EXP cursor is invalid at position {grid.Position}.");
        }
    }

    private static SoulCultivationRow SoulRow(JsonElement row, int randomWeight) => new(
        row.GetProperty("position").GetUInt32(), row.GetProperty("level").GetUInt32(),
        row.GetProperty("addExperience").GetUInt32(), row.GetProperty("maxExperience").GetUInt32(),
        row.GetProperty("criticalWeights").EnumerateArray().Select(weight => weight.GetInt32()).ToArray(),
        row.GetProperty("costs").EnumerateArray().Select(cost =>
        {
            if (cost.GetProperty("rewardType").GetUInt32() != 4)
                throw new InvalidDataException("The verified soul cultivation row contains a non-item cost.");
            return new CultivationCost(cost.GetProperty("definitionId").GetUInt32(), cost.GetProperty("quantity").GetUInt64());
        }).ToArray(), Attributes(row, "addValue"), Attributes(row, "maxValueTotal"), randomWeight);

    private static IReadOnlyDictionary<string, decimal> Attributes(JsonElement row, string property) =>
        row.GetProperty(property).EnumerateObject().ToDictionary(value => value.Name, value => value.Value.GetDecimal());
}
