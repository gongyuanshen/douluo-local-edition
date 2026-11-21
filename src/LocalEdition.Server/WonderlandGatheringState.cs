using System.Text.Json.Serialization;

namespace LocalEdition.Server;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WonderlandGatheringState(
    [property: JsonRequired] string Version,
    [property: JsonRequired] string SourceSha256,
    [property: JsonRequired] long LastAtMs,
    [property: JsonRequired] WonderlandGatheringNode[] Nodes,
    [property: JsonRequired] WonderlandGatheringToken[] Tokens);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WonderlandGatheringNode(
    [property: JsonRequired] uint RegionId,
    [property: JsonRequired] uint Slot,
    [property: JsonRequired] uint ConfigurationId,
    [property: JsonRequired] ulong Version,
    [property: JsonRequired] ulong OwnerId,
    [property: JsonRequired] string OwnerName,
    [property: JsonRequired] string JobId,
    [property: JsonRequired] long StartedAtMs,
    [property: JsonRequired] long EndsAtMs,
    [property: JsonRequired] uint PlannedUnits,
    [property: JsonRequired] long ProtectUntilMs);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WonderlandGatheringToken(
    [property: JsonRequired] string TokenId,
    [property: JsonRequired] ulong ChallengerId,
    [property: JsonRequired] ulong DefenderId,
    [property: JsonRequired] uint RegionId,
    [property: JsonRequired] uint Slot,
    [property: JsonRequired] ulong NodeVersion,
    [property: JsonRequired] ulong BattleId,
    [property: JsonRequired] long CreatedAtMs,
    [property: JsonRequired] long ExpiresAtMs);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WonderlandGatheringBattle(
    [property: JsonRequired] ulong BattleId,
    [property: JsonRequired] SoulCoreBattleRoleInputs AttackerSource,
    [property: JsonRequired] SoulCoreBattleRoleInputs DefenderSource,
    [property: JsonRequired] GuildResearchEffectContext? AttackerResearch,
    [property: JsonRequired] GuildResearchEffectContext? DefenderResearch,
    [property: JsonRequired] DungeonBattleActorSnapshot[] Actors,
    [property: JsonRequired] DungeonBattleRandomDraw[] Draws,
    [property: JsonRequired] byte[] Script,
    [property: JsonRequired] byte[] ScriptGzip,
    [property: JsonRequired] byte[] Result);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WonderlandGatheringFact(
    [property: JsonRequired] WonderlandGatheringState? BeforeState,
    [property: JsonRequired] byte[]? BeforeOtherAccount,
    [property: JsonRequired] WonderlandCheckpointRole? BeforeOtherProgress,
    [property: JsonRequired] string? AfterOtherAccountSha256,
    [property: JsonRequired] WonderlandGatheringBattle? Battle,
    [property: JsonRequired] string AfterStateSha256);
