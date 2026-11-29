using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Chat.V1;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.Social.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record SocialMailReceipt(ulong Recipient, ulong MailId, string MailSha256);

public sealed class SocialMailService(LocalStore store, TimeProvider clock)
{
    public const ushort Command = 0x322;
    internal const string Version = "f26-social-mail-v1";
    private const long IntervalMs = 5000;
    private const ulong RetentionMs = 30UL * 24 * 60 * 60 * 1000;
    // MailEntry fields 1–10 are the frozen client schema. Field 11 is a fixed64 sender, nonzero only on F26 mail.
    private const uint SenderTag = 89;

    public SendChatMessageResponse Send(ulong sender, SendChatMessageRequest request)
    {
        var requestBytes = request.ToByteArray();
        // Reuse the generated envelope, not the private-chat command, channel or message state.
        var canonical = new SendChatMessageRequest { MessageId = request.MessageId, TargetPlayerId = request.TargetPlayerId, Text = request.Text };
        if (request.MessageId.Length != 16 || request.TargetPlayerId == 0 || !canonical.ToByteArray().AsSpan().SequenceEqual(requestBytes))
            throw Reject(ResultCode.BadPayload, "社交邮件只接受操作号、收信角色和纯文字。");
        if (!ValidText(request.Text)) throw Reject(ResultCode.ChatTextInvalid, "邮件请输入 1–40 个字符，不能只包含空白或控制字符。");
        if (request.TargetPlayerId == sender) throw Reject(ResultCode.SocialSelfTarget, "不能给自己发邮件。");
        var key = $"{sender}/{Command}/{Convert.ToHexString(request.MessageId.Span)}";
        var hash = FormationReceiptPolicy.Hash(requestBytes);
        return store.Commit(data =>
        {
            if (data.Operations.TryGetValue(key, out var prior))
            {
                if (prior.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "邮件操作号已用于其他内容。");
                return ValidateOperation(data, sender, key, prior);
            }

            var actor = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, sender));
            var recipient = data.Accounts.SingleOrDefault(x => x.AccountId == request.TargetPlayerId && x.World is not null)
                ?? throw Reject(ResultCode.SocialTargetInvalid, "该收信角色不在本区服。");
            switch (ForbiddenFriendService.CurrentMailRelation(data, sender, recipient.AccountId))
            {
                case SocialRelationKind.Friend: break;
                case SocialRelationKind.BlockedBySelf or SocialRelationKind.BlockedByPeer or SocialRelationKind.BlockedBoth:
                    throw Reject(ResultCode.SocialBlocked, "双方存在拉黑关系，无法发送邮件。");
                default: throw Reject(ResultCode.SocialNotFriend, "只能给同服好友发邮件。");
            }

            var at = clock.GetUtcNow().ToUnixTimeMilliseconds();
            if (data.FormationReceiptAudit is null)
                throw new InvalidDataException("Social mail requires an activated signed receipt ledger.");
            var sendTimes = ActivityReceiptReadIndex.SocialMailTimes(data);
            if (sendTimes is null)
            {
                FormationReceiptPolicy.RequireCurrent(data);
                sendTimes = ActivityReceiptReadIndex.SocialMailTimes(data)
                    ?? throw new InvalidOperationException("The verified social-mail receipt index was not published for this store draft.");
            }
            var previous = sendTimes.GetValueOrDefault(sender);
            if (at < previous || at <= 0) throw new InvalidDataException("Social-mail clock moved behind the last accepted send.");
            if (previous != 0 && at - previous < IntervalMs) throw Reject(ResultCode.ChatRateLimited, "每 5 秒只能发一封邮件。");

            var world = WorldService.ReadSavedWorld(recipient);
            var mail = new MailEntry
            {
                MailId = checked(world.Mailbox.Baseline.Mails.Select(x => x.MailId).DefaultIfEmpty().Max() + 1),
                Category = MailCategory.Social, Title = actor.Profile.Baseline.Role.Name, Content = request.Text,
                CreatedAtMs = checked((ulong)at), ExpiresAtMs = checked((ulong)at + RetentionMs)
            };
            using var wire = new MemoryStream();
            mail.WriteTo(wire);
            using (var output = new CodedOutputStream(wire, leaveOpen: true))
            {
                output.WriteTag(SenderTag);
                output.WriteFixed64(sender);
            }
            mail = MailEntry.Parser.ParseFrom(wire.ToArray());
            world.Mailbox.Baseline.Mails.Add(mail);
            recipient.World = world.ToByteArray();
            var response = new SendChatMessageResponse { MessageId = request.MessageId, AcceptedAtMs = (ulong)at };
            var operation = new OperationRecord { ReceiptFormat = Version, RequestSha256 = hash, Response = response.ToByteArray(),
                CommittedAtMs = at, SocialMail = new(recipient.AccountId, mail.MailId, ImmutableHash(mail)) };
            data.Operations.Add(key, operation);
            store.RegisterFinalReceipt(data, key, operation);
            return response;
        });
    }

    public static bool IsReceipt(OperationRecord operation) => operation.ReceiptFormat == Version || operation.SocialMail is not null;

    internal static SendChatMessageResponse ValidateOperation(SaveData data, ulong owner, string key, OperationRecord operation)
    {
        var response = SendChatMessageResponse.Parser.ParseFrom(operation.Response);
        if (operation.ReceiptFormat != Version || operation.SocialMail is not { } receipt || receipt.Recipient == owner ||
            response.MessageId.Length != 16 || key != $"{owner}/{Command}/{Convert.ToHexString(response.MessageId.Span)}" ||
            operation.CommittedAtMs <= 0 || response.AcceptedAtMs != (ulong)operation.CommittedAtMs)
            throw new InvalidDataException($"Invalid social-mail receipt: {key}.");
        var recipient = data.Accounts.SingleOrDefault(x => x.AccountId == receipt.Recipient && x.World is not null)
            ?? throw new InvalidDataException($"Social-mail receipt {key} has no recipient role.");
        var mail = WorldService.ReadSavedWorld(recipient).Mailbox.Baseline.Mails.SingleOrDefault(x => x.MailId == receipt.MailId);
        if (mail is null || Sender(mail) != owner || mail.CreatedAtMs != response.AcceptedAtMs || ImmutableHash(mail) != receipt.MailSha256 ||
            FormationReceiptPolicy.Hash(new SendChatMessageRequest { MessageId = response.MessageId, TargetPlayerId = receipt.Recipient, Text = mail.Content }.ToByteArray()) != operation.RequestSha256)
            throw new InvalidDataException($"Social-mail receipt {key} disagrees with the recipient's original letter.");
        return response;
    }

    internal static ulong Sender(MailEntry mail)
    {
        if (mail.Category != MailCategory.Social) return 0;
        var input = new CodedInputStream(mail.ToByteArray());
        ulong sender = 0;
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if (tag != SenderTag) { input.SkipLastField(); continue; }
            if (sender != 0 || (sender = input.ReadFixed64()) == 0)
                throw new InvalidDataException($"Invalid social-mail sender field in letter {mail.MailId}.");
        }
        if (sender != 0 && (mail.Attachments.Count != 0 || mail.Action != MailAction.Unspecified || mail.Claimed ||
            !ValidText(mail.Content) || mail.ExpiresAtMs != checked(mail.CreatedAtMs + RetentionMs)))
            throw new InvalidDataException($"Invalid text-only social letter {mail.MailId}.");
        return sender;
    }

    internal static void HideExpired(MailDomainBlock mailbox, TimeProvider clock) =>
        HideExpired(mailbox, checked((ulong)clock.GetUtcNow().ToUnixTimeMilliseconds()));

    internal static void HideExpired(MailDomainBlock mailbox, ulong now)
    {
        var mails = mailbox.Baseline.Mails;
        for (var i = mails.Count - 1; i >= 0; i--)
            if (mails[i].ExpiresAtMs < now && Sender(mails[i]) != 0) mails.RemoveAt(i);
    }

    private static bool ValidText(string text) => !string.IsNullOrWhiteSpace(text) && !text.Any(char.IsControl) && text.EnumerateRunes().Count() <= 40;
    private static string ImmutableHash(MailEntry mail)
    {
        var original = mail.Clone();
        original.Read = false;
        return FormationReceiptPolicy.Hash(original.ToByteArray());
    }
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
