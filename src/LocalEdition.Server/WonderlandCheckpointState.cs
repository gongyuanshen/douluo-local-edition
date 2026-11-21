using System.Text.Json.Serialization;

namespace LocalEdition.Server;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WonderlandCheckpointRole(
    [property: JsonRequired] ulong AccountId,
    [property: JsonRequired] string CreationRequestHash,
    [property: JsonRequired] bool ExistingRole,
    [property: JsonRequired] uint Completed,
    [property: JsonRequired] bool Box2Claimed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Box4Claimed = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Box8Claimed = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Box10Claimed = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WonderlandExplorationProgress? Exploration = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WonderlandRegionProgress[]? Regions = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WonderlandCheckpointState(
    [property: JsonRequired] string Version,
    [property: JsonRequired] string SourceSha256,
    [property: JsonRequired] string BeforeSaveSha256,
    [property: JsonRequired] long ActivatedAtMs,
    [property: JsonRequired] string[] BaselineOperationKeys,
    [property: JsonRequired] WonderlandCheckpointRole[] Roles,
    [property: JsonRequired] string Signature,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WonderlandGatheringState? Gathering = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WonderlandCheckpointBattleFact(
    [property: JsonRequired] ulong BattleId,
    [property: JsonRequired] uint CheckpointId,
    [property: JsonRequired] long AtMs,
    [property: JsonRequired] DungeonBattleActorSnapshot[] Actors,
    [property: JsonRequired] DungeonBattleRandomDraw[] Draws,
    [property: JsonRequired] byte[] Script,
    [property: JsonRequired] byte[] ScriptGzip,
    [property: JsonRequired] byte[] Result,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] uint RegionId = 0);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WonderlandCheckpointTransaction(
    [property: JsonRequired] ulong AccountId,
    [property: JsonRequired] string SourceSha256,
    [property: JsonRequired] byte[] Request,
    [property: JsonRequired] byte[] BeforeAccount,
    [property: JsonRequired] WonderlandCheckpointRole BeforeProgress,
    [property: JsonRequired] int BeforeReceiptCount,
    [property: JsonRequired] string BeforeReceiptSha256,
    [property: JsonRequired] WonderlandCheckpointBattleFact? Battle,
    [property: JsonRequired] string AfterAccountSha256,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WonderlandExplorationFact? Exploration = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WonderlandGatheringFact? Gathering = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WonderlandRegionProgress(
    [property: JsonRequired] uint RegionId,
    [property: JsonRequired] uint Completed,
    [property: JsonRequired] uint[] ClaimedBoxes);
