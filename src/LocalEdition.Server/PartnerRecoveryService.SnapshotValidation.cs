using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class PartnerRecoveryService
{
    private static T RequireRow<T>(IEnumerable<T> candidates,string key,string description) where T:class
    {
        using var rows=candidates.GetEnumerator();
        if(!rows.MoveNext())throw new InvalidDataException($"Partner recovery receipt {key} is missing {description}.");
        var row=rows.Current;
        if(rows.MoveNext())throw new InvalidDataException($"Partner recovery receipt {key} has duplicate {description}.");
        return row;
    }

    private static HeroSummary RequireTarget(EnterWorldResponse world,ulong id,string key,string side)=>
        RequireRow(world.Heroes.SelectMany(block=>block.BaselineChunk.Heroes).Where(hero=>hero.HeroInstanceId==id),key,$"{side} partner {id}");

    private static CurrencyBalance RequireDiamonds(EnterWorldResponse world,string key,string side)=>RequireRow(
        (world.Wallet?.Baseline?.Currencies??throw new InvalidDataException($"Partner recovery receipt {key} is missing {side} wallet."))
        .Where(currency=>currency.CurrencyId==3),key,$"{side} diamond currency 3");

    private static EnterWorldResponse ReadRecoveryWorld(byte[] bytes,string key,string side)
    {
        var world=ReadRecoverySnapshot(EnterWorldResponse.Parser,bytes,key,$"{side} world");
        if(world.Profile?.Baseline?.Role is null || world.Heroes.Any(block=>block.BaselineChunk is null))
            throw new InvalidDataException($"Partner recovery receipt {key} has malformed {side} world role or hero blocks.");
        return world;
    }

    private static GetPartnerDevelopmentStateResponse ReadRecoveryPartners(byte[] bytes,string key,string side)=>
        ReadRecoverySnapshot(GetPartnerDevelopmentStateResponse.Parser,bytes,key,$"{side} partner development");

    private static T ReadRecoverySnapshot<T>(MessageParser<T> parser,byte[] bytes,string key,string description) where T:IMessage<T>
    {
        if(bytes is null)throw new InvalidDataException($"Partner recovery receipt {key} is missing {description} snapshot.");
        try{return parser.ParseFrom(bytes);}
        catch(InvalidProtocolBufferException error){throw new InvalidDataException($"Partner recovery receipt {key} has malformed {description} snapshot.",error);}
    }

    private static void ValidateFrozenSnapshots(PartnerRecoveryReceipt receipt,string key)
    {
        const string beforeSide="before recovery",afterSide="after recovery";
        var before=ReadRecoveryWorld(receipt.WorldBefore,key,beforeSide);
        var after=ReadRecoveryWorld(receipt.WorldAfter,key,afterSide);
        if(before.Profile.Baseline.Role.PlayerId!=receipt.AccountId||after.Profile.Baseline.Role.PlayerId!=receipt.AccountId)
            throw new InvalidDataException($"Partner recovery receipt {key} has before/after worlds belonging to another role.");
        _=RequireDiamonds(before,key,beforeSide);_=RequireDiamonds(after,key,afterSide);
        var partnersBefore=ReadRecoveryPartners(receipt.PartnersBefore,key,beforeSide);
        var partnersAfter=ReadRecoveryPartners(receipt.PartnersAfter,key,afterSide);
        var created=receipt.Plan.CreatedHeroes.Select(bytes=>ReadRecoverySnapshot(HeroSummary.Parser,bytes,key,"created partner"))
            .Select(hero=>hero.HeroInstanceId).ToArray();
        var createdSet=created.ToHashSet();
        if(created.Any(id=>id<=1)||createdSet.Count!=created.Length)
            throw new InvalidDataException($"Partner recovery receipt {key} has invalid or duplicate restored partner IDs.");
        var afterHeroIds=after.Heroes.SelectMany(block=>block.BaselineChunk.Heroes).Select(hero=>hero.HeroInstanceId).ToHashSet();
        var afterStateIds=partnersAfter.States.Select(row=>row.HeroInstanceId).ToHashSet();
        foreach(var id in receipt.Plan.RemovedIds)
        {
            _=RequireTarget(before,id,key,beforeSide);
            _=RequireRow(partnersBefore.States.Where(row=>row.HeroInstanceId==id),key,$"{beforeSide} partner development {id}");
            if(!createdSet.Contains(id)&&(afterHeroIds.Contains(id)||afterStateIds.Contains(id)))
                throw new InvalidDataException($"Partner recovery receipt {key} still has consumed partner {id} in an after recovery snapshot.");
        }
        foreach(var id in created)
        {
            _=RequireTarget(after,id,key,afterSide);
            _=RequireRow(partnersAfter.States.Where(row=>row.HeroInstanceId==id),key,$"{afterSide} partner development {id}");
        }
    }
}
