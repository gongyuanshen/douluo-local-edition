using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.ShenYu.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class RecruitU06Service
{
    public static bool IsReceipt(OperationRecord record)=>record.RecruitU06Receipt is not null||record.ReceiptFormat==RecruitU06Catalog.Version;
    public static void ValidateState(SaveData data) => ValidateState(data, null);

    internal static void ValidateState(SaveData data, SaveData? origin)
    {
        var previousWire = origin?.Accounts.Where(row => row.World is not null).ToDictionary(row => row.AccountId, row => row.World!);
        ShopBaseline Shop(AccountRecord account)
        {
            var wire = account.World!;
            return previousWire is not null && previousWire.TryGetValue(account.AccountId, out var previous) &&
                wire.AsSpan().SequenceEqual(previous)
                ? WorldService.ReadSavedWorldDomains(wire, [EnterWorldResponse.ShopFieldNumber]).Shop.Baseline
                : EnterWorldResponse.Parser.ParseFrom(wire).Shop.Baseline;
        }
        var activation=data.FormationReceiptAudit?.RecruitU06;
        RecruitU06Migration.ValidateActivation(activation);
        if(activation is null)
        {
            if(data.Accounts.Any(x=>x.RecruitU06 is not null||x.World is not null&&Shop(x).RecruitPools.Any(p=>p.PoolId is 3 or 10))||data.Operations.Values.Any(IsReceipt))throw new InvalidDataException("U06 history lost its independent explicit activation.");
            return;
        }
        var byOwner = data.FormationReceiptAudit!.CurrentReceipts
            .Select(row => (row.AccountId, Receipt: data.Operations[row.OperationKey].RecruitU06Receipt))
            .Where(row => row.Receipt is not null).ToLookup(row => row.AccountId, row => row.Receipt!);
        foreach(var account in data.Accounts.Where(x=>x.World is not null))
        {
            var state=account.RecruitU06??throw new InvalidDataException("Activated U06 role has no actual initial state.");ValidateProgress(state);
            var shop=Shop(account);var prayer=shop.RecruitPools.Single(x=>x.PoolId==3);var twenty=shop.RecruitPools.Single(x=>x.PoolId==10);
            if(prayer.FreeUsed!=state.FreeUsed||prayer.FreeReadyAtMs!=state.FreeReadyAtMs||prayer.DrawCount!=state.PrayerCount||prayer.ShenyuLucky!=state.Lucky||twenty.DrawCount!=state.TwentyCount)throw new InvalidDataException("U06 shop projection differs from actual protected counters.");
            var rows=byOwner[account.AccountId];
            var previous=new RecruitU06Progress{BusinessDay=rows.FirstOrDefault()?.Before.BusinessDay??state.BusinessDay};
            foreach(var receipt in rows)
            {
                ValidateProgress(receipt.Before);ValidateProgress(receipt.After);
                if(!EquivalentAfterDay(previous,receipt.Before)||receipt.After.Sequence!=receipt.Before.Sequence+1)throw new InvalidDataException("U06 chronological state history has a missing, rolled-back or invented transition.");previous=receipt.After;
            }
            if(!EquivalentAfterDay(previous,state))throw new InvalidDataException("Current U06 balance/counters differ from the real signed committed sequence.");
        }
        foreach(var(key,record)in data.Operations.Where(x=>IsReceipt(x.Value)))ValidateCommitted(record,key);
    }
    private static bool EquivalentAfterDay(RecruitU06Progress before,RecruitU06Progress after)
    {
        var copy=Copy(before);var order=string.CompareOrdinal(after.BusinessDay,before.BusinessDay);if(order<0)return false;
        if(order>0){copy.BusinessDay=after.BusinessDay;copy.PaidCount=0;copy.FreeUsed=0;}
        return JsonSerializer.SerializeToUtf8Bytes(copy).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(after));
    }
    private static void ValidateProgress(RecruitU06Progress state)
    {
        if(state.Version!=RecruitU06Catalog.Version||!DateOnly.TryParseExact(state.BusinessDay,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out _)||state.PaidCount>50||state.FreeUsed>1||state.FreeUsed>state.PrayerCount||state.Lucky>int.MaxValue||state.FreeReadyAtMs>long.MaxValue||state.TwentyCount%20!=0)throw new InvalidDataException("U06 version, day, exact counters or client ranges are invalid.");
    }
    public static void ValidateCommitted(OperationRecord record,string key)
    {
        var r=record.RecruitU06Receipt??throw new InvalidDataException("U06 protected receipt body is absent.");var parts=key.Split('/');
        if(record.ReceiptFormat!=RecruitU06Catalog.Version||r.Version!=RecruitU06Catalog.Version||r.SourceSha256!=RecruitU06Catalog.SourceSha256||r.AtMs!=record.CommittedAtMs||parts.Length!=3||parts[0]!=r.AccountId.ToString(CultureInfo.InvariantCulture)||parts[1]!=r.Command.ToString(CultureInfo.InvariantCulture)||record.RequestSha256!=FormationReceiptPolicy.Hash(r.Request)||!record.Response.SequenceEqual(r.Response))throw new InvalidDataException("U06 receipt identity, source, request, result or timestamp differs.");
        IMessage request=r.Command switch{70=>RecruitShopRequest.Parser.ParseFrom(r.Request),250=>PrayShenYuRequest.Parser.ParseFrom(r.Request),251=>RedeemShenYuRequest.Parser.ParseFrom(r.Request),_=>throw new InvalidDataException("U06 receipt command is unregistered.")};ValidateRequest(r.Command,request);
        var op=request switch{RecruitShopRequest x=>x.OpId,PrayShenYuRequest x=>x.OpId,RedeemShenYuRequest x=>x.OpId,_=>throw new InvalidDataException("U06 request type differs.")};
        if(op.Length!=16||parts[2]!=Convert.ToHexString(op.Span))throw new InvalidDataException("U06 operation ID differs from its actual request.");
        var body=Response(r.Command,r.Response);var mutation=body switch{RecruitShopResponse x=>x.Mutation,PrayShenYuResponse x=>x.Mutation,RedeemShenYuResponse x=>x.Mutation,_=>throw new InvalidDataException("U06 response type differs.")};
        if(mutation is null||mutation.Replayed||r.Draws.Length!=(r.Command==70?20:r.Command==250?(int)((PrayShenYuRequest)request).Count:0)||EnterWorldResponse.Parser.ParseFrom(r.WorldBefore).Profile.Baseline.Role.PlayerId!=r.AccountId||EnterWorldResponse.Parser.ParseFrom(r.WorldAfter).Profile.Baseline.Role.PlayerId!=r.AccountId)throw new InvalidDataException("U06 frozen real result, samples or world owner differ.");
    }
    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        FormationReceiptPolicy.RequireCurrent(data, startupAudit);ValidateState(data);
        foreach(var entry in data.FormationReceiptAudit!.CurrentReceipts)
        {
            var record=data.Operations[entry.OperationKey];if(record.RecruitU06Receipt is not{} r)continue;ValidateCommitted(record,entry.OperationKey);
            var account=new AccountRecord{AccountId=r.AccountId,Username="frozen-u06-actual-source",PasswordSalt=[],PasswordHash=[],ResumeCredential=[],RegistrationId=[],RegistrationRequestHash="",World=r.WorldBefore.ToArray(),PartnerState=r.PartnersBefore.ToArray(),NextHeroInstanceId=r.NextHeroBefore,RecruitU06=Copy(r.Before),DailyTasks=Copy(r.TasksBefore),HeartMethods=Copy(r.HeartBefore),SoulCore=Copy(r.CoreBefore),Titles=Copy(r.TitlesBefore)};
            var request=r.Command switch{70=>(IMessage)RecruitShopRequest.Parser.ParseFrom(r.Request),250=>PrayShenYuRequest.Parser.ParseFrom(r.Request),251=>RedeemShenYuRequest.Parser.ParseFrom(r.Request),_=>throw new InvalidDataException("U06 receipt command differs.")};
            var queue=new Queue<RecruitU06Draw>(r.Draws);var draws=new List<RecruitU06Draw>();var world=EnterWorldResponse.Parser.ParseFrom(account.World);
            var response=Perform(account,world,r.Command,request,DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs),upper=>{if(queue.Count==0)throw new InvalidDataException("U06 source replay needs an unrecorded random result.");var value=queue.Dequeue();if(value.Upper!=upper)throw new InvalidDataException("U06 random denominator differs from the complete source weights.");return value.Value;},draws);
            if(queue.Count!=0||!Same(draws.ToArray(),r.Draws)||!response.ToByteArray().SequenceEqual(r.Response)||!world.ToByteArray().SequenceEqual(r.WorldAfter)||!account.PartnerState!.SequenceEqual(r.PartnersAfter)||account.NextHeroInstanceId!=r.NextHeroAfter||!Same(account.RecruitU06,r.After)||!Same(account.DailyTasks,r.TasksAfter))throw new InvalidDataException("U06 receipt does not reproduce exact source selection, cost, real grant, counter, attributes and task transition.");
        }
    }
    private static bool Same<T>(T x,T y)=>JsonSerializer.SerializeToUtf8Bytes(x).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(y));
}
