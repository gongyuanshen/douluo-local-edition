using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed record GuildEconomyOffer(uint Id, uint Tab, uint Sort, uint GuildLevel, uint PlayerLevel,
    uint DailyLimit, uint TotalLimit, string Rebate, ResourceRewardSummary[] Costs, ResourceRewardSummary Reward);

public sealed class GuildEconomyCatalog
{
    public const string SourceSha256 = GuildCatalog.SourceSha256;
    public const string SubsetSha256 = "4273D002E490F992885BF891A97AA534F243545E6A2549D28387CA285F52DDD5";
    public static readonly GuildEconomyCatalog Shared = new();
    public JsonElement Source { get; }
    public IReadOnlyDictionary<uint, GuildEconomyOffer> Offers { get; }
    public GuildEconomyCatalog()
    {
        using var stream = typeof(GuildEconomyCatalog).Assembly.GetManifestResourceStream("Guild.economy.json")
            ?? throw new InvalidDataException("Missing paired-source Huanghun guild economy catalog.");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer); var bytes = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != SubsetSha256) throw new InvalidDataException("Guild economy source differs from the frozen Huanghun subset.");
        using var document = JsonDocument.Parse(bytes); Source = document.RootElement.Clone();
        if (Source.GetProperty("schema").GetString() != "guild-economy-source-v1" || Source.GetProperty("sourceSha256").GetString() != SourceSha256 ||
            Source.GetProperty("levels").GetArrayLength() != 10 || Source.GetProperty("flip").GetArrayLength() != 10 ||
            Source.GetProperty("shop").GetArrayLength() != 28 || Source.GetProperty("deferredMilestones").GetArrayLength() != 5 ||
            Source.GetProperty("changeCosts").EnumerateObject().Count(row => row.Name != "Snapshot") != 49)
            throw new InvalidDataException("Guild economy source has another identity or incomplete frozen rows.");
        Offers = Source.GetProperty("shop").EnumerateArray().Select(row => new GuildEconomyOffer(U(row, "defineid"), U(row, "tabno"), U(row, "sortweight"),
            U(row, "cond"), U(row, "needlevel"), U(row, "maxbuy"), U(row, "totalmaxbuy"), row.GetProperty("rebate").GetString()!,
            Enumerable.Range(1, 3).Where(index => row.TryGetProperty("mnum" + index, out var quantity) && quantity.GetUInt64() != 0).Select(index => new ResourceRewardSummary
                { RewardType = U(row, "mtype" + index), DefinitionId = U(row, "mid" + index), Quantity = row.GetProperty("mnum" + index).GetUInt64() }).ToArray(),
            new ResourceRewardSummary { RewardType = U(row, "itemtype"), DefinitionId = U(row, "itemid"), Quantity = row.GetProperty("num").GetUInt64() }))
            .ToDictionary(row => row.Id);
        if (!Offers.Keys.Order().SequenceEqual(Enumerable.Range(1, 28).Select(value => (uint)value)) ||
            Offers.Values.Any(row => row.Costs.Any(cost => cost.RewardType is not (57 or 95) || cost.DefinitionId != 0) || row.Costs.Count(cost => cost.RewardType == 57) != 1))
            throw new InvalidDataException("Guild permanent source shop has unexpected IDs or unmapped currency costs.");
    }

    public JsonElement Flip(uint level) => Source.GetProperty("flip").EnumerateArray().Single(row => U(row, "FactionLevel") == level);
    public uint Rate(uint level) => checked((uint)(Flip(level).GetProperty("Rate").GetDecimal() * 1000000));
    public ulong Experience(uint level) => Flip(level).GetProperty("FactionExp").GetUInt64();
    public uint FreeDeals(uint level) => U(Flip(level), "FreeDeal");
    public GuildLevelRule Level(uint level)
    {
        var row = Source.GetProperty("levels").EnumerateArray().Single(row => U(row, "defineid") == level);
        return new() { Level = level, MaximumExperience = row.GetProperty("maxexp").GetUInt64(), MemberCapacity = U(row, "members") };
    }
    public ResourceRewardSummary[] Rewards(uint level, int count) => Flip(level).GetProperty("RewardPool").GetProperty(count.ToString(CultureInfo.InvariantCulture))
        .EnumerateArray().Select(Reward).ToArray();
    public ulong[] ChangeCosts() => Enumerable.Range(1, 49).Select(index =>
    {
        var rows = Source.GetProperty("changeCosts").GetProperty(index.ToString(CultureInfo.InvariantCulture)).GetProperty("Cost");
        if (rows.GetArrayLength() == 0) return 0uL;
        var reward = Reward(rows[0]);
        if (rows.GetArrayLength() != 1 || reward.RewardType != 95 || reward.DefinitionId != 0) throw new InvalidDataException("Guild source swap cost has an unmapped currency.");
        return reward.Quantity;
    }).ToArray();
    private static uint U(JsonElement row, string name) => row.GetProperty(name).GetUInt32();
    private static ResourceRewardSummary Reward(JsonElement row) => new() { RewardType = U(row, "RewardType"), DefinitionId = U(row, "DefineID"), Quantity = row.GetProperty("Count").GetUInt64() };
}
