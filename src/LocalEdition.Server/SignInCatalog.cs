using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed record SignInReward(uint RewardType, uint DefinitionId, ulong Quantity, uint CurrencyId)
{
    public ResourceRewardSummary Summary(ulong multiplier = 1) => new()
        { RewardType = RewardType, DefinitionId = DefinitionId, Quantity = checked(Quantity * multiplier) };
    public ActivityConfiguredReward Configured() => new()
    {
        Kind = RewardType == 4 ? ActivityConfiguredReward.Types.Kind.Item : ActivityConfiguredReward.Types.Kind.Currency,
        RewardType = RewardType, DefinitionId = RewardType == 4 ? DefinitionId : CurrencyId, Quantity = Quantity
    };
}
public sealed record SignInDay(uint Day, uint VipDoubleLevel, IReadOnlyList<SignInReward> NormalRewards, IReadOnlyList<SignInReward> PremiumRewards);
public sealed record SignInRewardGroup(uint RewardSet, IReadOnlyList<SignInDay> Days);
public sealed record SignInRoulettePreview(uint MinimumLevel, uint MaximumLevel, IReadOnlyList<SignInReward> Entries);

public sealed class SignInCatalog
{
    public const string Version = "banxia-cumulative-signin-v1";
    public const string ManifestSha256 = "C65D7C53CB0DEC0A6844CA716B17815430958934F4AC8CDF4212AB3C76C74FF8";
    public IReadOnlyList<SignInRewardGroup> Groups { get; }
    public IReadOnlyList<SignInRoulettePreview> RoulettePreviews { get; }

    public SignInCatalog(string catalogRoot)
    {
        var root = Path.Combine(Path.GetFullPath(catalogRoot), "banxia-signin");
        using var manifest = JsonDocument.Parse(ReadVerified(root, "manifest.json", ManifestSha256));
        var outputs = manifest.RootElement.GetProperty("outputs");
        using var rules = JsonDocument.Parse(ReadVerified(root, "SignInRules.json", outputs.GetProperty("SignInRules.json").GetString()!));
        ReadVerified(root, "source-audit.json", outputs.GetProperty("source-audit.json").GetString()!);
        Groups = rules.RootElement.GetProperty("groups").EnumerateArray().Select(group => new SignInRewardGroup(
            group.GetProperty("rewardSet").GetUInt32(), group.GetProperty("days").EnumerateArray().Select(day => new SignInDay(
                day.GetProperty("day").GetUInt32(), day.GetProperty("vipDoubleLevel").GetUInt32(),
                Rewards(day.GetProperty("normalRewards")), Rewards(day.GetProperty("premiumRewards")))).ToArray())).ToArray();
        RoulettePreviews = rules.RootElement.GetProperty("roulettePreviews").EnumerateArray().Select(row => new SignInRoulettePreview(
            row.GetProperty("minimumLevel").GetUInt32(), row.GetProperty("maximumLevel").GetUInt32(), Rewards(row.GetProperty("entries")))).ToArray();
    }

    public static void ValidateOperationSource(OperationRecord operation)
    {
        if (operation.SignInRuleVersion is null && operation.SignInSourceSha256 is null) return;
        if (operation.SignInRuleVersion != Version || operation.SignInSourceSha256 != ManifestSha256)
            throw new InvalidDataException("Sign-in operation has an unknown or incomplete source receipt.");
    }

    private static SignInReward[] Rewards(JsonElement values) => values.EnumerateArray().Select(row => new SignInReward(
        row.GetProperty("rewardType").GetUInt32(), row.GetProperty("definitionId").GetUInt32(),
        row.GetProperty("quantity").GetUInt64(), row.GetProperty("currencyId").GetUInt32())).ToArray();

    private static byte[] ReadVerified(string root, string name, string expectedSha256)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root, name));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Sign-in catalog {name} does not match the frozen {Version} source.");
        return bytes;
    }
}
