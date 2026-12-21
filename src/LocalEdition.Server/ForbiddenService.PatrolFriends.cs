using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ForbiddenService
{
    public ListForbiddenLandPatrolFriendsResponse ListPatrolFriends(ulong accountId)
    {
        var data = store.Read(); RequireCurrent(data); ValidateShape(data);
        var account = data.Accounts.SingleOrDefault(row => row.AccountId == accountId)
            ?? throw new CommandRejectedException(ResultCode.InvalidCredentials, "Patrol friend list requires an actual authenticated role.");
        if (account.World is null || EnterWorldResponse.Parser.ParseFrom(account.World).Profile.Baseline.Role.Level < 32 || account.Forbidden is not { Opened: true })
            throw new CommandRejectedException(ResultCode.ActivityUnavailable, "Actual patrol friends require source level32 and an opened forbidden domain.");
        var friends = new ForbiddenFriendService(store, clock, catalogRoot);
        var result = new ListForbiddenLandPatrolFriendsResponse();
        foreach (var target in data.Accounts.Where(row => row.World is not null && ForbiddenFriendService.AreFriends(data, accountId, row.AccountId)).OrderBy(row => row.AccountId))
            result.Friends.Add(BuildPatrolFriendSnapshot(data, accountId, target, friends));
        return result;
    }

    internal ForbiddenLandPatrolFriend BuildPatrolFriendSnapshot(SaveData data, ulong helperAccountId, AccountRecord target, ForbiddenFriendService? friends = null)
    {
        friends ??= new ForbiddenFriendService(store, clock, catalogRoot);
        var friend = new ForbiddenLandPatrolFriend { Player = friends.Summary(data, target.AccountId) };
        if (target.Forbidden is { Opened: true } progress)
            foreach (var visible in EnterWorldResponse.Parser.ParseFrom(target.World).ForbiddenLand.Baseline.PatrolLands)
            {
                var binding = LandBinding(target.AccountId, PatrolLand(progress, visible.LandId)) with { AccountId = helperAccountId, TargetAccountId = target.AccountId };
                friend.Lands.Add(ForbiddenProtocol.WithBinding(visible, binding));
            }
        return friend;
    }

    private ForbiddenAssistReceiptRule? AssistPatrol(SaveData data, AccountRecord helper, EnterWorldResponse helperWorld, OperateForbiddenLandPatrol request,
        ForbiddenBusinessBinding expected, List<ResourceRewardSummary> acquired, List<ForbiddenAffectedAccount> affected)
    {
        if (helperWorld.Profile.Baseline.Role.Level < 32 || !ForbiddenFriendService.AreFriends(data, helper.AccountId, request.TargetPlayerId))
            throw new CommandRejectedException(ResultCode.RequestConflict, "Patrol assistance requires two actual source-level32 current mutually accepted same-local-zone friends.");
        var owner = data.Accounts.Single(row => row.AccountId == request.TargetPlayerId);
        if (owner.World is null || owner.Forbidden is not { Opened: true })
            throw new CommandRejectedException(ResultCode.RequestConflict, "The actual friend has no opened patrol job.");
        var progress = owner.Forbidden; var land = PatrolLand(progress, request.LandId); var job = land.Job;
        var actual = LandBinding(owner.AccountId, land) with { AccountId = helper.AccountId, TargetAccountId = owner.AccountId };
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (expected != actual || job is not { Phase: ForbiddenPatrolPhase.Running, Treasure.Consumed: false } || now >= job.ReadyAtMs)
            throw new CommandRejectedException(ResultCode.RequestConflict, "The exact live friend job/epoch/treasure was consumed, ended or replaced.");
        if (now < job.AccountedThroughMs) throw new InvalidDataException("Patrol assistance server clock moved backwards.");
        var state = helperWorld.ForbiddenLand.Baseline;
        if (state.PatrolAssistsUsed >= assistConfig.DailyAssistLimit)
            throw new CommandRejectedException(ResultCode.ShopPurchaseLimit, $"Today's {assistConfig.DailyAssistLimit} actual successful patrol assists are exhausted.");
        var before = Copy(owner); var world = EnterWorldResponse.Parser.ParseFrom(owner.World);
        ResourceRecovery.Settle(world, clock.GetUtcNow()); SettleDay(progress, world);
        _ = rewards.Grant(owner, world, clock.GetUtcNow(), [assistConfig.OwnerRewardSummary()]);
        job.Treasure = job.Treasure with { Consumed = true };
        job.Events.Add(new ForbiddenLandPatrolEvent
        {
            EventId = assistConfig.AssistEventId,
            OccurredAtMs = checked((ulong)now),
            RewardType = assistConfig.OwnerReward.RewardType,
            Quantity = checked((uint)assistConfig.OwnerReward.Quantity),
            HelperName = helperWorld.Profile.Baseline.Role.Name,
            RewardMultiplier = 1
        });
        land.Epoch = checked(land.Epoch + 1); progress.StateVersion = checked(progress.StateVersion + 1);
        var sequence = progress.NextOperationSequence; progress.NextOperationSequence = checked(sequence + 1);
        Bind(owner, world); owner.World = world.ToByteArray(); affected.Add(new(sequence, before, Copy(owner)));
        state.PatrolAssistsUsed = checked(state.PatrolAssistsUsed + 1);
        state.PatrolAssistsRemaining = assistConfig.DailyAssistLimit - state.PatrolAssistsUsed;
        acquired.Add(assistConfig.HelperRewardSummary());
        DailyTaskService.Record(helper, DailyTaskService.PatrolAssistCounter, 1);
        return recordAssistRule ? assistConfig.ToReceiptRule() : null;
    }
}
