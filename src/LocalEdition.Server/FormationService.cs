using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class FormationService(LocalStore store, HeroDevelopmentService heroes, HeroGrowth growth)
{
    public UpdateFormationResponse Update(ulong accountId, UpdateFormationRequest request) => store.Commit(data =>
    {
        // Formation edits do not change paid soul-tool receipts; the owning commit still validates all signatures.
        var (account, world, _, partners, _) = heroes.ReadRole(data, accountId, soulToolAuditAlreadyChecked: true);
        var owned = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToArray();
        var error = FormationRules.Error(request.Formation, owned, world.Profile.Baseline.Role.Level);
        if (error is not null) throw new CommandRejectedException(ResultCode.InvalidFormation, error);

        // Command 13 carries an absolute snapshot, with no operation ID or previous-version cursor.
        world.Formation.Baseline.Formations[0] = request.Formation.Clone();
        growth.ApplyFormation(world, partners, heroes.CurrentHeartMethods(account));
        account.World = world.ToByteArray();
        var response = new UpdateFormationResponse
        {
            Formation = world.Formation.Baseline.Formations[0].Clone(),
            CombatPower = world.Formation.Baseline.CombatPower
        };
        response.AffectedHeroes.Add(world.Heroes.SelectMany(block => block.BaselineChunk.Heroes)
            .OrderBy(hero => hero.HeroInstanceId).Select(hero => hero.Clone()));
        return response;
    });
}
