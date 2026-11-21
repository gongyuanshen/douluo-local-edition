using System.Globalization;

namespace LocalEdition.Server;

public sealed partial class EquipmentService
{
    // Owned by one source-replay call over its detached, authenticated history.
    // It cannot survive into the next request or accept another history/catalog.
    internal sealed class PaidHistoryScope(SaveData history,EquipmentCatalog catalog)
    {
        private readonly Dictionary<string,PaidLedger> ledgers=new(StringComparer.Ordinal);
        private readonly byte[] signingKey=(byte[])history.TicketSigningKey.Clone();
        private readonly ulong[] owners=history.Accounts.Select(row=>row.AccountId).ToArray();
        private readonly Dictionary<string,PaidOperationInput> inputs=history.Operations
            .Where(row=>row.Value.ReceiptFormat==PaidHistoryFormat)
            .ToDictionary(row=>row.Key,row=>PaidOperationInput.Capture(row.Value),StringComparer.Ordinal);
        internal PaidLedger Read(SaveData actual,EquipmentCatalog actualCatalog,ulong accountId,KeyValuePair<string,OperationRecord>[] operations)
        {
            if(!ReferenceEquals(actual,history)||!ReferenceEquals(actualCatalog,catalog))
                throw new InvalidDataException("Equipment replay scope belongs to another authenticated history or source catalog.");
            if(!signingKey.AsSpan().SequenceEqual(history.TicketSigningKey)||!owners.SequenceEqual(history.Accounts.Select(row=>row.AccountId)))
                throw new InvalidDataException("Equipment replay history changed its receipt-signing or account boundary during validation.");
            foreach(var row in operations)
                if(!history.Operations.TryGetValue(row.Key,out var actualOperation)||!ReferenceEquals(actualOperation,row.Value)||
                    !inputs.TryGetValue(row.Key,out var input)||!input.Matches(row.Value))
                    throw new InvalidDataException("Equipment paid receipt input changed during its source-replay validation scope.");
            var key=accountId.ToString(CultureInfo.InvariantCulture)+"\n"+string.Join("\n",operations.Select(row=>row.Key));
            if(ledgers.TryGetValue(key,out var ledger))return ledger;
            ledger=ReadPaidLedger(history,operations,catalog);
            ledgers.Add(key,ledger);
            return ledger;
        }
        // These are every OperationRecord input consumed by ValidatePaidOperation/PaidTargets.
        // Response holds the complete paid request, worlds, investments and cursors; freeze its bytes too.
        private sealed record PaidOperationInput(string RequestSha256,byte[] Response,long CommittedAtMs,
            string? RuleVersion,string? SourceSha256,string? Format)
        {
            internal static PaidOperationInput Capture(OperationRecord row)=>new(row.RequestSha256,(byte[])row.Response.Clone(),
                row.CommittedAtMs,row.EquipmentRuleVersion,row.EquipmentSourceSha256,row.ReceiptFormat);
            internal bool Matches(OperationRecord row)=>RequestSha256==row.RequestSha256&&Response.AsSpan().SequenceEqual(row.Response)&&
                CommittedAtMs==row.CommittedAtMs&&RuleVersion==row.EquipmentRuleVersion&&SourceSha256==row.EquipmentSourceSha256&&Format==row.ReceiptFormat;
        }
    }
}
