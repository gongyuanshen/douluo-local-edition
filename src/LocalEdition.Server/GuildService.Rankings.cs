using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Guild.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GuildService
{
    private readonly Lazy<GuildDungeonCatalog> rankingDungeonCatalog = new(() => new(catalogRoot));

    private GuildFeatureJsonResponse Rankings(SaveData data, GuildWorldState state, GuildExpectation expected, GuildFeatureViewKind kind)
    {
        var now = clock.GetUtcNow();
        var guilds = Ordered(state).ToArray();
        var history = guilds.Length > 1 && data.GuildResearch is not null ? new ResearchHistory(data) : null;
        var dungeon = data.GuildDungeon;
        var first = dungeon is null ? null : rankingDungeonCatalog.Value.Chapter(1);
        var rows = guilds.Select(guild =>
        {
            var summary = Summary(data, guild, 0, history);
            var chapter = first is not null && summary.Level >= first.MinimumGuildLevel
                ? rankingDungeonCatalog.Value.Chapter(dungeon!.Guilds.GetValueOrDefault(guild.GuildId)?.HighestChapter ?? first.Id)
                : null;
            return (Summary: summary, Chapter: chapter);
        });
        // Stable ordering keeps the directory's guild-ID order when progression is tied.
        var rankings = rows.OrderByDescending(row => kind == GuildFeatureViewKind.LevelRanking ? row.Summary.Level : row.Chapter?.Id ?? 0)
            .Select((row, index) => new
            {
                rank = index + 1,
                guild_id = row.Summary.GuildId.ToString(CultureInfo.InvariantCulture),
                guild_name = row.Summary.Name,
                leader_name = row.Summary.LeaderName,
                leader_title_id = TitleService.RankingTitleId(data, Account(data, row.Summary.LeaderPlayerId), now),
                member_count = row.Summary.MemberCount,
                level = row.Summary.Level,
                icon = checked(row.Summary.Icon.EmblemId * 100 + row.Summary.Icon.BorderId),
                dungeon_checkpoint_id = row.Chapter?.Id ?? 0,
                dungeon_name = row.Chapter?.Name ?? string.Empty
            }).ToArray();
        var result = new GuildFeatureJsonResponse { JsonPayload = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new { rankings })) };
        return GuildProtocol.Bind(result, expected);
    }
}
