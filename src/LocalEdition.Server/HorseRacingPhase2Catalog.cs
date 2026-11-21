using System.Globalization;
using System.Text.Json;

namespace LocalEdition.Server;

internal sealed record HorseItemOutcome(int Key, int Weight, int Squares, string Animation, string Effect, string Text);
internal sealed record HorseItem(uint Id, int Icon, uint Wallet, uint RewardType, ulong Price, string Description,
    string Projectile, int Scale, HorseItemOutcome Dizzy, HorseItemOutcome[] Outcomes)
{
    internal object Native() => new
    {
        item_id = Id, icon_id = Icon, description = Description.Replace("%d", Price.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal),
        projectile_effect = Projectile,
        projectile_move_mode = 0, projectile_scale_milli = Scale,
        cost = new { reward_type = RewardType, definition_id = 0, quantity = Price },
        dizziness_animation = Dizzy.Animation, dizziness_effect = Dizzy.Effect, dizziness_message = Dizzy.Text,
        outcomes = Outcomes.Select(row => new { event_key = row.Key, source_probability_value = row.Weight, weight = row.Weight,
            distance = row.Squares, horse_animation = row.Animation, result_effect = row.Effect, message = row.Text })
    };
}

internal static class HorseRacingPhase2Catalog
{
    internal static readonly Lazy<HorseItem[]> Items = new(Read);

    private static HorseItem[] Read()
    {
        using var stream = typeof(HorseRacingPhase2Catalog).Assembly.GetManifestResourceStream("HorseRacing.phase2.json")
            ?? throw new InvalidDataException("Exact original Horse Racing phase2 proof resource missing.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != HorseRacingPhase2Migration.SourceSha256)
            throw new InvalidDataException("Original Horse Racing phase2 source proof differs.");
        using var document = JsonDocument.Parse(bytes);
        var source = document.RootElement.GetProperty("banxia");
        if (source.GetProperty("finishCells").GetInt32() != 93 || source.GetProperty("sprintCells").GetInt32() != 78 ||
            source.GetProperty("chatChannel").GetInt32() != 13)
            throw new InvalidDataException("Original race track and channel IDs differ.");
        var items = source.GetProperty("items").EnumerateArray().Select(row =>
        {
            var id = row.GetProperty("id").GetUInt32();
            var cost = row.GetProperty("sourceCost");
            var (wallet, type) = cost.GetProperty("RewardType").GetUInt32() switch
            {
                52 => (2u, 52u), 51 => (3u, 95u),
                _ => throw new InvalidDataException("Original Horse Racing item cost type differs.")
            };
            if (cost.GetProperty("DefineID").GetUInt32() != 0)
                throw new InvalidDataException("Original horse racing currency requires no item definition.");
            var dizziness = row.GetProperty("dizziness");
            var dizzy = new HorseItemOutcome(0, 0, 0, Text(dizziness, "horseeffect"), Text(dizziness, "anieffect"), Text(dizziness, "sourceText"));
            var outcomes = row.GetProperty("outcomes").EnumerateArray().Select(option =>
            {
                var key = option.GetProperty("eventKey").GetInt32();
                var squares = id switch { 1 or 2 => 0, 3 => 1, 4 => 2, 5 => key,
                    _ => throw new InvalidDataException("Unknown original Horse Racing item.") };
                return new HorseItemOutcome(key, option.GetProperty("probit").GetInt32(), squares, Text(option, "horseeffect"),
                    Text(option, "effect"), Text(option, "sourceText"));
            }).ToArray();
            return new HorseItem(id, row.GetProperty("iconId").GetInt32(), wallet, type, cost.GetProperty("Count").GetUInt64(),
                Text(row, "description"), Text(row, "projectile"), row.GetProperty("projectileScaleMilli").GetInt32(), dizzy, outcomes);
        }).ToArray();
        if (!items.Select(row => (row.Id, row.Icon, row.Wallet, row.Price, row.Outcomes.Length)).SequenceEqual(
            new[] { (1u, 101, 2u, 5000ul, 1), (2u, 102, 2u, 5000ul, 1), (3u, 103, 3u, 10ul, 1),
                (4u, 104, 3u, 20ul, 1), (5u, 105, 3u, 30ul, 3) }) ||
            !items[4].Outcomes.Select(row => (row.Key, row.Weight)).SequenceEqual(new[] { (1, 10), (2, 30), (3, 50) }))
            throw new InvalidDataException("The original five race item quotes and whip weights differ.");
        return items;
    }

    private static string Text(JsonElement row, string name) => row.GetProperty(name).GetString()
        ?? throw new InvalidDataException("The verified Horse Racing source string is absent: " + name);
}
