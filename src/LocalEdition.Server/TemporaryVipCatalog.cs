using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed record TemporaryVipItem(uint ItemId, uint Level, long Seconds, ulong Diamonds);

public sealed class TemporaryVipCatalog
{
    public const string Version = "TV-local-v1";
    public const string SourceSha256 = "8D123BD74F579C9D1E881AE0966B08DE65E54BFF2EDADE0C2FD682DFB74C3658";
    public static TemporaryVipCatalog Shared { get; } = new();
    public IReadOnlyDictionary<uint, TemporaryVipItem> Items { get; }
    private TemporaryVipCatalog()
    {
        using var stream = typeof(TemporaryVipCatalog).Assembly.GetManifestResourceStream("TemporaryVip.source.json")
            ?? throw new InvalidDataException("Embedded temporary-VIP source is missing.");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer); var raw = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(raw)) != SourceSha256) throw new InvalidDataException("Temporary-VIP source SHA256 differs.");
        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.GetProperty("version").GetString() != Version) throw new InvalidDataException("Temporary-VIP source version differs.");
        Items = doc.RootElement.GetProperty("items").EnumerateArray().Select(row => new TemporaryVipItem(row.GetProperty("itemId").GetUInt32(),
            row.GetProperty("level").GetUInt32(), row.GetProperty("seconds").GetInt64(), row.GetProperty("diamonds").GetUInt64())).ToDictionary(row => row.ItemId);
        if (!Items.Keys.Order().SequenceEqual(Enumerable.Range(40111, 10).Select(id => (uint)id)) || Items.Values.Any(row => row.Level is < 3 or > 12 || row.Seconds is not (864000 or 2592000)))
            throw new InvalidDataException("Temporary-VIP source must contain the ten approved cards only.");
    }
    public static bool IsItem(uint id) => id is >= 40111 and <= 40120;
    public static uint Effective(uint permanent, IEnumerable<TemporaryVipLayer> layers, long at) =>
        layers.Where(layer => at < layer.ExpiresAtMs).Select(layer => layer.Level).Append(permanent).Max();
    public static TemporaryVipLayer[] Renew(TemporaryVipLayer[] layers, uint level, long durationMs, long at)
    {
        var prior = layers.SingleOrDefault(layer => layer.Level == level);
        var expires = checked(Math.Max(at, prior?.ExpiresAtMs ?? at) + durationMs);
        return layers.Where(layer => layer.Level != level && at < layer.ExpiresAtMs).Append(new(level, expires)).OrderBy(layer => layer.Level).ToArray();
    }
}
