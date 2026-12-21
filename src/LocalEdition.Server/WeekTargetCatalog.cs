using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public enum WeekTargetScope
{
    SameZone = 1,
    CrossZone = 2
}

public sealed record WeekTargetExecutionPolicy(
    string PolicyVersion,
    WeekTargetScope Scope,
    uint MinimumVipLevel,
    uint OriginalVipGradeReference,
    uint RotationDaysPerTheme,
    bool SettlementMailEnabled,
    bool PermanentMailRetention,
    bool IdempotentPerWindowAndPlayer,
    bool FreezeRankingSnapshotInCrossWorldStore,
    uint FormationInspectionCommandId,
    bool IncludeZoneId);

public sealed record WeekTargetThemeRule(
    uint TypeId,
    string Name,
    string RankTips,
    string Tips,
    uint OriginalVipGrade,
    uint HelpId,
    uint BuyLevel,
    uint RankId,
    string UiTitle,
    string UiName,
    string TitleStr,
    string ShangbangTips);

public sealed record WeekTargetScoreWeight(
    uint QualityLevel,
    ulong Strengthen,
    ulong Refine,
    ulong RisingStar,
    ulong Cuilian,
    ulong ArtifactStrengthen,
    ulong ArtifactAdvance,
    ulong ArtifactTalent,
    ulong ArtifactAwakening,
    ulong GodBoneStrengthen,
    ulong GodBoneRefine,
    ulong GodBoneSpirit,
    ulong LeadShenmai,
    ulong LeadBreakthrough,
    ulong LeadDestiny,
    ulong LeadSoulGrid,
    ulong LeadAwakening);

public sealed record WeekTargetRewardRule(uint RewardType, uint DefinitionId, ulong Quantity)
{
    public ActivityConfiguredReward ToConfigured() => new()
    {
        Kind = RewardType == 4 ? ActivityConfiguredReward.Types.Kind.Item : ActivityConfiguredReward.Types.Kind.Currency,
        RewardType = RewardType,
        DefinitionId = RewardType == 4 ? DefinitionId : AcquisitionRewards.WalletCurrencyId(RewardType),
        Quantity = Quantity
    };

    public ResourceRewardSummary ToSummary() => new()
    {
        RewardType = RewardType,
        DefinitionId = RewardType == 4 ? DefinitionId : 0u,
        Quantity = Quantity
    };

    public MailAttachment ToMailAttachment() => new()
    {
        RewardType = RewardType,
        DefinitionId = RewardType == 4 ? DefinitionId : MailService.CurrencyDisplayDefinitionId(RewardType),
        Quantity = Quantity
    };
}

public sealed record WeekTargetBoxRule(uint BoxId, ulong Threshold, WeekTargetRewardRule[] Rewards);

public sealed record WeekTargetRankTierRule(uint TierId, uint MinRank, uint MaxRank, WeekTargetRewardRule[] Rewards);

public sealed record WeekTargetWindow(uint WindowId, uint TypeId, long CycleIndex, ulong StartsAtMs, ulong EndsAtMs);

public sealed class WeekTargetCatalog
{
    public const string Version = "HH6-week-target-v1";
    public const string SourceRuleVersion = "week-target-v1";
    public const string DefaultPolicyVersion = "week-target-local-multiplayer-v1";
    public const string SourceResourceName = "WeekTarget.source.json";
    public const string PolicyResourceName = "WeekTarget.policy.json";
    public const string SourceSha256 = "65C8DD18589E6E2C7C88E652F060D8AE30E7A2845FE3FBEB41EC28F7BD9EAD17";
    public const string PolicySha256 = "1B8CE0EF94D9CB7EA443929D295B69D6F25ACDEB195E971F0CC5964872D469F0";

    public const uint ActivityDefinitionId = 5u;
    public const ulong ActivityId = 8000000000000005UL;
    public const uint ClaimWeekTargetBoxAction = (uint)ActivityActionKind.ClaimWeekTargetBox;
    public const int ThemeCount = 7;
    public const int BoxesPerTheme = 3;
    public const int RankTiersPerTheme = 7;
    public const int MaxRankEntries = 50;

    // Monday 2026-11-16T00:00:00+08:00 — aligned with FestivalActivityCatalog & DragonTreasureCatalog.
    public const long AnchorAtMs = 1794758400000L;
    private const long MillisecondsPerDay = 86_400_000L;
    private static readonly TimeSpan BusinessOffset = TimeSpan.FromHours(8);

    private static readonly Lazy<WeekTargetCatalog> LazyShared = new(LoadEmbedded);
    public static WeekTargetCatalog Shared => LazyShared.Value;

    private readonly Dictionary<uint, WeekTargetThemeRule> _themesById;
    private readonly Dictionary<uint, WeekTargetScoreWeight> _weightsByQuality;
    private readonly Dictionary<uint, WeekTargetBoxRule[]> _boxesByType;
    private readonly Dictionary<uint, WeekTargetRankTierRule[]> _rankTiersByType;

    public WeekTargetExecutionPolicy Policy { get; }
    public IReadOnlyList<WeekTargetThemeRule> Themes { get; }
    public IReadOnlyList<WeekTargetScoreWeight> ScoreWeights { get; }
    public uint MaxRewardedRank { get; }

    private WeekTargetCatalog(
        WeekTargetExecutionPolicy policy,
        WeekTargetThemeRule[] themes,
        WeekTargetScoreWeight[] weights,
        Dictionary<uint, WeekTargetBoxRule[]> boxesByType,
        Dictionary<uint, WeekTargetRankTierRule[]> rankTiersByType)
    {
        ValidatePolicy(policy);
        Policy = policy;
        Themes = themes;
        ScoreWeights = weights;
        _themesById = themes.ToDictionary(t => t.TypeId);
        _weightsByQuality = weights.ToDictionary(w => w.QualityLevel);
        _boxesByType = boxesByType;
        _rankTiersByType = rankTiersByType;
        MaxRewardedRank = rankTiersByType.Values.SelectMany(rows => rows).Max(r => r.MaxRank);
    }

    public static WeekTargetCatalog LoadFromDirectory(string catalogRoot, bool requirePinnedPolicySha = true)
    {
        var dir = Path.Combine(Path.GetFullPath(catalogRoot), "week-target-v1");
        var sourcePath = Path.Combine(dir, "SourceRules.json");
        var policyPath = Path.Combine(dir, "ExecutionPolicy.json");
        if (!File.Exists(sourcePath) || !File.Exists(policyPath))
            return LoadEmbedded();
        var sourceBytes = File.ReadAllBytes(sourcePath);
        var policyBytes = File.ReadAllBytes(policyPath);
        return Parse(sourceBytes, policyBytes, requirePinnedPolicySha);
    }

    public WeekTargetCatalog WithPolicy(WeekTargetExecutionPolicy policy) =>
        new(policy, [.. Themes], [.. ScoreWeights], _boxesByType, _rankTiersByType);

    public WeekTargetThemeRule Theme(uint typeId) =>
        _themesById.TryGetValue(typeId, out var theme)
            ? theme
            : throw new InvalidDataException($"Unknown WeekTarget theme type {typeId}.");

    public bool TryGetTheme(uint typeId, out WeekTargetThemeRule theme) =>
        _themesById.TryGetValue(typeId, out theme!);

    public WeekTargetScoreWeight ScoreWeightForQuality(uint quality)
    {
        var clamped = Math.Clamp(quality, 1u, 8u);
        return _weightsByQuality[clamped];
    }

    public IReadOnlyList<WeekTargetBoxRule> Boxes(uint typeId) =>
        _boxesByType.TryGetValue(typeId, out var boxes)
            ? boxes
            : throw new InvalidDataException($"Unknown WeekTarget box group {typeId}.");

    public IReadOnlyList<WeekTargetRankTierRule> RankTiers(uint typeId) =>
        _rankTiersByType.TryGetValue(typeId, out var tiers)
            ? tiers
            : throw new InvalidDataException($"Unknown WeekTarget rank reward group {typeId}.");

    public WeekTargetRankTierRule? FindRankTier(uint typeId, uint rank)
    {
        if (rank == 0 || !_rankTiersByType.TryGetValue(typeId, out var tiers)) return null;
        foreach (var tier in tiers)
        {
            if (rank >= tier.MinRank && rank <= tier.MaxRank)
                return tier;
        }
        return null;
    }

    public long CycleDurationMs => checked((long)Policy.RotationDaysPerTheme * MillisecondsPerDay);

    public WeekTargetWindow ResolveWindow(DateTimeOffset now)
    {
        var nowMs = now.ToUnixTimeMilliseconds();
        if (nowMs <= 0)
            throw new InvalidDataException("WeekTarget window resolution requires a positive timestamp.");
        var cycleMs = CycleDurationMs;
        var cycleIndex = FloorDiv(checked(nowMs - AnchorAtMs), cycleMs);
        return WindowForCycle(cycleIndex);
    }

    public WeekTargetWindow WindowForCycle(long cycleIndex)
    {
        var cycleMs = CycleDurationMs;
        var startsAtMs = checked(AnchorAtMs + cycleIndex * cycleMs);
        var endsAtMs = checked(startsAtMs + cycleMs);
        if (startsAtMs <= 0 || endsAtMs <= startsAtMs)
            throw new InvalidDataException($"WeekTarget cycle {cycleIndex} produced non-positive timestamps.");
        var startLocal = DateTimeOffset.FromUnixTimeMilliseconds(startsAtMs).ToOffset(BusinessOffset);
        var windowId = checked((uint)(startLocal.Year * 10000 + startLocal.Month * 100 + startLocal.Day));
        var typeId = checked((uint)((((cycleIndex % ThemeCount) + ThemeCount) % ThemeCount) + 1));
        return new WeekTargetWindow(windowId, typeId, cycleIndex, checked((ulong)startsAtMs), checked((ulong)endsAtMs));
    }

    public bool TryResolveWindowById(uint windowId, out WeekTargetWindow window)
    {
        window = default!;
        var year = (int)(windowId / 10000);
        var month = (int)((windowId / 100) % 100);
        var day = (int)(windowId % 100);
        if (year < 2000 || year > 2100 || month is < 1 or > 12 || day is < 1 or > 31)
            return false;
        if (day > DateTime.DaysInMonth(year, month))
            return false;
        var start = new DateTimeOffset(year, month, day, 0, 0, 0, BusinessOffset);
        var delta = start.ToUnixTimeMilliseconds() - AnchorAtMs;
        var cycleMs = CycleDurationMs;
        if (delta % cycleMs != 0)
            return false;
        window = WindowForCycle(delta / cycleMs);
        return window.WindowId == windowId;
    }

    private static long FloorDiv(long numerator, long denominator)
    {
        var q = numerator / denominator;
        var r = numerator % denominator;
        if (r != 0 && (r < 0) != (denominator < 0))
            q--;
        return q;
    }

    private static WeekTargetCatalog LoadEmbedded()
    {
        var sourceBytes = ReadResource(SourceResourceName);
        var policyBytes = ReadResource(PolicyResourceName);
        return Parse(sourceBytes, policyBytes, requirePinnedPolicySha: true);
    }

    private static byte[] ReadResource(string logicalName)
    {
        using var stream = typeof(WeekTargetCatalog).Assembly.GetManifestResourceStream(logicalName)
            ?? throw new InvalidDataException($"Missing embedded WeekTarget resource: {logicalName}");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static WeekTargetCatalog Parse(byte[] sourceBytes, byte[] policyBytes, bool requirePinnedPolicySha)
    {
        var actualSourceSha = Convert.ToHexString(SHA256.HashData(sourceBytes));
        if (!actualSourceSha.Equals(SourceSha256, StringComparison.Ordinal))
            throw new InvalidDataException($"WeekTarget SourceRules.json SHA256 mismatch: expected {SourceSha256}, actual {actualSourceSha}.");

        var actualPolicySha = Convert.ToHexString(SHA256.HashData(policyBytes));
        if (requirePinnedPolicySha && !actualPolicySha.Equals(PolicySha256, StringComparison.Ordinal))
            throw new InvalidDataException($"WeekTarget ExecutionPolicy.json SHA256 mismatch: expected {PolicySha256}, actual {actualPolicySha}.");

        using var sourceDoc = JsonDocument.Parse(sourceBytes);
        var root = sourceDoc.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32() != 1 ||
            root.GetProperty("ruleVersion").GetString() != SourceRuleVersion ||
            root.GetProperty("activityDefinitionId").GetUInt32() != ActivityDefinitionId ||
            root.GetProperty("activityId").GetString() != ActivityId.ToString(CultureInfo.InvariantCulture) ||
            root.GetProperty("actionKindClaimWeekTargetBox").GetUInt32() != ClaimWeekTargetBoxAction)
            throw new InvalidDataException("WeekTarget SourceRules.json header differs from the pinned M11 contract.");

        var themes = root.GetProperty("themes").EnumerateArray().Select(row => new WeekTargetThemeRule(
            row.GetProperty("BaseID").GetUInt32(),
            row.GetProperty("Name").GetString() ?? throw new InvalidDataException("Theme Name missing."),
            row.GetProperty("rankTips").GetString() ?? "",
            row.GetProperty("Tips").GetString() ?? "",
            row.GetProperty("VIPGrade").GetUInt32(),
            row.GetProperty("Helpid").GetUInt32(),
            row.GetProperty("buylevel").GetUInt32(),
            row.GetProperty("RankID").GetUInt32(),
            row.GetProperty("Uititle").GetString() ?? "",
            row.GetProperty("UIName").GetString() ?? "",
            row.GetProperty("titileStr").GetString() ?? "",
            row.GetProperty("shangbangTips").GetString() ?? "")).OrderBy(t => t.TypeId).ToArray();

        if (themes.Length != ThemeCount || !themes.Select(t => t.TypeId).SequenceEqual([1u, 2u, 3u, 4u, 5u, 6u, 7u]))
            throw new InvalidDataException("WeekTarget SourceRules.json must define exactly themes 1..7.");

        var weights = root.GetProperty("scoreWeights").EnumerateArray().Select(row => new WeekTargetScoreWeight(
            row.GetProperty("buylevel").GetUInt32(),
            row.GetProperty("Strengthen").GetUInt64(),
            row.GetProperty("jinglian").GetUInt64(),
            row.GetProperty("RisingStar").GetUInt64(),
            row.GetProperty("Cuilian").GetUInt64(),
            row.GetProperty("Artifactqianghua").GetUInt64(),
            row.GetProperty("Artifactjinjie").GetUInt64(),
            row.GetProperty("Artifacttianfu").GetUInt64(),
            row.GetProperty("Artifactjuexing").GetUInt64(),
            row.GetProperty("GodBoneqianghua").GetUInt64(),
            row.GetProperty("GodBonejinglian").GetUInt64(),
            row.GetProperty("GodBonefuling").GetUInt64(),
            row.GetProperty("Leadshenmai").GetUInt64(),
            row.GetProperty("Leadtupo").GetUInt64(),
            row.GetProperty("Leadshenci").GetUInt64(),
            row.GetProperty("Leadhunge").GetUInt64(),
            row.GetProperty("Leadtianqi").GetUInt64())).OrderBy(w => w.QualityLevel).ToArray();

        if (weights.Length != 8 || !weights.Select(w => w.QualityLevel).SequenceEqual([1u, 2u, 3u, 4u, 5u, 6u, 7u, 8u]))
            throw new InvalidDataException("WeekTarget SourceRules.json must define scoreWeights for quality levels 1..8.");

        var boxesByType = new Dictionary<uint, WeekTargetBoxRule[]>(ThemeCount);
        foreach (var prop in root.GetProperty("guaranteeBoxesByType").EnumerateObject())
        {
            var typeId = uint.Parse(prop.Name, NumberStyles.None, CultureInfo.InvariantCulture);
            var boxes = prop.Value.EnumerateArray().Select(row => new WeekTargetBoxRule(
                row.GetProperty("boxIndex").GetUInt32(),
                row.GetProperty("DrawConditon").GetUInt64(),
                ParseRewards(row.GetProperty("Reward")))).OrderBy(b => b.BoxId).ToArray();
            if (boxes.Length != BoxesPerTheme || !boxes.Select(b => b.BoxId).SequenceEqual([1u, 2u, 3u]))
                throw new InvalidDataException($"WeekTarget theme {typeId} must define exactly 3 guarantee boxes.");
            ulong prev = 0;
            foreach (var box in boxes)
            {
                if (box.Threshold == 0 || box.Threshold < prev || box.Rewards.Length == 0)
                    throw new InvalidDataException($"WeekTarget theme {typeId} box {box.BoxId} has invalid threshold or empty rewards.");
                prev = box.Threshold;
            }
            boxesByType.Add(typeId, boxes);
        }
        if (boxesByType.Count != ThemeCount)
            throw new InvalidDataException("WeekTarget SourceRules.json must define guarantee boxes for all 7 themes.");

        var rankTiersByType = new Dictionary<uint, WeekTargetRankTierRule[]>(ThemeCount);
        foreach (var prop in root.GetProperty("rankRewardsByType").EnumerateObject())
        {
            var typeId = uint.Parse(prop.Name, NumberStyles.None, CultureInfo.InvariantCulture);
            var tiers = prop.Value.EnumerateArray().Select(row => new WeekTargetRankTierRule(
                row.GetProperty("tierIndex").GetUInt32(),
                row.GetProperty("minlevel").GetUInt32(),
                row.GetProperty("maxlevel").GetUInt32(),
                ParseRewards(row.GetProperty("Reward")))).OrderBy(t => t.TierId).ToArray();
            if (tiers.Length != RankTiersPerTheme)
                throw new InvalidDataException($"WeekTarget theme {typeId} must define exactly {RankTiersPerTheme} rank reward tiers.");
            uint expectedMin = 1;
            foreach (var tier in tiers)
            {
                if (tier.MinRank != expectedMin || tier.MaxRank < tier.MinRank || tier.Rewards.Length == 0)
                    throw new InvalidDataException($"WeekTarget theme {typeId} rank tier {tier.TierId} has non-contiguous ranks or empty rewards.");
                expectedMin = tier.MaxRank + 1;
            }
            rankTiersByType.Add(typeId, tiers);
        }
        if (rankTiersByType.Count != ThemeCount)
            throw new InvalidDataException("WeekTarget SourceRules.json must define rank rewards for all 7 themes.");

        var policy = ParsePolicy(policyBytes);
        return new WeekTargetCatalog(policy, themes, weights, boxesByType, rankTiersByType);
    }

    private static WeekTargetRewardRule[] ParseRewards(JsonElement array)
    {
        var result = new List<WeekTargetRewardRule>();
        foreach (var row in array.EnumerateArray())
        {
            var rewardType = row.GetProperty("enctype").GetUInt32();
            var definitionId = row.GetProperty("id").GetUInt32();
            var quantity = row.GetProperty("num").GetUInt64();
            if (rewardType == 0 || quantity == 0)
                throw new InvalidDataException($"WeekTarget reward ({rewardType}/{definitionId}/{quantity}) is invalid.");
            if (rewardType == 4 && definitionId == 0)
                throw new InvalidDataException("WeekTarget item reward requires a non-zero item definition ID.");
            if (rewardType != 4 && (AcquisitionRewards.WalletCurrencyId(rewardType) == 0 || MailService.CurrencyDisplayDefinitionId(rewardType) == 0))
                throw new InvalidDataException($"WeekTarget currency rewardType {rewardType} lacks wallet or mail display mapping.");
            result.Add(new WeekTargetRewardRule(rewardType, definitionId, quantity));
        }
        return [.. result];
    }

    private static WeekTargetExecutionPolicy ParsePolicy(byte[] policyBytes)
    {
        using var doc = JsonDocument.Parse(policyBytes);
        var root = doc.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32() != 1)
            throw new InvalidDataException("WeekTarget ExecutionPolicy.json schemaVersion must be 1.");
        var scopeText = root.GetProperty("scope").GetString() ?? "";
        var scope = scopeText switch
        {
            "SameZone" => WeekTargetScope.SameZone,
            "CrossZone" => WeekTargetScope.CrossZone,
            _ => throw new InvalidDataException($"Unsupported WeekTarget execution scope: {scopeText}")
        };
        var mail = root.GetProperty("settlementMail");
        var inspect = root.GetProperty("formationInspection");
        var policy = new WeekTargetExecutionPolicy(
            root.GetProperty("policyVersion").GetString() ?? "",
            scope,
            root.GetProperty("minimumVipLevel").GetUInt32(),
            root.GetProperty("originalVipGradeReference").GetUInt32(),
            root.GetProperty("rotationDaysPerTheme").GetUInt32(),
            mail.GetProperty("enabled").GetBoolean(),
            mail.GetProperty("permanentMailRetention").GetBoolean(),
            mail.GetProperty("idempotentPerWindowAndPlayer").GetBoolean(),
            mail.GetProperty("freezeRankingSnapshotInCrossWorldStore").GetBoolean(),
            inspect.GetProperty("commandId").GetUInt32(),
            inspect.GetProperty("includeZoneId").GetBoolean());
        ValidatePolicy(policy);
        return policy;
    }

    private static void ValidatePolicy(WeekTargetExecutionPolicy policy)
    {
        if (string.IsNullOrWhiteSpace(policy.PolicyVersion) ||
            policy.Scope is not (WeekTargetScope.SameZone or WeekTargetScope.CrossZone) ||
            policy.RotationDaysPerTheme is < 1 or > 30 ||
            policy.FormationInspectionCommandId != 253u ||
            !policy.IncludeZoneId ||
            !policy.PermanentMailRetention ||
            !policy.IdempotentPerWindowAndPlayer)
            throw new InvalidDataException("WeekTarget ExecutionPolicy violates required runtime constraints.");
    }
}
