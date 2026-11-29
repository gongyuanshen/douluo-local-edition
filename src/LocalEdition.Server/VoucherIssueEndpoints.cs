using System.Text.Json;
using DLHH.Protocol.Boot.V1;

namespace LocalEdition.Server;

public static class VoucherIssueEndpoints
{
    public static void MapVoucherIssues(this IEndpointRouteBuilder app, WorldService worlds)
    {
        VoucherIssueService Service() => new(worlds.TryResolveZoneRegistry()
            ?? throw new CommandRejectedException(ResultCode.ActivityUnavailable, "发券需要已启用的跨区存档。"));

        app.MapGet("/admin/api/voucher-issues", (HttpContext context) =>
        {
            AdminNoticeEndpoints.ValidateBoundary(context, false);
            return Service().Receipts().Select(View);
        });
        app.MapPost("/admin/api/voucher-issues", async (HttpContext context) =>
        {
            AdminNoticeEndpoints.ValidateBoundary(context, true);
            VoucherIssueRequest request;
            try
            {
                using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
                request = Parse(document.RootElement);
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
            {
                throw new ArgumentException("发券请求需包含 UUID batchId、区服数组 zoneIds 和整数 amount。", error);
            }
            return View(Service().Publish(request));
        });
    }

    private static VoucherIssueRequest Parse(JsonElement value)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (field.Name is not ("batchId" or "zoneIds" or "amount") || !fields.TryAdd(field.Name, field.Value))
                throw new ArgumentException("发券请求含未知或重复字段：" + field.Name);
        if (fields.Count != 3 || !Guid.TryParseExact(fields["batchId"].GetString(), "D", out var batch))
            throw new ArgumentException("发券请求需包含 UUID batchId、区服数组 zoneIds 和整数 amount。");
        return new(batch, fields["zoneIds"].EnumerateArray().Select(zone => zone.GetUInt32()).ToArray(), fields["amount"].GetUInt64());
    }

    private static object View(VoucherIssueReceipt receipt) => new
    {
        receipt.BatchId, receipt.Amount, receipt.PublishedAtMs,
        Zones = receipt.Zones.Select(zone => new
        {
            zone.ZoneId, RecipientCount = zone.Recipients.Length,
            Recipients = zone.Recipients.Select(owner => owner.ToString(System.Globalization.CultureInfo.InvariantCulture))
        })
    };
}
