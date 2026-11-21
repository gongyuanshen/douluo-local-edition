using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Dungeon.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class DungeonService
{
    private readonly Lazy<ForbiddenService> _privilegePlanForbidden;
    public GetDungeonPrivilegeSweepPlansResponse GetPrivilegeSweepPlans(ulong accountId)
    {
        var data = _store.Read();
        _privilegePlanForbidden.Value.ValidateSourceReceipts(data);
        var account = PrivilegePlanAccount(data, accountId);
        var result = new GetDungeonPrivilegeSweepPlansResponse();
        if (account.Forbidden!.SavedNormalPrivilegeSweepPlan is { } saved)
            result.Plans.Add(DungeonPrivilegeSweepSavedPlan.Parser.ParseFrom(saved));
        return result;
    }

    public UpdateDungeonPrivilegeSweepPlanResponse UpdatePrivilegeSweepPlan(ulong accountId, UpdateDungeonPrivilegeSweepPlanRequest request)
    {
        if (request.Save is null ? request.RemoveDungeonType != 1 : request.RemoveDungeonType != 0)
            throw new CommandRejectedException(ResultCode.BadPayload, "Plan update requires exactly one explicit normal saved-plan or normal remove selector.");
        var exact = request.Save is null ? new UpdateDungeonPrivilegeSweepPlanRequest { RemoveDungeonType = 1 }
            : new UpdateDungeonPrivilegeSweepPlanRequest { Save = request.Save.Clone() };
        if (!request.Equals(exact)) throw new CommandRejectedException(ResultCode.BadPayload, "Plan update contains unpublished fields.");
        return _store.Commit(data =>
        {
            _privilegePlanForbidden.Value.ValidateSourceReceipts(data);
            var account = PrivilegePlanAccount(data, accountId);
            if (request.Save is null)
            {
                account.Forbidden!.SavedNormalPrivilegeSweepPlan = null;
                return new UpdateDungeonPrivilegeSweepPlanResponse { RemovedDungeonType = 1 };
            }
            var saved = ValidateSavedPrivilegePlan(account, request.Save);
            account.Forbidden!.SavedNormalPrivilegeSweepPlan = saved.ToByteArray();
            return new UpdateDungeonPrivilegeSweepPlanResponse { Saved = saved };
        });
    }

    internal void ValidateSavedPrivilegePlans(SaveData data)
    {
        foreach (var account in data.Accounts.Where(row => row.Forbidden?.SavedNormalPrivilegeSweepPlan is not null))
        {
            var saved = DungeonPrivilegeSweepSavedPlan.Parser.ParseFrom(account.Forbidden!.SavedNormalPrivilegeSweepPlan);
            var expected = ValidateSavedPrivilegePlan(account, saved);
            if (!saved.Equals(expected)) throw new InvalidDataException("Saved normal privilege plan is not in its actual native canonical stage order.");
        }
    }

    private DungeonPrivilegeSweepSavedPlan ValidateSavedPrivilegePlan(AccountRecord account, DungeonPrivilegeSweepSavedPlan request)
    {
        var exact = new DungeonPrivilegeSweepSavedPlan { DungeonType = request.DungeonType, StageIds = { request.StageIds }, AutoAddStamina = request.AutoAddStamina,
            AutoBuyAttempts = request.AutoBuyAttempts, AutoSell = request.AutoSell, AutoStrongEnemy = request.AutoStrongEnemy };
        if (!request.Equals(exact) || request.DungeonType != 1 || request.StageIds.Count is < 1 or > 30 || request.StageIds.Any(id => id == 0) ||
            request.StageIds.Distinct().Count() != request.StageIds.Count)
            throw new CommandRejectedException(ResultCode.BadPayload, "Saved normal plan requires its complete source options and1..30 unique actual stage IDs.");
        var world = EnterWorldResponse.Parser.ParseFrom(account.World);
        foreach (var id in request.StageIds)
        {
            var stage = RequireStage(id);
            if (stage.StageType != 1) throw new CommandRejectedException(ResultCode.UnsupportedCommand, "Saved privilege plans are scoped to implemented normal source stages.");
            RequireUnlocked(world, stage);
            if (!world.StageProgress.SelectMany(block => block.BaselineChunk.Chapters).Any(chapter => chapter.ChapterId == stage.ChapterId &&
                chapter.Checkpoints.Any(progress => progress.StageId == stage.StageId && progress.PassedStarMask == 7)))
                throw new CommandRejectedException(ResultCode.DungeonSweepNotAllowed, "Saved privilege plan requires actual historical3stars on every selected normal stage.");
        }
        exact.StageIds.Clear(); exact.StageIds.Add(request.StageIds.OrderByDescending(id => id));
        return exact;
    }

    private static AccountRecord PrivilegePlanAccount(SaveData data, ulong accountId)
    {
        ForbiddenService.RequireCurrent(data);
        var account = data.Accounts.SingleOrDefault(row => row.AccountId == accountId)
            ?? throw new CommandRejectedException(ResultCode.InvalidCredentials, "Saved privilege plan account is absent.");
        if (account.World is null) throw new CommandRejectedException(ResultCode.RoleRequired, "Saved privilege plan requires a real role.");
        if (account.Forbidden is null) throw new InvalidDataException("Saved privilege plan requires explicit forbidden eligibility.");
        return account;
    }
}
