using DLHH.Protocol.Dress.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class DressService
{
    public const string TimedUseFormat = "TD-use-v1";
    private static bool ValidOriginal(uint commodity, PlayerDressState item) =>
        commodity == Catalog.Get(item.DressId).CommodityDefinitionId && item.OwnershipMode == 1 ||
        TimedDressCatalog.Cards.Any(x => x.CommodityId == commodity && x.DressId == item.DressId) && item.OwnershipMode == 2;

    private static void ActivateTimed(AccountRecord account, EnterWorldResponse world, OperateDressRequest request, DateTimeOffset at)
    {
        var source = TimedDressProtocol.ReadRequest(request.ToByteArray()).SourceCommodityId ?? Catalog.Get(request.DressId).CommodityDefinitionId;
        var timed = TimedDressCatalog.Cards.SingleOrDefault(x => x.CommodityId == source);
        if (timed is not null ? timed.DressId != request.DressId : Catalog.Get(request.DressId).CommodityDefinitionId != source)
            throw Reject(DLHH.Protocol.Boot.V1.ResultCode.BadPayload, "Selected dress commodity does not map to target dress.");
        var state = account.DressState!;
        state.Timed ??= new() { SourceSha256 = DressTimedWireSchema.SourceSha256 };
        if (at.ToUnixTimeMilliseconds() < state.Timed.AcceptedAtMs) throw new InvalidDataException("Timed dress business clock moved backwards.");
        Pay(world, 4, source, 1);
        var item = Domain(world).Dresses.SingleOrDefault(x => x.DressId == request.DressId);
        if (item?.OwnershipMode == 1)
            Add(world, 4, Catalog.Get(request.DressId).RepeatItemDefinitionId, 1);
        else
        {
            if (item is null)
            {
                item = state.Timed.Dormant.Remove(request.DressId, out var dormant)
                    ? PlayerDressState.Parser.ParseFrom(dormant) : new PlayerDressState { DressId = request.DressId, StrengthenLevel = 1 };
                Domain(world).Dresses.Add(item);
            }
            item.OwnershipMode = timed is null ? 1u : 2u;
            item.ExpiresAtUnixSeconds = timed is null ? 0 : checked(Math.Max(at.ToUnixTimeSeconds(), item.ExpiresAtUnixSeconds) + checked((long)timed.DurationSeconds));
            if (!state.Investments.TryGetValue(request.DressId, out var investment))
            { investment = new() { OriginalCommodityId = source, ActivationOperationId = Convert.ToHexString(request.OperationId.Span) }; state.Investments.Add(request.DressId, investment); }
            investment.OriginalCommodityId = source;
            investment.ActivationOperationId = Convert.ToHexString(request.OperationId.Span);
        }
        state.Timed.Sequence = checked(state.Timed.Sequence + 1);
        state.Timed.AcceptedAtMs = at.ToUnixTimeMilliseconds();
    }
}

