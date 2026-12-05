using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.Profile.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record OperatorMailItem(uint ItemId, uint Quantity);
public sealed record OperatorMailDraft(Guid Id, uint ZoneId, string Scope, string[] RoleIds, string Kind,
    string Title, string Content, OperatorMailItem[] Items);
public sealed record OperatorMailRecipient(string RoleId, string Name);
public sealed record OperatorMailDelivery(string RoleId, string MailId);
public sealed record OperatorMailJob(OperatorMailDraft Draft, OperatorMailRecipient[] Recipients, long FrozenAtMs,
    long? ConfirmedAtMs, long? DeliveredAtMs, OperatorMailDelivery[]? Deliveries, string Signature,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? CycleId = null);

public sealed partial class OperatorMailService(LocalStore store, TimeProvider clock, string catalogRoot)
{
    // Additive protobuf field 1001 (length-delimited UUID). Legacy clients ignore it.
    private const uint CampaignTag = (1001 << 3) | 2;
    private readonly Lazy<AcquisitionRewards> _rewards = new(() => new(catalogRoot));

    public OperatorMailRecipient[] Recipients() => store.ReadUnsettledProjection(Recipients);

    public OperatorMailJob[] Jobs() => store.ReadUnsettledProjection(ReadJobs);

    private static OperatorMailJob[] ReadJobs(SaveData data) =>
        (data.OperatorMail?.Values ?? Enumerable.Empty<OperatorMailJob>()).OrderByDescending(x => x.FrozenAtMs)
            .Select(Detached).ToArray();

    public OperatorMailJob Freeze(OperatorMailDraft draft)
    {
        draft = Normalize(draft);
        var frozen = store.ResolveOrCommit(data =>
        {
            RequireZone(data, draft.ZoneId);
            if (data.OperatorMail?.GetValueOrDefault(draft.Id) is not { } prior) return null;
            if (!SameDraft(draft, prior.Draft))
                throw Rejected("此操作编号已冻结另一份邮件，不能覆盖。");
            return prior;
        }, data =>
        {
            ValidateItems(draft);
            var recipients = SelectRecipients(data, draft);
            if (recipients.Length == 0) throw Rejected("该区没有已创建角色，未冻结或发送任何邮件。");
            var job = Sign(data, new(draft, recipients, Now(), null, null, null, ""));
            (data.OperatorMail ??= []).Add(draft.Id, job);
            return job;
        });
        return Detached(frozen);
    }

    public OperatorMailJob Confirm(uint zoneId, Guid id)
    {
        // Only the public return needs detached arrays; background delivery discards its result.
        _ = store.ResolveOrCommit(data => Find(data, zoneId, id) is { ConfirmedAtMs: not null } job ? job : null, data =>
        {
            var job = Find(data, zoneId, id);
            var at = Now();
            DurableClockBehindException.ThrowIfBehind("Operator mail confirmation", at, job.FrozenAtMs);
            return data.OperatorMail![id] = Sign(data, job with { ConfirmedAtMs = at });
        });
        return Detached(Deliver(zoneId, id));
    }

    public void ResumeConfirmed(ILogger logger)
    {
        var pending = store.ReadUnsettledProjection(data => (data.OperatorMail?.Values ?? Enumerable.Empty<OperatorMailJob>())
            .Where(x => x is { ConfirmedAtMs: not null, DeliveredAtMs: null }).OrderBy(x => x.ConfirmedAtMs)
            .ThenBy(x => x.Draft.Id).Select(x => (x.Draft.ZoneId, x.Draft.Id)).ToArray());
        foreach (var (zone, id) in pending)
        {
            try { Deliver(zone, id); }
            catch (Exception error) when (error is DurableClockBehindException or StoreWriteUnavailableException or DeliveryPlanChangedException)
            {
                logger.LogError(error, "Confirmed operator mail {Batch} for zone {Zone} remains pending; delivery will retry", id, zone);
            }
        }
    }

    private sealed record CapturedMailbox(byte[] Wire, ExceptionDispatchInfo? InvalidWire = null);
    private sealed record PreparedMailbox(CapturedMailbox Source, MailDomainBlock? Mailbox, ulong HighestId, ExceptionDispatchInfo? InvalidMailbox);
    private sealed record DeliveryPlan(string Signature, Dictionary<ulong, PreparedMailbox> Mailboxes);
    private sealed class DeliveryPlanChangedException() : IOException("运营邮件收件箱在准备期间发生变化，已确认批次未投递，请重试。") { }

    private OperatorMailJob Deliver(uint zoneId, Guid id)
    {
        for (var attempt = 0; ; attempt++)
        {
            var plan = PrepareDelivery(zoneId, id);
            try { return PublishDelivery(zoneId, id, plan); }
            catch (DeliveryPlanChangedException) when (attempt < 2) { continue; }
        }
    }

    private DeliveryPlan? PrepareDelivery(uint zoneId, Guid id)
    {
        var captured = store.ReadUnsettledProjection<(string Signature, Dictionary<ulong, CapturedMailbox> Mailboxes)?>(data =>
        {
            // The publishing path still resolves the authoritative zone, phase and errors.
            if (Zone(data) != zoneId || data.OperatorMail?.GetValueOrDefault(id) is not { ConfirmedAtMs: not null, DeliveredAtMs: null } job)
                return null;
            var accounts = data.Accounts.ToDictionary(account => account.AccountId);
            var mailboxes = new Dictionary<ulong, CapturedMailbox>(job.Recipients.Length);
            foreach (var recipient in job.Recipients)
            {
                var owner = Number(recipient.RoleId);
                if (accounts.GetValueOrDefault(owner)?.World is { } wire) mailboxes.Add(owner, CaptureMailbox(wire));
            }
            return (job.Signature, mailboxes);
        });
        return captured is { } snapshot
            ? new(snapshot.Signature, snapshot.Mailboxes.ToDictionary(row => row.Key, row => PrepareMailbox(row.Value)))
            : null;
    }

    private static CapturedMailbox CaptureMailbox(byte[] wire)
    {
        try
        {
            using var input = new CodedInputStream(wire);
            using var capture = new MemoryStream();
            while (true)
            {
                var start = checked((int)input.Position);
                var tag = input.ReadTag();
                if (tag == 0) break;
                input.SkipLastField();
                if (tag == MailboxWireTag) capture.Write(wire.AsSpan(start, checked((int)input.Position) - start));
            }
            return new(capture.ToArray());
        }
        catch (InvalidProtocolBufferException error)
        {
            // A damaged wire cannot establish mailbox boundaries; preserve its exact rejection at publish time.
            return new(wire.ToArray(), ExceptionDispatchInfo.Capture(error));
        }
    }

    private static PreparedMailbox PrepareMailbox(CapturedMailbox source)
    {
        if (source.InvalidWire is not null) return new(source, null, 0, null);
        MailDomainBlock? mailbox = null;
        try
        {
            mailbox = EnterWorldResponse.Parser.ParseFrom(source.Wire).Mailbox;
            return new(source, mailbox, mailbox?.Baseline is null ? 0 : MailService.ValidateMailboxAndHighestId(mailbox), null);
        }
        catch (Exception error) when (error is InvalidProtocolBufferException or InvalidDataException)
        {
            // Re-throw the recorded failure only after the current mailbox bytes and business time are checked.
            return new(source, mailbox, 0, ExceptionDispatchInfo.Capture(error));
        }
    }

    private OperatorMailJob PublishDelivery(uint zoneId, Guid id, DeliveryPlan? plan) => store.ResolveOrCommit(data =>
        Find(data, zoneId, id) is { DeliveredAtMs: not null } job ? job : null, data =>
    {
        var job = Find(data, zoneId, id);
        var at = Now();
        if (job.ConfirmedAtMs is not { } confirmed)
            throw new InvalidDataException("运营邮件尚未确认。");
        DurableClockBehindException.ThrowIfBehind("Operator mail delivery", at, confirmed);
        if (plan is null || plan.Signature != job.Signature) throw new DeliveryPlanChangedException();
        return data.OperatorMail![id] = DeliverFrozen(data, job, at, plan);
    });

    private static OperatorMailJob DeliverFrozen(SaveData data, OperatorMailJob job, long at, DeliveryPlan? plan = null)
    {
        var deliveries = new List<OperatorMailDelivery>(job.Recipients.Length);
        var accounts = data.Accounts.ToDictionary(account => account.AccountId);
        var template = Create(job.Draft, 0, at);
        foreach (var recipient in job.Recipients)
        {
            if (!accounts.TryGetValue(Number(recipient.RoleId), out var account))
                throw new CommandRejectedException(ResultCode.InvalidCredentials, "World account is absent from the save.");
            var wire = account.World ?? throw new CommandRejectedException(ResultCode.RoleRequired, "The account has not created a role.");
            var prepared = plan is null ? null : plan.Mailboxes.GetValueOrDefault(account.AccountId) ?? throw new DeliveryPlanChangedException();
            var (updated, mailId) = AppendMailbox(wire, account.AccountId, template, prepared);
            account.World = updated;
            deliveries.Add(new(recipient.RoleId, Decimal(mailId)));
        }
        // The entire frozen home-zone batch and its receipt publish in the same save replacement.
        return Sign(data, job with { DeliveredAtMs = at, Deliveries = deliveries.ToArray() });
    }

    private static readonly uint MailboxWireTag = WireFormat.MakeTag(EnterWorldResponse.MailboxFieldNumber, WireFormat.WireType.LengthDelimited);

    // All other protobuf domains, including changes committed during preparation, remain byte-for-byte as saved.
    private static (byte[] Wire, ulong MailId) AppendMailbox(byte[] wire, ulong owner, MailEntry template, PreparedMailbox? prepared)
    {
        if (prepared?.Source.InvalidWire is { } invalid)
        {
            if (!wire.AsSpan().SequenceEqual(prepared.Source.Wire)) throw new DeliveryPlanChangedException();
            invalid.Throw();
        }
        var profileTag = WireFormat.MakeTag(EnterWorldResponse.ProfileFieldNumber, WireFormat.WireType.LengthDelimited);
        var readyTag = WireFormat.MakeTag(EnterWorldResponse.ReadyFieldNumber, WireFormat.WireType.LengthDelimited);
        using var input = new CodedInputStream(wire);
        var ranges = new List<(int Start, int End)>();
        ProfileDomainBlock? profile = null;
        WorldReadyBarrier? ready = null;
        var mailbox = prepared?.Mailbox;
        var removed = 0;
        var exact = true;
        for (;;)
        {
            var start = checked((int)input.Position);
            var tag = input.ReadTag();
            if (tag == 0) break;
            if (tag == MailboxWireTag)
            {
                if (prepared is null) input.ReadMessage(mailbox ??= new MailDomainBlock());
                else input.SkipLastField();
                var end = checked((int)input.Position);
                ranges.Add((start, end));
                if (prepared is not null && exact)
                    exact = end - start <= prepared.Source.Wire.Length - removed &&
                        wire.AsSpan(start, end - start).SequenceEqual(prepared.Source.Wire.AsSpan(removed, end - start));
                removed = checked(removed + (end - start));
            }
            else if (tag == profileTag) input.ReadMessage(profile ??= new ProfileDomainBlock());
            else if (tag == readyTag) input.ReadMessage(ready ??= new WorldReadyBarrier());
            else input.SkipLastField();
        }
        if (prepared is not null && (!exact || removed != prepared.Source.Wire.Length)) throw new DeliveryPlanChangedException();
        if (prepared?.InvalidMailbox is { SourceException: InvalidProtocolBufferException } malformed) malformed.Throw();
        if (profile?.Baseline?.Role?.PlayerId != owner || ready is null || mailbox?.Baseline is null)
            throw new InvalidDataException($"运营邮件收件角色 {owner} 的存档身份、Ready 或邮箱不完整。");
        prepared?.InvalidMailbox?.Throw();

        var mail = template.Clone();
        mail.MailId = checked((prepared?.HighestId ?? MailService.ValidateMailboxAndHighestId(mailbox)) + 1);
        MailService.ValidateAppendedMail(mail);
        mailbox.Baseline.Mails.Add(mail);

        var replacement = new EnterWorldResponse { Mailbox = mailbox }.ToByteArray();
        var result = new byte[checked(wire.Length - removed + replacement.Length)];
        var read = 0;
        var written = 0;
        foreach (var (start, end) in ranges)
        {
            wire.AsSpan(read, start - read).CopyTo(result.AsSpan(written));
            written += start - read;
            if (read == 0)
            {
                replacement.CopyTo(result.AsSpan(written));
                written += replacement.Length;
            }
            read = end;
        }
        wire.AsSpan(read).CopyTo(result.AsSpan(written));
        return (result, mail.MailId);
    }

    internal static void ValidateState(SaveData data, bool requireAuthority)
    {
        var periods = ValidateCycles(data, requireAuthority);
        if (data.OperatorMail is null) return;
        var owners = data.Accounts.Where(x => x.World is not null).Select(x => Decimal(x.AccountId)).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, job) in data.OperatorMail)
        {
            if (job?.Draft is null || id != job.Draft.Id || job.Draft.ZoneId != Zone(data) || job.FrozenAtMs <= 0 ||
                job.ConfirmedAtMs < job.FrozenAtMs || job.DeliveredAtMs < job.ConfirmedAtMs ||
                job.DeliveredAtMs is not null && job.ConfirmedAtMs is null ||
                (job.DeliveredAtMs is null) != (job.Deliveries is null) || job.Recipients is null ||
                (job.CycleId is not null) != periods.Contains(id) ||
                job.Recipients.Length == 0 && !periods.Contains(id) ||
                job.Recipients.Any(x => x is null || !owners.Contains(x.RoleId) || string.IsNullOrWhiteSpace(x.Name)) ||
                job.Recipients.Select(x => x.RoleId).Distinct().Count() != job.Recipients.Length ||
                job.Signature is not { Length: 64 } || !job.Signature.All(char.IsAsciiHexDigit))
                throw new InvalidDataException($"运营邮件回执 {id} 的身份、收件角色或阶段无效。");
            try { ValidateDraft(job.Draft); }
            catch (ArgumentException error) { throw new InvalidDataException($"运营邮件回执 {id} 的冻结内容无效。", error); }
            if (job.Draft.Scope == "roles" && !job.Draft.RoleIds.ToHashSet().SetEquals(job.Recipients.Select(x => x.RoleId)) ||
                job.Deliveries is { } rows && (rows.Length != job.Recipients.Length || rows.Where((x, i) =>
                    x is null || x.RoleId != job.Recipients[i].RoleId || !TryNumber(x.MailId, out _)).Any()))
                throw new InvalidDataException($"运营邮件回执 {id} 的冻结名单与投递明细不一致。");
            if (requireAuthority && !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(job.Signature),
                Convert.FromHexString(Sign(data, job).Signature))) throw new InvalidDataException($"运营邮件回执 {id} 签名不匹配。");
        }
    }

    internal static void ValidateMailboxSources(SaveData data, ulong owner, IEnumerable<MailEntry> mails)
    {
        var marked = 0;
        foreach (var mail in mails)
            if (RequireSource(data, owner, mail)) marked++;
        var roleId = Decimal(owner);
        var expected = data.OperatorMail?.Values.Count(x => x.Deliveries?.Any(row => row.RoleId == roleId) == true) ?? 0;
        if (marked != expected) throw new InvalidDataException($"角色 {owner} 的运营邮件缺少已签名的投递记录或原信。");
    }

    internal static bool RequireSource(SaveData data, ulong owner, MailEntry mail)
    {
        if (mail.Category != MailCategory.System) return false;
        var input = new CodedInputStream(mail.ToByteArray());
        Guid? id = null;
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if (tag != CampaignTag) { input.SkipLastField(); continue; }
            var bytes = input.ReadBytes();
            if (id is not null || bytes.Length != 16) throw new InvalidDataException("运营邮件标识格式无效。");
            id = new Guid(bytes.Span);
        }
        if (id is null) return false;
        var role = Decimal(owner);
        if (data.OperatorMail?.GetValueOrDefault(id.Value) is not { DeliveredAtMs: long at, Deliveries: { } rows } job ||
            !rows.Any(x => x.RoleId == role && x.MailId == Decimal(mail.MailId)))
            throw new InvalidDataException($"邮件 {mail.MailId} 没有匹配其角色和编号的运营回执。");
        var source = mail.Clone(); source.Read = false; source.Claimed = false;
        if (!source.Equals(Create(job.Draft, mail.MailId, at)) || mail.Claimed && mail.Attachments.Count == 0)
            throw new InvalidDataException($"邮件 {mail.MailId} 与运营冻结原文或附件不一致。");
        return true;
    }

    private static MailEntry Create(OperatorMailDraft draft, ulong id, long at)
    {
        var mail = new MailEntry { MailId = id, Category = MailCategory.System, Title = draft.Title, Content = draft.Content,
            CreatedAtMs = checked((ulong)at), ExpiresAtMs = BeastService.PermanentRankMailExpiryMs };
        mail.Attachments.Add(draft.Items.Select(x => new MailAttachment { RewardType = 4, DefinitionId = x.ItemId, Quantity = x.Quantity }));
        using var wire = new MemoryStream();
        mail.WriteTo(wire);
        using (var output = new CodedOutputStream(wire, leaveOpen: true))
        {
            output.WriteTag(CampaignTag);
            output.WriteBytes(ByteString.CopyFrom(draft.Id.ToByteArray()));
        }
        return MailEntry.Parser.ParseFrom(wire.ToArray());
    }

    private static OperatorMailRecipient[] Recipients(SaveData data) => Recipients(data, null);

    private static OperatorMailRecipient[] Recipients(SaveData data, long? before) => data.Accounts
        .Where(x => x.World is not null && (before is null || x.OperatorMailRoleCreatedAtMs is null || x.OperatorMailRoleCreatedAtMs < before))
        .OrderBy(x => x.AccountId).Select(x =>
        {
            var role = WorldService.ReadSavedRoleHeader(x).Profile.Baseline.Role;
            if (role.PlayerId != x.AccountId || string.IsNullOrWhiteSpace(role.Name))
                throw new InvalidDataException($"存档角色 {x.AccountId} 的运营邮件身份无效。");
            return new OperatorMailRecipient(Decimal(role.PlayerId), role.Name);
        }).ToArray();

    private static OperatorMailRecipient[] SelectRecipients(SaveData data, OperatorMailDraft draft, long? before = null)
    {
        var recipients = Recipients(data, before);
        if (draft.Scope == "zone") return recipients;
        recipients = recipients.Where(x => draft.RoleIds.Contains(x.RoleId, StringComparer.Ordinal)).ToArray();
        if (recipients.Length != draft.RoleIds.Length) throw Rejected("所选区服里不存在全部指定角色，未冻结或发送任何邮件。");
        return recipients;
    }

    private static OperatorMailDraft Normalize(OperatorMailDraft draft)
    {
        ValidateDraft(draft);
        return draft with { RoleIds = draft.RoleIds.Order(StringComparer.Ordinal).ToArray(), Items = draft.Items.OrderBy(x => x.ItemId).ToArray() };
    }

    private static bool SameDraft(OperatorMailDraft a, OperatorMailDraft b) =>
        JsonSerializer.SerializeToUtf8Bytes(a).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(b));

    private void ValidateItems(OperatorMailDraft draft)
    {
        if (draft.Items.Any(item => item.ItemId == BanxiaRetirement.BoxId))
            throw new ArgumentException("半夏大陆礼盒已停止运营投递。");
        try
        {
            if (draft.Items.Length != 0) _rewards.Value.Validate(draft.Items.Select(x => new ResourceRewardSummary
                { RewardType = 4, DefinitionId = x.ItemId, Quantity = x.Quantity }));
        }
        catch (InvalidDataException error) { throw new ArgumentException("补偿包含当前背包目录不支持的道具。", error); }
    }

    private static void ValidateDraft(OperatorMailDraft draft)
    {
        if (draft.Id == Guid.Empty || draft.ZoneId == 0 || draft.Scope is not ("zone" or "roles") ||
            draft.RoleIds is null || (draft.Scope == "zone") != (draft.RoleIds.Length == 0) ||
            draft.RoleIds.Any(x => !TryNumber(x, out _)) || draft.RoleIds.Distinct().Count() != draft.RoleIds.Length)
            throw new ArgumentException("请选择一个区服，明确选择全区已建角色或不重复的角色名单，并使用有效操作编号。");
        if (draft.Kind is not ("notice" or "compensation") || draft.Items is null || draft.Items.Length > 8 ||
            (draft.Kind == "notice") != (draft.Items.Length == 0) || draft.Items.Any(x => x is null || x.ItemId is 0 or > int.MaxValue ||
            x.Quantity is 0 or > int.MaxValue) || draft.Items.Select(x => x.ItemId).Distinct().Count() != draft.Items.Length)
            throw new ArgumentException("通知不带附件；补偿须明确列出 1–8 个不同道具及正整数数量。");
        if (draft.Items.Any(x => x.ItemId is >= 40121 and <= 40124 or >= 41026 and <= 41030 or 40459))
            throw new ArgumentException("内部种族资源包、旧高额钻石充值卡与已取消补发的 40459 不开放运营投递。");
        if (string.IsNullOrWhiteSpace(draft.Title) || draft.Title.Length > 40 ||
            string.IsNullOrWhiteSpace(draft.Content) || draft.Content.Length > 400)
            throw new ArgumentException("标题须 1–40 个 UTF-16 字符，正文须 1–400 个 UTF-16 字符。");
        AdminNoticeService.Plain(draft.Title);
        AdminNoticeService.Plain(draft.Content);
    }

    private static OperatorMailJob Sign(SaveData data, OperatorMailJob job) => job with
    {
        Signature = Convert.ToHexString(HMACSHA256.HashData((data.FormationReceiptAuthority ??
            throw new InvalidDataException("运营邮件缺少区服签名凭据。")).SigningKey,
            JsonSerializer.SerializeToUtf8Bytes(job with { Signature = "local-operator-mail-v1" })))
    };

    private static OperatorMailJob Detached(OperatorMailJob job) => job with
    {
        Draft = job.Draft with { RoleIds = job.Draft.RoleIds.ToArray(), Items = job.Draft.Items.ToArray() },
        Recipients = job.Recipients.ToArray(), Deliveries = job.Deliveries?.ToArray(), Signature = ""
    };
    private static uint Zone(SaveData data) => data.FormationReceiptAudit?.CrossHomeZone?.ZoneId ?? 1u;
    private static void RequireZone(SaveData data, uint zoneId)
    {
        if (Zone(data) != zoneId) throw new CommandRejectedException(ResultCode.InvalidZone, "运营邮件请求与存档区服不一致。");
    }
    private static OperatorMailJob Find(SaveData data, uint zoneId, Guid id)
    {
        RequireZone(data, zoneId);
        return data.OperatorMail?.GetValueOrDefault(id) ?? throw Rejected("操作编号未在所选区服冻结，未投递。");
    }
    private static string Decimal(ulong value) => value.ToString(CultureInfo.InvariantCulture);
    private static bool TryNumber(string? text, out ulong number) => ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
        number != 0 && text == Decimal(number);
    private static ulong Number(string text) => ulong.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
    private long Now() => clock.GetUtcNow().ToUnixTimeMilliseconds();
    private static CommandRejectedException Rejected(string message) => new(ResultCode.RequestConflict, message);
}
