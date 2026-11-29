namespace LocalEdition.Server;

public sealed class CrossHegemonyWorldState
{
    public Dictionary<string, HegemonyWeekRecord> Weeks { get; set; } = [];
    public Dictionary<uint, HegemonyCycleArenaRecord> CycleArenas { get; set; } = [];
}

public sealed class HegemonyWeekRecord
{
    public string WeekKey { get; set; } = "";
    public uint CycleIndex { get; set; }
    public int CycleWeek { get; set; }
    public long WeekMondayMs { get; set; }
    public ulong NextScoreSequence { get; set; } = 1UL;
    public Dictionary<ulong, HegemonyQualifierPlayer> Participants { get; set; } = [];
    public bool FridayQualifierSettled { get; set; }
    public HashSet<ulong> QualifierRankMailDelivered { get; set; } = [];
}

public sealed class HegemonyQualifierPlayer
{
    public ulong CrossPlayerId { get; set; }
    public uint ZoneId { get; set; }
    public ulong RoleAccountId { get; set; }
    public string ZoneName { get; set; } = "";
    public int CampId { get; set; } // 1..4
    public uint Score { get; set; } = 1000u;
    public ulong ScoreReachedSequence { get; set; }
    public P3cParticipantSnapshot Snapshot { get; set; } = null!;
    public List<HegemonyTargetSlot> CurrentTargets { get; set; } = [];
    public Dictionary<string, HegemonyDailyQuota> DailyQuotas { get; set; } = [];
}

public sealed class HegemonyTargetSlot
{
    public ulong TargetCrossPlayerId { get; set; }
    public int TargetCampId { get; set; }
    public uint RewardPoints { get; set; }
    public bool Defeated { get; set; }
}

public sealed class HegemonyDailyQuota
{
    public uint ChallengesUsed { get; set; }
    public uint BoughtChallenges { get; set; }
    public uint FreeRefreshesUsed { get; set; }
    public uint Wins { get; set; }
    public HashSet<int> ClaimedWinThresholds { get; set; } = [];
}

public sealed class HegemonyCycleArenaRecord
{
    public uint CycleIndex { get; set; }
    public string CycleId { get; set; } = "";
    public long Week4MondayMs { get; set; }
    public bool QualifiedSeeded { get; set; }
    public List<ulong> LadderOrder { get; set; } = []; // Index 0 => Rank 1
    public Dictionary<ulong, HegemonyFinalistEntry> Finalists { get; set; } = [];
    public bool SaturdaySettled { get; set; }
    public HashSet<ulong> ArenaRankMailDelivered { get; set; } = [];
    // Key: "{callerCrossId}:{slotRank1to10}"
    public HashSet<string> ClaimedServerRewards { get; set; } = [];
}

public sealed class HegemonyFinalistEntry
{
    public ulong CrossPlayerId { get; set; }
    public uint ZoneId { get; set; }
    public ulong RoleAccountId { get; set; }
    public string ZoneName { get; set; } = "";
    public string InvitationSource { get; set; } = ""; // "qualifier" or "arena"
    public int InvitationRank { get; set; }
    public int CampId { get; set; }
    public P3cParticipantSnapshot Snapshot { get; set; } = null!;
    public uint ChallengesUsed { get; set; }
    public uint BoughtChallenges { get; set; }
    public uint Wins { get; set; }
}

public sealed record HegemonyHomeActionReceipt(
    string RuleVersion,
    string SourceSha256,
    string Action,
    string CycleId,
    int CycleWeek,
    ulong DiamondSpent,
    ulong Points65Granted,
    byte[] BeforeAccount,
    string AfterAccountSha256);
