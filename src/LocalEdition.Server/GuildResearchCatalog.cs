using System.Text.Json;

namespace LocalEdition.Server;

public sealed record GuildResearchRule(uint Id, uint Level, bool Learnable, uint MinimumGuildLevel,
    ulong ResearchCost, ulong LearnCost, IReadOnlyDictionary<string, decimal> Attributes);

public sealed class GuildResearchCatalog
{
    public const string Version = "local-guild-research-v1";
    public const string SourceSha256 = "55C3AE542DFCB9B27A1AD9B79873D3A9F194A80583A5C958A835579CADA6E608";
    private static readonly Lazy<GuildResearchCatalog> Instance = new(() => new());
    public static GuildResearchCatalog Shared => Instance.Value;
    public IReadOnlyList<GuildResearchRule> Rows { get; }
    private readonly IReadOnlyDictionary<(uint, uint), GuildResearchRule> rows;
    public GuildResearchCatalog()
    {
        var source = new GuildCatalog();
        Rows = source.Source.GetProperty("research").EnumerateArray().SelectMany(skill =>
            skill.GetProperty("levels").EnumerateArray().Select(level => new GuildResearchRule(
                skill.GetProperty("skill_id").GetUInt32(), level.GetProperty("level").GetUInt32(),
                skill.GetProperty("learnable").GetBoolean(), level.GetProperty("minimum_guild_level").GetUInt32(),
                level.GetProperty("research_experience_cost").GetUInt64(), level.GetProperty("learn_contribution_cost").GetUInt64(),
                level.GetProperty("attributes").EnumerateObject().ToDictionary(row => row.Name, row => row.Value.GetDecimal())))).ToArray();
        rows = Rows.ToDictionary(row => (row.Id, row.Level));
        if (Rows.Count != 868 || Rows.Any(row => row.Id is < 1 or > 10 || row.Level == 0 || row.ResearchCost == 0 ||
                row.MinimumGuildLevel is < 4 or > 10 || row.Learnable != (row.Id != 10) || row.Learnable && row.LearnCost == 0 ||
                row.Attributes.Count != 1 || row.Attributes.Values.Single() <= 0) ||
            !Rows.GroupBy(row => row.Id).OrderBy(group => group.Key).Select(group => group.Count()).SequenceEqual(new[] { 200,200,200,200,10,10,10,10,20,8 }))
            throw new InvalidDataException("Paired Banxia-priority guild research must preserve all original868 levels and exact nonzero costs/attributes.");
    }
    public GuildResearchRule Row(uint skill, uint level) => rows.TryGetValue((skill, level), out var row) ? row
        : throw new InvalidDataException($"Guild research {skill}/{level} has no original paired source row.");
    public bool Has(uint skill, uint level) => rows.ContainsKey((skill, level));
}
