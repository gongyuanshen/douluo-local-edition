using System.Globalization;
using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class HeroMirrorService
{
    public const string BatchFeature = "hero-mirror-batch-v1";
    public const int BatchLimit = 20;

    // Command 258 is read-only. Every debit still requires its own signed preview and original command 190.
    public GetFeatureViewResponse BatchView(ulong accountId, GetFeatureViewRequest request, ReadOnlySpan<byte> wire)
    {
        var view = request.View;
        if (request.Feature != BatchFeature || view.Length > "preview/".Length + BatchLimit * 43 ||
            !wire.SequenceEqual(new GetFeatureViewRequest { Feature = BatchFeature, View = view }.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "批量镜像请求格式错误。");
        if (view.StartsWith("receipt/", StringComparison.Ordinal)) return Receipt(accountId, view["receipt/".Length..]);

        var rows = view == "sources" ? [] : Selection(view);
        var data = store.Read();
        var now = clock.GetUtcNow();
        var (account, world, _, partners, _) = heroes.ReadRole(data, accountId, projectionTime: now);
        var rules = _rules.Value;
        var level = world.Profile.Baseline.Role.Level;
        if (level < rules.OpenLevel) throw Reject(ResultCode.RequestConflict, $"{rules.OpenLevel}级开启该功能");
        if (view == "sources")
        {
            var states = partners.States.ToDictionary(x => x.HeroInstanceId);
            var groups = All(world).Where(hero => !PartnerDevelopmentService.InFormation(world, hero.HeroInstanceId) &&
                    rules.Partners.TryGetValue(hero.HeroDefinitionId, out var from) && from.Faction != 0 &&
                    CanMirror(rules, hero, from, level) && PartnerDevelopmentService.Pristine(hero, states[hero.HeroInstanceId], account))
                .GroupBy(hero => rules.Partners[hero.HeroDefinitionId])
                .OrderByDescending(group => group.Key.Color).ThenByDescending(group => group.Key.Id)
                .Select(group => new
                {
                    definition = group.Key.Id,
                    ids = group.OrderBy(hero => hero.HeroInstanceId).Select(hero => hero.HeroInstanceId.ToString(CultureInfo.InvariantCulture)),
                    targets = rules.Partners.Values.Where(to => MatchesTarget(group.Key, to, false) &&
                        (group.Key.Color != 5 || level >= rules.CrossFactionOpenLevel || to.Faction == group.Key.Faction))
                        .Select(to => to.Id).OrderDescending().ToArray()
                }).Where(group => group.targets.Length != 0);
            return Json(new { limit = BatchLimit, groups });
        }

        var previews = new List<byte[]>(rows.Length);
        foreach (var (id, source, target) in rows)
        {
            var plan = Quote(account, world, partners, id, target, BatchFeature);
            if (plan.From.Id != source) throw Reject(ResultCode.RequestConflict, "伙伴已变化，请重新选择。");
            previews.Add(Preview(data, plan, now, BatchFeature).ToByteArray());
        }
        return Json(new { previews });
    }

    private static (ulong, uint, uint)[] Selection(string view)
    {
        if (!view.StartsWith("preview/", StringComparison.Ordinal)) throw Reject(ResultCode.BadPayload, "未知批量镜像页面。");
        var parts = view["preview/".Length..].Split(',');
        if (parts.Length > BatchLimit) throw Reject(ResultCode.BadPayload, $"批量镜像最多{BatchLimit}人。");
        var ids = new HashSet<ulong>();
        var rows = new (ulong, uint, uint)[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Split(':') is not [var instance, var source, var target] ||
                !ulong.TryParse(instance, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 1 || !ids.Add(id) ||
                !uint.TryParse(source, NumberStyles.None, CultureInfo.InvariantCulture, out var from) || from == 0 ||
                !uint.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out var to) || to == 0 ||
                parts[i] != FormattableString.Invariant($"{id}:{from}:{to}"))
                throw Reject(ResultCode.BadPayload, "镜像伙伴或目标无效，不能重复选择。");
            rows[i] = (id, from, to);
        }
        return rows;
    }

    private GetFeatureViewResponse Receipt(ulong accountId, string operation)
    {
        if (operation.Length != 32 || !operation.All(char.IsAsciiHexDigitUpper))
            throw Reject(ResultCode.BadPayload, "镜像核单需要原16字节操作号。");
        var data = store.Read();
        if (!data.Operations.TryGetValue($"{accountId}/{Command}/{operation}", out var record))
            return Json(new { operation, committed = false });
        ValidateCommitted(record, ByteString.CopyFrom(Convert.FromHexString(operation)));
        var proof = record.PartnerInvestment!;
        var before = All(EnterWorldResponse.Parser.ParseFrom(proof.WorldBefore)).Single(x => x.HeroInstanceId == proof.HeroInstanceId);
        // A later mirror or recovery can invalidate the live projection, never the original settlement.
        return Json(new
        {
            operation, committed = true, id = proof.HeroInstanceId.ToString(CultureInfo.InvariantCulture),
            source = before.HeroDefinitionId, target = Target(proof),
            ticket = proof.Costs.Any(cost => cost.RewardType == 4 && cost.DefinitionId == _rules.Value.TicketItemId),
            live = Replay(data, accountId, record)?.ToByteArray()
        });
    }

    private static GetFeatureViewResponse Json(object value) =>
        new() { ProjectionJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(value)) };
}
