using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
using Content = LocalEdition.Server.HistoryArchiveStorage.Content;
using Placement = LocalEdition.Server.HistoryArchiveStorage.Placement;

namespace LocalEdition.Server;

internal static class SocialMailArchiveProjection
{
    internal static (Content Content, Placement Placement)[] Extract(SaveData data, long cutoffMs)
    {
        var cutoff = checked((ulong)cutoffMs);
        var audit = data.FormationReceiptAudit!;
        var operations = data.Operations.Select((row, index) => (row.Key, Operation: row.Value, Index: index))
            .Where(row => SocialMailService.IsReceipt(row.Operation)).ToArray();
        var auditPositions = audit.CurrentReceipts.Select((row, index) => (row, index))
            .Where(row => row.row.Command == SocialMailService.Command).ToDictionary(row => row.row.OperationKey);
        var accounts = data.Accounts.ToDictionary(account => account.AccountId);
        var entries = new List<(Content Content, Placement Placement)>();
        foreach (var owner in operations.GroupBy(row => Source(row.Operation).Recipient))
        {
            if (!accounts.TryGetValue(owner.Key, out var account))
                throw new InvalidDataException($"Social archive cannot locate recipient {owner.Key}.");
            var world = ReadWorld(account);
            var mailbox = world.Mailbox.Baseline.Mails;
            var mails = mailbox.Select((mail, index) => (mail, index)).ToDictionary(row => row.mail.MailId);
            var remove = new HashSet<ulong>();
            foreach (var row in owner)
            {
                var receipt = Source(row.Operation);
                if (!mails.TryGetValue(receipt.MailId, out var found))
                    throw new InvalidDataException($"Social archive cannot locate the exact letter for {row.Key}.");
                if (found.mail.ExpiresAtMs >= cutoff) continue;
                if (!auditPositions.TryGetValue(row.Key, out var signed) || !remove.Add(receipt.MailId))
                    throw new InvalidDataException($"Social archive entry {row.Key} lacks unique audit/mail binding.");
                var content = new Content(row.Key, found.mail.ToByteArray(), row.Operation, signed.row);
                Validate(data, content, found.mail, cutoff);
                entries.Add((content, new(row.Key, found.index, row.Index, signed.index)));
            }
            if (remove.Count == 0) continue;
            var survivors = mailbox.Where(mail => !remove.Contains(mail.MailId)).ToArray();
            mailbox.Clear();
            mailbox.Add(survivors);
            account.World = world.ToByteArray();
        }

        if (entries.Count == 0) return [];
        var keys = entries.Select(row => row.Content.Key).ToHashSet(StringComparer.Ordinal);
        data.Operations = data.Operations.Where(row => !keys.Contains(row.Key)).ToDictionary(StringComparer.Ordinal);
        data.FormationReceiptAudit = audit with
        {
            CurrentReceipts = audit.CurrentReceipts.Where(row => !keys.Contains(row.OperationKey)).ToArray()
        };
        return entries.ToArray();
    }

    internal static void Restore(SaveData data, (Content Content, Placement Placement)[] rows, long cutoffMs)
    {
        if (rows.Length == 0) return;
        var cutoff = checked((ulong)cutoffMs);
        var audit = data.FormationReceiptAudit!;
        var operations = HistoryArchiveStorage.Place(data.Operations.ToArray(),
            rows.Select(row => (row.Placement.OperationIndex, KeyValuePair.Create(row.Content.Key, row.Content.Operation))).ToArray());
        var full = new Dictionary<string, OperationRecord>(operations.Length, StringComparer.Ordinal);
        foreach (var (key, value) in operations)
            if (!full.TryAdd(key, value)) throw new InvalidDataException($"Social archive duplicated operation key {key}.");
        data.Operations = full;
        data.FormationReceiptAudit = audit with
        {
            CurrentReceipts = HistoryArchiveStorage.Place(audit.CurrentReceipts, rows.Select(row => (row.Placement.AuditIndex, row.Content.Audit)).ToArray())
        };
        var accounts = data.Accounts.ToDictionary(account => account.AccountId);
        foreach (var owner in rows.GroupBy(row => Source(row.Content.Operation).Recipient))
        {
            if (!accounts.TryGetValue(owner.Key, out var account))
                throw new InvalidDataException($"Social archive recipient {owner.Key} does not exist in the hot store.");
            var world = ReadWorld(account);
            var mailbox = world.Mailbox.Baseline.Mails;
            var moved = owner.Select(row => (row.Content, row.Placement, Mail: MailEntry.Parser.ParseFrom(row.Content.Mail))).ToArray();
            var letters = HistoryArchiveStorage.Place(mailbox, moved.Select(row => (row.Placement.MailIndex, row.Mail)).ToArray());
            if (letters.Select(mail => mail.MailId).Distinct().Count() != letters.Length)
                throw new InvalidDataException($"Social archive duplicated a mail ID in recipient {owner.Key}.");
            mailbox.Clear();
            mailbox.Add(letters);
            account.World = world.ToByteArray();
            foreach (var row in moved)
            {
                if (!row.Content.Mail.AsSpan().SequenceEqual(row.Mail.ToByteArray()))
                    throw new InvalidDataException($"Social archive changed the original protobuf for {row.Content.Key}.");
                Validate(data, row.Content, row.Mail, cutoff);
            }
        }
    }

    private static SocialMailReceipt Source(OperationRecord operation) =>
        operation.SocialMail ?? throw new InvalidDataException("Social archive operation is missing its mail source.");

    private static EnterWorldResponse ReadWorld(AccountRecord account)
    {
        var stored = account.World ?? throw new InvalidDataException($"Social archive expects a saved world for {account.AccountId}.");
        var world = EnterWorldResponse.Parser.ParseFrom(stored);
        if (!stored.AsSpan().SequenceEqual(world.ToByteArray()))
            throw new InvalidDataException($"Social archive cannot reproduce the original world protobuf for {account.AccountId}.");
        return world;
    }

    private static void Validate(SaveData data, Content row, MailEntry mail, ulong cutoff)
    {
        var source = Source(row.Operation);
        if (source.MailId != mail.MailId || mail.ExpiresAtMs >= cutoff ||
            row.Audit.AccountId == 0 || row.Audit.Command != SocialMailService.Command || row.Audit.OperationKey != row.Key ||
            row.Audit.RecordSha256 != FormationReceiptPolicy.RecordHash(row.Operation))
            throw new InvalidDataException($"Social archive letter {row.Key} differs from its signed source or expiry.");
        _ = SocialMailService.ValidateOperation(data, row.Audit.AccountId, row.Key, row.Operation);
    }
}
