using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed class SourceMineCatalog
{
    public const string Version = "SM-local-v1";
    public const string SourceSha256 = "9A9D38B377F07EDC8D9BB35538D176227898411AD5B8EED789F16722F04D9B11";
    private const long DayMs = 86_400_000;
    private static readonly Lazy<SourceMineCatalog> Instance = new(() => new());
    public static SourceMineCatalog Shared => Instance.Value;
    public IReadOnlyList<Project> Projects { get; }
    public IReadOnlyList<EventRange> EventRanges { get; }
    public IReadOnlyList<DiscountBand> DiscountBands { get; }

    private SourceMineCatalog()
    {
        using var stream = typeof(SourceMineCatalog).Assembly.GetManifestResourceStream("SourceMine.source.json")
            ?? throw new InvalidDataException("Source-mine source is missing.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        var bytes = copy.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != SourceSha256)
            throw new InvalidDataException("Source-mine source SHA256 changed.");
        var source = JsonSerializer.Deserialize<Source>(bytes, new JsonSerializerOptions { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow })
            ?? throw new InvalidDataException("Source-mine source is malformed.");
        if (source.RuleVersion != Version ||
            source.BanxiaProjectsSha256 != "0757B09DE6350DBF3E427358AE6AC2E83C981DF15EC44AB1C7DAB7B7361C1B54" ||
            source.BanxiaRatesSha256 != "AD1AC6ECE3ACFCFA2FBCE1B07931CF2E8E707A28C674A72E57BF1A7062E2C636" ||
            source.BanxiaOffersSha256 != "70D51333226C63BEF9B9B1C6EFC2BD8A7ED35A7C93D2B2522F8DF703A5F88A25" ||
            source.BanxiaHelpSha256 != "50F625740EA2BB56D5028012415E4D326A94197DD28611F4EB804DA0D43655D5" ||
            source.BanxiaUiSha256 != "C711B684979966EEB2E8C9B22BCA62CDF764EE6EAA24C75044E38773D5C81CC1" ||
            source.BanxiaItemsSha256 != "C81B6BA0451318E11ABD2CAA36A5B29067FB3957C2B0B939072F8D2FB9D78320" ||
            source.Projects.Length != 20 || source.Projects.Select(row => (row.Kind, row.Row, row.Tier)).Distinct().Count() != 20 ||
            source.Projects.Any(row => row.Kind is not (1 or 2) || row.Row is < 1 or > 3 || row.Tier < 1 || row.Tier > (row.Row == 1 ? 4 : 3) ||
                row.SourceType is not ("ubind" or "charge") || row.SourceCost == 0 || row.PrincipalDiamonds == 0 || row.Icon == 0 || string.IsNullOrWhiteSpace(row.Name)) ||
            !source.EventRanges.Select(row => row.EventIndex).SequenceEqual([1u, 2u, 3u, 4u, 5u]) ||
            !source.EventRanges.Select(row => row.MinimumBasisPoints).SequenceEqual([9000u, 5000u, 6000u, 7000u, 8000u]) ||
            !source.EventRanges.Select(row => row.MaximumBasisPoints).SequenceEqual([12000u, 25000u, 21000u, 19000u, 15000u]) ||
            !source.DiscountBands.Select(row => row.Id).SequenceEqual([1u, 2u, 3u, 4u, 5u, 6u, 7u, 8u, 9u]) ||
            source.DiscountBands.Sum(row => row.Candidates.Length) != 18 ||
            source.DiscountBands.Any(row => row.MinimumSettlement > row.MaximumSettlement || row.ListPrice == 0 || row.DiscountBasisPoints != 7000 ||
                row.Candidates.Length == 0 || row.Candidates.Any(reward => reward.RewardType != 4 || reward.DefinitionId == 0 || reward.Quantity == 0)))
            throw new InvalidDataException("Source-mine source differs from its twenty-project, five-event, nine-band, eighteen-reward contract.");
        var policy = source.LocalPolicy;
        if (policy.EnumerateObject().Count() != 26 ||
            !policy.GetProperty("chargeToContUbind").GetBoolean() || !policy.GetProperty("noRechargeOrVipCredit").GetBoolean() ||
            policy.GetProperty("dailyProject").GetString() != "1/1/1" || policy.GetProperty("dailyUtcOffsetHours").GetInt32() != 8 ||
            !policy.GetProperty("otherProjectsOncePerWindow").GetBoolean() || !policy.GetProperty("rowLocalPreviousCompletion").GetBoolean() ||
            policy.GetProperty("globalPaidOrRunningLimit").GetUInt32() != 1 || policy.GetProperty("windowElapsedDays").GetUInt32() != 60 ||
            policy.GetProperty("elapsedDayMs").GetInt64() != DayMs || !policy.GetProperty("windowHalfOpen").GetBoolean() ||
            !policy.GetProperty("sharedServerActivationWindow").GetBoolean() || policy.GetProperty("eventCount").GetUInt32() != 5 ||
            policy.GetProperty("smallEventStepMs").GetInt64() != 4000 || !policy.GetProperty("largeStrictlyNextUtc8Noon").GetBoolean() ||
            policy.GetProperty("basisPointDenominator").GetUInt32() != 10000 || policy.GetProperty("inclusiveUniformStepBasisPoints").GetUInt32() != 1000 ||
            policy.GetProperty("initialBasisPoints").GetUInt32() != 10000 ||
            !policy.GetProperty("expiryBasisPoints").EnumerateArray().Select(row => row.GetUInt32()).SequenceEqual([9000u, 10000u, 11000u]) ||
            !policy.GetProperty("floorRounding").GetBoolean() || !policy.GetProperty("discountUsesActualSettlement").GetBoolean() ||
            !policy.GetProperty("uniformOriginalOrderCandidates").GetBoolean() || !policy.GetProperty("unresolvedOfferBlocksSelect").GetBoolean() ||
            !policy.GetProperty("unresolvedOfferSurvivesPageAndWindowClose").GetBoolean() || !policy.GetProperty("expiryUnstartedRefundPrincipal").GetBoolean() ||
            !policy.GetProperty("expiryRunningUsesStoredRate").GetBoolean() || !policy.GetProperty("permanentClaimCenterDebt").GetBoolean())
            throw new InvalidDataException("Source-mine approved local policy differs.");
        Projects = Array.AsReadOnly(source.Projects);
        EventRanges = Array.AsReadOnly(source.EventRanges);
        DiscountBands = Array.AsReadOnly(source.DiscountBands.Select(row => new DiscountBand(row.Id, row.MinimumSettlement,
            row.MaximumSettlement, row.ListPrice, row.DiscountBasisPoints, Array.AsReadOnly(row.Candidates))).ToArray());
    }

    // Fixed twenty-row source order: a linear lookup avoids a second mutable index.
    public Project GetProject(uint kind, uint row, uint tier) => Projects.FirstOrDefault(project => project.Kind == kind && project.Row == row && project.Tier == tier)
        ?? throw new ArgumentOutOfRangeException(nameof(tier), $"{kind}/{row}/{tier}", "Unknown source-mine project tuple.");

    public ResourceRewardSummary PurchaseCost(uint kind, uint row, uint tier) => new()
        { RewardType = 95, DefinitionId = 0, Quantity = GetProject(kind, row, tier).PrincipalDiamonds };

    public ResourceRewardSummary SettlementReward(uint kind, uint row, uint tier, uint basisPoints)
    {
        var project = GetProject(kind, row, tier);
        if (basisPoints is < 5000 or > 25000 || basisPoints % 1000 != 0)
            throw new ArgumentOutOfRangeException(nameof(basisPoints), basisPoints, "Source-mine settlement rate must be on the 1000bp grid in [5000,25000].");
        return new ResourceRewardSummary { RewardType = 95, DefinitionId = 0, Quantity = checked(project.PrincipalDiamonds * basisPoints) / 10000 };
    }

    public EventRange GetEventRange(uint eventIndex)
    {
        if (eventIndex == 0 || eventIndex > EventRanges.Count)
            throw new ArgumentOutOfRangeException(nameof(eventIndex), eventIndex, "Unknown source-mine event index.");
        return EventRanges[(int)eventIndex - 1];
    }

    public DiscountBand? FindDiscountBand(ulong settledDiamonds) => DiscountBands.FirstOrDefault(band =>
        settledDiamonds >= band.MinimumSettlement && settledDiamonds <= band.MaximumSettlement);

    public ResourceRewardSummary DiscountCost(uint bandId)
    {
        var band = GetDiscountBand(bandId);
        return new ResourceRewardSummary { RewardType = 95, DefinitionId = 0, Quantity = checked(band.ListPrice * band.DiscountBasisPoints) / 10000 };
    }

    public ResourceRewardSummary DiscountReward(uint bandId, uint candidateIndex)
    {
        var band = GetDiscountBand(bandId);
        if (candidateIndex == 0 || candidateIndex > band.Candidates.Count)
            throw new ArgumentOutOfRangeException(nameof(candidateIndex), candidateIndex, "Unknown source-mine discount candidate index.");
        var reward = band.Candidates[(int)candidateIndex - 1];
        return new ResourceRewardSummary { RewardType = reward.RewardType, DefinitionId = reward.DefinitionId, Quantity = reward.Quantity };
    }

    public long WindowEndsAtMs(long opening)
    {
        if (opening <= 0) throw new ArgumentOutOfRangeException(nameof(opening), opening, "Source-mine opening timestamp must be positive.");
        return checked(opening + 60 * DayMs);
    }

    public long[] EventTimesMs(uint kind, long started)
    {
        if (kind is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown source-mine project kind.");
        if (started <= 0) throw new ArgumentOutOfRangeException(nameof(started), started, "Source-mine start timestamp must be positive.");
        if (kind == 1) return Enumerable.Range(1, 5).Select(index => checked(started + index * 4000L)).ToArray();
        var utc8 = TimeSpan.FromHours(8);
        var local = DateTimeOffset.FromUnixTimeMilliseconds(started).ToOffset(utc8);
        var noon = new DateTimeOffset(local.Year, local.Month, local.Day, 12, 0, 0, utc8);
        // Strictly future noon: starting at noon does not receive an immediate event.
        if (noon <= local) noon = noon.AddDays(1);
        return Enumerable.Range(0, 5).Select(index => noon.AddDays(index).ToUnixTimeMilliseconds()).ToArray();
    }

    private DiscountBand GetDiscountBand(uint bandId)
    {
        if (bandId == 0 || bandId > DiscountBands.Count)
            throw new ArgumentOutOfRangeException(nameof(bandId), bandId, "Unknown source-mine discount band ID.");
        return DiscountBands[(int)bandId - 1];
    }

    public sealed record Reward(uint RewardType, uint DefinitionId, ulong Quantity);
    public sealed record Project(uint Kind, uint Row, uint Tier, string SourceType, ulong SourceCost, ulong PrincipalDiamonds, uint Color, uint Icon, string Name);
    public sealed record EventRange(uint EventIndex, uint MinimumBasisPoints, uint MaximumBasisPoints);
    public sealed record DiscountBand(uint Id, ulong MinimumSettlement, ulong MaximumSettlement, ulong ListPrice, uint DiscountBasisPoints, IReadOnlyList<Reward> Candidates);
    private sealed record SourceBand(uint Id, ulong MinimumSettlement, ulong MaximumSettlement, ulong ListPrice, uint DiscountBasisPoints, Reward[] Candidates);
    private sealed record Source(string RuleVersion, string BanxiaProjectsSha256, string BanxiaRatesSha256, string BanxiaOffersSha256,
        string BanxiaHelpSha256, string BanxiaUiSha256, string BanxiaItemsSha256, JsonElement LocalPolicy,
        Project[] Projects, EventRange[] EventRanges, SourceBand[] DiscountBands);
}
