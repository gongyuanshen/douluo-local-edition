using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using DLHH.Protocol.World.V1;
using LocalEdition.Server;
using Microsoft.Extensions.FileProviders;

var builder = WebApplication.CreateBuilder(args);
var gatewayHost = IPAddress.Parse(builder.Configuration["Gateway:Host"]
    ?? throw new InvalidOperationException("Gateway:Host is required."));
var gatewayPort = int.Parse(builder.Configuration["Gateway:Port"]
    ?? throw new InvalidOperationException("Gateway:Port is required."));
var contentRoot = Path.GetFullPath(builder.Configuration["LocalContentRoot"]
    ?? throw new InvalidOperationException("LocalContentRoot is required."), builder.Environment.ContentRootPath);
var reportRoot = Path.GetFullPath(builder.Configuration["ClientReportRoot"]
    ?? throw new InvalidOperationException("ClientReportRoot is required."), builder.Environment.ContentRootPath);
var configuredApkPath = builder.Configuration["LocalApkPath"];
var localApkPath = configuredApkPath is null
    ? null
    : Path.GetFullPath(configuredApkPath, builder.Environment.ContentRootPath);
var savePath = Path.GetFullPath(builder.Configuration["LocalSavePath"]
    ?? throw new InvalidOperationException("LocalSavePath is required."), builder.Environment.ContentRootPath);
var catalogRoot = Path.GetFullPath(builder.Configuration["CatalogRoot"]
    ?? throw new InvalidOperationException("CatalogRoot is required."), builder.Environment.ContentRootPath);
var backupRoot = Path.Combine(Path.GetDirectoryName(savePath)!, "backups");
if (CheckpointMaintenance.TryRun(args, catalogRoot)) return;
CheckpointMaintenance.RequirePortableInputsForLegacyMigration(args, savePath);
if (FormationReceiptMigration.TryRun(args,backupRoot)) return;
if (WorldPublicationMigration.TryRun(args)) return;
if (TitleMigration.TryRun(args)) return;
if (MineMigration.TryRun(args)) return;
if (TitleAcquisitionMigration.TryRun(args)) return;
if (CrossSaveSet.TryRun(args, catalogRoot)) return;
if (SaveMaintenance.TryRun(args, savePath, backupRoot)) return;
if (ResourceMigration.TryRun(args, catalogRoot)) return;
if (DailyTaskMigration.TryRun(args, catalogRoot)) return;
if (MidasMigration.TryRun(args, catalogRoot)) return;
if (ArenaMigration.TryRun(args, catalogRoot)) return;
if (ArenaRulerMigration.TryRun(args, catalogRoot)) return;
if (GodKingMigration.TryRun(args, catalogRoot)) return;
if (ChatMigration.TryRun(args)) return;
if (UserBarrageMigration.TryRun(args)) return;
if (GuildMigration.TryRun(args)) return;
if (GuildAutoDissolveMigration.TryRun(args)) return;
if (GuildEconomyMigration.TryRun(args)) return;
if (GuildResearchMigration.TryRun(args)) return;
if (GuildDungeonMigration.TryRun(args)) return;
if (ForbiddenDailyMigration.TryRun(args)) return;
if (SignInAdvancedMigration.TryRun(args)) return;
if (PremiumRouletteMigration.TryRun(args)) return;
if (WeekendRouletteMigration.TryRun(args)) return;
if (WeekendDiamondRouletteMigration.TryRun(args)) return;
if (SevenDayRebateMigration.TryRun(args, catalogRoot)) return;
if (FieldFightMigration.TryRun(args, catalogRoot)) return;
if (WonderlandCheckpointMigration.TryRun(args, catalogRoot)) return;
if (LevelGiftExchangeMigration.TryRun(args)) return;
if (LevelGiftDiamondMigration.TryRun(args)) return;
if (DailyDungeonMigration.TryRun(args)) return;
if (PeakRoadMigration.TryRun(args)) return;
if (SausageFeastMigration.TryRun(args)) return;
if (FestivalActivityMigration.TryRun(args)) return;
if (BanxiaRetirement.TryRun(args, catalogRoot)) return;
if (NightMarketMigration.TryRun(args)) return;
if (NightMarketBuffMigration.TryRun(args)) return;
if (VoucherChainMigration.TryRun(args)) return;
if (OpeningFundMigration.TryRun(args)) return;
if (ZeroPurchaseMigration.TryRun(args)) return;
if (LuckyDrawMigration.TryRun(args)) return;
if (FestivalPlayerSendMigration.TryRun(args)) return;
if (SourceMineMigration.TryRun(args)) return;
if (TemporaryVipMigration.TryRun(args)) return;
if (GuildTimedShopMigration.TryRun(args)) return;
if (GuildDungeonChapterRewardMigration.TryRun(args)) return;
if (GuildDungeonTreasureMigration.TryRun(args)) return;
if (GuildDungeonResetMigration.TryRun(args)) return;
if (GuildBossMigration.TryRun(args)) return;
if (GuildWarMigration.TryRun(args)) return;
if (GuildBossRewardMigration.TryRun(args)) return;
if (GroupDupMigration.TryRun(args)) return;
if (GroupDupMatchMigration.TryRun(args)) return;
if (GroupDupWeekMailMigration.TryRun(args)) return;
if (HorseRacingMigration.TryRun(args)) return;
if (HorseRacingPhase2Migration.TryRun(args)) return;
if (FunAnswerMigration.TryRun(args)) return;
if (GroupDupPurchaseMigration.TryRun(args)) return;
if (GroupDupTitleMigration.TryRun(args)) return;
if (DragonLegendMigration.TryRun(args)) return;
if (DragonLegendPurchaseMigration.TryRun(args)) return;
if (DragonLegendShopMigration.TryRun(args)) return;
if (DragonLegendWeekMailMigration.TryRun(args)) return;
if (DragonLegendTitleMigration.TryRun(args)) return;
if (DragonLegendTeamP2bMigration.TryRun(args)) return;
if (DragonLegendBotFillMigration.TryRun(args)) return;
if (WorldBossGuildMigration.TryRun(args)) return;
if (SoulCoreMigration.TryRun(args,catalogRoot))return;
if (PartnerRecoveryMigration.TryRun(args))return;
if (PartnerStarRetirement.TryRun(args,catalogRoot))return;
if (PartnerStarCrossRetirement.TryRun(args, catalogRoot)) return;
if (RecruitU06Migration.TryRun(args))return;
if (BeastMigration.TryRun(args, catalogRoot)) return;
if (WorldBossMigration.TryRun(args,catalogRoot)) return;
if (BeastExperienceMaterialMigration.TryRun(args,catalogRoot)) return;
if (SoulBoneRobMigration.TryRun(args, catalogRoot)) return;
if (SoulBoneRobPvpMigration.TryRun(args)) return;
if (CrossFoundationMigration.TryRun(args, catalogRoot)) return;
if (DragonTreasureRankMigration.TryRun(args)) return;
if (CrossGroupDupMigration.TryRun(args)) return;
if (CrossDragonLegendMigration.TryRun(args)) return;
if (CrossDragonBotFillMigration.TryRun(args)) return;
if (CrossFieldFightMigration.TryRun(args, catalogRoot)) return;
if (P3cTourneyMigrations.TryRun(args, catalogRoot)) return;
if (SeaTrialMigration.TryRun(args,catalogRoot)) return;
if (SixBoxDependencyMigration.TryRun(args,catalogRoot)) return;
if (ForbiddenMigration.TryRun(args,catalogRoot)) return;
if (FriendEnergyMigration.TryRun(args,catalogRoot)) return;
using var writerLease = LocalStore.AcquireWriterLease(savePath);
if (args.Contains("--initialize-store", StringComparer.Ordinal))
{
    _ = LocalStore.Create(savePath);
    Console.WriteLine($"Created independent local save at {savePath}");
    return;
}
CheckpointMaintenance.OptimizeBeforeServe(savePath, backupRoot, catalogRoot, writerLease);
var store = LocalStore.Open(savePath);
using var crossHostLease = CrossHostWriterLeases.Acquire(store);
if (CrossWorldStore.RecoverPendingBatch(store))
    store = LocalStore.Open(savePath);
PartnerStarCrossRetirement.RequireReady(store);
AccountService accounts;
WorldService worlds;
ShopService shop;
DungeonService dungeon;
HeroDevelopmentService heroes;
{
    (object? Version, SaveData? Detached) startupSnapshot = default;
    SaveData CheckedSnapshot() => store.ReadStartupSnapshot(ref startupSnapshot);
    FormationReceiptPolicy.StartupAudit? startupAudit = null;
    FormationReceiptPolicy.StartupAudit CheckedAudit()
    {
        var snapshot = CheckedSnapshot();
        if (startupAudit is null || !startupAudit.IsFor(snapshot))
        {
            startupAudit?.ConfirmStillValid();
            startupAudit = new FormationReceiptPolicy.StartupAudit(snapshot);
        }
        return startupAudit;
    }
    // Open validates the signed root; each snapshot reacquisition still checks the paired authority.
    ResourceMigration.RequireCurrent(CheckedSnapshot());
    MidasService.RequireCurrent(CheckedSnapshot());
    DailyTaskMigration.RequireCurrent(CheckedSnapshot());
    BeastMigration.RequireCurrent(CheckedSnapshot());
    SoulBoneRobService.RequireCurrent(CheckedSnapshot());
    SixBoxDependencyService.RequireCurrent(CheckedSnapshot());
    ArenaService.RequireCurrent(CheckedSnapshot());
    ForbiddenService.RequireCurrent(CheckedSnapshot());
    accounts = new AccountService(store, TimeProvider.System);
    worlds = new WorldService(store, TimeProvider.System, catalogRoot);
    worlds.TemporaryVip.ValidateSourceReceipts(CheckedSnapshot());
    worlds.TemporaryVip.SettleNow();
    if(CheckedSnapshot().FormationReceiptAudit?.Mine is not null)worlds.Mine.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    worlds.Midas.ValidateSourceReceipts(CheckedSnapshot());
    worlds.Titles.ValidateSourceReceipts(CheckedSnapshot());
    worlds.TitleSources.ValidateSourceReceipts(CheckedSnapshot());
    worlds.SoulBoneRob.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    worlds.Divinity.ValidateSourceReceipts(CheckedSnapshot());
    worlds.HiddenWeapons.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    worlds.SoulTools.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    worlds.Arena.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    worlds.Arena.ValidateRulerSourceReceipts(CheckedSnapshot(), CheckedAudit());
    worlds.Arena.ValidateGodKingSourceReceipts(CheckedSnapshot(), CheckedAudit());
    worlds.Arena.ValidatePeakRoadSourceReceipts(CheckedSnapshot(), CheckedAudit());
    worlds.Chat.ValidateSourceReceipts(CheckedSnapshot());
    worlds.UserBarrages.ValidateSourceReceipts(CheckedSnapshot());
    worlds.Guilds.ValidateSourceReceipts(CheckedSnapshot());
    if (worlds.Guilds.SettleNow())
        worlds.Guilds.ValidateSourceReceipts(CheckedSnapshot());
    worlds.Guilds.ValidateEconomySourceReceipts(CheckedSnapshot());
    new GuildResearchService(store, TimeProvider.System, catalogRoot).ValidateSourceReceipts(CheckedSnapshot());
    new GuildTimedShopService(store, TimeProvider.System, catalogRoot).ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    worlds.AncientRuins.ValidateSourceReceipts(CheckedSnapshot());
    worlds.SoulCore.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    worlds.Forbidden.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    SignInService.ValidateAdvancedSourceReceipts(CheckedSnapshot(), catalogRoot);
    worlds.PremiumRoulette.ValidateSourceReceipts(CheckedSnapshot());
    worlds.LevelGifts.ValidateExchangeSourceReceipts(CheckedSnapshot());
    worlds.LevelGifts.ValidateDiamondSourceReceipts(CheckedSnapshot());
    worlds.SevenDayRebate.ValidateSourceReceipts(CheckedSnapshot());
    shop = new ShopService(store, TimeProvider.System,
        Path.Combine(catalogRoot, "ShopCatalog.bytes"), Path.Combine(catalogRoot, "ItemCatalog.bytes"));
    shop.ValidateTemporaryVipSupplySourceReceipts(CheckedSnapshot());
    shop.ValidatePermanentDressSupplySourceReceipts(CheckedSnapshot());
    shop.ValidateTimedDressSupplySourceReceipts(CheckedSnapshot());
    shop.ValidateLuckyDrawSupplySourceReceipts(CheckedSnapshot());
    worlds.LuckyDraw.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    shop.ValidateFestivalSendSupplySourceReceipts(CheckedSnapshot());
    worlds.FestivalSend.ValidateSourceReceipts(CheckedSnapshot());
    var growth = new HeroGrowth(Path.Combine(catalogRoot, "formation-catalog.json"), Path.Combine(catalogRoot, "partner-development-catalog.json"));
    dungeon = new DungeonService(store, TimeProvider.System, new DungeonCatalog(catalogRoot), Path.Combine(catalogRoot, "ItemCatalog.bytes"), growth, worlds.Forbidden);
    heroes = new HeroDevelopmentService(store, TimeProvider.System, growth);
    worlds.AttachZone1Peers(shop, dungeon, heroes);
    dungeon.FieldFight.ValidateSourceReceipts(CheckedSnapshot());
    dungeon.WonderlandCheckpoints.ValidateSourceReceipts(CheckedSnapshot());
    dungeon.GroupDup.ValidateSourceReceipts(CheckedSnapshot());
    GroupDupWeekMailService.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    HorseRacingService.ValidateSourceReceipts(CheckedSnapshot());
    worlds.FunAnswer.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    worlds.NightMarket.ValidateSourceReceipts(CheckedSnapshot());
    worlds.FestivalActivity.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    new NightMarketBuffService(store, TimeProvider.System, catalogRoot).ValidateSourceReceipts(CheckedSnapshot());
    new MonthCardService(store, TimeProvider.System, catalogRoot).ValidateSourceReceipts(CheckedSnapshot());
    worlds.VoucherCampaigns.ValidateSourceReceipts(CheckedSnapshot());
    new PrivilegeInvestmentService(store, TimeProvider.System, catalogRoot).ValidateSourceReceipts(CheckedSnapshot());
    new NightMarketVoucherService(store, TimeProvider.System, catalogRoot).ValidateSourceReceipts(CheckedSnapshot());
    worlds.OpeningFund.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    var beforeSettlement = CheckedSnapshot();
    worlds.ZeroPurchase.ValidateSourceReceipts(beforeSettlement, CheckedAudit());
    worlds.SourceMine.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    worlds.ClaimCenter.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    worlds.SourceMine.SettleNow();
    if (!ReferenceEquals(beforeSettlement, CheckedSnapshot()))
    {
        worlds.SourceMine.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
        worlds.ClaimCenter.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    }
    worlds.ZeroPurchase.SettleNow();
    if (!ReferenceEquals(beforeSettlement, CheckedSnapshot()))
        worlds.ZeroPurchase.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    GroupDupTitleService.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    dungeon.DragonLegend.ValidateSourceReceipts(CheckedSnapshot());
    DragonLegendWeekMailService.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    var dragonHomeSource = CheckedSnapshot();
    var dragonCrossSource = worlds.CrossFoundation.ValidateStartupSourceReceipts(dragonHomeSource);
    worlds.DragonTreasure.ValidateZoneSourceReceipts(dragonHomeSource, worlds.ZoneId, dragonCrossSource);
    new GuildDungeonResetService(store, TimeProvider.System, catalogRoot).ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    new GuildBossService(store, TimeProvider.System, catalogRoot).ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    dungeon.GuildWar.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    new GuildBossRewardService(store, TimeProvider.System, catalogRoot).ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    if(CheckedSnapshot().GuildDungeon is not null) dungeon.GuildDungeon.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    new GuildDungeonChapterRewardService(store, TimeProvider.System, catalogRoot).ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    new GuildDungeonTreasureService(store, TimeProvider.System, catalogRoot).ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    dungeon.Trials.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    dungeon.DailyDungeons.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    dungeon.ValidateMemorySourceReceipts(CheckedSnapshot());
    BeastService.ValidateSourceState(CheckedSnapshot(), dungeon.Beasts.Catalog);
    if(CheckedSnapshot().WorldBosses is not null)dungeon.WorldBosses.ValidateSourceReceipts(CheckedSnapshot());
    foreach (var (key, operation) in CheckedSnapshot().Operations.Where(pair => pair.Value.BeastDiscovery is not null))
    {
        var parts = key.Split('/'); // LocalStore has already validated the ledger-key shape.
        BeastDiscoveryEvidence.ValidateSource(operation, ushort.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture),
            ulong.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture), dungeon.Beasts.Catalog);
    }
    heroes.HeartMethods.ValidateSourceReceipts(CheckedSnapshot());
    heroes.Recovery.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    heroes.Partners.ValidateFengshenResetSourceReceipts(CheckedSnapshot());
    shop.Recruitment.U06.ValidateSourceReceipts(CheckedSnapshot(), CheckedAudit());
    worlds.Tasks.WarmReadProjectionSources(CheckedSnapshot());
    shop.Inventory.WarmPublicationSources(CheckedSnapshot());
    CheckedAudit().ConfirmStillValid();
}
new GuildBossRewardService(store, TimeProvider.System, catalogRoot).Observe();
try { new GuildWarService(store, TimeProvider.System, catalogRoot).Observe(); }
catch (DurableClockBehindException error)
{
    Console.Error.WriteLine($"Guild War startup settlement was deferred; the worker will retry when UTC catches up. {error}");
}
var crossSaveEnabled = store.ReadUnsettledProjection(data => data.FormationReceiptAudit?.CrossFoundation is not null);
if (crossSaveEnabled)
{
    var registry = worlds.TryResolveZoneRegistry() ?? throw new InvalidDataException("Activated cross-save requires an owning ZoneRegistry.");
    var owner = registry.RequireZone(1);
    if (!ReferenceEquals(owner.Worlds, worlds) || !ReferenceEquals(owner.Shop, shop) ||
        !ReferenceEquals(owner.Dungeon, dungeon) || !ReferenceEquals(owner.Heroes, heroes))
        throw new InvalidDataException("The validated cross-zone registry does not use the gateway's owning services.");
    registry.Tourney.ValidateSources();
}
var saves = new SaveManagement(store, backupRoot, TimeProvider.System);
Directory.CreateDirectory(contentRoot);
Directory.CreateDirectory(reportRoot);
builder.Services.AddSingleton(accounts);
builder.Services.AddSingleton(worlds);
builder.Services.AddSingleton(shop);
builder.Services.AddSingleton(dungeon);
builder.Services.AddSingleton(heroes);
builder.Services.AddSingleton(new TcpListener(gatewayHost, gatewayPort));
var operatorMail = OperatorMailEndpoints.CreateZones(store, worlds.TryResolveZoneRegistry(), TimeProvider.System, catalogRoot);
if (worlds.TryResolveZoneRegistry() is { } foeZones)
    foreach (var zone in foeZones.Zones) zone.Dungeon.UpgradeFoeEligibility();
else dungeon.UpgradeFoeEligibility();
builder.Services.AddHostedService(services => new OperatorMailCycleWorker(operatorMail.Select(x => x.Service).ToArray(), TimeProvider.System,
    services.GetRequiredService<ILogger<OperatorMailCycleWorker>>()));
builder.Services.AddHostedService<GatewayWorker>();
builder.Services.AddHostedService<ArenaSettlementWorker>();
builder.Services.AddHostedService<WorldBossSettlementWorker>();
builder.Services.AddHostedService<GuildWarSettlementWorker>();
builder.Services.AddHostedService<GuildAutoDissolveWorker>();
builder.Services.AddHostedService<MineSettlementWorker>();
builder.Services.AddHostedService<DragonLegendWeekMailWorker>();
builder.Services.AddHostedService<GroupDupWeekMailWorker>();
builder.Services.AddHostedService<SourceMineSettlementWorker>();
builder.Services.AddHostedService<HorseRacingWorker>();
builder.Services.AddHostedService<FunAnswerWorker>();
builder.Services.AddHostedService<ForbiddenPatrolWorker>();
builder.Services.AddHostedService<P3cTourneyWorker>();
var app = builder.Build();
app.Use(async (context, next) =>
{
    var adminRequest = context.Request.Path.StartsWithSegments("/admin");
    if (adminRequest != (context.Connection.LocalPort == 44090))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    await next(context);
    app.Logger.LogInformation("HTTP {Method} {Path} result={Status}",
        context.Request.Method, context.Request.Path, context.Response.StatusCode);
});
app.Use(async (context, next) =>
{
    try { await next(context); }
    catch (CommandRejectedException error) when (context.Request.Path.StartsWithSegments("/admin"))
    {
        app.Logger.LogWarning("Management command rejected: {Code} {Reason}", error.ResultCode, error.Message);
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { code = error.ResultCode.ToString(), message = error.Message });
    }
    catch (ArgumentException error) when (context.Request.Path.StartsWithSegments("/admin"))
    {
        app.Logger.LogWarning(error, "Management input rejected");
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { code = "BadPayload", message = error.Message });
    }
    catch (Exception error) when (context.Request.Path.StartsWithSegments("/admin") &&
        error is IOException or InvalidDataException or JsonException or DurableClockBehindException)
    {
        app.Logger.LogError(error, "Management storage operation failed at {Path}", context.Request.Path);
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        await context.Response.WriteAsJsonAsync(new { code = "StorageFailure", message = error.Message });
    }
});
app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(contentRoot) });
app.MapAdminNotices(worlds.AdminNotices);
app.MapOperatorMail(operatorMail);
app.MapVoucherIssues(worlds);
app.MapGet("/admin", () => Results.Content(
    File.ReadAllText(Path.Combine(app.Environment.ContentRootPath, "wwwroot", "admin.html")), "text/html; charset=utf-8"));
app.MapGet("/admin/api/roles", () => store.Read().Accounts.Where(account => account.World is not null).Select(account =>
{
    var role = EnterWorldResponse.Parser.ParseFrom(account.World).Profile.Baseline.Role;
    return new { accountId = account.AccountId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        username = account.Username, roleName = role.Name };
}).ToArray());
app.MapGet("/admin/api/roles/{accountId}/resources", (ulong accountId) => shop.ReadResources(accountId));
app.MapPost("/admin/api/roles/{accountId}/resources", (ulong accountId, ResourceSetRequest request) => shop.SetResources(accountId, request));
app.MapGet("/admin/api/roles/{accountId}/hero", (ulong accountId) => heroes.Read(accountId));
app.MapGet("/admin/api/roles/{accountId}/partners", (ulong accountId) => heroes.ReadPartners(accountId));
app.MapPost("/admin/api/roles/{accountId}/level", (ulong accountId, PlayerLevelSetRequest request) => heroes.SetPlayerLevel(accountId, request));
app.MapGet("/admin/api/save", () => saves.Overview());
app.MapGet("/admin/api/save/backups", () => saves.ListBackups());
app.MapPost("/admin/api/save/backups", () => crossSaveEnabled
    ? (IResult)Results.Conflict(new { message = "已启用跨服，请停服后用 --backup-cross-set 创建完整配对备份。" })
    : Results.Ok(saves.CreateBackup()));
app.MapGet("/admin/api/save/backups/{backupId}/check", (string backupId) => saves.CheckBackup(backupId));
app.MapGet("/admin/api/save/backups/{backupId}/download", (string backupId) =>
{
    var download = saves.DownloadBackup(backupId);
    return Results.File(download.Content, "application/zip", fileDownloadName: download.FileName);
});
if (localApkPath is not null)
    app.MapGet("/client-updates/releases/huanghun-local-4.2.apk", () =>
        Results.File(localApkPath, "application/vnd.android.package-archive", enableRangeProcessing: true));
app.MapGet("/api/v1/login-announcements", () => Results.Json(new { data = new { sections = Array.Empty<object>() } }));
app.MapPost("/client/api/v1/errors", async (HttpRequest request, CancellationToken token) =>
{
    using var body = await JsonDocument.ParseAsync(request.Body, cancellationToken: token);
    if (!body.RootElement.TryGetProperty("reports", out var reports) || reports.ValueKind != JsonValueKind.Array)
        return Results.Problem("Expected a reports array.", statusCode: StatusCodes.Status400BadRequest);
    var path = Path.Combine(reportRoot, $"{DateTimeOffset.UtcNow:yyyyMMddTHHmmssfff}-{Guid.NewGuid():N}.json");
    await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    {
        await JsonSerializer.SerializeAsync(file, body.RootElement, cancellationToken: token);
        file.Flush(flushToDisk: true);
    }
    app.Logger.LogError("Client submitted {Count} reports; archived at {Path}", reports.GetArrayLength(), path);
    return Results.Accepted(value: new { accepted = reports.GetArrayLength() });
});
await app.RunAsync();
