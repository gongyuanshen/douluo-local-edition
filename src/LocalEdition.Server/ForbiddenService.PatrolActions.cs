using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed partial class ForbiddenService
{
    // Numeric6 is the explicitly approved new cancel action. Original protobuf
    // enums retain unknown numeric values; Protocol.dll is not replaced.
    public const int CancelPatrolOperation = 6;

    private void CollectAllPatrol(AccountRecord account, EnterWorldResponse world, IReadOnlyList<ForbiddenBusinessBinding> quoted, List<ResourceRewardSummary> acquired)
    {
        var eligible = account.Forbidden!.PatrolLands.Where(row => row.Job?.Phase is ForbiddenPatrolPhase.Ready or ForbiddenPatrolPhase.Cancelled).OrderBy(row => row.LandId).ToArray();
        if (eligible.Length == 0 || !quoted.SequenceEqual(eligible.Select(row => LandBinding(account.AccountId, row))))
            throw new CommandRejectedException(ResultCode.RequestConflict, "The complete quoted Ready/Cancelled job set was collected, changed, added to or replaced; explicitly review the actual ordinary-only jobs again.");
        foreach (var land in eligible) CollectPatrol(account, world, land, false, acquired);
    }

    private void OperatePatrol(AccountRecord account, EnterWorldResponse world, OperateForbiddenLandPatrol request,
        ForbiddenBusinessBinding expected, List<ResourceRewardSummary> acquired)
    {
        var progress = account.Forbidden!; var land = PatrolLand(progress, request.LandId);
        if (expected != LandBinding(account.AccountId, land))
            throw new CommandRejectedException(ResultCode.RequestConflict, "Patrol action differs from the actual issued source/account/land/epoch/job/treasure/phase.");
        if ((int)request.Operation == CancelPatrolOperation)
        {
            var job = land.Job ?? throw new CommandRejectedException(ResultCode.RequestConflict, "No actual patrol job exists to cancel.");
            if (job.Phase != ForbiddenPatrolPhase.Running)
                throw new CommandRejectedException(ResultCode.ActivityUnavailable, "A naturally ready or cancelled job must be explicitly collected, never cancelled again.");
            RequirePatrolWorkerCurrent(job);
            AccruePatrolTime(progress, job, clock.GetUtcNow().ToUnixTimeMilliseconds());
            job.Phase = ForbiddenPatrolPhase.Cancelled; job.Treasure = null;
            land.Epoch = checked(land.Epoch + 1);
            return;
        }
        if (request.Operation == OperateForbiddenLandPatrol.Types.Operation.Collect)
        {
            CollectPatrol(account, world, land, false, acquired); return;
        }
        if (request.Operation == OperateForbiddenLandPatrol.Types.Operation.ClaimPrivilegeReward)
        {
            CollectPatrol(account, world, land, true, acquired); return;
        }
        if (request.Operation == OperateForbiddenLandPatrol.Types.Operation.UpgradeSkill)
        {
            var visible = world.ForbiddenLand.Baseline.PatrolLands.Single(row => row.LandId == land.LandId);
            if (!visible.Conquered || land.SkillLevel == 5)
                throw new CommandRejectedException(ResultCode.ActivityUnavailable, "Patrol skill requires a conquered source land and an unlearned next source level.");
            foreach (var running in progress.PatrolLands.Select(row => row.Job).Where(job => job?.Phase == ForbiddenPatrolPhase.Running))
            {
                RequirePatrolWorkerCurrent(running!);
                AccruePatrolTime(progress, running!, clock.GetUtcNow().ToUnixTimeMilliseconds());
            }
            var next = catalog.Table("jdxl")[land.LandId].GetProperty("skilllist").GetProperty((land.SkillLevel + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (progress.WorkedMilliseconds / 3600000 < ForbiddenCatalog.U(next, "time"))
                throw new CommandRejectedException(ResultCode.ActivityUnavailable, "Actual elapsed patrol hours do not meet the next exact source skill threshold.");
            DebitDiamonds(world, ForbiddenCatalog.U(next, "unbind")); land.SkillLevel = checked(land.SkillLevel + 1); land.Epoch = checked(land.Epoch + 1);
            return;
        }
        throw new InvalidDataException("Validated patrol operation lost its concrete execution route.");
    }

    private void RequirePatrolWorkerCurrent(ForbiddenPatrolJob job)
    {
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (now < job.AccountedThroughMs) throw new InvalidDataException("Patrol action server time moved backwards.");
        var interval = checked((long)ForbiddenCatalog.U(Style(job.PatrolType), "intervalSeconds") * 1000);
        if (checked(job.StartedAtMs + (job.MaterializedIntervals + 1L) * interval) <= Math.Min(now, job.ReadyAtMs) || now >= job.ReadyAtMs)
            throw new CommandRejectedException(ResultCode.ActivityUnavailable, "Actual due patrol events are settling in their background transactions; this failed request writes nothing.");
    }

    private void CollectPatrol(AccountRecord account, EnterWorldResponse world, ForbiddenPatrolLandProgress land,
        bool withExtra, List<ResourceRewardSummary> acquired)
    {
        var job = land.Job ?? throw new CommandRejectedException(ResultCode.RequestConflict, "The actual patrol job was already collected or replaced.");
        if (job.Phase == ForbiddenPatrolPhase.Running)
            throw new CommandRejectedException(ResultCode.ActivityUnavailable, "Running patrol rewards cannot be collected before actual natural completion or explicit cancellation.");
        if (withExtra)
        {
            var state = world.ForbiddenLand.Baseline;
            if (job.Phase != ForbiddenPatrolPhase.Ready || !PrivilegeActive(account.Forbidden!, 6001, clock.GetUtcNow().ToUnixTimeMilliseconds()) ||
                state.PatrolPrivilegeRewardTimes >= 5)
                throw new CommandRejectedException(ResultCode.ActivityUnavailable, "Combined normal+extra requires actual naturally Ready job, current6001 and today's unused5 quota; normal-only is a separate explicit choice.");
            acquired.AddRange(ForbiddenCatalog.Ordered(catalog.Table("jdxl")[land.LandId].GetProperty("baseReward"))
                .Select(row => ForbiddenCatalog.Reward(row, "rewardtype")));
            state.PatrolPrivilegeRewardTimes = checked(state.PatrolPrivilegeRewardTimes + 1);
        }
        acquired.AddRange(job.PendingRewards.Select(row => row.Clone()));
        land.Job = null; land.Epoch = checked(land.Epoch + 1);
    }

    private void ActivatePrivilege(AccountRecord account, EnterWorldResponse world, ActivateForbiddenLandPrivilege request, ForbiddenBusinessBinding expected)
    {
        var row = Rule("C01").GetProperty("purchaseRows").EnumerateArray().Single(value => ForbiddenCatalog.U(value, "id") == request.DefinitionId);
        var previous = world.ForbiddenLand.Baseline.Privileges.SingleOrDefault(value => value.DefinitionId == request.DefinitionId);
        var price = row.GetProperty("diamonds").GetUInt64();
        if (expected != new ForbiddenBusinessBinding(ForbiddenCatalog.ManifestSha256, account.AccountId, 0, previous?.EndsAtMs ?? 0, 0, 0, 0, 0, 0, price, request.DefinitionId))
            throw new CommandRejectedException(ResultCode.RequestConflict, "Privilege purchase has another source/account/definition/price or previous actual expiry quote.");
        DebitDiamonds(world, price);
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var end = checked(Math.Max(now, checked((long)(previous?.EndsAtMs ?? 0))) + checked((long)ForbiddenCatalog.U(row, "hours") * 3600000));
        RecordPrivilegePeriod(account, world, request.DefinitionId, now, end);
    }

    private static void RecordPrivilegePeriod(AccountRecord account, EnterWorldResponse world, uint definitionId, long now, long end)
    {
        var previous = world.ForbiddenLand.Baseline.Privileges.SingleOrDefault(value => value.DefinitionId == definitionId);
        if (previous is null) world.ForbiddenLand.Baseline.Privileges.Add(new ForbiddenLandPrivilegeActivation { DefinitionId = definitionId, EndsAtMs = checked((ulong)end) });
        else previous.EndsAtMs = checked((ulong)end);
        account.Forbidden!.PrivilegePeriods.Add(new(definitionId, now, end));
    }
}
