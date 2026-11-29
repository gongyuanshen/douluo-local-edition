using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;

namespace LocalEdition.Server;

internal static class OperatorMailEndpoints
{
    private const string Route = "/admin/api/operator-mail";
    private static readonly JsonSerializerOptions Input = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict
    };
    private sealed record Confirmation(uint ZoneId, Guid Id);

    internal static (uint ZoneId, string Name, OperatorMailService Service)[] CreateZones(LocalStore primary, ZoneRegistry? registry,
        TimeProvider clock, string catalogRoot)
    {
        var zones = registry?.Zones.Select(z => (z.Entry.ZoneId, z.Summary.Name, z.Store)).ToArray() ?? [(1u, "本地区", primary)];
        return zones.Select(z => (z.ZoneId, z.Name, new OperatorMailService(z.Store, clock, catalogRoot))).ToArray();
    }

    internal static void MapOperatorMail(this IEndpointRouteBuilder app, (uint ZoneId, string Name, OperatorMailService Service)[] zones)
    {
        var services = zones.ToDictionary(z => z.ZoneId, z => z.Service);
        OperatorMailService Zone(uint id) => services.TryGetValue(id, out var service) ? service : throw new ArgumentException("该运营邮件区服不存在。");
        foreach (var service in services.Values) service.ResumeConfirmed();

        app.MapGet("/admin/operator-mail", (HttpContext context) =>
        {
            Boundary(context, false);
            return Results.Stream(typeof(OperatorMailEndpoints).Assembly.GetManifestResourceStream("OperatorMail.admin.html")
                ?? throw new InvalidDataException("运营邮件管理页资源缺失。"), "text/html; charset=utf-8");
        });
        app.MapGet(Route + "/zones", (HttpContext context) =>
        {
            Boundary(context, false);
            return zones.Select(z => new { z.ZoneId, z.Name }).ToArray();
        });
        app.MapGet(Route + "/{zoneId:int}", (HttpContext context, uint zoneId) =>
        {
            Boundary(context, false);
            return Zone(zoneId).ManagementState();
        });
        app.MapPost(Route + "/freeze", async (HttpContext context) =>
        {
            var draft = await Read<OperatorMailDraft>(context);
            return Zone(draft.ZoneId).Freeze(draft);
        });
        app.MapPost(Route + "/confirm", async (HttpContext context) =>
        {
            var request = await Read<Confirmation>(context);
            return Zone(request.ZoneId).Confirm(request.ZoneId, request.Id);
        });
        app.MapPost(Route + "/schedule", async (HttpContext context) =>
        {
            var request = await Read<OperatorMailSchedule>(context);
            if (request.Draft is null) throw new ArgumentException("排期缺少邮件内容。");
            return Zone(request.Draft.ZoneId).Schedule(request);
        });
    }

    private static void Boundary(HttpContext context, bool json)
    {
        AdminNoticeEndpoints.ValidateBoundary(context, json);
        if (context.Request.Host.Port != 44090 || context.Request.Host.Host is not ("127.0.0.1" or "localhost" or "[::1]"))
            throw new ArgumentException("运营邮件管理只接受本机管理地址。");
        context.Response.Headers.CacheControl = "no-store";
    }

    private static async Task<T> Read<T>(HttpContext context) where T : class
    {
        Boundary(context, true);
        const int max = 65_536;
        if (context.Request.ContentLength > max) throw new ArgumentException("运营邮件请求超过 64 KiB。");
        var limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = max;
        try
        {
            using var doc = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            CheckDuplicateFields(doc.RootElement);
            return doc.RootElement.Deserialize<T>(Input) ?? throw new ArgumentException("运营邮件请求需要一个 JSON 对象。");
        }
        catch (JsonException error) { throw new ArgumentException("运营邮件请求包含无效或未知字段。", error); }
    }

    private static void CheckDuplicateFields(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in value.EnumerateObject())
            {
                if (!seen.Add(field.Name)) throw new ArgumentException($"运营邮件请求有重复字段：{field.Name}");
                CheckDuplicateFields(field.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var row in value.EnumerateArray()) CheckDuplicateFields(row);
    }
}
