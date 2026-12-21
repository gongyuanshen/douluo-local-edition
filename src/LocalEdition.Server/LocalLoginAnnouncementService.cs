using System.Globalization;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using LocalEdition.PlayerActions;

namespace LocalEdition.Server;

public sealed record LocalLoginAnnouncementSectionRequest(string Title, string Body, bool ExpandedByDefault = true);
public sealed record LocalLoginAnnouncementRequest(
    string OpId,
    string Action,
    string? PageId = null,
    string? Title = null,
    LocalLoginAnnouncementSectionRequest[]? Sections = null);
public sealed record LocalLoginAnnouncementSectionRecord(string Id, string Title, string Body, int SortOrder, bool ExpandedByDefault);
public sealed record LocalLoginAnnouncementPageRecord(
    string PageId,
    string Title,
    LocalLoginAnnouncementSectionRecord[] Sections,
    string CreatedAtMs,
    string OpId);
public sealed record LocalLoginAnnouncementReceipt(
    string OpId,
    string Action,
    string Sequence,
    string OccurredAtMs,
    string? PageId,
    int ActivePageCount,
    LocalLoginAnnouncementPageRecord? Page);
public sealed record LocalLoginAnnouncementAuditEntry(LocalLoginAnnouncementRequest Request, LocalLoginAnnouncementReceipt Receipt);
public sealed record LocalLoginAnnouncementState(
    string Version,
    ulong NextPageNumber,
    LocalLoginAnnouncementPageRecord[] Pages,
    LocalLoginAnnouncementAuditEntry[] History,
    string Signature);
public sealed record LocalLoginAnnouncementSnapshot(
    LocalLoginAnnouncementPageRecord[] Pages,
    LocalLoginAnnouncementReceipt[] Receipts);

// N47: 本地多页登录/系统公告存储与投影服务（独立 HMAC 签章，严禁任何外服/外部网址）。
public sealed class LocalLoginAnnouncementService(LocalStore store, TimeProvider clock)
{
    public const string Version = "login-announcement-local-v1";
    public const int MaxActivePages = 20;
    public const int MaxSectionsPerPage = 10;
    public const int MaxTitleLength = 60;
    public const int MaxBodyLength = 2000;

    public LocalLoginAnnouncementSnapshot Snapshot() => store.ReadAdminNoticeProjection(data =>
        data.LoginAnnouncements is { } state
            ? new LocalLoginAnnouncementSnapshot(state.Pages, state.History.Select(row => row.Receipt).ToArray())
            : new LocalLoginAnnouncementSnapshot([], []));

    public LocalLoginAnnouncementPageRecord[] ActivePages() => store.ReadAdminNoticeProjection(data =>
        data.LoginAnnouncements?.Pages ?? []);

    public object BuildPublicResponse() => store.ReadAdminNoticeProjection(data =>
    {
        var pages = (data.LoginAnnouncements?.Pages ?? []).Select(ProjectPage).ToArray();
        if (pages.Length == 0)
        {
            return (object)new
            {
                data = new
                {
                    title = "系统公告",
                    sections = Array.Empty<object>(),
                    pages = Array.Empty<object>()
                }
            };
        }
        return new
        {
            data = new
            {
                title = pages[0].title,
                sections = pages[0].sections,
                pages
            }
        };
    });

    public LocalLoginAnnouncementReceipt Apply(LocalLoginAnnouncementRequest request)
    {
        ValidateRequest(request);
        request = request with { OpId = Guid.ParseExact(request.OpId, "D").ToString("D") };
        return store.ResolveOrCommit(data =>
        {
            var previous = data.LoginAnnouncements?.History.SingleOrDefault(row => row.Request.OpId == request.OpId);
            if (previous is null) return null;
            if (!RequestEquals(previous.Request, request))
                throw new CommandRejectedException(ResultCode.RequestConflict, "opId already has different login announcement parameters.");
            return previous.Receipt;
        }, data =>
        {
            FormationReceiptPolicy.RequireOpenAuthority(data);
            var existing = data.LoginAnnouncements;
            var pages = existing?.Pages ?? [];
            var history = existing?.History ?? [];
            var nextPageNumber = existing?.NextPageNumber ?? 1UL;
            var at = clock.GetUtcNow().ToUnixTimeMilliseconds();
            if (at <= 0 || (history.Length != 0 && checked((ulong)at) < ParsePositive(history[^1].Receipt.OccurredAtMs)))
                throw new InvalidDataException("Login announcement clock is nonpositive or moved behind committed tail.");

            var atText = at.ToString(CultureInfo.InvariantCulture);
            var sequence = checked((ulong)history.Length + 1).ToString(CultureInfo.InvariantCulture);
            LocalLoginAnnouncementPageRecord[] updatedPages;
            LocalLoginAnnouncementPageRecord? createdPage = null;
            string? targetPageId = null;

            switch (request.Action)
            {
                case "publish":
                {
                    if (pages.Length >= MaxActivePages)
                        throw new CommandRejectedException(ResultCode.BadPayload, $"Active local login announcements cannot exceed {MaxActivePages}.");
                    targetPageId = "local-" + nextPageNumber.ToString(CultureInfo.InvariantCulture);
                    nextPageNumber = checked(nextPageNumber + 1);
                    var sections = request.Sections!.Select((sec, idx) => new LocalLoginAnnouncementSectionRecord(
                        $"{targetPageId}-s{idx + 1}",
                        sec.Title,
                        sec.Body,
                        idx + 1,
                        sec.ExpandedByDefault)).ToArray();
                    createdPage = new LocalLoginAnnouncementPageRecord(targetPageId, request.Title!, sections, atText, request.OpId);
                    updatedPages = [.. pages, createdPage];
                    break;
                }
                case "remove":
                {
                    targetPageId = request.PageId!;
                    if (!pages.Any(p => string.Equals(p.PageId, targetPageId, StringComparison.Ordinal)))
                        throw new CommandRejectedException(ResultCode.BadPayload, "Login announcement page does not exist.");
                    updatedPages = pages.Where(p => !string.Equals(p.PageId, targetPageId, StringComparison.Ordinal)).ToArray();
                    break;
                }
                case "clear":
                {
                    updatedPages = [];
                    break;
                }
                default:
                    throw new ArgumentException("Unsupported login announcement action: " + request.Action);
            }

            var receipt = new LocalLoginAnnouncementReceipt(
                request.OpId,
                request.Action,
                sequence,
                atText,
                targetPageId,
                updatedPages.Length,
                createdPage);
            var nextState = new LocalLoginAnnouncementState(
                Version,
                nextPageNumber,
                updatedPages,
                [.. history, new LocalLoginAnnouncementAuditEntry(request, receipt)],
                "");
            data.LoginAnnouncements = nextState with { Signature = Signature(data, nextState) };
            return receipt;
        });
    }

    public static void ValidateState(SaveData data)
    {
        ValidateShape(data);
        if (data.LoginAnnouncements is not { } state) return;
        var expected = Signature(data, state);
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(state.Signature), Convert.FromHexString(expected)))
            throw new InvalidDataException("Login-announcement HMAC differs from the independently loaded authority.");
    }

    internal static void ValidateShape(SaveData data)
    {
        if (data.LoginAnnouncements is not { } state) return;
        if (state.Version != Version || state.NextPageNumber == 0 || state.Pages is null || state.History is not { Length: > 0 } ||
            state.Pages.Length > MaxActivePages ||
            !(state.Signature is { Length: 64 } && state.Signature.All(char.IsAsciiHexDigit)))
            throw new InvalidDataException("Login-announcement domain version, page counter, history or signature is invalid.");

        var ids = new HashSet<string>(StringComparer.Ordinal);
        ulong previousAt = 0;
        var replayed = new List<LocalLoginAnnouncementPageRecord>();
        ulong nextNum = 1;

        for (int index = 0; index < state.History.Length; index++)
        {
            var entry = state.History[index];
            if (entry is null || entry.Request is null || entry.Receipt is null)
                throw new InvalidDataException("Login-announcement history contains a null entry.");
            try { ValidateRequest(entry.Request); }
            catch (ArgumentException error) { throw new InvalidDataException("Saved login-announcement request is invalid.", error); }

            var req = entry.Request;
            var rec = entry.Receipt;
            if (!ids.Add(req.OpId) || rec.OpId != req.OpId || rec.Action != req.Action ||
                rec.Sequence != checked((ulong)index + 1).ToString(CultureInfo.InvariantCulture) ||
                !TryParsePositive(rec.OccurredAtMs, out var at) || at > long.MaxValue || at < previousAt)
                throw new InvalidDataException("Login-announcement request/receipt identity, sequence or timestamp conflicts.");
            previousAt = at;

            switch (req.Action)
            {
                case "publish":
                {
                    if (replayed.Count >= MaxActivePages)
                        throw new InvalidDataException("Login-announcement history exceeds maximum active pages.");
                    var expectedPageId = "local-" + nextNum.ToString(CultureInfo.InvariantCulture);
                    nextNum = checked(nextNum + 1);
                    if (rec.PageId != expectedPageId || rec.Page is null || rec.Page.PageId != expectedPageId ||
                        rec.Page.Title != req.Title || rec.Page.CreatedAtMs != rec.OccurredAtMs || rec.Page.OpId != req.OpId ||
                        rec.Page.Sections is null || rec.Page.Sections.Length != req.Sections!.Length)
                        throw new InvalidDataException("Published login-announcement receipt differs from canonical request.");
                    for (int s = 0; s < req.Sections.Length; s++)
                    {
                        var rs = req.Sections[s];
                        var ps = rec.Page.Sections[s];
                        if (ps is null || ps.Id != $"{expectedPageId}-s{s + 1}" || ps.Title != rs.Title ||
                            ps.Body != rs.Body || ps.SortOrder != s + 1 || ps.ExpandedByDefault != rs.ExpandedByDefault)
                            throw new InvalidDataException("Published login-announcement section differs from canonical request.");
                    }
                    replayed.Add(rec.Page);
                    break;
                }
                case "remove":
                {
                    if (rec.Page is not null || rec.PageId != req.PageId)
                        throw new InvalidDataException("Remove login-announcement receipt is malformed.");
                    var removed = replayed.RemoveAll(p => string.Equals(p.PageId, req.PageId, StringComparison.Ordinal));
                    if (removed != 1)
                        throw new InvalidDataException("Remove login-announcement history entry referenced a missing page.");
                    break;
                }
                case "clear":
                {
                    if (rec.Page is not null || rec.PageId is not null)
                        throw new InvalidDataException("Clear login-announcement receipt is malformed.");
                    replayed.Clear();
                    break;
                }
            }

            if (rec.ActivePageCount != replayed.Count)
                throw new InvalidDataException("Login-announcement receipt active page count mismatches replayed state.");
        }

        if (state.NextPageNumber != nextNum || state.Pages.Length != replayed.Count)
            throw new InvalidDataException("Login-announcement active pages diverge from replayed history.");
        for (int i = 0; i < replayed.Count; i++)
        {
            if (!PageEquals(state.Pages[i], replayed[i]))
                throw new InvalidDataException("Login-announcement active page differs from replayed history.");
        }
    }

    public static void ValidateRequest(LocalLoginAnnouncementRequest request)
    {
        if (request is null) throw new ArgumentException("Login announcement request is required.");
        if (!Guid.TryParseExact(request.OpId, "D", out var id) || id == Guid.Empty)
            throw new ArgumentException("opId must be a nonzero D-format UUID.");

        switch (request.Action)
        {
            case "publish":
                if (request.PageId is not null)
                    throw new ArgumentException("publish action must not specify pageId.");
                ValidateSingleLine(request.Title, "title", MaxTitleLength);
                if (request.Sections is not { Length: >= 1 and <= MaxSectionsPerPage })
                    throw new ArgumentException($"publish requires 1–{MaxSectionsPerPage} sections.");
                foreach (var sec in request.Sections)
                {
                    if (sec is null) throw new ArgumentException("Section entry cannot be null.");
                    ValidateSingleLine(sec.Title, "section.title", MaxTitleLength);
                    ValidateMultiLine(sec.Body, "section.body", MaxBodyLength);
                }
                return;
            case "remove":
                if (request.Title is not null || request.Sections is not null)
                    throw new ArgumentException("remove action only accepts opId, action and pageId.");
                if (string.IsNullOrWhiteSpace(request.PageId) || !IsValidPageId(request.PageId))
                    throw new ArgumentException("remove requires a valid local pageId.");
                return;
            case "clear":
                if (request.PageId is not null || request.Title is not null || request.Sections is not null)
                    throw new ArgumentException("clear action only accepts opId and action.");
                return;
            default:
                throw new ArgumentException("action must be publish, remove or clear.");
        }
    }

    public static string FormatSafeRichText(string body)
    {
        var sb = new StringBuilder();
        var lines = (body ?? string.Empty).Split('\n');
        foreach (var raw in lines)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0) continue;
            sb.Append("<p>").Append(SecurityElement.Escape(trimmed)).Append("</p>");
        }
        return sb.ToString();
    }

    private static PublicPageDto ProjectPage(LocalLoginAnnouncementPageRecord page) => new(
        page.PageId,
        page.Title,
        page.Sections.Select(s => new PublicSectionDto(
            s.Id,
            s.Title,
            FormatSafeRichText(s.Body),
            true,
            s.SortOrder,
            s.ExpandedByDefault)).ToArray());

    private sealed record PublicSectionDto(
        string id,
        string title,
        string rich_text,
        bool enabled,
        int sort_order,
        bool expanded_by_default);

    private sealed record PublicPageDto(
        string id,
        string title,
        PublicSectionDto[] sections);

    private static void ValidateSingleLine(string? text, string field, int maxLength)
    {
        if (text is null || text.Length < 1 || text.Length > maxLength || string.IsNullOrWhiteSpace(text))
            throw new ArgumentException($"{field} must be 1–{maxLength} non-whitespace UTF-16 units.");
        AdminNoticeService.Plain(text);
        if (NoticeUrlGuard.ContainsExternalUrl(text))
            throw new ArgumentException($"{field} must not contain any external URL or host address.");
    }

    private static void ValidateMultiLine(string? text, string field, int maxLength)
    {
        if (text is null || text.Length < 1 || text.Length > maxLength || string.IsNullOrWhiteSpace(text))
            throw new ArgumentException($"{field} must be 1–{maxLength} non-whitespace UTF-16 units.");
        for (int index = 0; index < text.Length; index++)
        {
            char c = text[index];
            if (c == '\n') continue;
            if (char.IsControl(c) || c is '<' or '>' or '\u2028' or '\u2029' ||
                c is >= '\u202A' and <= '\u202E' || c is >= '\u2066' and <= '\u2069')
                throw new ArgumentException($"{field} must not contain markup, control or bidi override characters.");
            if (!char.IsSurrogate(c)) continue;
            if (!char.IsHighSurrogate(c) || index + 1 == text.Length || !char.IsLowSurrogate(text[++index]))
                throw new ArgumentException($"{field} contains an unpaired UTF-16 surrogate.");
        }
        if (NoticeUrlGuard.ContainsExternalUrl(text))
            throw new ArgumentException($"{field} must not contain any external URL or host address.");
    }

    private static bool IsValidPageId(string pageId)
    {
        if (!pageId.StartsWith("local-", StringComparison.Ordinal)) return false;
        var suffix = pageId["local-".Length..];
        return TryParsePositive(suffix, out _);
    }

    private static bool RequestEquals(LocalLoginAnnouncementRequest a, LocalLoginAnnouncementRequest b)
    {
        if (!string.Equals(a.OpId, b.OpId, StringComparison.Ordinal) ||
            !string.Equals(a.Action, b.Action, StringComparison.Ordinal) ||
            !string.Equals(a.PageId, b.PageId, StringComparison.Ordinal) ||
            !string.Equals(a.Title, b.Title, StringComparison.Ordinal))
            return false;
        if (a.Sections is null && b.Sections is null) return true;
        if (a.Sections is null || b.Sections is null || a.Sections.Length != b.Sections.Length) return false;
        for (int i = 0; i < a.Sections.Length; i++)
        {
            if (a.Sections[i] != b.Sections[i]) return false;
        }
        return true;
    }

    private static bool PageEquals(LocalLoginAnnouncementPageRecord? a, LocalLoginAnnouncementPageRecord? b)
    {
        if (a is null || b is null) return false;
        if (a.PageId != b.PageId || a.Title != b.Title || a.CreatedAtMs != b.CreatedAtMs || a.OpId != b.OpId)
            return false;
        if (a.Sections is null || b.Sections is null || a.Sections.Length != b.Sections.Length) return false;
        for (int i = 0; i < a.Sections.Length; i++)
        {
            if (a.Sections[i] != b.Sections[i]) return false;
        }
        return true;
    }

    private static string Signature(SaveData data, LocalLoginAnnouncementState state) => Convert.ToHexString(HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("Login announcement signing requires independently loaded authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(state with { Signature = "" })));

    private static bool TryParsePositive(string? value, out ulong number) =>
        ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out number) &&
        number > 0 && value == number.ToString(CultureInfo.InvariantCulture);

    private static ulong ParsePositive(string value) =>
        TryParsePositive(value, out var number) ? number : throw new InvalidDataException("Login announcement ID/timestamp is not a canonical positive decimal string.");
}
