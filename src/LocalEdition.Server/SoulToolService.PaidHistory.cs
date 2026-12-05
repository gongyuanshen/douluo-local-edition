using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed partial class SoulToolService
{
    internal sealed class PaidHistory
    {
        private sealed record Input(LegacyFormationReceipt Row, string Format, string RequestHash, long At, byte[] Response);
        private sealed record Proof(ulong Owner, FormationReceiptAuthority Authority, byte[] AuthorityKey, byte[] TicketKey,
            Input[] Inputs, Dictionary<string, PaidState> Graph);
        private Proof? _proof;

        internal void Validate(SaveData data, AccountRecord account, EnterWorldResponse world, Action<SoulToolFrozenReceipt>? validateSource = null)
        {
            var keys = HistoryKeys(data, account.AccountId).ToArray();
            var inputs = Collect(data, account.AccountId, keys);
            if (inputs is null)
            {
                _proof = null;
                ValidateHistoryBody(data, account, world, HistoryReceipts(data, account.AccountId, keys), validateSource);
                BattleInputAudit.Log.SoulToolHistory(keys.Length, false);
                return;
            }

            var authority = data.FormationReceiptAuthority!;
            var same = validateSource is null && _proof is { } old && old.Owner == account.AccountId &&
                ReferenceEquals(authority, old.Authority) && old.AuthorityKey.AsSpan().SequenceEqual(authority.SigningKey) &&
                old.TicketKey.AsSpan().SequenceEqual(data.TicketSigningKey) && old.Inputs.Length == inputs.Length &&
                inputs.Select((input, i) => Same(input, old.Inputs[i])).All(x => x);
            ValidateInvestments(account, world);
            var graph = same ? _proof!.Graph : ReadPaidPrefix(data, account.AccountId, HistoryReceipts(data, account.AccountId, keys), validateSource);
            // Closing a world adds pristine live items too; these are not historical inputs for the next world.
            ValidateCurrentHistory(account, world, CopyPaidGraph(graph));
            if (!same)
                _proof = new(account.AccountId, authority, authority.SigningKey.ToArray(), data.TicketSigningKey.ToArray(),
                    inputs.Select(x => x with { Response = x.Response.ToArray() }).ToArray(), graph);
            BattleInputAudit.Log.SoulToolHistory(keys.Length, same);
        }

        private static Input[]? Collect(SaveData data, ulong owner, string[] keys)
        {
            if (keys.Length == 0 || data.FormationReceiptAuthority is null || data.FormationReceiptAudit is not { } audit) return null;
            if (keys.Any(k => data.Operations[k].ReceiptFormat is not (HeartContextReceiptFormat or CoreContextReceiptFormat))) return null;
            var rows = audit.CurrentReceipts.Where(row => row.AccountId == owner && row.Command is 82 or 83 or 85)
                .ToDictionary(row => row.OperationKey, StringComparer.Ordinal);
            if (rows.Count != keys.Length) return null;
            var result = new Input[keys.Length];
            for (var i = 0; i < keys.Length; i++)
            {
                if (!rows.TryGetValue(keys[i], out var row)) return null;
                var record = data.Operations[keys[i]];
                result[i] = new(row, record.ReceiptFormat!, record.RequestSha256, record.CommittedAtMs, record.Response);
            }
            return result;
        }

        private static bool Same(Input left, Input right) =>
            left.Row == right.Row && left.Format == right.Format && left.RequestHash == right.RequestHash && left.At == right.At &&
            left.Response.AsSpan().SequenceEqual(right.Response);
    }
}
