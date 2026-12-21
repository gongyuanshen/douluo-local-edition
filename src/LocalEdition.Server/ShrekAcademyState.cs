namespace LocalEdition.Server;

public sealed class ShrekAcademySaveState
{
    public Dictionary<ulong, ShrekAcademyAccountState> Accounts { get; set; } = new();
}

public sealed class ShrekAcademyAccountState
{
    public Dictionary<uint, ShrekAcademyWindowState> Windows { get; set; } = new();
}

public sealed class ShrekAcademyWindowState
{
    public uint WindowId { get; set; }
    public uint SeasonDefineId { get; set; }
    public uint SelectedRewardGroup { get; set; }
    public ulong Experience { get; set; }
    public bool SeniorActivated { get; set; }
    public uint SeniorActivatedOptionId { get; set; }
    public HashSet<uint> ClaimedNormalLevels { get; set; } = new();
    public HashSet<uint> ClaimedSeniorLevels { get; set; } = new();
    public string DailyBusinessDay { get; set; } = "";
    public Dictionary<string, ulong> DailyCounters { get; set; } = new(StringComparer.Ordinal);
    public HashSet<uint> ClaimedDailyMissionIds { get; set; } = new();
    public uint WeeklyIndex { get; set; }
    public Dictionary<string, ulong> WeeklyCounters { get; set; } = new(StringComparer.Ordinal);
    public HashSet<uint> ClaimedWeeklyMissionIds { get; set; } = new();
    public Dictionary<string, ulong> SeasonCounters { get; set; } = new(StringComparer.Ordinal);
    public HashSet<uint> ClaimedSeasonMissionIds { get; set; } = new();
    public string ShopBusinessDay { get; set; } = "";
    public uint ShopRefreshesUsedToday { get; set; }
    public uint ShopRefreshGeneration { get; set; }
    public string ShopViewedBusinessDay { get; set; } = "";
    public List<ShrekAcademyShopSlotState> ShopSlots { get; set; } = new();
}

public sealed class ShrekAcademyShopSlotState
{
    public uint Slot { get; set; }
    public uint DefinitionId { get; set; }
    public bool Purchased { get; set; }
}

public sealed record ShrekAcademyReceipt(
    string Version,
    string SourceSha256,
    string PolicySha256,
    ulong AccountId,
    uint Command,
    uint WindowId,
    string Action,
    string RuleId,
    uint Slot,
    uint Quantity,
    uint Choice,
    ulong VoucherBefore,
    ulong VoucherCost,
    ulong DiamondCost,
    ulong CreditCost,
    ulong ExperienceBefore,
    ulong ExperienceAfter,
    uint LevelBefore,
    uint LevelAfter,
    uint SeniorOptionBefore,
    uint SeniorOptionAfter,
    byte[] Request,
    byte[] Response);
