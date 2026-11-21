using System.Text.Json;

namespace LocalEdition.Server;

public sealed class SevenDayRebateCatalog
{
    public const string Version = "SD-refund-local-v1";
    public const string SourceSha256 = "148905570FC9F5719E3D3568E92EE7C851497A8183308EC4B58D8F60A16E62D8";
    private const long WindowMs = 168 * 60 * 60 * 1000L;
    private static readonly Lazy<SevenDayRebateCatalog> Instance = new(() => new());
    public static SevenDayRebateCatalog Shared => Instance.Value;

    private SevenDayRebateCatalog()
    {
        using var stream = typeof(SevenDayRebateCatalog).Assembly.GetManifestResourceStream("SevenDayRebate.source.json")
            ?? throw new InvalidDataException("Seven-day rebate source is missing.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        var bytes = copy.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != SourceSha256)
            throw new InvalidDataException("Seven-day rebate source SHA256 changed.");
        using var document = JsonDocument.Parse(bytes);
        var source = document.RootElement;
        if (source.GetProperty("RuleVersion").GetString() != Version || source.GetProperty("RefundPercent").GetUInt32() != 15 ||
            source.GetProperty("BanxiaApkSha256").GetString() != "28726B1F97A25C407BB817C48DF111003C4528143B88DBEBAD32E384A5D549ED" ||
            source.GetProperty("BanxiaUiSha256").GetString() != "82A8BCA0B96711D60FE97C689EDD030F04B7BB3E97AD6CC68BF8A9A82E0A280F" ||
            source.GetProperty("BanxiaDataPoolSha256").GetString() != "DAB90BFDA7D256295647010C35C3E3F30E8B81A3BA06806E3B0509A03B738DA2" ||
            source.GetProperty("BanxiaImageSha256").GetString() != "EC62476D180A5BBB16A606A138DF0B4F30554981C1B6FBAFBBFF8FEA1488A3E3")
            throw new InvalidDataException("Seven-day rebate source differs from its original fifteen-percent contract.");
        var policy = source.GetProperty("LocalPolicy");
        if (policy.EnumerateObject().Count() != 11 || policy.GetProperty("spendWindowHours").GetInt64() != 168 ||
            policy.GetProperty("claimWindowHours").GetInt64() != 168 || !policy.GetProperty("halfOpenIntervals").GetBoolean() ||
            !policy.GetProperty("newRoleFromCreation").GetBoolean() || !policy.GetProperty("existingRoleFromExplicitActivation").GetBoolean() ||
            !policy.GetProperty("noHistoricalDebits").GetBoolean() || !policy.GetProperty("singleClaimPerRole").GetBoolean() ||
            !policy.GetProperty("cumulativeFloor").GetBoolean() || !policy.GetProperty("grossEligibleDebits").GetBoolean() ||
            !policy.GetProperty("excludeCredits").GetBoolean() || !policy.GetProperty("excludedDebitCategories").EnumerateArray()
                .Select(row => row.GetString()).SequenceEqual(["source-mine.principal", "zero-purchase.principal", "opening-fund.purchase"]))
            throw new InvalidDataException("Seven-day rebate approved local policy differs.");
    }

    public long SpendEndsAtMs(long opening)
    {
        if (opening <= 0) throw new ArgumentOutOfRangeException(nameof(opening), opening, "Seven-day rebate opening timestamp must be positive.");
        return checked(opening + WindowMs);
    }

    public long ClaimEndsAtMs(long opening) => checked(SpendEndsAtMs(opening) + WindowMs);

    // Quotient/remainder preserves the cumulative floor without overflowing a full-width amount times fifteen.
    public ulong Refund(ulong spent) => checked(spent / 100 * 15 + spent % 100 * 15 / 100);
}
