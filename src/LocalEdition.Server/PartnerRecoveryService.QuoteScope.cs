using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.DivineWing.V1;
using DLHH.Protocol.Equipment.V1;
using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.SoulBone.V1;
using DLHH.Protocol.SoulTool.V1;
using DLHH.Protocol.SoulWeapon.V1;
using DLHH.Protocol.World.V1;
using WireCommand = Douluo.Reborn.ServerApi.NewServer.CommandId;

namespace LocalEdition.Server;

internal static class PartnerDisposalPreviewScope
{
    internal sealed record Target(ulong Id,uint Level,ulong Experience,bool RecoveryBlocked,bool SpecialTrainingLocked,string Cultivation);

    internal static int OwnedCount(EnterWorldResponse world)=>world.Heroes.Sum(block=>block.BaselineChunk.Heroes.Count);

    internal static Target[] Targets(AccountRecord account,EnterWorldResponse world,GetPartnerDevelopmentStateResponse partners,ulong[] ids)
    {
        var idSet = ids.ToHashSet();
        var owned = new Dictionary<ulong, DLHH.Protocol.Formation.V1.HeroSummary>(idSet.Count);
        foreach (var block in world.Heroes)
            foreach (var hero in block.BaselineChunk.Heroes)
                if (idSet.Contains(hero.HeroInstanceId))
                    owned.Add(hero.HeroInstanceId, hero);
        var states = new Dictionary<ulong, PartnerDevelopmentState>(idSet.Count);
        foreach (var state in partners.States)
            if (idSet.Contains(state.HeroInstanceId))
                states.Add(state.HeroInstanceId, state);
        return ids.Select(id=>{
            var hero=owned[id];
            return new Target(id,hero.Level,hero.Experience,hero.RecoveryBlocked,hero.SpecialTrainingLocked,
                PartnerInvestmentLedger.History(account,hero,states[id]));
        }).ToArray();
    }

    internal static string[] OperationKeys(SaveData data,ulong owner,HashSet<ulong> ids)
    {
        var prefix=owner.ToString(CultureInfo.InvariantCulture)+"/";
        return data.Operations.Where(row=>row.Key.StartsWith(prefix,StringComparison.Ordinal)&&Touches(row.Key,row.Value,ids))
            .Select(row=>row.Key).Order(StringComparer.Ordinal).ToArray();
    }

    internal static bool Touches(string key,OperationRecord record,HashSet<ulong> ids)
    {
        if(record.PartnerInvestment is {} investment &&
            (ids.Contains(investment.HeroInstanceId)||investment.Consumed.Any(snapshot=>ids.Contains(snapshot.HeroInstanceId))))return true;
        if(record.PartnerRecovery is {} recovery &&
            (recovery.Plan.RemovedIds.Any(ids.Contains)||recovery.HistoriesAfter.Keys.Any(ids.Contains)))return true;
        if(record.ForbiddenReceipt is {} patrol && patrol.Command==(ushort)WireCommand.ExecuteForbiddenLandAction &&
            ExecuteForbiddenLandActionRequest.Parser.ParseFrom(patrol.Request).StartPatrol is {} dispatch &&
            dispatch.Plan.Any(entry=>ids.Contains(entry.PartnerInstanceId)))return true;

        // A valid preview starts with no attachments. The original positive assignment records the start of any attach/detach round trip.
        var command=key.AsSpan(key.IndexOf('/')+1);
        var slash=command.IndexOf('/');
        if(slash<0)throw new InvalidDataException($"Partner preview cannot classify malformed operation key {key}.");
        if(!ushort.TryParse(command[..slash],NumberStyles.None,CultureInfo.InvariantCulture,out var commandId))return false;
        return (WireCommand)commandId switch
        {
            WireCommand.ChangeEquipmentLoadout=>ChangeEquipmentLoadoutResponse.Parser.ParseFrom(record.Response).Equipment.Any(item=>ids.Contains(item.OwnerHeroInstanceId)),
            WireCommand.ChangeSoulBoneLoadout=>ids.Contains(ChangeSoulBoneLoadoutRequest.Parser.ParseFrom(Request(record,key)).HeroInstanceId),
            WireCommand.ChangeSoulToolPlacement=>ids.Contains(ChangeSoulToolPlacementRequest.Parser.ParseFrom(Request(record,key)).HeroInstanceId),
            WireCommand.ChangeDivineWingLoadout=>ids.Contains(ChangeDivineWingLoadoutRequest.Parser.ParseFrom(Request(record,key)).HeroInstanceId),
            WireCommand.ChangeSoulWeaponLoadout=>ids.Contains(ChangeSoulWeaponLoadoutRequest.Parser.ParseFrom(Request(record,key)).HeroInstanceId),
            _=>false
        };
    }

    private sealed record FrozenLoadout(byte[] Request);
    private static byte[] Request(OperationRecord record,string key)=>
        JsonSerializer.Deserialize<FrozenLoadout>(record.Response)?.Request is {Length:>0} request?request:
            throw new InvalidDataException($"Partner preview operation {key} lacks its frozen attachment request.");
}
