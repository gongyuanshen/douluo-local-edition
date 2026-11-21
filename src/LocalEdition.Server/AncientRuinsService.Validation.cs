using System.Text.Json;
using DLHH.Protocol.AncientRuins.V1;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Formation.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class AncientRuinsService
{
    public static void ValidateShape(SaveData data)
    {
        foreach(var account in data.Accounts.Where(a=>a.AncientRuins is not null)){
            var state=account.AncientRuins!;
            if(account.World is null||state.RuleVersion!=AncientRuinsCatalog.Version||state.SourceSha256!=AncientRuinsCatalog.ManifestSha256||state.Sequence==0||state.BusinessDay==0||state.BattleRemaining>15||state.FreeResetUsed>1||state.PaidResetCount>2||state.Score>144||state.HighestScore<state.Score||state.HighestScore>144||state.Guards.Length!=12||state.Guards.Select(g=>g.TargetId).Order().Where((id,index)=>id!=index+1).Any()||state.Guards.Select(g=>g.NpcId).Distinct().Count()!=12||state.ClaimedBoxes.Distinct().Count()!=state.ClaimedBoxes.Length||state.ClaimedBoxes.Any(id=>id is <1 or >5)||state.Score!=(ulong)state.Guards.Count(g=>g.Passed)*12)
                throw new InvalidDataException("Ancient-ruins persisted source,state,counters,guards or score disagree.");
            foreach(var guard in state.Guards){
                var player=ArenaPlayer.Parser.ParseFrom(guard.Player);
                if(guard.NpcId is <1 or >5000||guard.Actors.Length==0||guard.CurrentHealth.Length!=guard.Actors.Length||player.PlayerId!=guard.NpcId||!player.Robot||player.Lineup.Count!=guard.Actors.Length||guard.Passed&&(!guard.Unlocked||guard.CurrentHealth.Any(h=>h!=0))||!guard.Passed&&guard.CurrentHealth.All(h=>h==0))throw new InvalidDataException("Ancient-ruins frozen guardian identity,lineup or health disagree.");
                for(var i=0;i<guard.Actors.Length;i++)if(guard.CurrentHealth[i]>HeroSummary.Parser.ParseFrom(guard.Actors[i].HeroSnapshot).Health)throw new InvalidDataException("Ancient-ruins remaining health exceeds frozen source maximum.");
            }
        }
    }

    public static void ValidateOperationSource(OperationRecord operation)
    {
        var receipt=operation.AncientRuinsReceipt;
        if(receipt is null){if(operation.ReceiptFormat==ReceiptFormat)throw new InvalidDataException("Ancient-ruins receipt body is missing.");return;}
        if(operation.ReceiptFormat!=ReceiptFormat||receipt.Version!=AncientRuinsCatalog.Version||receipt.SourceSha256!=AncientRuinsCatalog.ManifestSha256||receipt.RoleInputs is null)throw new InvalidDataException("Ancient-ruins receipt source,format or required paid-history inputs changed.");
    }

    public static void ValidateCommitted(OperationRecord operation,ByteString operationId,uint command)
    {
        ValidateOperationSource(operation);var r=operation.AncientRuinsReceipt??throw new InvalidDataException("Ancient-ruins command lacks canonical receipt.");
        var request=ExecuteAncientRuinsRequest.Parser.ParseFrom(r.Request);ValidateRequest(request);var response=BattleResult.Parser.ParseFrom(r.Response);var commit=AncientRuinsCommit.Parser.ParseFrom(response.StateOps);
        if(command!=271||!request.OperationId.Equals(operationId)||operation.RequestSha256!=Hash(r.Request)||!operation.Response.SequenceEqual(r.Response)||operation.CommittedAtMs!=r.AtMs||r.BeforeAccount.AccountId!=r.AccountId||r.AfterAccount.AccountId!=r.AccountId||commit.Replayed||!commit.OperationId.Equals(operationId)||commit.Action!=request.Action||commit.State is null||commit.Grant is null||r.AfterAccount.AncientRuins is null||r.AfterAccount.AncientRuins.Sequence!=(r.BeforeAccount.AncientRuins?.Sequence??0)+1||request.Action!=AncientRuinsAction.Challenge&&(response.FrozenScript.Length!=0||r.Actors.Length!=0||r.BattleDraws.Length!=0)||request.Action==AncientRuinsAction.Challenge&&(response.FrozenScript.Length==0||response.Compression!=BattleScriptCompression.Gzip||r.Actors.Length==0))throw new InvalidDataException("Ancient-ruins canonical command/request/response/account/sequence/script binding differs.");
    }

    public void ValidateSourceReceipts(SaveData data)
    {
        ValidateShape(data);
        foreach(var account in data.Accounts){
            AncientRuinsAccountState? previous=null;
            var receipts=data.Operations.Where(row=>row.Value.AncientRuinsReceipt?.AccountId==account.AccountId).Select(row=>(row.Key,Operation:row.Value,Receipt:row.Value.AncientRuinsReceipt!)).OrderBy(row=>row.Receipt.AfterAccount.AncientRuins!.Sequence).ToArray();
            foreach(var row in receipts){
                var r=row.Receipt;var request=ExecuteAncientRuinsRequest.Parser.ParseFrom(r.Request);ValidateCommitted(row.Operation,request.OperationId,271);
                if(row.Key!=Key(account.AccountId,request.OperationId)||!Same(previous,r.BeforeAccount.AncientRuins))throw new InvalidDataException("Ancient-ruins adjacent domain history or operation owner changed.");
                var before=Copy(r.BeforeAccount);var world=World(before);var key=Key(account.AccountId,request.OperationId);var history=r.RoleInputs.Restore(before,data,key);var rewardIndex=0;var battleIndex=0;
                int Reward(int upper)=>ReadTape(r.RewardDraws,ref rewardIndex,upper);
                int Combat(int upper)=>ReadTape(r.BattleDraws,ref battleIndex,upper);
                var expected=Reduce(data,before,world,request,DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs),Reward,Combat,history,out var actors);before.World=world.ToByteArray();
                if(rewardIndex!=r.RewardDraws.Length||battleIndex!=r.BattleDraws.Length||!Same(actors,r.Actors)||!expected.ToByteArray().SequenceEqual(r.Response)||!Same(before,r.AfterAccount))throw new InvalidDataException("Ancient-ruins actual source transition,fees,draws,full frozen battle or grant does not reproduce.");
                previous=r.AfterAccount.AncientRuins;
            }
            if(!Same(previous,account.AncientRuins))throw new InvalidDataException("Ancient-ruins current domain lacks its complete canonical operation history.");
        }
    }

    private static int ReadTape(AncientRuinsDraw[] tape,ref int index,int upper){if(index>=tape.Length||tape[index].UpperBound!=upper||tape[index].Value<0||tape[index].Value>=upper)throw new InvalidDataException("Ancient-ruins source RNG tape is missing,reordered or out of range.");return tape[index++].Value;}
    private static DungeonBattleActorSnapshot FreezeNpc(BattleCombatant a)=>new(a.Hero.ToByteArray(),a.Position,a.Faction,a.ModelId,a.DisplayQuality,a.PhysicalDamage,a.Skills,a.InitialRage,a.RoundRage,a.Boss){RageProfile=a.RageProfile,HitBonusPartsPerMillion=a.HitBonusPartsPerMillion,FusionIdentityId=a.FusionIdentityId,SuperCombinedActivation=a.SuperCombinedActivation,EquipmentPassiveSkillIds=a.EquipmentPassiveSkillIds.ToArray(),EquipmentPassiveRuleVersion=EquipmentBattlePassives.RuleVersion,EquipmentResonance=a.EquipmentResonance,SoulBonePassives=a.SoulBonePassives.ToArray(),SoulBonePassiveRuleVersion=SoulBoneBattlePassives.RuleVersion,SoulBonePassiveSourceSha256=SoulBoneCatalog.ManifestSha256,InitialCurrentHp=a.InitialCurrentHp,EffectImmunities=a.EffectImmunities.ToArray(),NormalActionCycle=a.NormalActionCycle.Count==0?null:a.NormalActionCycle.ToArray(),HiddenWeapon=a.HiddenWeapon,SoulCoreBase=a.SoulCoreBase,Title=a.Title,NightMarketBuffs=a.NightMarketBuffs,DivineWing=a.DivineWing,SoulWeapon=a.SoulWeapon,Dress=a.Dress};
    private static BattleCombatant RestoreActor(DungeonBattleActorSnapshot a)
    {
        DivineWingBattleProfile.ValidateFrozen(a);
        SoulWeaponBattleProfile.ValidateFrozen(a);
        DressBattleProfile.ValidateFrozen(a);
        if(a.RageProfile is null||a.HitBonusPartsPerMillion is null||a.FusionIdentityId is null||a.SuperCombinedActivation is null||a.EquipmentPassiveSkillIds is null||a.SoulBonePassives is null||a.EffectImmunities is null)throw new InvalidDataException("Ancient-ruins frozen actor lacks complete engine inputs.");
        return new(HeroSummary.Parser.ParseFrom(a.HeroSnapshot),a.Position,a.Faction,a.ModelId,a.DisplayQuality,a.PhysicalDamage,a.Skills,a.InitialRage,a.RoundRage,a.RageProfile,a.HitBonusPartsPerMillion.Value,a.FusionIdentityId.Value,a.Boss){SuperCombinedActivation=a.SuperCombinedActivation.Value,EquipmentPassiveSkillIds=a.EquipmentPassiveSkillIds,EquipmentResonance=a.EquipmentResonance,SoulBonePassives=a.SoulBonePassives,InitialCurrentHp=a.InitialCurrentHp,EffectImmunities=a.EffectImmunities,NormalActionCycle=a.NormalActionCycle??[],HiddenWeapon=a.HiddenWeapon,SoulCoreBase=a.SoulCoreBase,Title=a.Title,NightMarketBuffs=a.NightMarketBuffs,DivineWing=a.DivineWing,SoulWeapon=a.SoulWeapon,Dress=a.Dress};
    }
}
