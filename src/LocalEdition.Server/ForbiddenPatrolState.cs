using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public enum ForbiddenPatrolPhase { Running = 1, Ready = 2, Cancelled = 3 }
public sealed class ForbiddenPatrolLandProgress
{
    public required uint LandId { get; set; }
    public required ulong Epoch { get; set; }
    public required uint SkillLevel { get; set; }
    public ForbiddenPatrolJob? Job { get; set; }
}
public sealed class ForbiddenPatrolJob
{
    public required ulong JobId { get; set; }
    public required uint LandId { get; set; }
    public required ulong PartnerInstanceId { get; set; }
    public required uint PartnerDefinitionId { get; set; }
    public required uint PartnerFragmentId { get; set; }
    public required uint PatrolType { get; set; }
    public required uint TimeType { get; set; }
    public required uint FrozenSkillLevel { get; set; }
    public required long StartedAtMs { get; set; }
    public required long ReadyAtMs { get; set; }
    public required long AccountedThroughMs { get; set; }
    public required uint MaterializedIntervals { get; set; }
    public required ForbiddenPatrolPhase Phase { get; set; }
    public required List<ForbiddenLandPatrolEvent> Events { get; set; }
    public required List<ResourceRewardSummary> PendingRewards { get; set; }
    public required ulong NextTreasureId { get; set; }
    public ForbiddenPatrolTreasure? Treasure { get; set; }
}
public sealed record ForbiddenPatrolTreasure(ulong TreasureId, uint SourceEventId, long AtMs, bool Consumed);
public sealed record ForbiddenPatrolDayTime(uint BusinessDay, ulong Milliseconds);

// The occupation is an actual durable job, including Ready/Cancelled-unclaimed.
// No formation filter or destructive-consumption fallback belongs here.
public static class ForbiddenPatrolService
{
    public static bool IsPartnerOccupied(AccountRecord account, ulong heroInstanceId)
    {
        if (account.Forbidden is null) return false; // Explicitly inactive legacy domain.
        if (account.Forbidden.PatrolLands is null) throw new InvalidDataException("The active patrol domain lost its required land occupation metadata.");
        return account.Forbidden.PatrolLands.Any(land => land.Job?.PartnerInstanceId == heroInstanceId);
    }
    public static void RequirePartnerUnoccupied(AccountRecord account, ulong heroInstanceId)
    {
        if (IsPartnerOccupied(account, heroInstanceId))
            throw new CommandRejectedException(DLHH.Protocol.Boot.V1.ResultCode.RequestConflict,
                "The actual partner is assigned to a patrol job; collect that job before destructive consumption.");
    }
}
