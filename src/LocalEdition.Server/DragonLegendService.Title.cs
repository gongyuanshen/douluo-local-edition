using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed record DragonLegendTitleActivation(string Version, string ContractSha256, string SourceRowsSha256,
    string BeforeSaveSha256, ulong BeforeDragonSequence, string BeforeDragonSha256, long AtMs, string Signature);

public sealed record DragonLegendFighterTitle(string Version, DateOnly Week, ulong AccountId, uint Honor, int Rank,
    uint DefinitionId, uint DamageAddPpm, uint DamageReducePpm);

public sealed record DragonLegendTitleDefinition(uint Id, string Name, uint Color, uint MinimumHonor, int MaximumRank,
    uint DamageAddPpm, uint DamageReducePpm);

public static class DragonLegendTitleRules
{
    internal const string SourceRowsSha256 = "E382D33758133A1F99AE045725796F1B404A1464687CC2E5885695F91A9B3F34";

    private static readonly DragonLegendTitleDefinition[] Rows =
    [
        new(1000, "初学灵师", 1, 0, 0, 0, 0),
        new(1001, "终极斗神", 7, 4800, 10, 150000, 150000),
        new(1002, "足踏万骸", 6, 4000, 100, 120000, 120000),
        new(1003, "拳碎千魂", 5, 3000, 300, 100000, 100000),
        new(1004, "百胜武尊", 4, 3000, 0, 80000, 80000),
        new(1005, "十胜精英 ", 3, 1000, 0, 50000, 50000),
        new(1006, "战场老手", 2, 500, 0, 30000, 30000)
    ];

    public static DragonLegendTitleDefinition Resolve(uint honor, int rank)
    {
        foreach (var row in Rows.AsSpan(1))
            if (honor >= row.MinimumHonor && (row.MaximumRank == 0 || rank > 0 && rank <= row.MaximumRank))
                return row;
        return Rows[0];
    }

    internal static object[] ProjectedRows { get; } = Rows.Select(Project).ToArray();

    internal static object Project(DragonLegendTitleDefinition row) => new
    {
        definition_id = row.Id, name = row.Name, color = row.Color, required_honor = row.MinimumHonor,
        maximum_rank = row.MaximumRank, pvp_damage_add = row.DamageAddPpm / 1_000_000m,
        pvp_damage_reduce = row.DamageReducePpm / 1_000_000m
    };
}

public sealed partial class DragonLegendService
{
    public const string TitleVersion = "DL-title-v1";
    private const string TitleContractSha256 = "F37497E0D61B9169F10A021921BD1A1F29C9F66BD00E95F2682A1425C9A47ED0";

    internal static void ActivateTitles(SaveData data, string beforeSaveSha256, long at)
    {
        var dragon = RequireState(data);
        var activation = new DragonLegendTitleActivation(TitleVersion, TitleContractSha256, DragonLegendTitleRules.SourceRowsSha256,
            beforeSaveSha256, dragon.Sequence, DomainHash(dragon), at, "");
        data.DragonLegendTitleActivation = activation with { Signature = Convert.ToHexString(SignTitles(data, activation)) };
    }

    private static byte[] SignTitles(SaveData data, DragonLegendTitleActivation activation) => HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("DragonLegend title activation requires the paired authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(activation with { Signature = "" }));

    private static void ValidateTitleActivation(SaveData data, (ulong Sequence, long AtMs, string DomainSha256)? boundary)
    {
        var activation = data.DragonLegendTitleActivation;
        if (data.Accounts.Any(account => account.DragonLegendTitleRuleVersion !=
                (activation is not null && account.World is not null ? TitleVersion : null)))
            throw new InvalidDataException("DragonLegend title activation and account version markers disagree.");
        if (activation is null) return;
        if (data.DragonLegendWeekMail is not { } weekMail || activation.AtMs < weekMail.ActivatedAtMs ||
            activation.Version != TitleVersion || activation.ContractSha256 != TitleContractSha256 ||
            activation.SourceRowsSha256 != DragonLegendTitleRules.SourceRowsSha256 ||
            !Hex(activation.BeforeSaveSha256) || !Hex(activation.BeforeDragonSha256) || !Hex(activation.Signature) ||
            boundary is not { } original || original.Sequence != activation.BeforeDragonSequence ||
            original.AtMs > activation.AtMs || original.DomainSha256 != activation.BeforeDragonSha256 ||
            !CryptographicOperations.FixedTimeEquals(SignTitles(data, activation), Convert.FromHexString(activation.Signature)))
            throw new InvalidDataException("DragonLegend title activation has no exact signed DragonLegend prefix.");
    }

    private static Dictionary<ulong, DragonLegendRankEntry>? TitleRanks(SaveData data, DragonLegendWorldState state, DateTimeOffset now) =>
        data.DragonLegendTitleActivation is null ? null : CurrentRanks(data, state, now).ToDictionary(row => row.AccountId);

    private static DragonLegendRankEntry? TitleRank(Dictionary<ulong, DragonLegendRankEntry>? ranks, ulong id) =>
        ranks?.GetValueOrDefault(id, new(id, 0, 0));

    private static void AddTitles(Dictionary<string, object?> projection, DragonLegendRankEntry? rank)
    {
        if (rank is not { } self) return;
        projection.Add("title", DragonLegendTitleRules.Project(DragonLegendTitleRules.Resolve(self.Honor, self.Rank)));
        projection.Add("titles", DragonLegendTitleRules.ProjectedRows);
    }

    private static DragonLegendFighterTitle? FreezeTitle(Dictionary<ulong, DragonLegendRankEntry>? ranks, DateOnly week, ulong id)
    {
        if (TitleRank(ranks, id) is not { } member) return null;
        var title = DragonLegendTitleRules.Resolve(member.Honor, member.Rank);
        return new(TitleVersion, week, id, member.Honor, member.Rank, title.Id, title.DamageAddPpm, title.DamageReducePpm);
    }

    private static void ValidateBattleTitles(SaveData data, DragonLegendWorldState before, DragonLegendBattleFact battle)
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(battle.AtMs);
        var week = BusinessWeek(now);
        var ranks = data.DragonLegendTitleActivation is { } activation && battle.Sequence > activation.BeforeDragonSequence
            ? TitleRanks(data, before, now) : null;
        if (battle.First.Concat(battle.Second).Any(role => role.Bot is null
                ? role.Fighter.Title != FreezeTitle(ranks, week, role.Fighter.AccountId)
                : role.Fighter.Title is not null))
            throw new InvalidDataException($"DragonLegend match {battle.Id} title eligibility differs from the signed pre-match honor and rank.");
    }
}
