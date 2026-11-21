using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.GodKing.V1;
using DLHH.Protocol.Shop.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class GodKingCatalog
{
    public const string Version = "local-god-king-v1";
    public const string SourceSha256 = "DDF685757B71DE0B226A2B496666E315F94B3E97390BE544A99104BE6584489A";
    public const string ManifestSha256 = SourceSha256;
    public const uint SettlementHour = 22;
    public const uint SeasonSettlementWeekday = 7;
    public const long SprintMinimumPowerGain = 100000;
    public uint OpenLevel { get; }
    public uint DailyFreeMatches { get; }
    public uint PurchaseCost { get; }
    public uint[] PurchaseLimitsByVip { get; }
    public GodKingGrade[] Grades { get; }
    public GodKingRankReward[] SeasonRankRewards { get; }
    public GodKingRankReward[] SprintRankRewards { get; }
    public ShopRuntimeOffer[] ShopOffers { get; }

    public GodKingCatalog(string catalogRoot)
    {
        var directory = Path.Combine(catalogRoot, "god-king-v1");
        using var manifest = JsonDocument.Parse(Read(directory, "manifest.json", SourceSha256));
        using var document = JsonDocument.Parse(Read(directory, "SourceRules.json",
            manifest.RootElement.GetProperty("outputs").GetProperty("SourceRules.json").GetString()!));
        var rules = document.RootElement;
        if (manifest.RootElement.GetProperty("schemaVersion").GetUInt32() != 1 ||
            manifest.RootElement.GetProperty("version").GetString() != Version ||
            rules.GetProperty("schemaVersion").GetUInt32() != 1 || rules.GetProperty("version").GetString() != Version)
            throw new InvalidDataException("GodKing source version changed.");
        OpenLevel = rules.GetProperty("openLevel").GetUInt32();
        DailyFreeMatches = rules.GetProperty("dailyFreeMatches").GetUInt32();
        PurchaseCost = rules.GetProperty("purchaseCost").GetUInt32();
        PurchaseLimitsByVip = rules.GetProperty("purchaseLimitsByVip").EnumerateArray().Select(row => row.GetUInt32()).ToArray();
        Grades = rules.GetProperty("grades").EnumerateArray().Select(row => JsonParser.Default.Parse<GodKingGrade>(row.GetRawText())).ToArray();
        SeasonRankRewards = rules.GetProperty("seasonRankRewards").EnumerateArray().Select(row => JsonParser.Default.Parse<GodKingRankReward>(row.GetRawText())).ToArray();
        SprintRankRewards = rules.GetProperty("sprintRankRewards").EnumerateArray().Select(row => JsonParser.Default.Parse<GodKingRankReward>(row.GetRawText())).ToArray();
        ShopOffers = rules.GetProperty("shopOffers").EnumerateArray().Select(row => JsonParser.Default.Parse<ShopRuntimeOffer>(row.GetRawText())).ToArray();
        if (OpenLevel != 30 || DailyFreeMatches != 10 || PurchaseCost != 50 ||
            !PurchaseLimitsByVip.SequenceEqual(Enumerable.Range(0, 21).Select(vip => (uint)vip)) ||
            Grades.Length != 7 || SeasonRankRewards.Length != 7 || SprintRankRewards.Length != 7 || ShopOffers.Length != 12 ||
            rules.GetProperty("dailySettlementHour").GetUInt32() != SettlementHour ||
            rules.GetProperty("seasonSettlementHour").GetUInt32() != SettlementHour ||
            rules.GetProperty("seasonSettlementWeekday").GetUInt32() != SeasonSettlementWeekday ||
            rules.GetProperty("sprintMinimumPowerGain").GetInt64() != SprintMinimumPowerGain)
            throw new InvalidDataException("GodKing requires the selected complete paired-client rules.");
    }

    public GodKingGrade Grade(int points) => Grades.Single(row => points >= row.MinimumPoints &&
        (row.GradeId == 6 || points <= row.MaximumPoints));

    public uint BuyLimit(uint vip) => vip < PurchaseLimitsByVip.Length ? PurchaseLimitsByVip[vip]
        : throw new InvalidDataException($"GodKing VIP {vip} has no selected source purchase quota.");

    public ArenaReward[] RankRewards(uint rank, bool sprint) => rank is 0 or > 100 ? [] :
        (sprint ? SprintRankRewards : SeasonRankRewards).Single(row => rank >= row.StartRank && rank <= row.EndRank)
        .Rewards.Select(row => row.Clone()).ToArray();

    private static byte[] Read(string directory, string name, string expected)
    {
        var bytes = File.ReadAllBytes(Path.Combine(directory, name));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("GodKing frozen source SHA mismatch: " + name);
        return bytes;
    }
}
