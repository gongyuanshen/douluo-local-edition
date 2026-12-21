using System.Net;
using System.Text.Json;

namespace LocalEdition.Server;

public static class AdminNoticeEndpoints
{
    public static void MapAdminNotices(this IEndpointRouteBuilder app, AdminNoticeService notices)
    {
        app.MapGet("/admin/api/notices/templates", (HttpContext context) => { ValidateBoundary(context, false); return AdminNoticeService.Templates(); });
        app.MapGet("/admin/api/notices", (HttpContext context) => { ValidateBoundary(context, false); return notices.Receipts(); });
        app.MapPost("/admin/api/notices", async (HttpContext context) =>
        {
            ValidateBoundary(context, true);
            AdminNoticeRequest request;
            try { using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted); request = Parse(document.RootElement); }
            catch (Exception error) when (error is JsonException or InvalidOperationException) { throw new ArgumentException("Notice request must be valid JSON with complete UTF16 strings.", error); }
            return notices.Publish(request);
        });
    }
    public static void MapAdminNotices(this IEndpointRouteBuilder app, AdminNoticeService notices, LocalLoginAnnouncementService loginAnnouncements)
    {
        app.MapAdminNotices(notices);
        app.MapLoginAnnouncements(loginAnnouncements);
    }
    public static void MapLoginAnnouncements(this IEndpointRouteBuilder app, LocalLoginAnnouncementService loginAnnouncements)
    {
        app.MapGet("/admin/api/login-announcements", (HttpContext context) => { ValidateBoundary(context, false); return loginAnnouncements.Snapshot(); });
        app.MapPost("/admin/api/login-announcements", async (HttpContext context) =>
        {
            ValidateBoundary(context, true);
            LocalLoginAnnouncementRequest request;
            try { using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted); request = ParseLoginAnnouncement(document.RootElement); }
            catch (Exception error) when (error is JsonException or InvalidOperationException) { throw new ArgumentException("Login announcement request must be valid JSON with complete UTF16 strings.", error); }
            return loginAnnouncements.Apply(request);
        });
    }
    public static void ValidateBoundary(HttpContext context, bool requireJson)
    {
        var remote = context.Connection.RemoteIpAddress; var local = context.Connection.LocalIpAddress;
        if (context.Connection.LocalPort != 44090 || remote is null || !IPAddress.IsLoopback(remote) || local is null || !IPAddress.IsLoopback(local))
            throw new ArgumentException("Notice management requires port44090 and a real loopback connection.");
        if (context.Request.Headers.TryGetValue("Origin", out var origins) && (origins.Count != 1 ||
            !string.Equals(origins[0], context.Request.Scheme + "://" + context.Request.Host.Value, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Notice management rejects a different browser Origin.");
        if (requireJson && !string.Equals(context.Request.ContentType?.Split(';', 2)[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Notice publish requires Content-Type application/json.");
    }
    public static AdminNoticeRequest Parse(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new ArgumentException("Notice request must be one JSON object.");
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (field.Name is not ("opId" or "kind" or "text" or "templateId" or "playerId" or "targetPlayerId") || !fields.TryAdd(field.Name, field.Value))
                throw new ArgumentException("Notice request contains an unknown or duplicate field: " + field.Name);
        string Required(string key) => fields.TryGetValue(key, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString()! : throw new ArgumentException(key + " must be a string.");
        var kind = Required("kind");
        var allowed = kind is "top" or "bottom" ? new[] { "opId", "kind", "text" } : new[] { "opId", "kind", "templateId", "playerId", "targetPlayerId" };
        if (fields.Keys.Any(key => !allowed.Contains(key, StringComparer.Ordinal))) throw new ArgumentException("Notice kind contains conflicting fields.");
        uint? template = null;
        if (fields.TryGetValue("templateId", out var number))
        {
            if (number.ValueKind != JsonValueKind.Number || !number.TryGetUInt32(out var id)) throw new ArgumentException("templateId must be an unsigned integer.");
            template = id;
        }
        var request = new AdminNoticeRequest(Required("opId"), kind, fields.ContainsKey("text") ? Required("text") : null, template,
            fields.ContainsKey("playerId") ? Required("playerId") : null, fields.ContainsKey("targetPlayerId") ? Required("targetPlayerId") : null);
        AdminNoticeService.ValidateRequest(request); return request;
    }
    public static LocalLoginAnnouncementRequest ParseLoginAnnouncement(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new ArgumentException("Login announcement request must be one JSON object.");
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (field.Name is not ("opId" or "action" or "pageId" or "title" or "sections") || !fields.TryAdd(field.Name, field.Value))
                throw new ArgumentException("Login announcement request contains an unknown or duplicate field: " + field.Name);
        string Required(string key) => fields.TryGetValue(key, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString()! : throw new ArgumentException(key + " must be a string.");
        var action = Required("action");
        var allowed = action switch
        {
            "publish" => new[] { "opId", "action", "title", "sections" },
            "remove" => new[] { "opId", "action", "pageId" },
            "clear" => new[] { "opId", "action" },
            _ => throw new ArgumentException("action must be publish, remove or clear.")
        };
        if (fields.Keys.Any(key => !allowed.Contains(key, StringComparer.Ordinal)))
            throw new ArgumentException("Login announcement action contains conflicting fields.");

        LocalLoginAnnouncementSectionRequest[]? sections = null;
        if (fields.TryGetValue("sections", out var rawSections))
        {
            if (rawSections.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("sections must be an array.");
            var list = new List<LocalLoginAnnouncementSectionRequest>();
            foreach (var item in rawSections.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("Each section must be one JSON object.");
                var sf = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var f in item.EnumerateObject())
                    if (f.Name is not ("title" or "body" or "expandedByDefault") || !sf.TryAdd(f.Name, f.Value))
                        throw new ArgumentException("Section contains an unknown or duplicate field: " + f.Name);
                var sTitle = sf.TryGetValue("title", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString()! : throw new ArgumentException("section.title must be a string.");
                var sBody = sf.TryGetValue("body", out var sb) && sb.ValueKind == JsonValueKind.String ? sb.GetString()! : throw new ArgumentException("section.body must be a string.");
                var expanded = true;
                if (sf.TryGetValue("expandedByDefault", out var se))
                {
                    if (se.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new ArgumentException("section.expandedByDefault must be a boolean.");
                    expanded = se.GetBoolean();
                }
                list.Add(new LocalLoginAnnouncementSectionRequest(sTitle, sBody, expanded));
            }
            sections = list.ToArray();
        }

        var request = new LocalLoginAnnouncementRequest(
            Required("opId"),
            action,
            fields.ContainsKey("pageId") ? Required("pageId") : null,
            fields.ContainsKey("title") ? Required("title") : null,
            sections);
        LocalLoginAnnouncementService.ValidateRequest(request);
        return request;
    }
}
