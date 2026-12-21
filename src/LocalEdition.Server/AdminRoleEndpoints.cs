using System.Globalization;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public static class AdminRoleEndpoints
{
    public static void MapAdminRoles(
        this IEndpointRouteBuilder app,
        LocalStore primaryStore,
        ShopService primaryShop,
        HeroDevelopmentService primaryHeroes,
        ZoneRegistry? registry)
    {
        var zoneList = registry?.Zones
            .Select(z => (z.Entry.ZoneId, z.Summary.Name, z.Store, z.Shop, z.Heroes))
            .ToArray()
            ?? [(1u, "本地区", primaryStore, primaryShop, primaryHeroes)];
        var zones = zoneList.ToDictionary(z => z.ZoneId);

        (uint ZoneId, string Name, LocalStore Store, ShopService Shop, HeroDevelopmentService Heroes) ResolveZone(HttpRequest request)
        {
            if (!request.Query.TryGetValue("zoneId", out var rawValues) || rawValues.Count == 0)
                return zones[1u];
            if (rawValues.Count != 1)
                throw new ArgumentException("zoneId 查询参数只能提供一个值。");
            var raw = rawValues[0];
            if (string.IsNullOrWhiteSpace(raw) ||
                !uint.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var zoneId) ||
                zoneId == 0)
                throw new ArgumentException("zoneId 必须为正整数。");
            return zones.TryGetValue(zoneId, out var zone)
                ? zone
                : throw new ArgumentException($"区服 {zoneId} 不存在。");
        }

        app.MapGet("/admin/api/zones", () => zoneList.Select(z => new { zoneId = z.ZoneId, name = z.Name }).ToArray());
        app.MapGet("/admin/api/roles", (HttpRequest request) =>
        {
            var zone = ResolveZone(request);
            var snapshots = zone.Store.ReadUnsettledProjection(data => data.Accounts
                .Where(account => account.World is not null)
                .Select(account => (account.AccountId, account.Username, World: account.World!.ToArray()))
                .ToArray());
            return snapshots.Select(account =>
            {
                var role = EnterWorldResponse.Parser.ParseFrom(account.World).Profile.Baseline.Role;
                return new
                {
                    accountId = account.AccountId.ToString(CultureInfo.InvariantCulture),
                    username = account.Username,
                    roleName = role.Name
                };
            }).ToArray();
        });
        app.MapGet("/admin/api/roles/{accountId}/resources", (HttpRequest request, ulong accountId) =>
            ResolveZone(request).Shop.ReadResources(accountId));
        app.MapPost("/admin/api/roles/{accountId}/resources", (HttpRequest request, ulong accountId, ResourceSetRequest body) =>
            ResolveZone(request).Shop.SetResources(accountId, body));
        app.MapGet("/admin/api/roles/{accountId}/hero", (HttpRequest request, ulong accountId) =>
            ResolveZone(request).Heroes.Read(accountId));
        app.MapGet("/admin/api/roles/{accountId}/partners", (HttpRequest request, ulong accountId) =>
            ResolveZone(request).Heroes.ReadPartners(accountId));
        app.MapPost("/admin/api/roles/{accountId}/level", (HttpRequest request, ulong accountId, PlayerLevelSetRequest body) =>
            ResolveZone(request).Heroes.SetPlayerLevel(accountId, body));
    }
}
