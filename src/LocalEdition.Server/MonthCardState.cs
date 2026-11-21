namespace LocalEdition.Server;

public sealed record MonthCardAccountState(long ActivatedAtMs,long ExpiresAtMs,uint LastClaimDay);
public sealed record MonthCardTransaction(string SourceSha256,byte[] BeforeAccount,byte[] Request,
    ulong GuildNextSequence,ulong EconomyNextSequence,ulong ResearchNextSequence,ulong DungeonNextSequence,
    ulong ChapterNextSequence,ulong TreasureNextSequence,ulong BossNextSequence,ulong BossRewardNextSequence,ulong WarNextSequence);

