using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed class PeakArenaCrossState
{
    public Dictionary<uint, PeakArenaSeasonRecord> Seasons { get; set; } = [];
    public List<PeakArenaChampionEntry> Champions { get; set; } = [];
}

public sealed record PeakArenaChampionEntry(
    uint SeasonIndex,
    string SeasonId,
    ulong CrossPlayerId,
    uint ZoneId,
    string ZoneName,
    byte[] ArenaPlayerBytes,
    long CrownedAtMs);

public sealed class PeakArenaSeasonRecord
{
    public uint SeasonIndex { get; set; }
    public string SeasonId { get; set; } = "";
    public long CycleMondayMs { get; set; }
    public Dictionary<ulong, PeakArenaRegistrant> Registrants { get; set; } = [];
    public int CompletedAuditionRounds { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PeakArenaAuditionFight>? AuditionBattles { get; set; }
    public bool AuditionCutFinalized { get; set; }
    public ulong[] SeededCrossPlayerIds { get; set; } = [];
    public uint SeaSelectCutoff { get; set; }
    public List<PeakArenaMatchRecord> Matches { get; set; } = [];
    public HashSet<uint> SimulatedBattlePhases { get; set; } = [];
    public HashSet<uint> DailyEliminationSettledPhases { get; set; } = [];
    public ulong CheerPool { get; set; }
    public List<PeakArenaCheerEntry> Cheers { get; set; } = [];
    public HashSet<ulong> RankMailDeliveredPlayers { get; set; } = [];
    public HashSet<ulong> CheerDividendDeliveredPlayers { get; set; } = [];
    public HashSet<ulong> SettledCommandPlayers { get; set; } = [];
    public bool PodiumRecorded { get; set; }
    public bool SundayFinalSweepDone { get; set; }
}

public sealed record PeakArenaAuditionFight(
    int Round, ulong PlayerOneCrossId, ulong PlayerTwoCrossId,
    ulong BattleId, bool PlayerOneWon, string ScriptSha256);

public sealed class PeakArenaRegistrant
{
    public ulong CrossPlayerId { get; set; }
    public uint ZoneId { get; set; }
    public ulong RoleAccountId { get; set; }
    public string ZoneName { get; set; } = "";
    public long RegisteredAtMs { get; set; }
    public uint ArenaRankAtSignup { get; set; }
    public P3cParticipantSnapshot FrozenSnapshot { get; set; } = null!;
    public uint AuditionPoints { get; set; } = 1000u;
    public uint AuditionWins { get; set; }
    public List<ulong> AuditionOpponentHistory { get; set; } = [];
    public bool HadAuditionBye { get; set; }
    public uint FinalRankBand { get; set; } = 9999u; // 1,2,3,4,8,16,32,64, or 0 (audition participant >64)
}

public sealed class PeakArenaMatchRecord
{
    public string MatchId { get; set; } = "";
    public string Round { get; set; } = ""; // "64强", "32强", "16强", "8强", "4强", "季军赛", "决赛"
    public uint CheerPhase { get; set; }
    public uint BattlePhase { get; set; }
    public uint BracketIndex { get; set; }
    public ulong PlayerOneCrossId { get; set; }
    public ulong PlayerTwoCrossId { get; set; } // 0 => Honest single-player real bye!
    public ulong WinnerCrossId { get; set; }
    public bool PlayerOneWon { get; set; }
    public uint PlayerOneCheerCount { get; set; }
    public uint PlayerTwoCheerCount { get; set; }
    public int RevealOrderIndex { get; set; } = -1; // >=0 for real 2-player matches, -1 for byes
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? FrozenBattleResultBytes { get; set; }
}

public sealed record PeakArenaCheerEntry(
    ulong CheererCrossId,
    uint CheererZoneId,
    ulong CheererRoleAccountId,
    string MatchId,
    uint CheerPhase,
    ulong TargetCrossId,
    ulong CostDiamonds,
    long CheeredAtMs);

public sealed record PeakArenaHomeTxReceipt(
    string RuleVersion,
    string SourceSha256,
    ushort Command,
    string Action,
    string SeasonId,
    string? MatchId,
    ulong? TargetCrossId,
    ulong DiamondSpent,
    byte[] BeforeAccount,
    string AfterAccountSha256);
