using DLHH.Protocol.Dress.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class DressService
{
    private static PlayerDressState ResetTarget(AccountRecord account, EnterWorldResponse world, uint id) => Domain(world).Dresses.SingleOrDefault(x => x.DressId == id)
        ?? (account.DressState?.Timed?.Dormant.TryGetValue(id, out var dormant) == true ? PlayerDressState.Parser.ParseFrom(dormant) : throw Reject(DLHH.Protocol.Boot.V1.ResultCode.DressNotOwned, "Dress has no active or retained paid state."));

    public OperateDressResponse ReadTimedState(ulong accountId) => PublishTimed(accountId, new OperateDressResponse { Mutation = new() }, 0);
    internal OperateDressResponse PublishTimed(ulong accountId, OperateDressResponse response, uint target)
    {
        var captured = store.ReadPublished(accountId, (data, stamp) =>
        {
            var account = WorldService.RequireAccount(data, accountId); var world = WorldService.ReadSavedWorld(account); var at = store.TimedDressPublicationTime();
            ValidateInvestments(account, world); RequireOpen(world);
            Reconcile(response.Mutation, world, target, response.Mutation.Replayed, response.Mutation.ItemPatches.Select(x => x.DefinitionId).ToArray());
            var dress = world.Dress.Clone();
            if (account.DressState?.Timed is { } timed)
                dress.Baseline.Dresses.Add(timed.Dormant.OrderBy(x => x.Key).Select(x => PlayerDressState.Parser.ParseFrom(x.Value)));
            var sync = new TimedDressSync(accountId, checked((ulong)at.ToUnixTimeMilliseconds()), stamp.ActivationId, stamp.CommitSequence, dress, account.DressState?.Timed?.Sequence ?? 0);
            return TimedDressSyncProtocol.Stamp(response, sync).ToByteArray();
        });
        return OperateDressResponse.Parser.ParseFrom(captured.Payload.Span);
    }
}
