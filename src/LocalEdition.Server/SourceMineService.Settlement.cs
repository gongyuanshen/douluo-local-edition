using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Community.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SourceMineService
{
    public void SettleNow()
    {
        DateTimeOffset now=default;
        store.ResolveOrCommit(data=> { if(data.FormationReceiptAudit?.SourceMine is null) return new object(); now=clock.GetUtcNow();RequireClock(data,now);return HasDue(data,now)?null:new object(); },
            data=> { SettleDue(data,now);return new object(); });
    }
    internal static bool HasDue(SaveData data,DateTimeOffset now) => data.FormationReceiptAudit?.SourceMine is {} activation && now.ToUnixTimeMilliseconds()>=Catalog.WindowEndsAtMs(activation.AtMs) && data.Accounts.Any(x=>x.SourceMine is not null && Active(x.SourceMine) is not null);
    internal static void SettleDue(SaveData data,DateTimeOffset now)
    {
        if(data.FormationReceiptAudit?.SourceMine is not {} activation) return;
        RequireClock(data,now);
        if(!HasDue(data,now)) return;
        foreach(var account in data.Accounts.Where(x=>x.SourceMine is not null && Active(x.SourceMine) is not null).OrderBy(x=>x.AccountId))
        {
            var world=WorldService.ReadSavedWorld(account); var before=Snapshot(account,world);
            var attempt=Active(account.SourceMine!)!;var cause=Encoding.UTF8.GetBytes(attempt.SelectionKey);
            var key=EventKey(account.AccountId,"expire",cause);
            var reward=Expire(account,key,activation.AtMs,now.ToUnixTimeMilliseconds());
            ClaimCenterService.Append(account,reward,key);
            RefreshHome(data,world,now);account.World=world.ToByteArray();
            AppendEvent(data,account,"expire",before,cause,activation.AtMs,attempt.SelectionKey,reward.ToByteArray(),now);
        }
    }
    private static CommunityClaimReward Expire(AccountRecord account,string eventKey,long opening,long at)
    {
        var state=account.SourceMine ?? throw new InvalidDataException("Expiry has no activated source-mine state.");
        var attempt=Active(state) ?? throw new InvalidDataException("Expiry has no genuinely paid unfinished source-mine.");
        var end=Catalog.WindowEndsAtMs(opening);
        if(at<end) throw new InvalidDataException("Source-mine expiry precedes the real global window end.");
        var bp=attempt.Status=="ready"?10000u:attempt.ExpiryRate;
        if(attempt.Status=="running" && bp is not (9000 or 10000 or 11000)) throw new InvalidDataException("Source-mine expiry lost the originally frozen sample.");
        var amount=Catalog.SettlementReward(attempt.Kind,attempt.Row,attempt.Tier,bp).Quantity;
        Replace(state,attempt,attempt with { Status="expired",SettledAtMs=end,Proceeds=amount });
        return new() {EntryId=ClaimCenterService.EntryId(account.AccountId,eventKey),Title="源矿期末收益",Description="真实预存来源："+attempt.SelectionKey,CreatedAtMs=checked((ulong)end),ExpiresAtMs=0,Diamonds=amount};
    }
    internal static void InitializeNewRole(SaveData data,AccountRecord account,DLHH.Protocol.Profile.V1.CreateRoleRequest request,DateTimeOffset now)
    {
        if(data.FormationReceiptAudit?.SourceMine is not {} activation) return;
        RequireClock(data,now);
        if(account.SourceMine is not null || account.CreationId is null || !account.CreationId.AsSpan().SequenceEqual(request.CreationId.Span)) throw new InvalidDataException("Source-mine new-role initialization requires actual unique CreateRole.");
        var world=WorldService.ReadSavedWorld(account);var before=Snapshot(account,world);
        account.SourceMine=InitialState();RefreshHome(data,world,now);account.World=world.ToByteArray();
        AppendEvent(data,account,"open",before,request.ToByteArray(),activation.AtMs,"",JsonSerializer.SerializeToUtf8Bytes(account.SourceMine),now);
    }
    private static void AppendEvent(SaveData data,AccountRecord account,string kind,byte[] before,byte[] cause,long opening,string selectionKey,byte[] response,DateTimeOffset now)
    {
        var audit=data.FormationReceiptAudit!;var key=EventKey(account.AccountId,kind,cause);
        var fact=new SourceMineEvent(kind,SourceMineCatalog.SourceSha256,before,cause,opening,selectionKey,audit.CurrentReceipts.Length,FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts));
        var record=new OperationRecord {ReceiptFormat=EventFormat,RequestSha256=FormationReceiptPolicy.Hash(cause),CommittedAtMs=now.ToUnixTimeMilliseconds(),Response=response,SourceMineEvent=fact};
        data.Operations.Add(key,record);
        if(kind=="open") FormationReceiptPolicy.AddRoleCreationCurrent(data,key,record);
        else FormationReceiptPolicy.AddCurrent(data,key,record);
    }
    private static string EventKey(ulong owner,string kind,byte[] cause) => FormattableString.Invariant($"{owner}/{EventNamespace}/{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{Version}/{owner}/{kind}/")).Concat(cause).ToArray()).AsSpan(0,16))}");
    internal static (ulong Owner,CommunityClaimReward Reward) ClaimRewardSource(string key,OperationRecord record)
    {
        ValidateOperation(record,key,0);
        var fact=record.SourceMineEvent;
        if(fact?.Kind!="expire") throw new InvalidDataException("Claim-center source is not an actual source-mine period-end event.");
        var account=Before(fact.BeforeAccount);
        var reward=Expire(account,key,fact.WindowOpenedAtMs,record.CommittedAtMs);
        if(!reward.ToByteArray().AsSpan().SequenceEqual(record.Response)) throw new InvalidDataException("Source-mine permanent claim debt differs from its exact genuine source.");
        return(account.AccountId,reward);
    }
}
