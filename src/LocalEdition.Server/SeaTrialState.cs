using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed class SeaTrialProgress
{
    public required string Version { get; set; }
    public required string SourceSha256 { get; set; }
    public required long ActivatedAtMs { get; set; }
    public List<uint> PurchasedProducts { get; set; } = [];
    public List<uint> ClaimedAchievements { get; set; } = [];
}

public sealed record SeaTrialBattleEvidence(ulong BattleId, uint StageId, byte[] Script,
    IReadOnlyList<DungeonBattleActorSnapshot> Actors, IReadOnlyList<DungeonBattleDraw> Draws,
    IReadOnlyList<DungeonBattleImpact> Impacts, IReadOnlyList<DungeonBattleAttributeDraw> Attributes,
    IReadOnlyList<DungeonBattleRandomDraw> RandomDraws, IReadOnlyList<DungeonBattleTargets> Targets,
    IReadOnlyList<DungeonBattleEffect> Effects, IReadOnlyDictionary<uint,ulong> FinalHealth);

public sealed record SeaTrialReceipt(string Version, string SourceSha256, ulong AccountId, ushort Command,
    long AtMs, byte[] Request, byte[] Response, SeaTrialProgress Before, SeaTrialProgress After,
    byte[] BeforeWorld, byte[] AfterWorld, byte[] BeforePartners, byte[] AfterPartners,
    HeartMethodProgress? HeartBefore, SoulCoreBattleRoleInputs? RoleInputs,
    SeaTrialBattleEvidence? Battle, ulong? PreBattlePower, string? PreBattleName,
    DailyTaskState? DailyBefore=null, DailyTaskState? DailyAfter=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] SoulCoreProgress? CoreBefore=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]TitleState? TitlesBefore=null);
