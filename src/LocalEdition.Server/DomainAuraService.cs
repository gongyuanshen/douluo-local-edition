using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Growth.V1;

namespace LocalEdition.Server;

public sealed class DomainAuraService
{
    private readonly LocalStore _store;
    private readonly HeroDevelopmentService _heroes;
    private readonly HeroGrowth _growth;

    public DomainAuraService(LocalStore store, TimeProvider clock, HeroDevelopmentService heroes, HeroGrowth growth)
    { _store = store; _heroes = heroes; _growth = growth; }

    public GetGrowthStateResponse Read(ulong accountId, GetGrowthStateRequest request)
    {
        if (!request.Equals(new GetGrowthStateRequest { HeroInstanceId = request.HeroInstanceId }))
            throw new CommandRejectedException(ResultCode.BadPayload, "领域读取包含未知请求字段。");
        var (_, world, hero, _, _) = _heroes.ReadRole(_store.Read(), accountId, request.HeroInstanceId == 0 ? 1 : request.HeroInstanceId);
        // Only the implemented domain is populated; no success state is fabricated for other growth systems.
        return new GetGrowthStateResponse { State = new GrowthState { DomainAura = _growth.DomainAura.State(world, hero.HeroInstanceId) } };
    }
}
