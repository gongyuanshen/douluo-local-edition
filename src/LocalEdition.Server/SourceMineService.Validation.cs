using System.Globalization;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Resource.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SourceMineService
{
    internal static bool IsReceipt(OperationRecord record) => record.ReceiptFormat is Version or EventFormat || record.SourceMineTransaction is not null || record.SourceMineEvent is not null;
    private static bool Same(SourceMineAccountState? a,SourceMineAccountState? b) => JsonSerializer.Serialize(a)==JsonSerializer.Serialize(b);
    private static Func<int,int> ReplaySamples(int[] samples,out Action finished)
    {
        var offset=0;
        finished=()=> {if(offset!=samples.Length) throw new InvalidDataException("Source-mine receipt has extra unused random samples.");};
        return bound=> {if(offset>=samples.Length) throw new InvalidDataException("Source-mine receipt lost a frozen random sample.");var n=samples[offset++];if(n<0||n>=bound) throw new InvalidDataException("Source-mine receipt has an out-of-range frozen sample.");return n;};
    }
    public static void ValidateOperation(OperationRecord record,string key,ushort command)
    {
        if(!IsReceipt(record)) return;
        try
        {
            if(record.SourceMineTransaction is {} tx && record.SourceMineEvent is null && record.ReceiptFormat==Version && command==179)
            {
                var request=ExecuteActivityActionRequest.Parser.ParseFrom(tx.Request);ValidateWire(request,tx.Request);
                var account=Before(tx.BeforeAccount);var world=WorldService.ReadSavedWorld(account);
                if(tx.SourceSha256!=SourceMineCatalog.SourceSha256 || key!=Key(account.AccountId,request.OpId) || record.RequestSha256!=FormationReceiptPolicy.Hash(tx.Request) ||
                    record.ResourceRuleVersion!=BanxiaResourceCatalog.Version || record.ResourceSourceSha256!=BanxiaResourceCatalog.ManifestSha256 || tx.WindowOpenedAtMs<=0 || tx.Samples is null) throw new InvalidDataException("Source-mine exact source/request identity changed.");
                var draw=ReplaySamples(tx.Samples,out var finished);
                var rows=Change(account,world,request,key,tx.WindowOpenedAtMs,record.CommittedAtMs,draw,live:false,longStageSeconds:tx.LongStageSeconds);finished();
                var response=ExecuteActivityActionResponse.Parser.ParseFrom(record.Response);
                if(response.Grant is null || !response.Grant.Rewards.SequenceEqual(rows) || !Response(account,request,tx.WindowOpenedAtMs,record.CommittedAtMs,response.Grant,tx.LongStageSeconds).ToByteArray().AsSpan().SequenceEqual(record.Response)) throw new InvalidDataException("Source-mine response differs from original request, sample or transition.");
                return;
            }
            if(record.SourceMineEvent is {} ev && record.SourceMineTransaction is null && record.ReceiptFormat==EventFormat && command==0 && ev.SourceSha256==SourceMineCatalog.SourceSha256 && ev.Kind is "open" or "expire")
            {
                var account=Before(ev.BeforeAccount);
                if(ev.WindowOpenedAtMs<=0 || record.CommittedAtMs<ev.WindowOpenedAtMs || key!=EventKey(account.AccountId,ev.Kind,ev.Cause) || record.RequestSha256!=FormationReceiptPolicy.Hash(ev.Cause)) throw new InvalidDataException("Source-mine event identity/source/time changed.");
                if(ev.Kind=="open")
                {
                    var request=DLHH.Protocol.Profile.V1.CreateRoleRequest.Parser.ParseFrom(ev.Cause);
                    if(account.SourceMine is not null || ev.SelectionKey!="" || request.CreationId.Length!=16 || account.CreationId is null || !account.CreationId.AsSpan().SequenceEqual(request.CreationId.Span) || account.CreationRequestHash!=FormationReceiptPolicy.Hash(ev.Cause) || !record.Response.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(InitialState()))) throw new InvalidDataException("Source-mine opening has no actual unique creation cause.");
                }
                else
                {
                    var attempt=Active(account.SourceMine ?? throw new InvalidDataException("Source-mine expiry has no activated state."));
                    if(attempt is null || ev.SelectionKey!=attempt.SelectionKey || !ev.Cause.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(ev.SelectionKey))) throw new InvalidDataException("Source-mine expiry source is not its genuine unfinished payment.");
                    var reward=Expire(account,key,ev.WindowOpenedAtMs,record.CommittedAtMs);
                    if(!record.Response.AsSpan().SequenceEqual(reward.ToByteArray())) throw new InvalidDataException("Source-mine expiry claim amount/identity changed.");
                }
                return;
            }
            throw new InvalidDataException("Source-mine receipt format/command/context disagree.");
        }
        catch(Exception error) when(error is CommandRejectedException or InvalidProtocolBufferException or ArgumentException or JsonException)
        {throw new InvalidDataException("Source-mine signed receipt has invalid original input.",error);}
    }
    public static void ValidateState(SaveData data)
    {
        var activation=data.FormationReceiptAudit!.SourceMine!;var audit=data.FormationReceiptAudit;
        var states=activation.ExistingRoleIds.ToDictionary(id=>id,_=>InitialState());var seen=new HashSet<string>();var last=activation.AtMs;
        // Full protected-prefix hashing deliberately checks order, not merely receipt counts.
        for(var index=0;index<audit.CurrentReceipts.Length;index++)
        {
            var entry=audit.CurrentReceipts[index];var record=data.Operations[entry.OperationKey];
            if(!IsReceipt(record)) continue;
            ValidateOperation(record,entry.OperationKey,entry.Command);
            var tx=record.SourceMineTransaction;var ev=record.SourceMineEvent;
            var account=Before(tx?.BeforeAccount??ev!.BeforeAccount);
            var count=tx?.BeforeReceiptCount??ev!.BeforeReceiptCount;var hash=tx?.BeforeReceiptSha256??ev!.BeforeReceiptSha256;var opening=tx?.WindowOpenedAtMs??ev!.WindowOpenedAtMs;
            if(index<activation.BeforeReceiptCount || !seen.Add(entry.OperationKey) || account.AccountId!=entry.AccountId || record.CommittedAtMs<last || opening!=activation.AtMs || count!=index || hash!=FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..index]) || entry.RecordSha256!=FormationReceiptPolicy.RecordHash(record) || !Same(account.SourceMine,states.GetValueOrDefault(entry.AccountId))) throw new InvalidDataException("Source-mine original owner, time, activation, state or complete preceding registry prefix changed.");
            if(tx is not null)
            {
                var draw=ReplaySamples(tx.Samples,out var finished);
                Change(account,WorldService.ReadSavedWorld(account),ExecuteActivityActionRequest.Parser.ParseFrom(tx.Request),entry.OperationKey,opening,record.CommittedAtMs,draw,live:false,longStageSeconds:tx.LongStageSeconds);finished();
                states[entry.AccountId]=account.SourceMine!;
            }
            else if(ev!.Kind=="open")
            {
                var current=data.Accounts.Single(x=>x.AccountId==entry.AccountId);
                if(states.ContainsKey(entry.AccountId) || current.CreationRequestHash!=account.CreationRequestHash || current.CreationId is null || !current.CreationId.AsSpan().SequenceEqual(account.CreationId)) throw new InvalidDataException("Source-mine new-role event differs from actual persistent creation identity.");
                states.Add(entry.AccountId,InitialState());
            }
            else {Expire(account,entry.OperationKey,opening,record.CommittedAtMs);states[entry.AccountId]=account.SourceMine!;}
            last=record.CommittedAtMs;
        }
        if(seen.Count!=data.Operations.Values.Count(IsReceipt) || data.Accounts.Any(account=>!Same(account.SourceMine,states.GetValueOrDefault(account.AccountId)) || account.World is not null && account.CreationId is not null && !states.ContainsKey(account.AccountId))) throw new InvalidDataException("Source-mine physical role/attempt/offer history differs from complete signed history.");
    }
    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        FormationReceiptPolicy.Validate(data, startupAudit);
        if(data.FormationReceiptAudit?.SourceMine is null) return;
        ValidateState(data);
        foreach(var entry in data.FormationReceiptAudit.CurrentReceipts)
        {
            var record=data.Operations[entry.OperationKey];if(record.SourceMineTransaction is not {} tx) continue;
            var account=Before(tx.BeforeAccount);var world=WorldService.ReadSavedWorld(account);var request=ExecuteActivityActionRequest.Parser.ParseFrom(tx.Request);
            var draw=ReplaySamples(tx.Samples,out var finished);
            var response=Apply(account,world,request,entry.OperationKey,tx.WindowOpenedAtMs,record.CommittedAtMs,draw,live:false,longStageSeconds:tx.LongStageSeconds);finished();
            if(!response.ToByteArray().AsSpan().SequenceEqual(record.Response)) throw new InvalidDataException("Source-mine original complete Grant/projection cannot be reconstructed from actual input and frozen samples.");
        }
    }
}
