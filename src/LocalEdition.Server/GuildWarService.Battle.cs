using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
using System.Security.Cryptography;
using System.Text.Json;
namespace LocalEdition.Server;
public sealed partial class GuildWarService
{
    private GuildWarBattleFact Run(SaveData data,AccountRecord account,EnterWorldResponse world,DateTimeOffset now,ulong sequence,GuildWarTargetRequest q,GuildWarMemberSnapshot defender,ulong hp,IReadOnlyList<string> equipmentKeys)
    {
        var players=(dungeon??throw new InvalidOperationException("War attack requires the actual battle engine.")).PrepareCurrentBattlePlayersWithEquipmentKeys(data,account,world,now,equipmentKeys,dressPvp:true);
        var defenderBuffs=NightMarketBuffEffects.AtSignedPrefix(data,defender.AccountId,null,now);
        var enemies=DefenseActors(data,defender,now,defenderBuffs);
        var run=DungeonBattleSimulation.Simulate(sequence,new BattleScenario(GuildWarCatalog.StageId,GuildWarCatalog.Version){BattleType=19},players.Concat(enemies).ToArray(),draw??RandomNumberGenerator.GetInt32);
        return Facts(sequence,q,defender,hp,run) with{DefenderBuffState=defenderBuffs};
    }
    private IReadOnlyList<BattleCombatant> DefenseActors(SaveData data,GuildWarMemberSnapshot defender,DateTimeOffset acceptedAt,NightMarketBuffState? buffs)
    {
        if(defender.BaseAccount is null)
        {
            if(defender.BaseInputs is not null||defender.BaseOperationKey is not null||buffs is not null)
                throw new InvalidDataException("War timed defense lacks its original frozen formation base.");
            return defender.Actors.Select(WorldBossService.RestoreActor).Select(actor=>actor with{Position=actor.HiddenWeapon is null?checked(actor.Position+6):14u}).ToArray();
        }
        var (account,world,selection,baseAt)=DefenseBase(data,defender);
        if(buffs is not null)NightMarketBuffEffects.Bind(world,buffs);
        else if(NightMarketBuffEffects.Read(world) is not null)throw new InvalidDataException("War defense removed an actual preceding signed Buff timeline.");
        var title=defender.Actors.Where(actor=>actor.HiddenWeapon is null).Select(actor=>actor.Title?.Title).FirstOrDefault();
        var actors=(dungeon??throw new InvalidOperationException("War timed defense requires its real shared formation engine."))
            .PrepareFrozenBaseBattlePlayers(data,account,world,baseAt,acceptedAt,selection,title);
        return actors.Select(actor=>actor with{Position=actor.HiddenWeapon is null?checked(actor.Position+6):14u}).ToArray();
    }
    private static (AccountRecord Account,EnterWorldResponse World,SoulCoreBattleRoleInputs.HistorySelection Selection,DateTimeOffset CapturedAt) DefenseBase(SaveData data,GuildWarMemberSnapshot member)
    {
        if(member.BaseAccount is null||member.BaseInputs is null||member.BaseOperationKey is null||
            !data.Operations.TryGetValue(member.BaseOperationKey,out var origin)||origin.GuildWarReceipt is not {Command:171 or 173} receipt||
            !(receipt.SignupRoster??receipt.Deployment??[]).Any(row=>row.AccountId==member.AccountId&&Same(row,member)))
            throw new InvalidDataException("War defense base has no exact original signed signup/deployment boundary.");
        var account=JsonSerializer.Deserialize<AccountRecord>(member.BaseAccount)??throw new InvalidDataException("War defense base account is null.");
        if(account.AccountId!=member.AccountId)throw new InvalidDataException("War defense base belongs to another actual account.");
        var selection=member.BaseInputs.Restore(account,data,member.BaseOperationKey);var world=WorldService.ReadSavedWorld(account);
        return(account,world,selection,DateTimeOffset.FromUnixTimeMilliseconds(receipt.AtMs));
    }
    private GuildWarBattleFact Facts(ulong sequence,GuildWarTargetRequest q,GuildWarMemberSnapshot defender,ulong hp,DungeonBattleRun run)
    {
        var won=run.Script.Completion==BattleCompletionReason.Victory;var rule=catalog.Tower(q.TowerId);var loss=Math.Min(hp,won?rule.WinDefenseLoss:rule.LossDefenseLoss);
        var damage=run.Actors.Where(x=>x.Position is >=7 and <=12).Aggregate(0UL,(sum,a)=>{var initial=DLHH.Protocol.Formation.V1.HeroSummary.Parser.ParseFrom(a.HeroSnapshot).Health;var final=run.FinalHealthByPosition[a.Position];return checked(sum+(initial>final?initial-final:0));});
        return new(defender.AccountId,defender.GuildId,defender.Generation,q.TowerId,hp,hp-loss,won,damage,won?rule.WinContribution:Math.Max(1UL,rule.WinContribution/10),won?rule.WinGuildExperience:0,won?rule.WinScore:Math.Max(1UL,rule.WinScore/10),won?0:rule.WinScore,run.Actors,run.RandomDraws,run.Script.ToByteArray());
    }
}
