using DLHH.Protocol.Social.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ForbiddenFriendService
{
    private readonly Lazy<DailyTaskService> _publicationTasks = new(() => new(store, clock, catalogRoot));

    internal IMessage PublishCaptured(ulong accountId, uint command, Func<SaveData, IMessage> mutation) =>
        PublishCaptured(accountId, command, mutation,
            (account, world, now) => _publicationTasks.Value.Project(account, world, now));

    internal IMessage PublishCaptured(ulong accountId, uint command, Func<SaveData, IMessage> mutation,
        Func<AccountRecord, EnterWorldResponse, DateTimeOffset, DLHH.Protocol.Task.V1.TaskView> projectTasks)
    {
        var captured = store.CommitPublished(accountId, mutation, (data, body, stamp) =>
        {
            var actor = Role(data, accountId); var world = EnterWorldResponse.Parser.ParseFrom(actor.World);
            var now = clock.GetUtcNow();
            ResourceRecovery.Settle(world, now);
            world.Social = Project(data, accountId, now);
            // Resolve the default owned task catalog only here, after the mutation succeeded.
            var tasks = projectTasks(actor, world, now);
            actor.World = world.ToByteArray();
            if(body is GetSocialOverviewResponse overview) overview.Social = world.Social.Clone();
            if(body is DLHH.Protocol.Task.V1.GetTaskViewResponse taskView) taskView.View = tasks.Clone();
            if(body is DLHH.Protocol.Task.V1.ClaimTaskRewardResponse taskClaim) taskClaim.View = tasks.Clone();
            return FriendEnergyProtocol.Stamp(body, command, world, tasks, stamp);
        });
        return command switch
        {
            236 => DLHH.Protocol.Task.V1.GetTaskViewResponse.Parser.ParseFrom(captured.Payload.Span),
            237 => DLHH.Protocol.Task.V1.ClaimTaskRewardResponse.Parser.ParseFrom(captured.Payload.Span),
            263 => GetSocialOverviewResponse.Parser.ParseFrom(captured.Payload.Span),
            _ => ParseEnergyResponse(captured.Payload.ToArray(), checked((ushort)command))
        };
    }
}
