using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed record GuildTimedShopOffer(uint Id, uint Group, uint Weight, uint Sort, uint GuildLevel,
    uint PublicLimit, uint PersonalLimit, ResourceRewardSummary Cost, ResourceRewardSummary Reward);

public sealed class GuildTimedShopCatalog
{
    public const string Version = "local-guild-timed-shop-v1";
    public const string SourceSha256 = "EED01530C63561E13978329E3ADE271D749FDC60EA186D9BB55ABACF8087DB66";
    public static readonly GuildTimedShopCatalog Shared = new();
    public JsonElement Source { get; }
    public IReadOnlyDictionary<uint, GuildTimedShopOffer> Offers { get; }

    public GuildTimedShopCatalog()
    {
        using var stream = typeof(GuildTimedShopCatalog).Assembly.GetManifestResourceStream("Guild.timed-shop.json")
            ?? throw new InvalidDataException("Missing Banxia timed guild shop source catalog.");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer); var bytes = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != SourceSha256)
            throw new InvalidDataException("Timed guild shop source differs from the frozen100-row catalog.");
        using var document = JsonDocument.Parse(bytes); Source = document.RootElement.Clone();
        if (Source.GetProperty("schemaVersion").GetUInt32() != 1 || Source.GetProperty("version").GetString() != Version ||
            Source.GetProperty("offers").GetArrayLength() != 100)
            throw new InvalidDataException("Timed guild shop source has another identity or incomplete rows.");
        Offers = Source.GetProperty("offers").EnumerateArray().Select(row => new GuildTimedShopOffer(
            U(row, "id"), U(row, "group"), U(row, "weight"), U(row, "sort"), U(row, "guildLevel"),
            U(row, "publicLimit"), U(row, "personalLimit"), Reward(row.GetProperty("cost")), Reward(row.GetProperty("reward"))))
            .ToDictionary(row => row.Id);
        if (!Offers.Keys.Order().SequenceEqual(Enumerable.Range(1, 100).Select(value => (uint)value)) ||
            !Offers.Values.Select(row => row.Group).Distinct().Order().SequenceEqual(Enumerable.Range(1, 19).Select(value => (uint)value)) ||
            Offers.Values.Any(row => row.Weight == 0 || row.Sort != row.Id || row.GuildLevel is < 1 or > 5 ||
                row.PublicLimit == 0 || row.PersonalLimit != 1 || row.Cost.RewardType != 95 || row.Cost.DefinitionId != 0 ||
                row.Cost.Quantity == 0 || row.Reward.RewardType is not (1 or 2 or 4 or 58 or 61) || row.Reward.Quantity == 0 ||
                ((row.Reward.RewardType is 58 or 61) != (row.Reward.DefinitionId == 0))))
            throw new InvalidDataException("Timed guild shop has incomplete IDs/groups or unmapped source economics.");
    }

    private static uint U(JsonElement row, string name) => row.GetProperty(name).GetUInt32();
    private static ResourceRewardSummary Reward(JsonElement row) => new()
        { RewardType = U(row, "rewardType"), DefinitionId = U(row, "definitionId"), Quantity = row.GetProperty("quantity").GetUInt64() };
}
