using System.Diagnostics.Tracing;
using System.Security.Cryptography;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Profile.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class WorldService(LocalStore store, TimeProvider clock, string catalogRoot)
{
    public SocialMailService SocialMail { get; } = new(store, clock);
    public TemporaryVipService TemporaryVip { get; } = new(store, clock);
    public GuildBossRewardService GuildBossRewards {get;}=new(store,clock,catalogRoot);
    private readonly Lazy<MineService> _mine=new(()=>new(store,clock,catalogRoot));
    public MineService Mine=>_mine.Value;
    public TitleAcquisitionService TitleSources {get;}=new(store,clock,catalogRoot);
    public TitleService Titles {get;}=new(store,clock,catalogRoot);
    private readonly Lazy<ForbiddenService> _forbidden = new(() => new(store, clock, catalogRoot));
    public ForbiddenService Forbidden => _forbidden.Value;
    private readonly Lazy<ForbiddenFriendService> _friends = new(() => new(store, clock, catalogRoot));
    public ForbiddenFriendService Friends => _friends.Value;
    private readonly Lazy<FriendlyBattleService> _friendlyBattle = new(() => new(store, clock, catalogRoot));
    public FriendlyBattleService FriendlyBattle => _friendlyBattle.Value;
    private readonly Lazy<ArenaService> _arena = new(() => new(store, clock, catalogRoot));
    public ArenaService Arena => _arena.Value;
    private readonly Lazy<ChatService> _chat = new(() => new(store, clock, catalogRoot));
    public ChatService Chat => _chat.Value;
    private readonly Lazy<UserBarrageService> _userBarrages = new(() => new(store, clock));
    public UserBarrageService UserBarrages => _userBarrages.Value;
    private AdminNoticeService? _adminNotices;
    public AdminNoticeService AdminNotices => LazyInitializer.EnsureInitialized(ref _adminNotices,
        () => new AdminNoticeService(store, clock, _growth));
    private SystemBarrageService? _systemBarrages;
    public SystemBarrageService SystemBarrages => LazyInitializer.EnsureInitialized(ref _systemBarrages,
        () => new SystemBarrageService(store, _growth, catalogRoot));
    private readonly Lazy<GuildService> _guilds = new(() => new(store, clock, catalogRoot));
    public GuildService Guilds => _guilds.Value;
    private readonly Lazy<AncientRuinsService> _ancientRuins = new(() => new(store, clock, catalogRoot));
    public AncientRuinsService AncientRuins => _ancientRuins.Value;
    private readonly Lazy<SoulCoreService> _soulCore=new(()=>new(store,clock,catalogRoot));
    public SoulCoreService SoulCore=>_soulCore.Value;
    private readonly HeroGrowth _growth = new(Path.Combine(catalogRoot, "formation-catalog.json"),
        Path.Combine(catalogRoot, "partner-development-catalog.json"));
    private readonly BeastCatalog _beasts = new(catalogRoot);
    private readonly Lazy<WorldBossCatalog> _worldBossCatalog = new(() => new WorldBossCatalog(catalogRoot));
    public LevelGiftService LevelGifts { get; } = new(store, clock, catalogRoot);
    public SignInService SignIn { get; } = new(store, clock, catalogRoot);
    public PremiumRouletteService PremiumRoulette { get; } = new(store, clock, catalogRoot);
    public SausageFeastService SausageFeast { get; } = new(store, clock, catalogRoot);
    private FestivalActivityService? _festivalActivity;
    public FestivalActivityService FestivalActivity => LazyInitializer.EnsureInitialized(ref _festivalActivity,
        () => new FestivalActivityService(store, clock, catalogRoot, () => ScopedLimits));
    public NightMarketService NightMarket { get; } = new(store, clock, catalogRoot);
    public MonthCardService MonthCards { get; } = new(store, clock, catalogRoot);
    public VoucherRedemptionService VoucherRedemption { get; } = new(store, clock, catalogRoot);
    public VoucherCommerceService VoucherCommerce { get; } = new(store, clock, catalogRoot);
    public VoucherCampaignService VoucherCampaigns { get; } = new(store, clock, catalogRoot, VoucherCommerceService.SignedRechargeDebits);
    internal F25HomeVoucherOffers VoucherOffers { get; } = new(store, clock);
    public PrivilegeInvestmentService PrivilegeInvestments { get; } = new(store, clock, catalogRoot);
    public OpeningFundService OpeningFund { get; } = new(store, clock, catalogRoot);
    public SevenDayRebateService SevenDayRebate { get; } = new(store, clock, catalogRoot);
    public SourceMineService SourceMine { get; } = new(store, clock, catalogRoot);
    public ClaimCenterService ClaimCenter { get; } = new(store, clock, catalogRoot);
    public ZeroPurchaseService ZeroPurchase { get; } = new(store, clock, catalogRoot);
    private DragonTreasureService? _dragonTreasure;
    public DragonTreasureService DragonTreasure => LazyInitializer.EnsureInitialized(ref _dragonTreasure, () =>
    {
        var svc = new DragonTreasureService(store, clock, catalogRoot);
        svc.BindOwnerWorlds(this);
        return svc;
    });
    private WeekTargetService? _weekTarget;
    public WeekTargetService WeekTarget => LazyInitializer.EnsureInitialized(ref _weekTarget, () =>
    {
        var svc = new WeekTargetService(store, clock, catalogRoot);
        svc.BindOwnerWorlds(this);
        return svc;
    });
    private CrossFoundationService? _crossFoundation;
    public CrossFoundationService CrossFoundation => LazyInitializer.EnsureInitialized(ref _crossFoundation,
        () => new CrossFoundationService(store, clock, catalogRoot, this));
    public uint ZoneId { get; private set; } = 1u;
    private ZoneRegistry? _zoneRegistry;
    private ShopService? _attachedPrimaryShop;
    private DungeonService? _attachedPrimaryDungeon;
    private HeroDevelopmentService? _attachedPrimaryHeroes;
    private readonly object _registryGate = new();
    internal void AttachZone1Peers(ShopService? shopSvc, DungeonService? dungeonSvc, HeroDevelopmentService? heroesSvc)
    {
        _attachedPrimaryShop = shopSvc;
        _attachedPrimaryDungeon = dungeonSvc;
        _attachedPrimaryHeroes = heroesSvc;
    }
    internal void BindZoneRegistry(ZoneRegistry registry, uint zoneId)
    {
        _zoneRegistry = registry;
        ZoneId = zoneId;
        _scopedLimits = null;
        ClaimCenter.BindZoneRegistry(registry);
    }
    internal void BindZoneIdentityOnly(uint zoneId) { ZoneId = zoneId; _scopedLimits = null; }
    internal ZoneRegistry? TryResolveZoneRegistry()
    {
        if (_zoneRegistry is not null) return _zoneRegistry;
        if (ZoneId != 1u) return null;
        lock (_registryGate)
        {
            if (_zoneRegistry is not null) return _zoneRegistry;
            bool activated = store.ReadUnsettledProjection(data => data.FormationReceiptAudit?.CrossFoundation is not null);
            StoreCommitEvents.Log.Write("ZoneRegistryTopologyRead", new EventSourceOptions { Level = EventLevel.Verbose });
            if (!activated) return null;
            if (!File.Exists(CrossWorldStore.DefaultPathForPrimary(store.SavePath))) return null;
            _zoneRegistry = ZoneRegistry.OpenFromPrimary(store, clock, catalogRoot,
                primaryWorlds: this, primaryShop: _attachedPrimaryShop, primaryDungeon: _attachedPrimaryDungeon, primaryHeroes: _attachedPrimaryHeroes);
            return _zoneRegistry;
        }
    }
    public LuckyDrawService LuckyDraw { get; } = new(store, clock, catalogRoot);
    public LuckyCarnivalService LuckyCarnival { get; } = new(store, clock, catalogRoot);
    public FestivalPlayerSendService FestivalSend { get; } = new(store, clock, catalogRoot);
    public PeakArenaService? PeakArena => TryResolveZoneRegistry()?.Tourney.PeakArena;
    public CrossServerHegemonyService? CrossHegemony => TryResolveZoneRegistry()?.Tourney.Hegemony;
    public CrossChampionNoticeService? ChampionNotices => TryResolveZoneRegistry()?.Tourney.Notices;
    public HorseRacingService HorseRacing { get; } = new(store, clock, catalogRoot);
    public TianMaRacingService TianMaRacing { get; } = new(store, clock, catalogRoot);
    public FunAnswerService FunAnswer { get; } = new(store, clock, catalogRoot);
    private readonly Lazy<ShrekAcademyService> _shrekAcademy = new(() => new(store, clock, catalogRoot));
    public ShrekAcademyService ShrekAcademy => _shrekAcademy.Value;
    public MailService Mail { get; } = new(store, clock, catalogRoot);
    public DragonLegendWeekMailService DragonLegendWeekMail { get; } = new(store, clock);
    public GroupDupWeekMailService GroupDupWeekMail { get; } = new(store, clock);
    public DailyTaskService Tasks { get; } = new(store, clock, catalogRoot);
    public MidasService Midas { get; } = new(store, clock, catalogRoot);
    public SourceSalesService Sales {get;}=new(store,clock);
    private ScopedPurchaseLimitService? _scopedLimits;
    public ScopedPurchaseLimitService ScopedLimits => LazyInitializer.EnsureInitialized(ref _scopedLimits,
        () => new ScopedPurchaseLimitService(store, clock, catalogRoot, ZoneId, () => TryResolveZoneRegistry()?.CrossStore));
    private MedalShopService? _medalShop;
    public MedalShopService MedalShop => LazyInitializer.EnsureInitialized(ref _medalShop,
        () => new MedalShopService(store, clock, catalogRoot, () => ScopedLimits));
    private readonly Lazy<SixBoxDependencyService> _dependencies=new(()=>new(store,clock,catalogRoot));
    public SixBoxDependencyService Dependencies=>_dependencies.Value;
    public PrivateShopService PrivateShops { get; } = new(store, clock, catalogRoot);
    private readonly Lazy<SoulBoneRobService> _soulBoneRob = new(() => new(store, clock, catalogRoot));
    public SoulBoneRobService SoulBoneRob => _soulBoneRob.Value;
    private DivinityService? _divinity;
    private SoulToolService? _soulTools;
    public SoulToolService SoulTools=>LazyInitializer.EnsureInitialized(ref _soulTools,
        ()=>new SoulToolService(store,clock,new HeroDevelopmentService(store,clock,_growth),_growth));
    private DivineWingService? _divineWings;
    public DivineWingService DivineWings=>LazyInitializer.EnsureInitialized(ref _divineWings,
        ()=>new DivineWingService(store,clock,new HeroDevelopmentService(store,clock,_growth),_growth));
    private SoulWeaponService? _soulWeapons;
    public SoulWeaponService SoulWeapons=>LazyInitializer.EnsureInitialized(ref _soulWeapons,
        ()=>new SoulWeaponService(store,clock,new HeroDevelopmentService(store,clock,_growth),_growth));
    private readonly DressService _dresses = CreateDressService(store, clock, catalogRoot);
    public DressService Dresses => _dresses;
    private static DressService CreateDressService(LocalStore store, TimeProvider clock, string catalogRoot)
    {
        var growth = new HeroGrowth(Path.Combine(catalogRoot, "formation-catalog.json"), Path.Combine(catalogRoot, "partner-development-catalog.json"));
        return new(store, clock, new HeroDevelopmentService(store, clock, growth), growth);
    }
    public DivinityService Divinity => LazyInitializer.EnsureInitialized(ref _divinity,
        () => new DivinityService(store, clock, new HeroDevelopmentService(store, clock, _growth), _growth));
    private HiddenWeaponService? _hiddenWeapons;
    public HiddenWeaponService HiddenWeapons => LazyInitializer.EnsureInitialized(ref _hiddenWeapons,
        () => new HiddenWeaponService(store, clock, new HeroDevelopmentService(store, clock, _growth), _growth));
    // Local edition launch configuration, unrelated to the original remote server's opening date.
    private static readonly ulong LocalZoneOpensAtMs = (ulong)new DateTimeOffset(2026, 10, 14, 0, 0, 0,
        TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();

    public ListZonesResponse ListZones(ulong accountId)
    {
        if (TryResolveZoneRegistry() is { } registry)
            return registry.ListZones(accountId);
        _ = store.ReadUnsettledProjection(data => RequireAccount(data, accountId).AccountId);
        return new ListZonesResponse
        {
            Zones =
            {
                new ZoneSummary
                {
                    ZoneId = 1u, Name = "本地区", RegionId = 1, RegionName = "本地区", RegionPrefix = "local",
                    OpensAtMs = LocalZoneOpensAtMs, Selectable = true
                }
            }
            // RecentRoles remains empty until actual role-login history is recorded.
        };
    }

    public SelectZoneResponse SelectZone(ulong accountId, uint zoneId) => SelectZoneWithRuntime(accountId, zoneId).Response;

    internal (ZoneRuntime? Zone, SelectZoneResponse Response) SelectZoneWithRuntime(ulong accountId, uint zoneId)
    {
        if (TryResolveZoneRegistry() is { } registry)
            return registry.SelectZone(accountId, zoneId);
        if (zoneId != 1)
            throw new CommandRejectedException(ResultCode.InvalidZone, "Only local zone 1 exists.");
        var response = store.Commit(data =>
        {
            var account = RequireAccount(data, accountId);
            if (account.World is null) return new SelectZoneResponse { HasRole = false };
            var (profile, ready) = ReadSavedRoleHeader(account);
            ObserveWorldInteractionOnAccount(account, ready.ServerTimeMs, clock.GetUtcNow());
            return new SelectZoneResponse { HasRole = true, Role = profile.Baseline.Role };
        });
        return (null, response);
    }

    public GetZoneInfoResponse GetZoneInfo(uint zoneId)
    {
        if (TryResolveZoneRegistry() is { } registry)
            return registry.GetZoneInfo(zoneId);
        if (zoneId != 1)
            throw new CommandRejectedException(ResultCode.InvalidZone, "Only local zone 1 exists.");
        return new GetZoneInfoResponse { ZoneId = 1, Name = "本地区" };
    }

    public DLHH.Protocol.Community.V1.GetPublicPlayerFormationResponse GetPublicPlayerFormation(
        ulong callerRoleAccountId,
        DLHH.Protocol.Community.V1.GetPublicPlayerFormationRequest request)
    {
        if (TryResolveZoneRegistry() is { } registry)
            return registry.GetPublicPlayerFormation(ZoneId, callerRoleAccountId, request);
        if (!request.TargetRobot && !(request.TargetRank != 0 && (request.TargetZoneId == 0 || request.TargetZoneId == ZoneId)))
        {
            if (request.TargetPlayerId == 0)
                throw new CommandRejectedException(ResultCode.BadPayload, "查看玩家阵容必须提供目标角色标识。");

            uint targetZoneId;
            ulong targetRoleAccountId;
            if (request.TargetZoneId != 0)
            {
                targetZoneId = request.TargetZoneId;
                if ((request.TargetPlayerId >> 32) == 0)
                {
                    targetRoleAccountId = CrossRoleKey.Encode(targetZoneId, request.TargetPlayerId);
                }
                else
                {
                    if (!CrossRoleKey.TryDecode(request.TargetPlayerId, out var decodedZone, out _, out targetRoleAccountId) || decodedZone != targetZoneId)
                        throw new CommandRejectedException(ResultCode.BadPayload, "目标角色区服与 CrossRoleKey 不一致。");
                }
            }
            else
            {
                if (!CrossRoleKey.TryDecode(request.TargetPlayerId, out targetZoneId, out _, out targetRoleAccountId))
                    throw new CommandRejectedException(ResultCode.BadPayload, "无效的跨服角色标识。");
            }

            if (targetZoneId != ZoneId)
                throw new CommandRejectedException(ResultCode.InvalidZone, $"目标角色所属区服 {targetZoneId} 不存在。");

            var (targetData, equipmentKeys) = store.ReadBusinessBattleHistory(targetRoleAccountId);
            var player = Arena.InspectPublicPlayer(
                targetData,
                targetRoleAccountId,
                ZoneId,
                GetZoneInfo(ZoneId).Name,
                request.TargetRank,
                clock.GetUtcNow(),
                equipmentKeys);
            return new DLHH.Protocol.Community.V1.GetPublicPlayerFormationResponse { Player = player };
        }
        return Arena.Formation(callerRoleAccountId, request);
    }

    public CreateRoleResponse CreateRole(ulong accountId, CreateRoleRequest request)
    {
        if (request.CreationId.Length != 16)
            throw new CommandRejectedException(ResultCode.BadPayload, "Creation ID must contain exactly 16 bytes.");
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new CommandRejectedException(ResultCode.InvalidRoleName, "Role name must not be blank.");
        ValidateSex(request.Sex);
        var requestHash = SHA256.HashData(request.ToByteArray());
        return store.Commit(data =>
        {
            var account = RequireAccount(data, accountId);
            if (account.CreationId is not null)
            {
                if (!CryptographicOperations.FixedTimeEquals(account.CreationId, request.CreationId.Span))
                    throw new CommandRejectedException(ResultCode.RoleAlreadyExists, "This account already has a role.");
                if (!CryptographicOperations.FixedTimeEquals(requestHash, Convert.FromHexString(account.CreationRequestHash!)))
                    throw new CommandRejectedException(ResultCode.RequestConflict, "Creation ID was already committed with different role parameters.");
                return new CreateRoleResponse { Role = ReadSavedWorld(account).Profile.Baseline.Role };
            }

            BeastMigration.RequireCurrent(data);
            SoulBoneRobService.RequireCurrent(data);
            MidasService.RequireCurrent(data);
            SixBoxDependencyService.RequireCurrent(data);
            ForbiddenService.RequireCurrent(data);
            var creationAt = clock.GetUtcNow();
            var initial = WorldInitializer.Create(accountId, request.Name, request.Sex, creationAt);
            if (data.GodKing is not null) initial.World.Wallet.Baseline.Currencies.Add(new DLHH.Protocol.Wallet.V1.CurrencyBalance { CurrencyId = 93 });
            if (data.GuildEconomy is not null) initial.World.Wallet.Baseline.Currencies.Add(new DLHH.Protocol.Wallet.V1.CurrencyBalance { CurrencyId = 57 });
            if(data.SeaTrialRuleVersion==SeaTrialCatalog.Version)
                SeaTrialService.Initialize(account,initial.World,new SeaTrialCatalog(catalogRoot,new DungeonEnemyCatalog(catalogRoot)),creationAt);
            foreach(var id in SixBoxDependencyCatalog.ResourceWalletIds)initial.World.Wallet.Baseline.Currencies.Add(new DLHH.Protocol.Wallet.V1.CurrencyBalance{CurrencyId=id});
            SoulBoneRobService.InitializeAchievements(initial.World);
            ResourceRecovery.Initialize(initial.World, creationAt);
            LevelGifts.RefreshHome(initial.World, 0);
            WeekTarget.RefreshHome(account, initial.World, creationAt);
            SignIn.RefreshHome(initial.World, null, creationAt);
            PremiumRouletteService.RefreshHome(data, initial.World, creationAt);
            SausageFeastService.RefreshHome(data, initial.World, creationAt);
            FestivalActivityService.RefreshHome(data, initial.World, creationAt);
            NightMarketService.RefreshHome(data, initial.World, creationAt);
            PrivilegeInvestmentService.RefreshHome(data, initial.World, creationAt, PrivilegeInvestments.Config);
            OpeningFundService.RefreshHome(data, initial.World, creationAt);
            LuckyDrawService.RefreshHome(data, initial.World, creationAt);
            LuckyCarnivalService.RefreshHome(data, initial.World, creationAt);
            FunAnswerService.RefreshHome(data, initial.World, creationAt);
            ShrekAcademyService.RefreshHome(data, accountId, initial.World, creationAt);
            SixBoxDependencyService.RefreshHome(initial.World);
            RecruitService.Settle(initial.World.Shop.Baseline, creationAt);
            if(data.FormationReceiptAudit?.RecruitU06 is not null)RecruitU06Service.Initialize(account,initial.World,creationAt);
            _growth.ApplyFormation(initial.World, initial.PartnerState, null);
            account.World = initial.World.ToByteArray();
            account.OperatorMailRoleCreatedAtMs = creationAt.ToUnixTimeMilliseconds();
            account.PartnerState = initial.PartnerState.ToByteArray();
            TitleService.InitializeNewRole(data,account);
            MineStorage.InitializeNewRole(data,account,creationAt);
            TitleAcquisitionService.InitializeNewRole(data,account);
            account.BeastDay = BeastService.NewDay(creationAt);
            account.SoulBoneRob = SoulBoneRobService.NewAccount();
            account.Midas = MidasService.NewProgress();
            account.Dependencies=SixBoxDependencyService.NewProgress(creationAt);
            account.Forbidden=ForbiddenService.NewUnopenedAccount();
            if(data.FriendEnergy is not null)account.FriendEnergyRuleVersion=FriendEnergyMigration.Version;
            if(data.GuildEconomy is not null)account.GuildEconomyRuleVersion=GuildService.EconomyVersion;
            if(data.GuildBossRewards is not null)account.GuildBossRewardRuleVersion=GuildBossRewardService.Version;
            if(data.GuildBoss is not null)account.GuildBossRuleVersion=GuildBossService.Version;
            if(data.GuildWar is not null)account.GuildWarRuleVersion=GuildWarService.Version;
            if(data.GroupDup is not null)account.GroupDupRuleVersion=GroupDupCatalog.Version;
            if(data.GroupDupMatch is not null)account.GroupDupMatchRuleVersion=GroupDupService.MatchVersion;
            if(data.GroupDupWeekMail is not null)account.GroupDupWeekMailRuleVersion=GroupDupWeekMailService.Version;
            if(data.GroupDupPurchaseActivation is not null)account.GroupDupPurchaseRuleVersion=GroupDupService.PurchaseVersion;
            if(data.GroupDupTitleActivation is not null)account.GroupDupTitleRuleVersion=GroupDupTitleService.Version;
            if(data.DragonLegend is not null)account.DragonLegendRuleVersion=DragonLegendService.Version;
            if(data.DragonLegendPurchaseActivation is not null)account.DragonLegendPurchaseRuleVersion=DragonLegendService.PurchaseVersion;
            if(data.DragonLegendShopActivation is not null)account.DragonLegendShopRuleVersion=DragonLegendService.ShopVersion;
            if(data.DragonLegendWeekMail is not null)account.DragonLegendWeekMailRuleVersion=DragonLegendWeekMailService.Version;
            if(data.DragonLegendTitleActivation is not null)account.DragonLegendTitleRuleVersion=DragonLegendService.TitleVersion;
            if(data.DragonLegendTeamP2bActivation is not null)account.DragonLegendTeamP2bRuleVersion=DragonLegendService.TeamP2bVersion;
            if(data.WorldBossGuild is not null)account.WorldBossGuildRuleVersion=WorldBossGuildService.Version;
            if(data.GuildDungeonReset is not null)account.GuildDungeonResetRuleVersion=GuildDungeonResetService.Version;
            if(data.GuildDungeonTreasure is not null)account.GuildDungeonTreasureRuleVersion=GuildDungeonTreasureService.Version;
            if(data.GuildDungeonChapterRewards is not null)account.GuildDungeonChapterRewardRuleVersion=GuildDungeonChapterRewardService.Version;
            if(data.GuildTimedShop is not null)account.GuildTimedShopRuleVersion=GuildTimedShopService.Version;
            if(data.GuildDungeon is not null)account.GuildDungeonRuleVersion=GuildDungeonService.Version;
            if(data.ForbiddenDailyActivation is not null)account.ForbiddenDailyRuleVersion=ForbiddenDailyMigration.Version;
            if(data.GuildResearch is not null)
            {
                account.GuildResearchRuleVersion=GuildResearchService.Version;
                account.World=GuildResearchEffects.Bind(EnterWorldResponse.Parser.ParseFrom(account.World),GuildResearchEffects.Capture(data,account.AccountId)).ToByteArray();
            }
            ObserveWorldInteraction(account, initial.World, creationAt);
            account.CreationId = request.CreationId.ToByteArray();
            account.CreationRequestHash = Convert.ToHexString(requestHash);
            WonderlandCheckpointService.InitializeNewRole(data, account, request, creationAt);
            SevenDayRebateService.InitializeNewRole(data, account, request, creationAt);
            ZeroPurchaseService.InitializeNewRole(data, account, request, creationAt);
            SourceMineService.InitializeNewRole(data, account, request, creationAt);
            TemporaryVipService.InitializeNewRole(data, account, request, creationAt);
            if (data.FormationReceiptAudit is not null) FormationReceiptPolicy.Validate(data);
            if (data.Guilds is not null) GuildService.InitializeNewRole(data, account);
            if(data.PublicationState is not null)SoulCore.Initialize(data,account,creationAt,new("NewRole",null,null,request.ToByteArray()));
            return new CreateRoleResponse { Role = initial.World.Profile.Baseline.Role };
        });
    }

    public RandomRoleNameResponse RandomName(RoleSex sex)
    {
        ValidateSex(sex);
        var prefix = sex == RoleSex.Male ? "本地男" : "本地女";
        return new RandomRoleNameResponse { Name = prefix + RandomNumberGenerator.GetInt32(10_000_000, 100_000_000) };
    }

    public EnterWorldResponse ReadWorld(ulong accountId, bool forSync = false) => ReadWorldCore(accountId, forSync, prepareCheckpoint: false);

    internal EnterWorldResponse ReadHeartbeatWorld(ulong accountId) => ReadWorldCore(accountId, forSync: false, prepareCheckpoint: true);

    private EnterWorldResponse ReadWorldCore(ulong accountId, bool forSync, bool prepareCheckpoint) => store.CommitWorldRead(accountId, (data, equipmentKeys) =>
    {
        var now=clock.GetUtcNow();
        ZeroPurchaseService.SettleDue(data, now, accountId);
        SourceMineService.SettleDue(data, now);
        FieldFightService.SettleDue(data, now);
        DragonLegendWeekMailService.SettleDue(data, now);
        GroupDupWeekMailService.SettleDue(data, now);
        HorseRacingService.SettleDue(data, now);
        TianMaRacingService.SettleDue(data, now);
        FunAnswerService.SettleDue(data, now);
        Guilds.SettleDue(data, now);
        GuildBossRewardService.SettleDue(data,now,catalogRoot);
        if(data.FormationReceiptAudit?.Mine is not null)Mine.SettleDueInTransaction(data, now, currentClock: true);
        BeastService.SettleRankings(data, now, _beasts, currentClock: true);
        if(data.WorldBosses is not null)WorldBossService.SettleDue(data,now,_worldBossCatalog.Value);
        Arena.SettleDue(data, now);
        var account = RequireAccount(data, accountId);
        var world = ReadSavedWorld(account);
        store.ValidateDraftPaidSoulToolHistory(data, account, world);
        TitleService.RefreshWorld(data,account,world,now);
        if(data.FormationReceiptAudit?.Mine is not null)Mine.RefreshWorld(data, account, world, now, currentClock: true);
        ResourceRecovery.SettleCurrent(world, now);
        MemoryDungeonCatalog.SettleAttempts(world,now);
        LevelGifts.RefreshHome(world, account.LevelGiftClaimedMask ?? 0);
        WeekTarget.RefreshHome(account, world, now);
        SignIn.RefreshHome(world, account.SignInState, now);
        PremiumRouletteService.RefreshHome(data, world, now);
        SausageFeastService.RefreshHome(data, world, now);
        FestivalActivityService.RefreshHome(data, world, now);
        NightMarketService.RefreshHome(data, world, now);
        PrivilegeInvestmentService.RefreshHome(data, world, now, PrivilegeInvestments.Config);
        OpeningFundService.RefreshHome(data, world, now);
        ZeroPurchaseService.RefreshHome(data, world, now);
        LuckyDrawService.RefreshHome(data, world, now);
        LuckyCarnivalService.RefreshHome(data, world, now);
        SourceMineService.RefreshHome(data, world, now);
        SevenDayRebateService.RefreshHome(data, world, now);
        HorseRacingService.RefreshHome(data, world, now);
        FunAnswerService.RefreshHome(data, world, now);
        ShrekAcademyService.RefreshHome(data, accountId, world, now);
        VoucherCampaigns.RefreshHome(data, account, world, now);
        F25HomeVoucherOffers.RefreshHome(data, world, now);
        if (data.DependencyRuleVersion == SixBoxDependencyCatalog.Version)
            SixBoxDependencyService.RefreshHome(world);
        RecruitService.Settle(world.Shop.Baseline, now);
        RecruitU06Service.SettleCurrent(account, world, now);
        InventoryRewards.ValidateEquipment(account, world);
        foreach (var item in world.Equipment.SelectMany(block => block.BaselineChunk.Equipment)) _growth.Equipment.Validate(item);
        EquipmentService.ValidatePaidHistoryWithCommittedKeys(data, account, world, _growth.Equipment, equipmentKeys);
        var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState);
        var partnersById = partners.States.ToDictionary(state => state.HeroInstanceId);
        foreach (var hero in world.Heroes.SelectMany(block => block.BaselineChunk.Heroes))
        {
            var state = partnersById[hero.HeroInstanceId];
            _growth.Partners.ValidateBreakthrough(hero, world.Profile.Baseline.Role.Level);
            if (PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId))
            {
                _growth.Partners.Validate(hero, world.Profile.Baseline.Role.Level, state);
                _growth.Cultivation.Validate(state, hero);
                _growth.ValidateMaterialProjection(hero, state);
            }
            _growth.Training.Validate(hero, state);
            _growth.Promotion.Validate(hero, world.Profile.Baseline.Role.Level);
        }
        TrainingService.ValidateInvestments(account, world, partners, _growth.Training);
        PromotionService.ValidateInvestments(account, world, _growth.Promotion);
        HiddenWeaponService.ValidateState(account, world, _growth.HiddenWeapons);
        
        world = GuildResearchEffects.RefreshSavedWorld(account, world, GuildResearchEffects.Capture(data, accountId));
        _growth.ApplyFormation(world, partners, HeartMethodService.Context(account, now));
        var destinyDay = HeroDestinyService.BusinessDay(now);
        foreach (var hero in world.Heroes.SelectMany(block => block.BaselineChunk.Heroes))
            HeroDestinyService.SettleDay(hero, destinyDay);
        ObserveWorldInteraction(account, world, now);
        if (data.Forbidden is not null) world.Social = Friends.Project(data, accountId, world);
        if (data.Guilds is not null) world.Guild.Snapshot = Guilds.Entry(data, accountId);
        account.World = world.ToByteArray();
        // Stamp wire-only divinity extended baseline (failed attempts & overflow XP) without altering persisted bytes.
        world.Divinity.Baseline = DivinityWireProtocol.StampBaseline(world.Divinity.Baseline,
            account.DivinityFailedAttempts, account.DivinityAvailableExperience);
        // Stamp wire-only rank mail sources on the returned projection without altering persisted bytes.
        MailboxProjection.StampSources(data, accountId, world.Mailbox);
        // Publication identity exists only after the explicit paired-save migration.
        if (forSync && data.PublicationState is not null)
            MinePublicationProtocol.StampWorldSync(world, data.FormationReceiptAudit?.Mine is not null, WorldPublicationPolicy.ForAccount(data,accountId), now);
        return world;
    }, prepareCheckpoint);

    private static void ObserveWorldInteraction(AccountRecord account, EnterWorldResponse world, DateTimeOffset now) =>
        ObserveWorldInteractionOnAccount(account, world.Ready.ServerTimeMs, now);

    internal static void ObserveWorldInteractionOnAccount(AccountRecord account, ulong readyAtMs, DateTimeOffset now)
    {
        var at = checked((ulong)now.ToUnixTimeMilliseconds());
        if (at == 0)
            throw new InvalidDataException("Authenticated world interaction requires a positive UTC timestamp.");
        var durable = Math.Max(readyAtMs, account.ObservedWorldInteractionAtMs.GetValueOrDefault());
        DurableClockBehindException.ThrowIfBehind($"World interaction for role {account.AccountId}", checked((long)at), checked((long)durable));
        account.ObservedWorldInteractionAtMs = at;
    }

    public GetPartnerDevelopmentStateResponse ReadPartnerState(ulong accountId) => store.ReadActivityProjection(data =>
    {
        var account = RequireAccount(data, accountId);
        if (account.World is null)
            throw new CommandRejectedException(ResultCode.RoleRequired, "The account has not created a role.");
        return GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState!);
    });

    public static IReadOnlyList<EnterWorldChunk> CoreChunks(EnterWorldResponse world)
    {
        var chunks = new List<EnterWorldChunk>
        {
            new() { Profile = world.Profile }, new() { Inventory = world.Inventory }, new() { Wallet = world.Wallet }
        };
        chunks.AddRange(world.Heroes.Select(hero => new EnterWorldChunk { Hero = hero }));
        chunks.Add(new EnterWorldChunk { Formation = world.Formation });
        chunks.Add(new EnterWorldChunk { Title = world.Title });
        chunks.Add(new EnterWorldChunk { Ready = world.Ready });
        return chunks;
    }

    public static IReadOnlyList<EnterWorldChunk> OptionalChunks(EnterWorldResponse world)
    {
        var chunks = new List<EnterWorldChunk>();
        chunks.AddRange(world.Equipment.Select(equipment => new EnterWorldChunk { Equipment = equipment }));
        chunks.AddRange(world.Heroes.Select(hero => new EnterWorldChunk { Hero = hero }));
        chunks.Add(new EnterWorldChunk { Formation = world.Formation });
        chunks.Add(new EnterWorldChunk { Divinity = world.Divinity });
        chunks.Add(new EnterWorldChunk { Home = world.Home });
        chunks.AddRange(world.HiddenWeapons.Select(weapon => new EnterWorldChunk { HiddenWeapon = weapon }));
        chunks.AddRange(world.SoulTools.Select(tool => new EnterWorldChunk { SoulTool = tool }));
        chunks.AddRange(world.DivineWings.Select(wing => new EnterWorldChunk { DivineWing = wing }));
        chunks.Add(new EnterWorldChunk { Dress = world.Dress });
        chunks.AddRange(world.StageProgress.Select(stage => new EnterWorldChunk { StageProgress = stage }));
        chunks.AddRange(world.SoulBones.Select(bone => new EnterWorldChunk { SoulBone = bone }));
        chunks.AddRange(world.SoulWeapons.Select(weapon => new EnterWorldChunk { SoulWeapon = weapon }));
        chunks.Add(new EnterWorldChunk { Shop = world.Shop });
        chunks.Add(new EnterWorldChunk { Mine = world.Mine });
        chunks.Add(new EnterWorldChunk { ForbiddenLand = world.ForbiddenLand });
        foreach (var mailChunk in LocalEdition.PlayerActions.MailboxWire.ChunkMailbox(world.Mailbox))
            chunks.Add(new EnterWorldChunk { Mailbox = mailChunk });
        chunks.Add(new EnterWorldChunk { Social = world.Social });
        chunks.Add(new EnterWorldChunk { Guild = world.Guild });
        chunks.Add(new EnterWorldChunk { Ready = world.Ready });
        return chunks;
    }

    internal static AccountRecord RequireAccount(SaveData data, ulong accountId)
    {
        if (accountId == 0)
            throw new CommandRejectedException(ResultCode.AuthenticationRequired, "World operations require an authenticated account.");
        return data.Accounts.SingleOrDefault(account => account.AccountId == accountId)
            ?? throw new CommandRejectedException(ResultCode.InvalidCredentials, "World account is absent from the save.");
    }

    internal static EnterWorldResponse ReadSavedWorld(AccountRecord account)
    {
        if (account.World is null)
            throw new CommandRejectedException(ResultCode.RoleRequired, "The account has not created a role.");
        var world = EnterWorldResponse.Parser.ParseFrom(account.World);
        if (world.Profile?.Baseline?.Role?.PlayerId != account.AccountId || world.Ready is null)
            throw new InvalidDataException($"Saved world for account {account.AccountId} has invalid role identity or lacks its Ready barrier.");
        return world;
    }

    // Use only on already-validated saved bytes. Copy complete wire fields so generated merge semantics are unchanged.
    internal static EnterWorldResponse ReadSavedWorldDomains(byte[] wire, ReadOnlySpan<int> fields)
    {
        using var input = new CodedInputStream(wire);
        using var selected = new MemoryStream();
        while (true)
        {
            int start = checked((int)input.Position);
            uint tag = input.ReadTag();
            if (tag == 0) break;
            input.SkipLastField();
            if (fields.Contains((int)(tag >> 3)))
                selected.Write(wire.AsSpan(start, checked((int)input.Position) - start));
        }
        return EnterWorldResponse.Parser.ParseFrom(selected.GetBuffer().AsSpan(0, checked((int)selected.Length)));
    }

    internal static (ProfileDomainBlock Profile, WorldReadyBarrier Ready) ReadSavedRoleHeader(AccountRecord account)
    {
        if (account.World is null)
            throw new CommandRejectedException(ResultCode.RoleRequired, "The account has not created a role.");
        using var input = new CodedInputStream(account.World);
        ProfileDomainBlock? profile = null;
        WorldReadyBarrier? ready = null;
        var profileTag = WireFormat.MakeTag(EnterWorldResponse.ProfileFieldNumber, WireFormat.WireType.LengthDelimited);
        var readyTag = WireFormat.MakeTag(EnterWorldResponse.ReadyFieldNumber, WireFormat.WireType.LengthDelimited);
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if (tag == profileTag) input.ReadMessage(profile ??= new());
            else if (tag == readyTag) input.ReadMessage(ready ??= new());
            else input.SkipLastField();
        }
        if (profile?.Baseline?.Role?.PlayerId != account.AccountId || ready is null)
            throw new InvalidDataException($"Saved world for account {account.AccountId} has invalid role identity or lacks its Ready barrier.");
        return (profile, ready);
    }

    internal static (string MailboxSha256, string FragmentsSha256) MailboxSyncStamp(EnterWorldResponse world)
    {
        var mailboxSha = FormationReceiptPolicy.Hash(world.Mailbox.ToByteArray());
        using var fragStream = new MemoryStream();
        using (var writer = new BinaryWriter(fragStream))
        {
            foreach (var item in world.Inventory.Baseline.Items.Where(i => i.ItemId is >= 48001 and <= 48108 && i.Quantity > 0).OrderBy(i => i.ItemId))
            {
                writer.Write(item.ItemId);
                writer.Write(item.Quantity);
            }
        }
        return (mailboxSha, FormationReceiptPolicy.Hash(fragStream.ToArray()));
    }

    internal (string MailboxSha256, string FragmentsSha256) CurrentMailboxSyncStamp(ulong accountId) =>
        store.ReadActivityProjection(data =>
        {
            var world = ReadMailboxWorld(RequireAccount(data, accountId));
            SocialMailService.HideExpired(world.Mailbox, clock);
            MailboxProjection.StampSources(data, accountId, world.Mailbox);
            return MailboxSyncStamp(world);
        });

    internal sealed record MailboxPollPoint(object Version, ulong ObservedAtMs, ulong NextExpiryMs,
        (string MailboxSha256, string FragmentsSha256) Stamp);

    internal (byte[]? PushPayload, MailboxPollPoint Scope) ObserveMailboxChange(
        ulong accountId, (string MailboxSha256, string FragmentsSha256)? lastStamp, MailboxPollPoint? previous)
    {
        var (payloads, scope) = ObserveMailboxChangeChunks(accountId, lastStamp, previous, snapshotId: 0, maxChunkBytes: int.MaxValue);
        return (payloads is { Length: > 0 } ? payloads[0] : null, scope);
    }

    internal (byte[][]? PushPayloads, MailboxPollPoint Scope) ObserveMailboxChangeChunks(
        ulong accountId,
        (string MailboxSha256, string FragmentsSha256)? lastStamp,
        MailboxPollPoint? previous,
        ulong snapshotId,
        int maxChunkBytes = LocalEdition.PlayerActions.MailboxWire.DefaultMaxChunkBytes) =>
        store.ReadActivityProjectionWithVersion((data, version) =>
        {
            var now = checked((ulong)clock.GetUtcNow().ToUnixTimeMilliseconds());
            if (previous is not null && ReferenceEquals(previous.Version, version) && previous.Stamp == lastStamp &&
                now >= previous.ObservedAtMs && now <= previous.NextExpiryMs)
                return ((byte[][]?)null, previous);

            var world = ReadMailboxWorld(RequireAccount(data, accountId));
            SocialMailService.HideExpired(world.Mailbox, now);
            MailboxProjection.StampSources(data, accountId, world.Mailbox);
            var current = MailboxSyncStamp(world);
            var next = world.Mailbox.Baseline.Mails.Where(mail => mail.ExpiresAtMs >= now)
                .Select(mail => mail.ExpiresAtMs).DefaultIfEmpty(ulong.MaxValue).Min();
            var scope = new MailboxPollPoint(version, now, next, current);
            if (lastStamp is null || current.MailboxSha256 == lastStamp.Value.MailboxSha256)
                return ((byte[][]?)null, scope);

            DLHH.Protocol.Inventory.V1.ItemStack[]? stacks = null;
            if (data.SoulBoneRob?.PvpActivation is not null && current.FragmentsSha256 != lastStamp.Value.FragmentsSha256)
            {
                var quantities = world.Inventory.Baseline.Items.ToDictionary(x => x.ItemId, x => x.Quantity);
                stacks = Enumerable.Range(48001, 48108 - 48001 + 1)
                    .Select(id => new DLHH.Protocol.Inventory.V1.ItemStack { ItemId = (uint)id, Quantity = quantities.GetValueOrDefault((uint)id) })
                    .ToArray();
            }
            return (MailboxProjection.EncodePushChunks(world.Mailbox, snapshotId, stacks, maxChunkBytes), scope);
        });

    private static EnterWorldResponse ReadMailboxWorld(AccountRecord account)
    {
        if (account.World is null)
            throw new CommandRejectedException(ResultCode.RoleRequired, "The account has not created a role.");
        var world = ReadSavedWorldDomains(account.World, [EnterWorldResponse.ProfileFieldNumber,
            EnterWorldResponse.ReadyFieldNumber, EnterWorldResponse.MailboxFieldNumber, EnterWorldResponse.InventoryFieldNumber]);
        if (world.Profile?.Baseline?.Role?.PlayerId != account.AccountId || world.Ready is null)
            throw new InvalidDataException($"Saved world for account {account.AccountId} has invalid role identity or lacks its Ready barrier.");
        return world;
    }

    private static void ValidateSex(RoleSex sex)
    {
        if (sex is not RoleSex.Male and not RoleSex.Female)
            throw new CommandRejectedException(ResultCode.BadPayload, "Role sex must be Male or Female.");
    }
}
