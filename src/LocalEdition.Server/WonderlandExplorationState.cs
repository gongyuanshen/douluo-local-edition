using System.Text.Json.Serialization;

namespace LocalEdition.Server;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WonderlandExplorationProgress(
    [property: JsonRequired] string Version,
    [property: JsonRequired] string SourceSha256,
    [property: JsonRequired] long InitializedAtMs,
    [property: JsonRequired] uint CampLevel,
    [property: JsonRequired] WonderlandExplorationRegion[] Regions,
    [property: JsonRequired] WonderlandExplorationAltar? Altar);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WonderlandExplorationRegion(
    [property: JsonRequired] uint RegionId,
    [property: JsonRequired] uint Process,
    [property: JsonRequired] uint[] DiscoveredSlots,
    [property: JsonRequired] WonderlandExpedition? Job);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WonderlandExpedition(
    [property: JsonRequired] string ExpeditionId,
    [property: JsonRequired] long StartedAtMs,
    [property: JsonRequired] long EndsAtMs,
    [property: JsonRequired] uint Experts,
    [property: JsonRequired] uint ProgressDelta,
    [property: JsonRequired] uint[] RewardIndices,
    [property: JsonRequired] uint[] DiscoverySlots);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WonderlandExplorationAltar(
    [property: JsonRequired] long StartedAtMs,
    [property: JsonRequired] long NextUnitAtMs,
    [property: JsonRequired] uint Level,
    [property: JsonRequired] uint[] UnitLevels);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WonderlandExplorationDraw(
    [property: JsonRequired] int UpperBound,
    [property: JsonRequired] int Value);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WonderlandExplorationFact(
    [property: JsonRequired] string Action,
    [property: JsonRequired] WonderlandExplorationDraw[] Draws,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WonderlandGatheringState? GatheringBefore = null);
