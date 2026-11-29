namespace LocalEdition.Server;

public sealed record GuildWarIncomePrefix(string Version,ulong WarNextSequence);

public static class GuildWarIncome
{
    public const string Version="local-guild-war-income-prefix-v1";
    public static ulong Current(SaveData data)=>data.GuildWar?.NextSequence??0;

    internal static void Capture(SaveData data,OperationRecord record)
    {
        if(record.GuildWarIncomePrefix is not null)throw new InvalidDataException("Only the central protected append may capture a new War income prefix.");
        if(data.GuildWar is {} state)
            record.GuildWarIncomePrefix=new(Version,record.GuildWarReceipt?.Sequence??state.NextSequence);
    }

    public static ulong Before(SaveData data,ulong accountId,ushort command,byte[] rawRequest)
    {
        if(data.GuildWar is not {} state)
        {
            RequireNoPreActivationPrefix(data);
            return 0;
        }
        var audit=data.FormationReceiptAudit??throw new InvalidDataException("Historical War income requires the original protected receipt append order.");
        var hash=FormationReceiptPolicy.Hash(rawRequest);
        var matches=audit.CurrentReceipts.Select((row,index)=>(row,index)).Where(pair=>pair.row.AccountId==accountId && pair.row.Command==command &&
            data.Operations[pair.row.OperationKey].RequestSha256==hash).Take(2).ToArray();
        if(matches.Length!=1)throw MissingIdentity();
        var match=matches[0];
        return Resolve(state,match.row,data.Operations[match.row.OperationKey],match.index);
    }

    private static void RequireNoPreActivationPrefix(SaveData data)
    {
        if(data.Operations.Values.Any(record=>record.GuildWarIncomePrefix is not null))
            throw new InvalidDataException("War income context cannot exist before explicit domain activation.");
    }

    private static InvalidDataException MissingIdentity() =>
        new("Historical War income requires exactly one protected account/command/request identity.");

    private static ulong Resolve(GuildWarWorldState state,LegacyFormationReceipt row,OperationRecord record,int index)
    {
        if(row.RecordSha256!=FormationReceiptPolicy.RecordHash(record))throw new InvalidDataException("War prefix source record differs from its protected hash.");
        if(index<state.ActivationReceiptFloor)
        {
            if(record.GuildWarIncomePrefix is not null)throw new InvalidDataException("A pre-activation operation acquired a later War income prefix.");
            return 0;
        }
        var prefix=record.GuildWarIncomePrefix;
        if(prefix is null || prefix.Version!=Version || prefix.WarNextSequence==0 || prefix.WarNextSequence>state.NextSequence)
            throw new InvalidDataException("A post-activation source receipt lacks its explicit frozen War income prefix.");
        return prefix.WarNextSequence;
    }

    // The audited operations and append registry must remain unchanged for this validation run.
    internal sealed class History
    {
        private readonly GuildWarWorldState? _state;
        private readonly Dictionary<(ulong Account,ushort Command,string RequestHash),
            (LegacyFormationReceipt Row,OperationRecord Record,int Index)?> _sources=[];

        internal History(SaveData data)
        {
            _state=data.GuildWar;
            if(_state is null)
            {
                RequireNoPreActivationPrefix(data);
                return;
            }
            var audit=data.FormationReceiptAudit??throw new InvalidDataException("Historical War income requires the original protected receipt append order.");
            for(var index=0;index<audit.CurrentReceipts.Length;index++)
            {
                var row=audit.CurrentReceipts[index];
                var record=data.Operations[row.OperationKey];
                var key=(row.AccountId,row.Command,record.RequestSha256);
                if(!_sources.TryAdd(key,(row,record,index)))
                    _sources[key]=null; // An ambiguous identity must fail even if one of the records is otherwise valid.
            }
        }

        internal ulong Before(ulong accountId,ushort command,byte[] rawRequest)
        {
            if(_state is null)return 0;
            if(!_sources.TryGetValue((accountId,command,FormationReceiptPolicy.Hash(rawRequest)),out var match) || match is not {} source)
                throw MissingIdentity();
            return Resolve(_state,source.Row,source.Record,source.Index);
        }
    }

    public static void Validate(SaveData data)
    {
        if(data.GuildWar is not {} state)
        {
            if(data.Operations.Values.Any(record=>record.GuildWarIncomePrefix is not null))throw new InvalidDataException("War income prefixes require their explicitly activated independent domain.");
            return;
        }
        var audit=data.FormationReceiptAudit??throw new InvalidDataException("War activation requires protected append chronology.");
        var protectedRecords=audit.CurrentReceipts.Select(row=>data.Operations[row.OperationKey]).ToHashSet();
        if(data.Operations.Values.Any(record=>record.GuildWarIncomePrefix is not null && !protectedRecords.Contains(record)))
            throw new InvalidDataException("A War income prefix has no protected append entry.");
        if(state.ActivationReceiptFloor<0 || state.ActivationReceiptFloor>audit.CurrentReceipts.Length)
            throw new InvalidDataException("War activation's signed receipt floor exceeds protected history.");
        GuildWarService.ValidateSystemReceipts(data);
        var systems=state.SystemReceipts.Select(receipt=>receipt.Sequence).ToHashSet();ulong next=1;
        if(systems.Count!=state.SystemReceipts.Count)throw new InvalidDataException("War system events duplicate an independent sequence.");
        for(var index=0;index<audit.CurrentReceipts.Length;index++)
        {
            var record=data.Operations[audit.CurrentReceipts[index].OperationKey];var prefix=record.GuildWarIncomePrefix;
            if(index<state.ActivationReceiptFloor)
            {
                if(prefix is not null || record.GuildWarReceipt is not null)throw new InvalidDataException("War activation changed the old protected receipt prefix.");
                continue;
            }
            if(prefix is null || prefix.Version!=Version)throw new InvalidDataException("A new protected operation is missing its required War income version/prefix.");
            while(next<prefix.WarNextSequence && systems.Contains(next))next=checked(next+1);
            if(prefix.WarNextSequence!=next)throw new InvalidDataException("War income prefix contradicts protected operation and signed system-event order.");
            if(record.GuildWarReceipt is {} own)
            {
                if(own.Sequence!=next)throw new InvalidDataException("War operation prefix must precede its own unique ledger sequence.");
                next=checked(next+1);
            }
        }
        while(systems.Contains(next))next=checked(next+1);
        if(next!=state.NextSequence)throw new InvalidDataException("Protected War income chronology does not end at the actual independent sequence.");
    }
}
