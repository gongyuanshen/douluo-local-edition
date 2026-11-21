namespace LocalEdition.Server;

public sealed class SoulBoneRobSaveState
{
    public required string RuleVersion { get; set; }
    public required string SourceSha256 { get; set; }
    public SoulBoneRobActivationAudit? ActivationAudit { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SoulBoneRobPvpActivation? PvpActivation { get; set; }
}

public sealed class SoulBoneRobAccountState
{
    public required string RuleVersion { get; set; }
    public required string SourceSha256 { get; set; }
    public uint CandidateFragmentItemId { get; set; }
    public required uint[] CandidateDefinitionIds { get; set; }
    public required SoulBoneRobRandomDraw[] CandidateDraws { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ulong[]? CandidatePlayerAccountIds { get; set; }
}

public sealed record SoulBoneRobHistoricalCount(ulong AccountId, ulong Quality3, ulong Quality4, ulong Quality5,
    string[] OperationKeys, string[] OperationRequestHashes);
public sealed record SoulBoneRobActivationAudit(string RuleVersion, string SourceSha256, long ActivatedAtMs,
    string CanonicalBeforeSha256, SoulBoneRobHistoricalCount[] HistoricalCounts);
public sealed record SoulBoneRobRandomDraw(uint Sequence, string Kind, int UpperBound, int Value);

public sealed record SoulBoneRobBattleEvidence(uint Sequence, uint OpponentDefinitionId, uint NpcLevel,
    uint PlayerLevel, byte[] FrozenScript, string FrozenScriptSha256,
    IReadOnlyList<DungeonBattleActorSnapshot> Actors, IReadOnlyList<DungeonBattleDraw> Draws,
    IReadOnlyList<DungeonBattleImpact> Impacts, IReadOnlyList<DungeonBattleAttributeDraw> AttributeDraws,
    IReadOnlyList<DungeonBattleRandomDraw> RandomDraws, IReadOnlyList<DungeonBattleTargets> Targets,
    IReadOnlyList<DungeonBattleEffect> Effects, IReadOnlyDictionary<uint, ulong> FinalHealthByPosition);

public sealed record SoulBoneRobPvpEvidence(
    string Version,
    ulong VictimAccountId,
    byte[] BeforeAttackerAccount,
    byte[] BeforeVictimAccount,
    string AfterAttackerWorldSha256,
    string AfterVictimWorldSha256,
    SoulCoreBattleRoleInputs AttackerInputs,
    SoulCoreBattleRoleInputs VictimInputs,
    GuildResearchEffectContext? AttackerResearch,
    GuildResearchEffectContext? VictimResearch,
    long AttackerImmunityBeforeMs,
    long VictimImmunityBeforeMs,
    uint StolenFragmentQuantity,
    ulong VictimMailId,
    byte[]? VictimMailBytes,
    byte[] PvpBattleResultBytes);

public sealed record SoulBoneRobReceipt(string RuleVersion, string SourceSha256, ushort Command,
    byte[] Request, byte[] Response, SoulBoneRobRandomDraw[] RandomDraws,
    SoulBoneRobBattleEvidence[] Battles, uint EnergyItemsUsed,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]SoulCoreDungeonContext? SoulCoreBefore=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]TitleCombatContext? TitleBefore=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]uint? FestivalWindowId=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]NormalDropReward[]? FestivalRewards=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]SoulBoneRobPvpEvidence? Pvp=null);
