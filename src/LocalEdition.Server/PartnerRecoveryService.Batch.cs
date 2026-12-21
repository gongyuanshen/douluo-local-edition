using System.Globalization;
using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Hero.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class PartnerRecoveryService
{
    public const string BatchFeature = "partner-rebirth-batch-v1";
    public const int BatchLimit = 20;

    // 258 reads candidates, individual quotes or a prior receipt. Only a single signed 185 can spend.
    public GetFeatureViewResponse BatchView(ulong accountId, GetFeatureViewRequest request, ReadOnlySpan<byte> wire)
    {
        var view = request.View;
        if (request.Feature != BatchFeature || view.Length > "preview/".Length + BatchLimit * 32 ||
            !wire.SequenceEqual(new GetFeatureViewRequest { Feature = BatchFeature, View = view }.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "批量重生请求格式错误。");
        if (view.StartsWith("receipt/", StringComparison.Ordinal)) return BatchReceipt(accountId, view["receipt/".Length..]);
        var rows = view == "sources" ? [] : BatchSelection(view);
        var data = store.Read();
        PartnerRecoveryMigration.RequireActive(data);
        var (account, world, _, partners, _) = heroes.ReadRole(data, accountId);
        var history = new PartnerInvestmentLedger.HistoryPrefix(PartnerInvestmentLedger.CurrentHistory(data));
        var owned = All(world).ToDictionary(hero => hero.HeroInstanceId);
        PartnerRecoveryPlan One(ulong id) => Plan(history, account, world, partners, HeroRecoveryMode.Rebirth, [id], BatchFeature);
        if (view == "sources")
        {
            var sources = new List<object>();
            int excluded = 0;
            foreach (var hero in owned.Values.Where(h => h.HeroInstanceId > 1 &&
                growth.Partners.ByDefinition(h.HeroDefinitionId).Color is 5 or 6).OrderBy(h => h.HeroInstanceId))
            {
                try
                {
                    _ = One(hero.HeroInstanceId);
                    sources.Add(new { id = hero.HeroInstanceId.ToString(CultureInfo.InvariantCulture), definition = hero.HeroDefinitionId });
                }
                catch (CommandRejectedException error) when (error.ResultCode is ResultCode.RequestConflict or
                    ResultCode.ItemResourceAtLimit or ResultCode.UnsupportedCommand or ResultCode.EquipmentWorn or
                    ResultCode.SoulBoneWorn or ResultCode.SoulToolWorn or ResultCode.DivineWingLoadoutInvalid)
                {
                    excluded++;
                }
            }
            return Json(new { limit = BatchLimit, sources, excluded });
        }
        var previews = new List<object>(rows.Length);
        foreach (var (id, definition) in rows)
        {
            if (!owned.TryGetValue(id, out var hero) || hero.HeroDefinitionId != definition)
                throw Reject(ResultCode.RequestConflict, "伙伴已变化，请重新选择。");
            var quote = SignPlan(data, account, world, partners, HeroRecoveryMode.Rebirth, One(id), BatchFeature).Response;
            previews.Add(new { id = id.ToString(CultureInfo.InvariantCulture), definition, quote = quote.ToByteArray() });
        }
        return Json(new { previews });

        static GetFeatureViewResponse Json(object value) =>
            new() { ProjectionJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(value)) };
    }

    private static (ulong, uint)[] BatchSelection(string view)
    {
        if (!view.StartsWith("preview/", StringComparison.Ordinal)) throw Reject(ResultCode.BadPayload, "未知批量重生页面。");
        var parts = view["preview/".Length..].Split(',');
        if (parts.Length > BatchLimit) throw Reject(ResultCode.BadPayload, $"批量重生最多{BatchLimit}人。");
        var ids = new HashSet<ulong>();
        var rows = new (ulong, uint)[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i].Split(':') is not [var instance, var source] ||
                !ulong.TryParse(instance, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 1 || !ids.Add(id) ||
                !uint.TryParse(source, NumberStyles.None, CultureInfo.InvariantCulture, out var definition) || definition == 0 ||
                parts[i] != FormattableString.Invariant($"{id}:{definition}"))
                throw Reject(ResultCode.BadPayload, "重生伙伴无效或重复选择。");
            rows[i] = (id, definition);
        }
        return rows;
    }

    private GetFeatureViewResponse BatchReceipt(ulong accountId, string operation)
    {
        if (operation.Length != 32 || !operation.All(char.IsAsciiHexDigitUpper))
            throw Reject(ResultCode.BadPayload, "重生核单需要原16字节操作号。");
        var capture = store.ReadPublished(accountId, (data, stamp) =>
        {
            PartnerRecoveryMigration.RequireActive(data);
            var key = $"{accountId}/185/{operation}";
            if (!data.Operations.TryGetValue(key, out var record))
                return JsonSerializer.SerializeToUtf8Bytes(new { operation, committed = false });
            ValidateCommitted(data, record, ByteString.CopyFrom(Convert.FromHexString(operation)), accountId);
            var receipt = record.PartnerRecovery!;
            var token = ConfirmHeroRecoveryRequest.Parser.ParseFrom(receipt.Request).PreviewToken;
            var signed = JsonSerializer.Deserialize<PartnerRecoveryPreview>(token.Span[..^32])!;
            if (signed.Version != BatchFeature || signed.Mode != HeroRecoveryMode.Rebirth)
                throw Reject(ResultCode.RequestConflict, "原操作并非批量重生。");
            var id = signed.HeroIds.Single();
            var hero = RequireTarget(ReadRecoveryWorld(receipt.WorldBefore, key, "before recovery"), id, key, "before recovery");
            var live = Publication(data, stamp, Replay(data, receipt), 185, "{}");
            return JsonSerializer.SerializeToUtf8Bytes(new
            {
                operation, committed = true, id = id.ToString(CultureInfo.InvariantCulture),
                definition = hero.HeroDefinitionId, fee = receipt.Plan.Cost, live
            });
        });
        return new() { ProjectionJson = ByteString.CopyFrom(capture.Payload.Span) };
    }
}
