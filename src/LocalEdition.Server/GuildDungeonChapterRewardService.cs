namespace LocalEdition.Server;

public sealed partial class GuildDungeonChapterRewardService
{
    // The caller validates the protected dungeon/source receipts before reading this historical prefix.
    public static IReadOnlySet<uint> CompletedChapters(SaveData data, ulong guildId, ulong dungeonBound, ulong? economyBound = null, ulong? researchBound = null) =>
        data.Operations.Values.Where(GuildDungeonService.IsReceipt).Select(operation => operation.GuildDungeonReceipt!)
            .Where(receipt => receipt.Sequence < dungeonBound && receipt.Command == 235 && receipt.Expected.GuildId == guildId &&
                receipt.AfterHp.All(hp => hp == 0) && (economyBound is null || receipt.EconomyNextSequence <= economyBound) &&
                (researchBound is null || receipt.ResearchNextSequence <= researchBound))
            .GroupBy(receipt => (receipt.BusinessDay, receipt.Chapter))
            .Where(group => group.Count() == 4 && group.Select(receipt => receipt.Group).ToHashSet().SetEquals([1u, 2u, 3u, 4u]))
            .Select(group => group.Key.Chapter).ToHashSet();
}
