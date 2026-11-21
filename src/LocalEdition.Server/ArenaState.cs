using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed record ArenaSeat(bool Robot, ulong Identity);
public sealed class ArenaWorldState
{
    public required string RuleVersion
    {
        get; set;
    }
    public required string SourceSha256
    {
        get; set;
    }
    public long ActivatedAtMs
    {
        get; set;
    }
    public long ObservedAtMs
    {
        get; set;
    }
    public long NextSettlementAtMs
    {
        get; set;
    }
    public uint NextRank
    {
        get; set;
    }
    public ulong NextBattleSequence
    {
        get; set;
    }
    public ulong NextPurchaseSequence { get; set; }
    public required Dictionary<uint, ArenaSeat> Ranks
    {
        get; set;
    }
    public required List<ArenaDailySettlement> Settlements
    {
        get; set;
    }
}
public sealed class ArenaEnrollment
{
    public required byte[] InitialShop { get; set; }
    public ulong LastPurchaseSequence { get; set; }
    public uint InitialRank
    {
        get; set;
    }
    public uint Rank
    {
        get; set;
    }
    public uint HighestRank
    {
        get; set;
    }
    public long EnrolledAtMs
    {
        get; set;
    }
    public long LastBattleAtMs
    {
        get; set;
    }
    public required Dictionary<uint, ArenaSeat> Candidates
    {
        get; set;
    }
    public Dictionary<uint, ArenaSeat> RankingCandidates { get; set; } = [];
}
public sealed record ArenaDailyAward(ulong AccountId, uint Rank, ulong MailId, byte[] AttachmentsSha256);
public sealed record ArenaDailySettlement(long CutoffMs, string RuleVersion, string SourceSha256, ArenaDailyAward[] Awards);
public sealed record ArenaRandomDraw(uint Run, string Kind, int UpperBound, int Value);
public sealed record ArenaRankTransition(ulong Sequence, uint Before, uint After, uint HighestBefore, uint HighestAfter);
public sealed record ArenaBattleEvidence(uint Run, ulong BattleId, ulong Sequence, uint PlayerLevel, uint TargetLevel,
    byte[] FrozenScript, string ScriptSha256, DungeonBattleActorSnapshot[] Actors, ArenaRandomDraw[] BattleDraws,
    ArenaRankTransition Rank);
public sealed class ArenaReceipt
{
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<ulong,SoulCoreBattleRoleInputs>? RoleInputs {get;set;}
    public required ushort Command
    {
        get; set;
    }
    public required ulong AccountId
    {
        get; set;
    }
    public required byte[] Request
    {
        get; set;
    }
    public required byte[] Response
    {
        get; set;
    }
    public required long AtMs
    {
        get; set;
    }
    public ulong RankSequenceBefore
    {
        get; set;
    }
    public ulong PurchaseSequence { get; set; }
    public required AccountRecord BeforeAccount
    {
        get; set;
    }
    public AccountRecord? BeforeTarget
    {
        get; set;
    }
    public ArenaSeat? Target
    {
        get; set;
    }
    public uint TargetRank
    {
        get; set;
    }
    public required byte[] AfterWorld
    {
        get; set;
    }
    public required byte[] AfterPartnerState
    {
        get; set;
    }
    public required AccountRecord AfterAccount
    {
        get; set;
    }
    public required ArenaRandomDraw[] RandomDraws
    {
        get; set;
    }
    public required ArenaBattleEvidence[] Battles
    {
        get; set;
    }
    public uint EnergyItems
    {
        get; set;
    }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public uint? FestivalWindowId { get; set; }
}
