using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed record PrivilegeInvestmentCostSnapshot(uint RewardType, uint DefinitionId, ulong Quantity);
public sealed record PrivilegeInvestmentAccountState(string SourceSha256, long OpeningAtMs, List<PrivilegeInvestmentTierState> Tiers);
public sealed record PrivilegeInvestmentTierState(uint TierId, long ActivatedAtMs, uint Multiplier, List<uint> ClaimedDays);
public sealed record PrivilegeInvestmentTransaction(string SourceSha256, long OpeningAtMs, byte[] BeforeAccount,
    ulong GuildNextSequence, ulong EconomyNextSequence, ulong ResearchNextSequence, ulong DungeonNextSequence,
    ulong ChapterNextSequence, ulong TreasureNextSequence, ulong BossNextSequence, ulong BossRewardNextSequence, ulong WarNextSequence,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] PrivilegeInvestmentCostSnapshot? Tier1Cost = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] PrivilegeInvestmentCostSnapshot? Tier2Cost = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AllowCycleReset = false);
