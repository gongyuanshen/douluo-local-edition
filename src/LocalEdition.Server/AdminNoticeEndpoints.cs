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
}
