using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed record ForbiddenAssistRewardRule(uint RewardType, uint DefinitionId, ulong Quantity);

public sealed class ForbiddenAssistConfig
{
    public const string Version = "forbidden-assist-rules-v1";
    public const string DefaultSourceSha256 = "082B62D6CCE3FB1E8579F9BE8921790A3C2410A7BF9CEC45DA89A28165857EE1";
    public const uint MaxDailyAssistLimit = 50;
    private static readonly uint[] ForbiddenItemIds = [40664, 40685, 40687, 50042, 40736];

    public string RuleVersion { get; }
    public string SourceSha256 { get; }
    public uint DailyAssistLimit { get; }
    public uint AssistEventId { get; }
    public ForbiddenAssistRewardRule OwnerReward { get; }
    public ForbiddenAssistRewardRule HelperReward { get; }

    public ForbiddenAssistConfig(
        string ruleVersion,
        string sourceSha256,
        uint dailyAssistLimit,
        uint assistEventId,
        ForbiddenAssistRewardRule ownerReward,
        ForbiddenAssistRewardRule helperReward)
    {
        if (ruleVersion != Version)
            throw new InvalidDataException($"Unsupported forbidden assist rules version: {ruleVersion}");
        if (string.IsNullOrWhiteSpace(sourceSha256) || sourceSha256.Length != 64 || !sourceSha256.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Forbidden assist rules require a 64-hex SHA-256 identity.");
        if (dailyAssistLimit is < 1 or > MaxDailyAssistLimit)
            throw new InvalidDataException($"Forbidden daily assist limit must be between 1 and {MaxDailyAssistLimit}.");
        if (assistEventId == 0)
            throw new InvalidDataException("Forbidden assist event ID must be positive.");
        ValidateRewardRule(ownerReward, "ownerReward");
        ValidateRewardRule(helperReward, "helperReward");
        RuleVersion = ruleVersion;
        SourceSha256 = sourceSha256.ToUpperInvariant();
        DailyAssistLimit = dailyAssistLimit;
        AssistEventId = assistEventId;
        OwnerReward = ownerReward;
        HelperReward = helperReward;
    }

    public static ForbiddenAssistConfig LegacyDefault { get; } = new(
        Version,
        DefaultSourceSha256,
        5,
        2,
        new ForbiddenAssistRewardRule(8, 0, 2),
        new ForbiddenAssistRewardRule(95, 0, 2));

    public static ForbiddenAssistConfig Load(string catalogRoot)
    {
        var path = Path.Combine(catalogRoot, "forbidden-assist-rules-v1", "SourceRules.json");
        if (File.Exists(path))
            return Parse(File.ReadAllBytes(path), expectedSha256: null);
        using var stream = typeof(ForbiddenAssistConfig).Assembly.GetManifestResourceStream("ForbiddenAssist.source.json")
            ?? throw new FileNotFoundException("Missing forbidden assist rules file and embedded resource.", path);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return Parse(buffer.ToArray(), DefaultSourceSha256);
    }

    public static ForbiddenAssistConfig Parse(byte[] utf8Json, string? expectedSha256 = null)
    {
        var sha = Convert.ToHexString(SHA256.HashData(utf8Json));
        if (expectedSha256 is not null && !sha.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Forbidden assist SourceRules.json SHA-256 mismatch: expected {expectedSha256}, got {sha}.");
        using var doc = JsonDocument.Parse(utf8Json);
        var root = doc.RootElement;
        var version = root.GetProperty("version").GetString() ?? "";
        var dailyLimit = root.GetProperty("dailyAssistLimit").GetUInt32();
        var eventId = root.GetProperty("assistEventId").GetUInt32();
        var owner = ReadReward(root.GetProperty("ownerReward"));
        var helper = ReadReward(root.GetProperty("helperReward"));
        return new ForbiddenAssistConfig(version, sha, dailyLimit, eventId, owner, helper);
    }

    public static ForbiddenAssistConfig FromReceiptRule(ForbiddenAssistReceiptRule rule) => new(
        rule.Version,
        rule.SourceSha256,
        rule.DailyAssistLimit,
        rule.AssistEventId,
        new ForbiddenAssistRewardRule(rule.OwnerRewardType, rule.OwnerRewardDefinitionId, rule.OwnerRewardQuantity),
        new ForbiddenAssistRewardRule(rule.HelperRewardType, rule.HelperRewardDefinitionId, rule.HelperRewardQuantity));

    public ForbiddenAssistReceiptRule ToReceiptRule() => new(
        RuleVersion,
        SourceSha256,
        DailyAssistLimit,
        AssistEventId,
        OwnerReward.RewardType,
        OwnerReward.DefinitionId,
        OwnerReward.Quantity,
        HelperReward.RewardType,
        HelperReward.DefinitionId,
        HelperReward.Quantity);

    public ResourceRewardSummary OwnerRewardSummary() =>
        ForbiddenCatalog.Reward(OwnerReward.RewardType, OwnerReward.DefinitionId, OwnerReward.Quantity);

    public ResourceRewardSummary HelperRewardSummary() =>
        ForbiddenCatalog.Reward(HelperReward.RewardType, HelperReward.DefinitionId, HelperReward.Quantity);

    public void ValidateAgainst(AcquisitionRewards rewards) =>
        rewards.Validate([OwnerRewardSummary(), HelperRewardSummary()]);

    private static ForbiddenAssistRewardRule ReadReward(JsonElement element) => new(
        element.GetProperty("rewardType").GetUInt32(),
        element.GetProperty("definitionId").GetUInt32(),
        element.GetProperty("quantity").GetUInt64());

    private static void ValidateRewardRule(ForbiddenAssistRewardRule reward, string label)
    {
        if (reward is null || reward.Quantity is 0 or > uint.MaxValue)
            throw new InvalidDataException($"Forbidden assist {label} requires a positive uint32-compatible quantity.");
        if (reward.RewardType == 4)
        {
            if (reward.DefinitionId == 0 || ForbiddenItemIds.Contains(reward.DefinitionId))
                throw new InvalidDataException($"Forbidden assist {label} uses an invalid or excluded item ID {reward.DefinitionId}.");
        }
        else if (reward.RewardType is not (5 or 8 or 52 or 95) || reward.DefinitionId != 0)
        {
            throw new InvalidDataException($"Forbidden assist {label} uses unsupported reward type/id {reward.RewardType}/{reward.DefinitionId}.");
        }
    }
}
