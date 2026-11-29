using DLHH.Protocol.Dress.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class DressService
{
    private static PlayerDressState ResetTarget(AccountRecord account, EnterWorldResponse world, uint id) => Domain(world).Dresses.SingleOrDefault(x => x.DressId == id)
        ?? (account.DressState?.Timed?.Dormant.TryGetValue(id, out var dormant) == true ? PlayerDressState.Parser.ParseFrom(dormant) : throw Reject(DLHH.Protocol.Boot.V1.ResultCode.DressNotOwned, "Dress has no active or retained paid state."));

    public OperateDressResponse ReadTimedState(ulong accountId) => PublishTimed(accountId, new OperateDressResponse { Mutation = new() }, 0);
    internal OperateDressResponse PublishTimed(ulong accountId, OperateDressResponse response, uint target) =>
        store.ReadPublishedAccount(accountId, (account, stamp, _) => ProjectTimed(account, stamp, CaptureTime(), response, target));

    internal (object Version, OperateDressResponse? Response) PollTimedState(ulong accountId, object? checkedVersion) =>
        store.ReadPublishedAccount(accountId, (account, stamp, version) =>
        {
            var at = CaptureTime();
            // Store preparation runs first, so a due expiry commits a new version before this comparison.
            var response = ReferenceEquals(version, checkedVersion)
                ? null : ProjectTimed(account, stamp, at, new OperateDressResponse { Mutation = new() }, 0);
            return (version, response);
        });

    private ulong CaptureTime()
    {
        var at = checked((ulong)store.TimedDressPublicationTime().ToUnixTimeMilliseconds());
        return at > 0 ? at : throw new InvalidDataException("Dress publication requires a positive capture time.");
    }

    private static OperateDressResponse ProjectTimed(AccountRecord account, WorldPublicationStamp stamp, ulong at,
        OperateDressResponse response, uint target)
    {
        var world = WorldService.ReadSavedWorld(account);
        // ReadState7 stays available at any level; mutating operations still require the feature level.
        ValidateInvestments(account, world);
        Reconcile(response.Mutation, world, target, response.Mutation.Replayed, response.Mutation.ItemPatches.Select(x => x.DefinitionId).ToArray());
        var dress = world.Dress.Clone();
        if (account.DressState?.Timed is { } timed)
            dress.Baseline.Dresses.Add(timed.Dormant.OrderBy(x => x.Key).Select(x => PlayerDressState.Parser.ParseFrom(x.Value)));
        var sync = new TimedDressSync(account.AccountId, at, stamp.ActivationId, stamp.CommitSequence, dress, account.DressState?.Timed?.Sequence ?? 0);
        return TimedDressSyncProtocol.Stamp(response, sync);
    }
}
