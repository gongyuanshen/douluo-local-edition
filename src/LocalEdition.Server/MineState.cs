using System.Text.Json;

namespace LocalEdition.Server;

public enum MineMapKind { Normal, High }
public enum MineMeterKind { NormalDig, NormalBattle, HighDig, HighBattle }
public enum MineCellKind { Rock, Monster, SilverBox, GoldBox, Exit, HighEntry }
public sealed record MineRange(int Min, int Max);
public sealed record MineReward(uint DefineId, uint RewardType, long Count);
public sealed record MineFormationBranch(uint FormationId, uint Image);
public sealed record MineContext(uint Id, int Band, int Floor, MineMapKind Kind,
    MineRange MonsterCount, MineRange SilverCount, MineRange GoldCount,
    IReadOnlyList<MineFormationBranch> FormationBranches,
    IReadOnlyList<IReadOnlyList<MineReward>> SilverRewards,
    IReadOnlyList<IReadOnlyList<MineReward>> GoldRewards,
    IReadOnlyList<IReadOnlyList<MineReward>> MonsterRewards,
    IReadOnlyList<MineReward> ExitRewards, JsonElement SourceRow)
{
    public int MaximumOccupiedCells => MonsterCount.Max + SilverCount.Max + GoldCount.Max + (Kind == MineMapKind.Normal ? 2 : 1);
}
public sealed record MineFormation(uint Id, IReadOnlyList<uint> MonsterIds, JsonElement SourceRow);
public sealed record MineMonster(uint Id, IReadOnlyList<uint> SkillIds, uint FusionIdentityId,
    IReadOnlyList<uint> FusionPartnerIds, bool SuperCombinedEnabled, string BindingReason, JsonElement SourceRow);
public sealed record MineSkillBinding(uint Id, uint Tier, uint SourceLevel, string SourceDescription,
    string SourceDescriptionSha256, string CompilerInput, string CompilerInputSha256);
public sealed record MinePriceTier(int Id, IReadOnlyDictionary<MineMeterKind, MineRange> Ranges,
    IReadOnlyDictionary<MineMeterKind, long> Prices, JsonElement SourceRow);
public sealed record MineStoreOffer(MineMapKind Kind, uint Id, uint ItemId, uint ItemType, long Quantity,
    int RequiredFloor, int RequiredLevel, long WeeklyLimit, long TotalLimit,
    IReadOnlyList<MineReward> Costs, JsonElement SourceRow);
public sealed record MineRankReward(int SourceOrder, int StartRank, int EndRank,
    IReadOnlyDictionary<int, IReadOnlyList<MineReward>> BandRewards, JsonElement SourceRow);

// Caller supplies the saved generation or an explicit new32-byte CSPRNG seed; no RNG or clock is read here.
public sealed record MineMapRequest(string AccountId, string WeekId, string GenerationId,
    int Band, int Floor, MineMapKind Kind, byte[] Seed);
public sealed record MineCell(int Position, MineCellKind Kind, uint FormationId, uint Image,
    int RewardBranch, IReadOnlyList<MineReward> Rewards, bool Revealed, bool Used, bool Dead, bool RewardClaimed);
public sealed record MineMapState(MineMapRequest Identity, string SourceSha256, IReadOnlyList<MineCell> Cells);
public sealed record MineVisibleCell(int Position, MineCellKind Kind, uint Image, bool Revealed, bool Blocked, bool Used, bool Dead);

public sealed record MineMeterState(long Balance, long Work, long SettledAtMs);
// Exact half-open real-time segment [FromMs,ToMs); both cap and actual title reduction are mandatory.
public sealed record MineMeterSegment(long FromMs, long ToMs, int Cap, decimal CooldownReduction);
public sealed record MinePurchaseQuote(int Quantity, long TotalDiamonds);
