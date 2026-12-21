using System.Text.Json;
using System.Security.Cryptography;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed class GuildCatalog
{
    public const string SourceSha256 = "5761A0F2849593599AE5A84ABB4B091D1F64ED7822E6D70545243DE757BF88B1";
    public const string SubsetSha256 = "C77B0547313428D79B3AE10E3BE2DFC8A70662F80AF13008DEFEF224063C127D";
    private static readonly Lazy<IReadOnlyDictionary<uint, string>> ResearchNames = new(() =>
    {
        var cat = new GuildCatalog();
        return cat.Source.GetProperty("research").EnumerateArray()
            .ToDictionary(s => U(s, "skill_id"), s => s.GetProperty("name").GetString() ?? string.Empty);
    });
    public static string ResearchName(uint skillId) => ResearchNames.Value.GetValueOrDefault(skillId, string.Empty);
    public JsonElement Source { get; }
    public GuildBaseRules BaseRules { get; }
    public GuildCatalog()
    {
        using var stream = typeof(GuildCatalog).Assembly.GetManifestResourceStream("Guild.source.json")
            ?? throw new InvalidDataException("Missing original Huanghun guild source catalog.");
        using var buffer = new MemoryStream(); stream.CopyTo(buffer); var bytes = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != SubsetSha256) throw new InvalidDataException("Embedded guild rules differ from their frozen original-source subset.");
        using var document = JsonDocument.Parse(bytes); Source = document.RootElement.Clone();
        if (Source.GetProperty("schema").GetString() != "guild-readonly-source-v1" || Source.GetProperty("sourceSha256").GetString() != SourceSha256 ||
            Source.GetProperty("levels").GetArrayLength() != 10 || Source.GetProperty("flip").GetArrayLength() != 10 ||
            Source.GetProperty("milestones").GetArrayLength() != 5 || Source.GetProperty("research").GetArrayLength() != 10)
            throw new InvalidDataException("The paired-source guild configuration is incomplete or identifies another APK.");
        BaseRules = new() { CreateDiamondCost = 500, RenameDiamondCost = 200, RenameCooldownSeconds = 2592000,
            ImpeachDiamondCost = 200, DeputyImpeachInactivitySeconds = 432000, MemberImpeachInactivitySeconds = 604800, UnlockPlayerLevel = 38 };
        BaseRules.Levels.Add(Source.GetProperty("levels").EnumerateArray().Select(row => new GuildLevelRule
            { Level = U(row, "defineid"), MaximumExperience = row.GetProperty("maxexp").GetUInt64(), MemberCapacity = U(row, "members") }));
        foreach (var level in Enumerable.Range(1, 10)) _ = FlipRules((uint)level);
    }

    public GuildFlipRules FlipRules(uint level)
    {
        var row = Source.GetProperty("flip").EnumerateArray().Single(row => U(row, "FactionLevel") == level);
        var result = new GuildFlipRules { FreeDeals = U(row, "FreeDeal"),
            ReplacementBoundary = "翻牌、贡献、里程碑及研究尚未开放；当前仅查看原始规则。" };
        var costs = Source.GetProperty("changeCosts");
        for (var index = 1; index <= 49; index++)
        {
            var cost = costs.GetProperty(index.ToString(System.Globalization.CultureInfo.InvariantCulture)).GetProperty("Cost");
            result.ChangeDiamondCosts.Add(cost.GetArrayLength() == 0 ? 0 : cost[0].GetProperty("Count").GetUInt64());
        }
        foreach (var pool in row.GetProperty("RewardPool").EnumerateObject().OrderBy(pool => uint.Parse(pool.Name)))
        {
            var value = new GuildFlipRewardPool { RewardCardCount = uint.Parse(pool.Name) };
            value.Rewards.Add(pool.Value.EnumerateArray().Select(Reward)); result.RewardPools.Add(value);
        }
        foreach (var milestone in Source.GetProperty("milestones").EnumerateArray())
        {
            var value = new GuildFlipMilestone { MilestoneId = U(milestone, "defineid"), RequiredRewardCards = U(milestone, "integral"), DiamondCost = milestone.GetProperty("diamond").GetUInt64() };
            value.Rewards.Add(milestone.GetProperty("reward").EnumerateArray().Select(Reward)); result.Milestones.Add(value);
        }
        if (!result.RewardPools.Select(pool => pool.RewardCardCount).SequenceEqual(Enumerable.Range(0, 7).Select(value => (uint)value)))
            throw new InvalidDataException("Original guild flip source must retain all seven reward pools, including zero lucky cards.");
        return result;
    }

    public object[] Research() => Source.GetProperty("research").EnumerateArray().SelectMany(skill => skill.GetProperty("levels").EnumerateArray().Select(level => (object)new
    {
        research_id = U(skill, "skill_id"), name = skill.GetProperty("name").GetString(), level = U(level, "level"), icon = U(skill, "icon"),
        side_color = U(skill, "side_color"), learnable = skill.GetProperty("learnable").GetBoolean(),
        attribute_description = level.GetProperty("attribute_description").GetString(), minimum_guild_level = U(level, "minimum_guild_level"),
        guild_funds_cost = level.GetProperty("research_experience_cost").GetUInt64(), learn_contribution_cost = level.GetProperty("learn_contribution_cost").GetUInt64()
    })).ToArray();
    private static uint U(JsonElement row, string name) => row.GetProperty(name).GetUInt32();
    private static ResourceRewardSummary Reward(JsonElement row) => new() { RewardType = U(row, "RewardType"), DefinitionId = U(row, "DefineID"), Quantity = row.GetProperty("Count").GetUInt64() };
}
