using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Dungeon.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Stage.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class DungeonService
{
    private readonly LocalStore _store;
    private readonly TimeProvider _clock;
    private readonly DungeonCatalog _catalog;
    private readonly HeroGrowth _growth;
    private readonly DungeonEnemyCatalog _enemies;
    private readonly Func<int, int> _draw;
    private readonly Func<int, int> _dropDraw;
    private readonly Func<int, int> _beastDraw;
    private readonly Func<int, int> _luckyDrawDropDraw;
    public BeastService Beasts { get; }
    private FieldFightService? _fieldFight;
    public FieldFightService FieldFight => LazyInitializer.EnsureInitialized(ref _fieldFight, () =>
    {
        var svc = new FieldFightService(_store, _clock, this, _draw);
        if (_zoneRegistry is not null) svc.BindZoneRegistry(_zoneRegistry, _zoneId);
        return svc;
    });
    private WonderlandCheckpointService? _wonderlandCheckpoints;
    public WonderlandCheckpointService WonderlandCheckpoints => LazyInitializer.EnsureInitialized(ref _wonderlandCheckpoints,
        () => new WonderlandCheckpointService(_store, _clock, _catalog.CatalogRoot, this, _draw));
    private DragonLegendService? _dragonLegend;
    public DragonLegendService DragonLegend => LazyInitializer.EnsureInitialized(ref _dragonLegend, () =>
    {
        var svc = new DragonLegendService(_store, _clock, _catalog.CatalogRoot, this, _draw);
        if (_zoneRegistry is not null) svc.BindZoneRegistry(_zoneRegistry, _zoneId);
        return svc;
    });
    private GroupDupService? _groupDup;
    public GroupDupService GroupDup => LazyInitializer.EnsureInitialized(ref _groupDup, () =>
    {
        var svc = new GroupDupService(_store, _clock, _catalog.CatalogRoot, _enemies, this, _draw);
        if (_zoneRegistry is not null) svc.BindZoneRegistry(_zoneRegistry, _zoneId);
        return svc;
    });
    private ZoneRegistry? _zoneRegistry;
    private uint _zoneId = 1u;
    // Bound at host startup for zone 1 when the cross save is active; background settlement reads it.
    internal ZoneRegistry? BoundZoneRegistry => _zoneRegistry;
    internal Func<int, int> BattleDraw => _draw;
    internal DungeonEnemyCatalog EnemyCatalog => _enemies;
    internal void BindZoneRegistry(ZoneRegistry registry, uint zoneId)
    {
        _zoneRegistry = registry;
        _zoneId = zoneId;
        _fieldFight?.BindZoneRegistry(registry, zoneId);
        _dragonLegend?.BindZoneRegistry(registry, zoneId);
        _groupDup?.BindZoneRegistry(registry, zoneId);
    }
    private GuildWarService? _guildWar;
    public GuildWarService GuildWar => LazyInitializer.EnsureInitialized(ref _guildWar, () => new GuildWarService(_store,_clock,_catalog.CatalogRoot,this,_draw));
    private GuildBossService? _guildBoss;
    public GuildBossService GuildBoss => LazyInitializer.EnsureInitialized(ref _guildBoss, () => new GuildBossService(_store,_clock,_catalog.CatalogRoot,this,_draw));
    private GuildDungeonService? _guildDungeon;
    public GuildDungeonService GuildDungeon => LazyInitializer.EnsureInitialized(ref _guildDungeon, () => new GuildDungeonService(_store,_clock,_catalog.CatalogRoot,this,_draw));
    private WorldBossService? _worldBosses;
    public WorldBossService WorldBosses => LazyInitializer.EnsureInitialized(ref _worldBosses, () => new WorldBossService(_store,_clock,_catalog.CatalogRoot,this,Beasts,_draw));
    private SeaTrialService? _trials;
    public SeaTrialService Trials=>LazyInitializer.EnsureInitialized(ref _trials,()=>new SeaTrialService(_store,_clock,_catalog,_growth,this,_draw));
    private DailyDungeonService? _dailyDungeons;
    internal DailyDungeonService DailyDungeons => LazyInitializer.EnsureInitialized(ref _dailyDungeons,
        () => new DailyDungeonService(_store, _clock, _catalog, this, _draw));
    public void ValidateDailyDungeonSourceReceipts(SaveData data) => DailyDungeons.ValidateSourceReceipts(data);
    private readonly uint[] _itemIds;

    public DungeonService(LocalStore store, TimeProvider clock, DungeonCatalog catalog, string itemCatalogPath, HeroGrowth growth)
        : this(store, clock, catalog, itemCatalogPath, growth, RandomNumberGenerator.GetInt32) { }

    internal DungeonService(LocalStore store, TimeProvider clock, DungeonCatalog catalog, string itemCatalogPath,
        HeroGrowth growth, ForbiddenService forbidden)
        : this(store, clock, catalog, itemCatalogPath, growth)
    {
        // Program already validates worlds.Forbidden; reuse its immutable catalogs, not a second loader.
        _privilegePlanForbidden = new(() => forbidden);
    }

    public DungeonService(LocalStore store, TimeProvider clock, DungeonCatalog catalog, string itemCatalogPath,
        HeroGrowth growth, Func<int, int> draw, Func<int, int>? dropDraw = null, Func<int, int>? beastDraw = null, Func<int, int>? luckyDrawDropDraw = null, Func<int,int>? foeDraw = null)
    {
        _store = store; _clock = clock; _catalog = catalog; _growth = growth; _draw = draw;
        _privilegePlanForbidden = new(() => new ForbiddenService(store, clock, catalog.CatalogRoot));
        _foes = new(() => LoadFoes(catalog.CatalogRoot));
        _foeDraw = foeDraw ?? RandomNumberGenerator.GetInt32;
        _dropDraw = dropDraw ?? RandomNumberGenerator.GetInt32;
        _beastDraw = beastDraw ?? RandomNumberGenerator.GetInt32;
        _luckyDrawDropDraw = luckyDrawDropDraw ?? RandomNumberGenerator.GetInt32;
        Beasts = new BeastService(store, clock, catalog.CatalogRoot, growth, this, _beastDraw);
        Beasts.WorldBosses = () => WorldBosses;
        _enemies = catalog.Enemies;
        var items = File.ReadAllBytes(itemCatalogPath);
        if (Convert.ToHexString(SHA256.HashData(items)) != "B3781DFC29DACDE1F9D2429D7D8DE9301633D2CBE1E76221F3635B6FA22B1D88")
            throw new InvalidDataException("Dungeon inventory catalog does not match the verified APK.");
        _sweepStaminaItem = ClientItemCatalog.Parser.ParseFrom(items).Definitions.Single(row => row.DefinitionId == 40003).Clone();
        _itemIds = ClientItemCatalog.Parser.ParseFrom(items).Definitions.Select(item => item.DefinitionId)
            .Concat(new SixBoxDependencyCatalog(catalog.CatalogRoot).Definitions.Select(item=>item.DefinitionId))
            .Concat(new TitleSourceGiftCatalog(catalog.CatalogRoot).Definitions.Select(item=>item.DefinitionId)).Order().ToArray();
        foreach (var stage in catalog.NormalStages.Concat(catalog.Memory.Stages))
        foreach (var reward in stage.FirstWinRewards)
            if (reward.RewardType is not (4 or 51 or 52) || reward.RewardType == 4 && !_itemIds.Contains(reward.DefinitionId))
                throw new InvalidDataException($"Stage {stage.StageId} has an unimplemented first-win reward {reward.RewardType}/{reward.DefinitionId}.");
        foreach (var box in catalog.PlayableChapters.SelectMany(chapter => catalog.StarBoxesForChapter(chapter.ChapterId)))
        foreach (var reward in box.Rewards)
            if (reward.RewardType is not (4 or 52 or 58 or 95) || reward.RewardType == 4 && !_itemIds.Contains(reward.DefinitionId))
                throw new InvalidDataException($"Chapter {box.ChapterId} star-box tier {box.Tier} has an unsupported reward {reward.RewardType}/{reward.DefinitionId}.");
        foreach (var box in catalog.MapBoxes.Concat(catalog.Elite.MapBoxes).Concat(catalog.Memory.MapBoxes))
        foreach (var reward in box.Rewards)
            if (reward.RewardType is not (1 or 2 or 4 or 52) ||
                reward.RewardType == 1 && !growth.Partners.CanGrant(reward.DefinitionId) ||
                reward.RewardType == 2 && !catalog.Game.EquipmentDefinitions.Any(row => row.DefinitionId == reward.DefinitionId) ||
                reward.RewardType == 4 && !_itemIds.Contains(reward.DefinitionId))
                throw new InvalidDataException($"Stage {box.StageId} map box has an unsupported reward {reward.RewardType}/{reward.DefinitionId}.");
    }

    public ListDungeonStarRankingsResponse ReadStarRankings(ulong accountId, uint dungeonType)
    {
        if (dungeonType is not (1 or 2))
            throw new CommandRejectedException(ResultCode.BadPayload, "Star rankings require a normal or elite dungeon.");
        return _store.ReadActivityProjection(data =>
        {
            var rankedChapters = _catalog.PlayableChapters.Where(c => c.ChapterType == dungeonType)
                .Select(c => c.ChapterId).ToHashSet();
            var rows = new List<DungeonStarRankEntry>();
            var response = new ListDungeonStarRankingsResponse { DungeonType = dungeonType };
            foreach (var account in data.Accounts.Where(a => a.World is not null))
            {
                var world = WorldService.ReadSavedWorld(account);
                var role = world.Profile.Baseline.Role;
                var stars = world.StageProgress.SelectMany(block => block.BaselineChunk.Chapters)
                    .Where(chapter => rankedChapters.Contains(chapter.ChapterId))
                    .Aggregate(0u, (total, chapter) => checked(total + ChapterStars(chapter)));
                var row = new DungeonStarRankEntry { PlayerId = role.PlayerId, PlayerName = role.Name, Stars = stars };
                if (account.AccountId == accountId) response.Mine = row;
                if (stars > 0) rows.Add(row);
            }
            if (response.Mine is null)
                throw new CommandRejectedException(ResultCode.RoleRequired, "The account has not created a role.");
            foreach (var row in rows.OrderByDescending(row => row.Stars).ThenBy(row => row.PlayerId))
            {
                row.Rank = checked((uint)response.List.Count + 1);
                response.List.Add(row);
            }
            return response;
        });
    }

    public GetDungeonChapterViewResponse GetChapterView(ulong accountId, GetDungeonChapterViewRequest request)
    {
        if(SeaTrialService.IsChapter(request.ChapterId))return Trials.View(accountId,request);
        if (request.ChapterId == DailyDungeonCatalog.ChapterId) return DailyDungeons.View(accountId);
        RequireChapter(request.ChapterId);
        return _store.Commit(data =>
        {
            var (account, world) = ReadRole(data, accountId);
            if (_catalog.GetChapter(request.ChapterId).ChapterType == 4) _ = MemoryAttempts(world);
            _ = CurrentChapter(world, request.ChapterId);
            var boxes = _catalog.StarBoxesForChapter(request.ChapterId);
            var response = new GetDungeonChapterViewResponse
            {
                ChapterId = request.ChapterId,
                StageProgress = { world.StageProgress },
                Boxes = { boxes.Concat(_catalog.MapBoxesForChapter(request.ChapterId)).Select(box => box.Clone()) }
            };
            if (boxes.Count != 0) response.ChapterRewardRules.Add(new DungeonChapterRewardRules
                { ChapterId = request.ChapterId, StarThresholds = { boxes.Select(box => box.RequiredStars) } });
            var level = world.Profile.Baseline.Role.Level;
            var researchContext = GuildResearchEffects.Read(world);
            var titleContext = TitleEffects.Capture(account, world, DateTimeOffset.FromUnixTimeMilliseconds(checked((long)world.Ready.ServerTimeMs)));
            response.RewardPreviews.Add(_catalog.StagesForChapter(request.ChapterId).Select(stage => new DungeonStageRewardPreview
            {
                StageId = stage.StageId,
                Experience = titleContext is null ? checked((ulong)decimal.Floor(GuildResearchEffects.Experience(researchContext,
                    checked((ulong)level * 10 * (stage.StaminaCost / 5)), stage.StageType))) :
                    TitleEffects.Economy(titleContext, stage.StageType, level, stage.StaminaCost, true, researchContext).Experience,
                SoulCoins = checked(((54uL * level + 325) / 10) * 10 * (stage.StaminaCost / 5))
            }));
            account.World = world.ToByteArray();
            return response;
        });
    }

    public MarkDungeonStoryViewedResponse MarkStoryViewed(ulong accountId, MarkDungeonStoryViewedRequest request)
    {
        RequireChapter(request.ChapterId);
        if (request.Kind is not (DungeonStoryKind.Intro or DungeonStoryKind.Outro))
            throw new CommandRejectedException(ResultCode.BadPayload, "Story kind must be Intro or Outro.");
        return _store.Commit(data =>
        {
            var (account, world) = ReadRole(data, accountId);
            var chapter = CurrentChapter(world, request.ChapterId);
            var replayed = request.Kind == DungeonStoryKind.Intro ? chapter.IntroViewed : chapter.OutroViewed;
            if (request.Kind == DungeonStoryKind.Intro) chapter.IntroViewed = true;
            else chapter.OutroViewed = true;
            account.World = world.ToByteArray();
            return new MarkDungeonStoryViewedResponse { ChapterProgress = chapter.Clone(), Replayed = replayed };
        });
    }

    public BattleResult StartBattle(ulong accountId, StartDungeonBattleRequest request)
    {
        if(SeaTrialService.IsStage(request.StageId))return Trials.Battle(accountId,request);
        if (DailyDungeonCatalog.IsStage(request.StageId)) return DailyDungeons.Start(accountId, request);
        if (request.OpId.Length != 16 || request.StageId == 0)
            throw new CommandRejectedException(ResultCode.BadPayload, "Battle requires a 16-byte operation ID and stage ID.");
        var key = $"{accountId}/{(uint)CommandId.StartDungeonBattle}/{Convert.ToHexString(request.OpId.Span)}";
        var requestHash = Convert.ToHexString(SHA256.HashData(request.ToByteArray()));
        return _store.CommitWithBattleEquipmentKeys(accountId,(data,equipmentKeys) =>
        {
            var (account, world) = ReadRole(data, accountId);
            var currentReceiptAuditDone = account.SoulCore is not null;
            if (currentReceiptAuditDone) FormationReceiptPolicy.RequireCurrent(data);
            if (data.Operations.TryGetValue(key, out var committed))
            {
                if (DailyDungeonService.IsReceipt(committed)) throw new CommandRejectedException(ResultCode.RequestConflict, "Battle operation ID was committed with different parameters.");
                GuildResearchEffects.ValidateEconomicOperation(key, committed, 33);
                ValidateCoreOperation(committed,33);
                ResourceMigration.ValidateOperationResources(committed);
                NormalDropCatalog.ValidateOperationSource(committed);
                EliteDungeonCatalog.ValidateOperationSource(committed, (ushort)CommandId.StartDungeonBattle);
                MemoryDungeonCatalog.ValidateOperationSource(committed, (ushort)CommandId.StartDungeonBattle);
                BeastDiscoveryEvidence.ValidateSource(committed, (ushort)CommandId.StartDungeonBattle, accountId, Beasts.Catalog);
                if (committed.RequestSha256 != requestHash)
                    throw new CommandRejectedException(ResultCode.RequestConflict, "Battle operation ID was committed with different parameters.");
                var saved = JsonSerializer.Deserialize<SavedDungeonBattle>(committed.Response)
                    ?? throw new InvalidDataException("Committed battle audit is null.");
                if (saved.DropRuleVersion != committed.DropRuleVersion)
                    throw new InvalidDataException("Committed battle is missing or has conflicting normal-drop source metadata.");
                var legacy101 = saved.RuleVersion is "personal-pve-101-v1" or "personal-pve-101-v2" or "personal-pve-101-v3";
                var banxia = saved.RuleVersion is DungeonEnemyCatalog.RuleVersion or EliteDungeonCatalog.Version or MemoryDungeonCatalog.Version;
                if (!legacy101 && !banxia)
                    throw new InvalidDataException($"Unsupported committed battle rule version: {saved.RuleVersion}.");
                if (saved.RuleVersion != "personal-pve-101-v1" && saved.AttributeDraws is null)
                    throw new InvalidDataException("Committed cultivated battle is missing its attribute draw audit.");
                var formationAudit = saved.RuleVersion == "personal-pve-101-v3" || banxia;
                if (formationAudit &&
                    (saved.Formation is null || saved.Actors is null || saved.RandomDraws is null || saved.Targets is null || saved.Effects is null ||
                     saved.FormationHeroes is null || saved.FormationCultivation is null))
                    throw new InvalidDataException("Committed formation battle is missing its roster or execution audit.");
                if (formationAudit) ValidateFormationAudit(saved);
                var replay = BattleResult.Parser.ParseFrom(saved.Response);
                var replayMutation = DungeonBattleCommit.Parser.ParseFrom(replay.StateOps);
                if (committed.DropRuleVersion is not null)
                {
                    var audit = ReadDropAudit(committed, request.StageId,
                        replay.Settlement.Completion == BattleCompletionReason.Victory, false);
                    FestivalActivityService.ValidateDungeonDropOperation(committed, key, (ushort)CommandId.StartDungeonBattle);
                    if (!replayMutation.Rewards.SequenceEqual(FestivalActivityService.CombineDungeonRewards(audit.NetRewards, committed.FestivalDrop, committed.LuckyDrawStageDrop)))
                        throw new InvalidDataException("Committed battle drop audit differs from its actual net reward summary.");
                }
                var replayChapter = 11001u;
                if (legacy101 && (request.StageId != 101 || replayMutation.ChapterId != 11001))
                    throw new InvalidDataException("Committed legacy101 battle has a different requested stage or stored chapter.");
                if (banxia)
                {
                    ValidateBanxiaAudit(saved, request.StageId, replay, replayMutation);
                    if(saved.RuleVersion == EliteDungeonCatalog.Version) _catalog.Elite.ValidateBattleActors(saved,request.StageId);
                    if(saved.RuleVersion == MemoryDungeonCatalog.Version) ValidateMemoryBattle(saved,replay,replayMutation,committed);
                    replayChapter = saved.ChapterId!.Value;
                }
                Reconcile(replayMutation, world, CurrentChapter(world, replayChapter));
                replayMutation.DiscoveredLargePveInvasionJson = ByteString.Empty;
                replayMutation.Replayed = true;
                replay.StateOps = replayMutation.ToByteString();
                account.World = world.ToByteArray();
                return replay;
            }
            var stage = RequireStage(request.StageId);
            RequireUnlocked(world, stage);
            var titleCapturedAt=DateTimeOffset.FromUnixTimeMilliseconds(checked((long)world.Ready.ServerTimeMs));
            var (hero, position, partners, players) = RequireSupportedFormation(world, account, data,account.Titles is null?null:titleCapturedAt,
                committedEquipmentKeys:equipmentKeys, currentReceiptAuditDone: currentReceiptAuditDone);
            var titleContext=TitleEffects.Capture(account,world,titleCapturedAt);
            var researchContext=GuildResearchEffects.Read(world);
            var startingLevel=world.Profile.Baseline.Role.Level;
            var chapter = CurrentChapter(world, stage.ChapterId);
            var progress = chapter.Checkpoints.SingleOrDefault(row => row.StageId == stage.StageId);
            var stamina = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 5);
            if (stamina.Balance < stage.StaminaCost)
                throw new CommandRejectedException(ResultCode.DungeonStaminaNotEnough, $"Stage {stage.StageId} requires {stage.StaminaCost} stamina.");
            if (stage.StageType == 4 ? MemoryAttempts(world).UsedCount >= 5 : progress is not null && progress.UsedCount >= stage.DailyLimit)
                throw new CommandRejectedException(ResultCode.DungeonDailyLimit, $"Stage {stage.StageId} daily challenge limit is reached.");
            DailyTaskService.EnsureDay(account, world, _clock.GetUtcNow());
            var profile = world.Profile.Baseline;
            var acquisitionRoleBefore=profile.Role.ToByteArray();
            var beforeHero = hero.ToByteArray();
            var beforeFormation = world.Formation.Baseline.Formations[0].ToByteArray();
            var assigned = world.Formation.Baseline.Formations[0].MainHeroInstanceIds
                .Concat(world.Formation.Baseline.Formations[0].ReinforcementHeroInstanceIds).Where(id => id != 0).ToHashSet();
            var formationHeroes = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes)
                .Where(value => assigned.Contains(value.HeroInstanceId)).OrderBy(value => value.HeroInstanceId)
                .Select(value => value.ToByteArray()).ToArray();
            var formationCultivation = partners.States.Where(value => assigned.Contains(value.HeroInstanceId))
                .OrderBy(value => value.HeroInstanceId).Select(value => value.ToByteArray()).ToArray();
            var skipAllowed = progress?.PassedStarMask == 7 || profile.VipLevel >= 3;
            var wasPassed = progress is not null && progress.PassedStarMask != 0;
            // The append-only shared operation ledger makes this ID monotonic within this save.
            var battleId = checked((ulong)data.Operations.Count + 1);
            var is101 = stage.StageId == 101;
            var ruleVersion = stage.StageType switch { 2 => EliteDungeonCatalog.Version, 4 => MemoryDungeonCatalog.Version, _ => DungeonEnemyCatalog.RuleVersion };
            var run = stage.StageType == 4 ? DungeonBattleSimulation.SimulateMultiwave(battleId,
                new BattleScenario(stage.StageId, ruleVersion) { BattleType = 4, MultiwaveRuleVersion = DungeonBattleSimulation.MultiwaveRuleVersion },
                players, _catalog.Memory.Enemies(stage.StageId), _draw) : is101 ? DungeonBattleSimulation.Run(battleId, players, _draw) :
                DungeonBattleSimulation.Simulate(battleId, new BattleScenario(stage.StageId, ruleVersion) { BattleType = stage.StageType },
                    players.Concat(stage.StageType == 2 ? _catalog.Elite.Enemies(stage.StageId) : _enemies.Enemies(stage.StageId)).ToArray(), _draw);
            var won = run.Script.Completion == BattleCompletionReason.Victory;
            var firstWin = won && !wasPassed;
            var experience = won ? checked((ulong)profile.Role.Level * 10 * (stage.StaminaCost / 5)) : 0;
            var coins = won ? checked(((54uL * profile.Role.Level + 325) / 10) * 10 * (stage.StaminaCost / 5)) : 0;
            experience=checked((ulong)decimal.Floor(GuildResearchEffects.Experience(researchContext,experience,stage.StageType)));
            var titleEconomy=titleContext is null?null:TitleEffects.Economy(titleContext,stage.StageType,profile.Role.Level,stage.StaminaCost,won,researchContext);
            if(titleEconomy is not null){experience=titleEconomy.Experience;coins=titleEconomy.SoulCoins;}
            stamina.Balance -= stage.StaminaCost;
            if (progress is null)
            {
                progress = new CheckpointStageProgress { StageId = stage.StageId };
                chapter.Checkpoints.Add(progress);
            }
            progress.UsedCount = checked(progress.UsedCount + 1);
            if (stage.StageType == 4) MemoryAttempts(world).UsedCount++;
            progress.PassedStarMask |= run.Script.PassedStarMask;
            var mutation = new DungeonBattleCommit
            {
                ChapterId = stage.ChapterId, StageType = stage.StageType, FirstWin = firstWin,
                PassedStarMask = run.Script.PassedStarMask, BaseExperience = experience, BaseSoulCoins = coins
            };
            var dropAudit = RollDrops(stage, won, false);
            var settledAt = _clock.GetUtcNow();
            var acquisitionAt = settledAt.ToUnixTimeMilliseconds();
            if (stage.StageType == 2 && won && FullElite(chapter))
                (account.FoeInvasions ??= new()).QualifiedAtMs.TryAdd(stage.ChapterId, acquisitionAt);
            var luckyDrawStageDrop = RollLuckyDrawStageDrop(data, stage, startingLevel, won, acquisitionAt);
            var festivalDrop = FestivalActivityService.RollDungeonDrop(data, stage, won, settledAt, _dropDraw);
            if (won)
            {
                var soulCoins = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 2);
                soulCoins.Balance = checked(soulCoins.Balance + coins);
                if (firstWin)
                {
                    var firstRewards = stage.FirstWinRewards.Select(reward => new DungeonRewardSummary
                        { RewardType = reward.RewardType, DefinitionId = reward.DefinitionId, Quantity = reward.Quantity }).ToArray();
                    var grant = new DLHH.Protocol.Resource.V1.ResourceGrantCommit();
                    ApplyBoxRewards(account,world,partners,grant,firstRewards);
                    mutation.FirstWinRewards.Add(firstRewards);
                    mutation.HeroUpserts.Add(grant.HeroUpserts); mutation.EquipmentUpserts.Add(grant.EquipmentUpserts);
                }
                PlayerProgression.AddExperience(world, partners, _catalog, _growth, experience, HeartMethodService.Context(account.HeartMethods,titleCapturedAt,SoulCoreService.CombatContext(account.SoulCore),titleContext));
                ApplyNormalDrops(account, world, partners, mutation, dropAudit);
                ApplyLuckyDrawStageDrop(world, mutation, luckyDrawStageDrop);
                if (festivalDrop is { Rewards.Length: > 0 })
                {
                    var festivalSummaries = NormalDropCatalog.Summaries(festivalDrop.Rewards);
                    ApplyBoxRewards(account, world, partners, new DLHH.Protocol.Resource.V1.ResourceGrantCommit(), festivalSummaries);
                    mutation.Rewards.Add(festivalSummaries);
                }
            }
            if (festivalDrop is not null)
                FestivalActivityService.RefreshHome(data, world, settledAt);
            if (LuckyDrawMigration.IsActivated(data) && acquisitionAt >= data.FormationReceiptAudit!.LuckyDraw!.AtMs)
                LuckyDrawService.RefreshHome(data, world, settledAt);
            ResourceRecovery.AfterMutation(world);
            var discovery = stage.StageType == 4 ? null : Beasts.Discover(data, account, world, won, _beastDraw);
            mutation.DiscoveredLargePveInvasionJson = discovery?.Discovered is null ? ByteString.Empty : ByteString.CopyFrom(discovery.Discovered);
            Reconcile(mutation, world, chapter);
            var rawScript = run.Script.ToByteArray();
            using var compressed = new MemoryStream();
            using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true)) gzip.Write(rawScript);
            var response = new BattleResult
            {
                BattleId = battleId, Compression = BattleScriptCompression.Gzip,
                FrozenScriptUncompressedSize = checked((uint)rawScript.Length),
                FrozenScriptSha256 = ByteString.CopyFrom(SHA256.HashData(rawScript)),
                FrozenScript = ByteString.CopyFrom(compressed.ToArray()), StateOps = mutation.ToByteString(),
                Settlement = new BattleSettlement
                {
                    Completion = run.Script.Completion, Rounds = run.Script.Rounds, SkipAllowed = skipAllowed,
                    Damage = run.Script.Events.Last().Completed.TotalFriendDamage,
                    Rewards = { mutation.FirstWinRewards.Concat(mutation.Rewards).Select(reward => new BattleSettlementReward
                    { RewardType = reward.RewardType, DefinitionId = reward.DefinitionId, Quantity = reward.Quantity }) }
                }
            };
            DailyTaskService.Record(account, stage.StageType switch {2=>DailyTaskService.EliteCounter,4=>DailyTaskService.MemoryCounter,_=>DailyTaskService.MainLineCounter}, 1);
            account.World = world.ToByteArray();
            account.PartnerState = partners.ToByteArray();
            var acquisitionWin=TitleAcquisitionService.RecordBattle(data,account,stage.StageId,stage.StageType,acquisitionRoleBefore,won,acquisitionAt);
            data.Operations.Add(key, new OperationRecord
            {
                TitleAcquisitionWin=acquisitionWin,
                DivineWingBattleVersion=players.Any(actor=>actor.DivineWing is not null)?DivineWingContextVersion:null,
                SoulWeaponBattleVersion=players.Any(actor=>actor.SoulWeapon is not null)?SoulWeaponContextVersion:null,
                DressBattleVersion=players.Any(actor=>actor.Dress is not null)?DressContextVersion:null,
                TitleEconomy=titleEconomy,
                GuildResearchContext=researchContext,
                GuildResearchIncome=researchContext is null?null:new(researchContext,stage.StageType,startingLevel,stage.StaminaCost,won,experience),
                ReceiptFormat=account.SoulCore is null?null:CoreContextReceiptFormat,
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = _catalog.Resources.SourceSha256,
                TaskRuleVersion = TaskCatalog.Version, TaskSourceSha256 = TaskCatalog.ManifestSha256,
                DropRuleVersion = DropVersion(stage.StageId), DropSourceSha256 = DropSource(stage.StageId),
                EliteRuleVersion = stage.StageType == 2 ? EliteDungeonCatalog.Version : null,
                EliteSourceSha256 = stage.StageType == 2 ? EliteDungeonCatalog.ManifestSha256 : null,
                MemoryRuleVersion = stage.StageType == 4 ? MemoryDungeonCatalog.Version : null,
                MemorySourceSha256 = stage.StageType == 4 ? MemoryDungeonCatalog.ManifestSha256 : null,
                DropAudit = JsonSerializer.SerializeToUtf8Bytes(dropAudit),
                LuckyDrawStageDrop = luckyDrawStageDrop,
                FestivalDrop = festivalDrop,
                BeastDiscovery = discovery is null ? null : BeastDiscoveryEvidence.Create(world.Profile.Baseline.Role.Level, discovery),
                RequestSha256 = requestHash, CommittedAtMs = acquisitionAt,
                Response = JsonSerializer.SerializeToUtf8Bytes(new SavedDungeonBattle
                {
                    SoulCoreBefore=CoreContext(account),
                    RuleVersion = is101 ? "personal-pve-101-v3" : ruleVersion,
                    HiddenWeaponRuleVersion = run.Scenario!.HiddenWeaponRuleVersion,
                    DropRuleVersion = DropVersion(stage.StageId),
                    BeastDiscoveryRuleVersion = stage.StageType == 4 ? null : BeastCatalog.Version,
                    AuditVersion = is101 ? null : stage.StageType == 4 ? 5u : 4u, StageId = is101 ? null : stage.StageId,
                    ChapterId = is101 ? null : stage.ChapterId, SourceHash = is101 ? null : stage.StageType == 4 ? MemoryDungeonCatalog.ManifestSha256 : stage.StageType == 2 ? EliteDungeonCatalog.ManifestSha256 : _enemies.SourceHash,
                    Response = response.ToByteArray(),
                    Protagonist = beforeHero, Position = position, Draws = run.Draws, Impacts = run.Impacts,
                    AttributeDraws = run.AttributeDraws,
                    Formation = beforeFormation, FormationHeroes = formationHeroes, FormationCultivation = formationCultivation,
                    Actors = run.Actors,
                    RandomDraws = run.RandomDraws, Targets = run.Targets, Effects = run.Effects, MultiwaveAudit = run.MultiwaveAudit
                })
            });
            ValidateCoreOperation(data.Operations[key],33);
            if(account.SoulCore is not null||titleEconomy is not null||researchContext is not null||acquisitionWin is not null||luckyDrawStageDrop is not null||festivalDrop is not null||players.Any(actor=>actor.DivineWing is not null||actor.SoulWeapon is not null||actor.Dress is not null))_store.RegisterFinalReceipt(data,key,data.Operations[key]);
            BeastDiscoveryEvidence.ValidateSource(data.Operations[key], (ushort)CommandId.StartDungeonBattle, accountId, Beasts.Catalog);
            return response;
        });
    }

    private LuckyDrawStageDropAudit? RollLuckyDrawStageDrop(SaveData data, ClientStageDefinition stage, uint roleLevel, bool won, long atMs)
    {
        if (!won || data.FormationReceiptAudit?.LuckyDraw is not { } activation || atMs < activation.AtMs)
            return null;
        if (roleLevel < LuckyDrawCatalog.MinimumLevel || !LuckyDrawCatalog.IsEligibleStageDrop((uint)stage.StageType, stage.Quality))
            return null;
        var eval = LuckyDrawCatalog.Shared.EvaluateWindow(atMs);
        if (!eval.IsOpen)
            return null;
        var sample = _luckyDrawDropDraw(LuckyDrawCatalog.StageDropTotalWeight);
        if (sample is < 0 or >= LuckyDrawCatalog.StageDropTotalWeight)
            throw new InvalidDataException("LuckyDraw stage-drop RNG returned an out-of-range sample.");
        return new LuckyDrawStageDropAudit(
            LuckyDrawCatalog.Version,
            LuckyDrawCatalog.SourceSha256,
            eval.WindowId,
            stage.StageId,
            LuckyDrawCatalog.StageDropTotalWeight,
            sample,
            sample < LuckyDrawCatalog.StageDropWeight);
    }

    private static void ApplyLuckyDrawStageDrop(EnterWorldResponse world, DungeonBattleCommit? commit, LuckyDrawStageDropAudit? drop)
    {
        if (drop is not { Granted: true }) return;
        var stack = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == LuckyDrawCatalog.HolidayBoxItemId);
        if (stack is null)
        {
            stack = new ItemStack { ItemId = LuckyDrawCatalog.HolidayBoxItemId };
            world.Inventory.Baseline.Items.Add(stack);
        }
        stack.Quantity = checked(stack.Quantity + 1);
        commit?.Rewards.Add(new DungeonRewardSummary
        {
            RewardType = 4,
            DefinitionId = LuckyDrawCatalog.HolidayBoxItemId,
            Quantity = 1
        });
    }

    internal static IEnumerable<DungeonRewardSummary> LuckyDrawStageDropSummaries(LuckyDrawStageDropAudit? drop) =>
        drop is { Granted: true }
            ? [new DungeonRewardSummary { RewardType = 4, DefinitionId = LuckyDrawCatalog.HolidayBoxItemId, Quantity = 1 }]
            : [];

    private static void ValidateBanxiaAudit(SavedDungeonBattle saved, uint requestedStage,
        BattleResult response, DungeonBattleCommit mutation)
    {
        if (saved.AuditVersion != (saved.RuleVersion == MemoryDungeonCatalog.Version ? 5u : 4u) || saved.StageId != requestedStage || saved.ChapterId is null or 0 ||
            saved.SourceHash is null || saved.SourceHash.Length != 64 || !saved.SourceHash.All(Uri.IsHexDigit) ||
            saved.Actors!.Any(actor => actor.RageProfile is null || actor.HitBonusPartsPerMillion is null || actor.FusionIdentityId is null) ||
            mutation.ChapterId != saved.ChapterId || mutation.ChapterProgress is null ||
            mutation.ChapterProgress.ChapterId != saved.ChapterId ||
            !mutation.ChapterProgress.Checkpoints.Any(stage => stage.StageId == saved.StageId))
            throw new InvalidDataException("Committed Banxia battle has incomplete or conflicting stage/chapter/source/actor metadata.");
        foreach (var actor in saved.Actors!)
        {
            HiddenWeaponBattleCatalog.ValidateFrozen(actor);
            DivineWingBattleProfile.ValidateFrozen(actor);
        SoulWeaponBattleProfile.ValidateFrozen(actor);
            DressBattleProfile.ValidateFrozen(actor);
            if (actor.Skills.SuperCombined is { } super)
            {
                if (super.Tier != 4 || actor.SuperCombinedActivation is not
                    (BattleSuperCombinedActivation.Enabled or BattleSuperCombinedActivation.Disabled))
                    throw new InvalidDataException($"Committed Banxia actor {actor.Position} Type4 skill requires tier4 and explicit activation.");
            }
            else if (actor.SuperCombinedActivation is not (null or BattleSuperCombinedActivation.NotApplicable))
                throw new InvalidDataException($"Committed Banxia actor {actor.Position} declares activation without a Type4 skill.");
        }
        if (response.Compression != BattleScriptCompression.Gzip)
            throw new InvalidDataException("Committed Banxia battle does not contain the recorded gzip script.");
        using var compressed = new MemoryStream(response.FrozenScript.ToByteArray());
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using var uncompressed = new MemoryStream();
        gzip.CopyTo(uncompressed);
        var scriptBytes = uncompressed.ToArray();
        var script = BattleFrozenScript.Parser.ParseFrom(scriptBytes);
        if (script.BattleId != response.BattleId || script.Events.Count == 0 || script.Events[0].Started is null ||
            script.Events[0].Started.StageId != saved.StageId ||
            scriptBytes.Length != response.FrozenScriptUncompressedSize ||
            !SHA256.HashData(scriptBytes).AsSpan().SequenceEqual(response.FrozenScriptSha256.Span))
            throw new InvalidDataException("Committed Banxia battle metadata does not match its frozen protocol.");
    }

    private static void ValidateFormationAudit(SavedDungeonBattle saved)
    {
        var pets = saved.Actors!.Where(actor => actor.HiddenWeapon is not null).ToArray();
        if (pets.Length == 0 ? saved.HiddenWeaponRuleVersion is not null :
            saved.HiddenWeaponRuleVersion != HiddenWeaponBattleCatalog.Version || pets.Any(actor => actor.Position != 13))
            throw new InvalidDataException("Committed dungeon seventh actor lacks its explicit source-slot execution rule.");
        FormationSnapshot formation;
        HeroSummary[] heroes;
        PartnerDevelopmentState[] cultivation;
        try
        {
            formation = FormationSnapshot.Parser.ParseFrom(saved.Formation);
            heroes = saved.FormationHeroes!.Select(bytes => HeroSummary.Parser.ParseFrom(bytes)).ToArray();
            cultivation = saved.FormationCultivation!.Select(bytes => PartnerDevelopmentState.Parser.ParseFrom(bytes)).ToArray();
        }
        catch (InvalidProtocolBufferException error)
        {
            throw new InvalidDataException("Committed formation battle contains an invalid roster or cultivation protobuf snapshot.", error);
        }
        var assigned = formation.MainHeroInstanceIds.Concat(formation.ReinforcementHeroInstanceIds).Where(id => id != 0).Order().ToArray();
        if (!heroes.Select(value => value.HeroInstanceId).Order().SequenceEqual(assigned) ||
            !cultivation.Select(value => value.HeroInstanceId).Order().SequenceEqual(assigned) ||
            assigned.Distinct().Count() != assigned.Length)
            throw new InvalidDataException("Committed formation battle roster and cultivation snapshots do not match its assigned members.");
        var protagonist = heroes.SingleOrDefault(value => value.HeroInstanceId == 1)
            ?? throw new InvalidDataException("Committed formation battle has no protagonist snapshot.");
        var formationError = FormationRules.Error(formation, heroes, protagonist.Level);
        if (formationError is not null) throw new InvalidDataException("Committed formation battle: " + formationError);
        foreach (var hero in heroes)
            CultivationCatalog.ValidateShape(cultivation.Single(value => value.HeroInstanceId == hero.HeroInstanceId), hero);
        foreach (var actor in saved.Actors!)
        {
            HiddenWeaponBattleCatalog.ValidateFrozen(actor);
            // Historic frozen scripts predate equipment passive metadata and are replayed without recomputation.
            if (actor.EquipmentPassiveSkillIds is not null || actor.EquipmentPassiveRuleVersion is not null)
            {
                if (actor.EquipmentPassiveRuleVersion != EquipmentBattlePassives.RuleVersion || actor.EquipmentPassiveSkillIds is null ||
                    actor.EquipmentPassiveSkillIds.Distinct().Count() != actor.EquipmentPassiveSkillIds.Count)
                    throw new InvalidDataException("Committed battle has invalid equipment passive identities or rule provenance.");
                foreach (var id in actor.EquipmentPassiveSkillIds) _ = EquipmentBattlePassives.Resolve(id);
            }
            if (actor.SoulBonePassives is not null || actor.SoulBonePassiveRuleVersion is not null || actor.SoulBonePassiveSourceSha256 is not null)
            {
                if (actor.SoulBonePassiveRuleVersion != SoulBoneBattlePassives.RuleVersion ||
                    actor.SoulBonePassiveSourceSha256 != SoulBoneCatalog.ManifestSha256 || actor.SoulBonePassives is null ||
                    actor.SoulBonePassives.Count(passive => passive.DefenseIgnoreBasisPoints != 0) > 1 ||
                    actor.SoulBonePassives.Count(passive => passive.LifeStealBasisPoints != 0) > 1)
                    throw new InvalidDataException("Committed battle has invalid soul-bone passive parameters or source provenance.");
                foreach (var passive in actor.SoulBonePassives) SoulBoneBattlePassives.Validate(passive);
            }
        }
    }

    private void Reconcile(DungeonBattleCommit mutation, EnterWorldResponse world, ChapterStageProgress chapter)
    {
        var heroes = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToDictionary(row => row.HeroInstanceId);
        for (var index = 0; index < mutation.HeroUpserts.Count; index++)
        {
            var granted = mutation.HeroUpserts[index];
            if (!heroes.TryGetValue(granted.HeroInstanceId, out var current) || current.HeroDefinitionId != granted.HeroDefinitionId)
                throw new CommandRejectedException(ResultCode.RequestConflict, "The dungeon reward partner was consumed or changed; re-login to synchronize. The recorded drop will not grant it again.");
            mutation.HeroUpserts[index] = current.Clone();
        }
        var equipment = world.Equipment.SelectMany(block => block.BaselineChunk.Equipment).ToDictionary(row => row.EquipmentInstanceId);
        for (var index = 0; index < mutation.EquipmentUpserts.Count; index++)
        {
            var granted = mutation.EquipmentUpserts[index];
            if (!equipment.TryGetValue(granted.EquipmentInstanceId, out var current) || current.EquipmentDefinitionId != granted.EquipmentDefinitionId)
                throw new CommandRejectedException(ResultCode.RequestConflict, "The dungeon reward equipment was consumed or changed; re-login to synchronize. The recorded drop will not grant it again.");
            mutation.EquipmentUpserts[index] = current.Clone();
        }
        mutation.ChapterProgress = chapter.Clone();
        mutation.ChapterProgresses.Clear();
        mutation.ChapterProgresses.Add(world.StageProgress.SelectMany(block => block.BaselineChunk.Chapters).Select(value => value.Clone()));
        mutation.StoryAttempts = world.StageProgress[0].StoryAttempts.Clone();
        mutation.CurrencyBalances.Clear();
        mutation.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(row => new CurrencyBalanceSet
        { CurrencyId = row.CurrencyId, Balance = row.Balance }));
        mutation.StaminaBalance = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 5).Balance;
        var items = world.Inventory.Baseline.Items.ToDictionary(item => item.ItemId, item => item.Quantity);
        mutation.ItemStacks.Clear();
        mutation.ItemStacks.Add(_itemIds.Select(id => new ItemStack { ItemId = id, Quantity = items.GetValueOrDefault(id) }));
        mutation.PlayerLevel = world.Profile.Baseline.Role.Level;
        mutation.ExperienceBalance = world.Profile.Baseline.Experience;
        mutation.RequiredExperience = RequiredExperience(mutation.PlayerLevel);
        mutation.ProtagonistUpsert = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Single(hero => hero.HeroInstanceId == 1).Clone();
        mutation.FormationCombatPower = world.Formation.Baseline.CombatPower;
    }

    private ulong RequiredExperience(uint level) => level == 180 ? 0 : _catalog.Experience.Levels[checked((int)level)].EffectiveExperience;

    private string DropVersion(uint stageId) => _catalog.GetStage(stageId).StageType switch {2=>EliteDungeonCatalog.Version,4=>MemoryDungeonCatalog.Version,_=>NormalDropCatalog.Version};
    private string DropSource(uint stageId) => _catalog.GetStage(stageId).StageType switch {2=>EliteDungeonCatalog.ManifestSha256,4=>MemoryDungeonCatalog.ManifestSha256,_=>NormalDropCatalog.ManifestSha256};
    private NormalDropAudit RollDrops(ClientStageDefinition stage, bool won, bool autoSell) => stage.StageType switch
        {2=>_catalog.Elite.Roll(stage.StageId,won,autoSell,_dropDraw),4=>_catalog.Memory.Roll(stage.StageId,won,autoSell,_dropDraw),_=>_catalog.NormalDrops.Roll(stage.StageId,won,autoSell,_dropDraw)};
    private NormalDropAudit ReadDropAudit(OperationRecord operation, uint stageId, bool won, bool autoSell) => _catalog.GetStage(stageId).StageType switch
        {2=>_catalog.Elite.ReadAudit(operation,stageId,won,autoSell),4=>_catalog.Memory.ReadAudit(operation,stageId,won,autoSell),_=>_catalog.NormalDrops.ReadAudit(operation,stageId,won,autoSell)};
    private uint AttemptMaximum(ClientStageDefinition stage, uint vip) => stage.StageType switch {2=>_catalog.Elite.AttemptMaximum(vip),4=>0,_=>_catalog.Resources.AttemptMaximumPurchases(vip)};
    private uint AttemptCost(ClientStageDefinition stage, uint purchased) => stage.StageType == 2 ? _catalog.Elite.AttemptPrice(purchased) : _catalog.Resources.AttemptPrice(purchased);

    private void RequireUnlocked(EnterWorldResponse world, ClientStageDefinition stage)
    {
        if (!IsUnlocked(world, stage))
            throw new CommandRejectedException(ResultCode.DungeonStageLocked,
                $"Stage {stage.StageId} requires its source player level and passing preceding stage {_catalog.PreviousStage(stage.StageId)}.");
    }

    private bool IsUnlocked(EnterWorldResponse world, ClientStageDefinition stage)
    {
        var level = world.Profile.Baseline.Role.Level;
        if (level < stage.MinimumPlayerLevel || level < _catalog.GetChapter(stage.ChapterId).MinimumPlayerLevel)
            return false;
        if (stage.StageType == 4)
        {
            var chapter = _catalog.GetChapter(stage.ChapterId);
            var normalChapter = world.StageProgress.SelectMany(block=>block.BaselineChunk.Chapters).SingleOrDefault(row=>row.ChapterId==chapter.EnterNormalChapter);
            if (normalChapter is null || !_catalog.StagesForChapter(chapter.EnterNormalChapter).All(normal=>normalChapter.Checkpoints.Any(row=>row.StageId==normal.StageId && row.PassedStarMask!=0))) return false;
        }
        var previousId = _catalog.PreviousStage(stage.StageId);
        if (previousId is null) return true;
        var previousStage = _catalog.GetStage(previousId.Value);
        var previousChapter = world.StageProgress.SelectMany(block => block.BaselineChunk.Chapters)
            .SingleOrDefault(chapter => chapter.ChapterId == previousStage.ChapterId);
        return previousChapter is not null && previousChapter.Checkpoints.Any(value => value.StageId == previousId && value.PassedStarMask != 0);
    }

    private ChapterStageProgress CurrentChapter(EnterWorldResponse world, uint chapterId, DateTimeOffset? acceptedAt = null)
    {
        var chapter = world.StageProgress.SelectMany(block => block.BaselineChunk.Chapters).SingleOrDefault(row => row.ChapterId == chapterId);
        var date = (acceptedAt ?? _clock.GetUtcNow()).ToOffset(TimeSpan.FromHours(8));
        var day = checked((uint)(date.Year * 10000 + date.Month * 100 + date.Day));
        if (chapter is null)
        {
            chapter = new ChapterStageProgress { ChapterId = chapterId, AttemptBusinessDay = day };
            world.StageProgress[0].BaselineChunk.Chapters.Add(chapter);
        }
        if (chapter.AttemptBusinessDay != day)
        {
            chapter.AttemptBusinessDay = day;
            foreach (var stage in chapter.Checkpoints) { stage.UsedCount = 0; stage.PurchasedCount = 0; }
        }
        return chapter;
    }

    private StoryDungeonAttempts MemoryAttempts(EnterWorldResponse world)=>MemoryDungeonCatalog.SettleAttempts(world,_clock.GetUtcNow());

    internal IReadOnlyList<BattleCombatant> PrepareBattlePlayers(AccountRecord account, EnterWorldResponse world,TitleCombatContext? frozenTitle=null,DateTimeOffset? acceptedAt=null)
    {
        var (history, keys) = _store.ReadBattleHistory(account.AccountId);
        return RequireSupportedFormation(world, account, history, acceptedAt, frozenTitle:frozenTitle, committedEquipmentKeys:keys).Players;
    }

    internal IReadOnlyList<BattleCombatant> PrepareCurrentBattlePlayers(AccountRecord account, EnterWorldResponse world, DateTimeOffset acceptedAt,SoulCoreBattleRoleInputs.HistorySelection? historyKeys=null, bool dressPvp=false)
    {
        if (historyKeys is not null) return PrepareCurrentBattlePlayers(_store.Read(), account, world, acceptedAt, historyKeys, dressPvp);
        var (history, keys) = _store.ReadBattleHistory(account.AccountId);
        return RequireSupportedFormation(world, account, history, acceptedAt, dressPvp:dressPvp, committedEquipmentKeys:keys).Players;
    }

    internal IReadOnlyList<BattleCombatant> PrepareCurrentBattlePlayers(SaveData history, AccountRecord account, EnterWorldResponse world,
        DateTimeOffset acceptedAt, SoulCoreBattleRoleInputs.HistorySelection? historyKeys = null, bool dressPvp=false,
        FormationReceiptPolicy.StartupAudit? startupAudit = null) =>
        RequireSupportedFormation(world, account, history, acceptedAt, historyKeys, dressPvp:dressPvp, startupAudit:startupAudit).Players;

    internal IReadOnlyList<BattleCombatant> PrepareCurrentBattlePlayersWithEquipmentKeys(SaveData history, AccountRecord account,
        EnterWorldResponse world,DateTimeOffset acceptedAt,IReadOnlyList<string> committedEquipmentKeys,bool dressPvp=false,BattleTrainingInputs? training=null) =>
        RequireSupportedFormation(world,account,history,acceptedAt,dressPvp:dressPvp,committedEquipmentKeys:committedEquipmentKeys,training:training).Players;

    // Call only from a home battle transaction that has not changed the paid-equipment ledger.
    internal Dictionary<ulong,IReadOnlyList<string>> ReadHomeBattleEquipmentKeys(IEnumerable<ulong> owners)
    {
        if (!Monitor.IsEntered(_store.SyncGate))
            throw new InvalidOperationException("A battle must hold the owning home store before reading its published equipment keys.");
        return _store.ReadUnsettledProjection(published => owners.Distinct().ToDictionary(
            owner => owner, owner => ActivityReceiptReadIndex.PublishedEquipmentKeys(published, owner)));
    }

    // Only one arena fight can hold this at a time. The proof covers the roster's exact identity/definitions,
    // partner wire and actual paid training data; per-hero level/cap checks still run on every battle.
    internal sealed class BattleTrainingInputs
    {
        private sealed record Proof(TrainingCatalog Catalog, (ulong Id,uint Definition)[] Heroes, byte[] Partners, byte[] Investments);
        private readonly Dictionary<ulong,Proof> _owners=[];
        internal EquipmentService.BattlePaidHistory EquipmentHistory { get; } = new();
        internal SoulToolService.BattlePaidHistory SoulToolHistory { get; } = new();

        internal void Validate(AccountRecord account,EnterWorldResponse world,HeroSummary[] heroes,GetPartnerDevelopmentStateResponse partners,TrainingCatalog catalog)
        {
            byte[] investments=account.TrainingInvestments is null?[]:JsonSerializer.SerializeToUtf8Bytes(account.TrainingInvestments);
            if (_owners.TryGetValue(account.AccountId,out var prior) && ReferenceEquals(prior.Catalog,catalog) &&
                prior.Partners.AsSpan().SequenceEqual(account.PartnerState) && prior.Investments.AsSpan().SequenceEqual(investments) &&
                SameRoster(prior.Heroes,heroes)) return;
            TrainingService.ValidateInvestments(account,world,partners,catalog);
            if (prior is not null || _owners.Count<2)
                _owners[account.AccountId]=new(catalog,heroes.Select(hero=>(hero.HeroInstanceId,hero.HeroDefinitionId)).ToArray(),
                    account.PartnerState!.ToArray(),investments);
        }

        private static bool SameRoster((ulong Id,uint Definition)[] frozen,HeroSummary[] current)
        {
            if(frozen.Length!=current.Length)return false;
            for(var index=0;index<frozen.Length;index++)
                if(frozen[index]!=(current[index].HeroInstanceId,current[index].HeroDefinitionId))return false;
            return true;
        }
    }

    internal IReadOnlyList<BattleCombatant> PrepareFrozenBaseBattlePlayers(SaveData history, AccountRecord account, EnterWorldResponse world,
        DateTimeOffset baseAcceptedAt, DateTimeOffset buffAcceptedAt, SoulCoreBattleRoleInputs.HistorySelection historyKeys, TitleCombatContext? frozenTitle) =>
        RequireSupportedFormation(world, account, history, baseAcceptedAt, historyKeys, frozenTitle, dressPvp:true,nightMarketAt:buffAcceptedAt).Players;

    private (HeroSummary Hero, uint Position, GetPartnerDevelopmentStateResponse Partners, IReadOnlyList<BattleCombatant> Players)
        RequireSupportedFormation(EnterWorldResponse world, AccountRecord account, SaveData history, DateTimeOffset? recomputeAt = null,SoulCoreBattleRoleInputs.HistorySelection? historyKeys=null,TitleCombatContext? frozenTitle=null,bool dressPvp=false,DateTimeOffset? nightMarketAt=null,
            FormationReceiptPolicy.StartupAudit? startupAudit = null, IReadOnlyList<string>? committedEquipmentKeys = null,BattleTrainingInputs? training=null,
            bool currentReceiptAuditDone = false)
    {
        if (historyKeys is not null && committedEquipmentKeys is not null)
            throw new InvalidOperationException("Battle preparation cannot combine a frozen receipt prefix and current committed equipment keys.");
        var heroes = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToArray();
        var heroesById = heroes.ToLookup(row => row.HeroInstanceId);
        var hero = heroesById[1].Single();
        var formation = world.Formation.Baseline.Formations.Single(row => row.FormationId == 1);
        var error = FormationRules.Error(formation, heroes, world.Profile.Baseline.Role.Level);
        if (error is not null) throw new CommandRejectedException(ResultCode.DungeonFormationInvalid, error);
        var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState!);
        if(training is null)TrainingService.ValidateInvestments(account,world,partners,_growth.Training);
        else training.Validate(account,world,heroes,partners,_growth.Training);
        PromotionService.ValidateInvestments(account, world, _growth.Promotion);
        if (hero.StarLevel != 0 || hero.AscensionLevel != 0 || hero.GoldAdvanced || hero.SoulSpirits.Count != 0)
            throw new CommandRejectedException(ResultCode.UnsupportedCommand, "Protagonist stars, ascension, gold advancement and soul spirits are not implemented.");
        _growth.Partners.ValidateBreakthrough(hero, world.Profile.Baseline.Role.Level);
        if (!DivinitySourceCatalog.IsProtagonistDefinition(hero.HeroDefinitionId) || hero.Level != world.Profile.Baseline.Role.Level || hero.Experience != 0)
            throw new InvalidDataException("Saved protagonist and player level are inconsistent.");
        var partnerByHero = partners.States.ToLookup(value => value.HeroInstanceId);
        foreach (var owned in heroes)
        {
            var state = partnerByHero[owned.HeroInstanceId].Single();
            if (owned.HeroInstanceId != 1) _growth.Partners.Validate(owned, world.Profile.Baseline.Role.Level, state);
            _growth.Cultivation.Validate(state, owned);
            _growth.ValidateMaterialProjection(owned, state);
            // Experience beasts have source cultivation but no awakening definition.
            if (!PartnerCatalog.IsMaterialDefinition(owned.HeroDefinitionId))
            {
                _growth.Awakening.Validate(owned);
            }
            _growth.Promotion.Validate(owned, world.Profile.Baseline.Role.Level);
            _growth.Training.Validate(owned, state);
        }
        var active = formation.MainHeroInstanceIds.Where(id => id != 0).Select(id => heroesById[id].Single()).ToArray();
        var equipment = world.Equipment.SelectMany(block => block.BaselineChunk.Equipment).ToArray();
        foreach (var item in equipment) _growth.Equipment.Validate(item);
        if (committedEquipmentKeys is not null)
            EquipmentService.ValidatePaidHistoryWithCommittedKeys(history, account, world, _growth.Equipment, committedEquipmentKeys, training?.EquipmentHistory);
        else
            EquipmentService.ValidatePaidHistory(history,account,world,_growth.Equipment,historyKeys);
        SoulBoneService.ValidateInvestments(account, world, _growth.SoulBones);
        DressService.ValidateInvestments(account,world);
        if (currentReceiptAuditDone && (training is not null || startupAudit is not null || historyKeys is not null))
            throw new InvalidOperationException("Live dungeon receipt validation cannot stand in for other battle history.");
        if (training is not null)
            SoulToolService.BattlePaidHistory.Validate(history,account,world,training.SoulToolHistory);
        else if (currentReceiptAuditDone)
            // CMD33 has already checked this unchanged transaction draft. Still replay the paid owner ledger.
            SoulToolService.ValidateHistoryInTransaction(history, account, world);
        else
            SoulToolService.ValidateHistory(history,account,world,historyKeys,startupAudit);
        var equipmentByHero = equipment.ToLookup(item => item.OwnerHeroInstanceId);
        var bonesByHero = world.SoulBones.SelectMany(block => block.BaselineChunk.SoulBones).ToLookup(item => item.OwnerHeroInstanceId);
        // Validate source cursors before deriving panels; invalid material/growth must fail at this shared boundary.
        var titleTime=recomputeAt??DateTimeOffset.FromUnixTimeMilliseconds(checked((long)world.Ready.ServerTimeMs));
        var titleContext=frozenTitle??TitleEffects.Capture(account,world,titleTime);
        var nightMarketBuffs = NightMarketBuffEffects.Freeze(world, nightMarketAt??titleTime);
        var soulCoreBase=SoulCoreBattleBase.Capture(account,_growth.SoulCores);
        HeartMethodContext? combatContext = null;
        if (recomputeAt is not null||account.Titles is not null||world.Dress.Baseline.Dresses.Count>0||GuildResearchEffects.Read(world) is not null||nightMarketBuffs is not null)
        {
            combatContext = HeartMethodService.Context(account.HeartMethods, titleTime, SoulCoreService.CombatContext(account.SoulCore), titleContext);
            _growth.ApplyFormation(world, partners, combatContext, dressPvp);
        }
        var players = active.Select(value =>
        {
            var main = value.HeroInstanceId == 1;
            var skills = main ? DungeonBattleSimulation.StarterSkills(value) : _growth.PartnerBattle.For(value);
            var dress = DressBattleProfile.Capture(world, value.HeroInstanceId, dressPvp);
            if (dress is not null) skills = dress.ApplySkills(value, skills);
            var appearance = _growth.PartnerBattle.Appearance(value.HeroDefinitionId, value.BreakthroughLevel, value.AscensionLevel, value.GoldAdvanced);
            var wearingDress = main && dress?.Worn() is not null;
            var talents = _growth.Formation.BattleTalents(value, active, _growth.Partners);
            var equipped = equipmentByHero[value.HeroInstanceId].ToArray();
            var equipmentRage = equipped.SelectMany(item => _growth.Equipment.Attributes(item))
                .Concat(_growth.Equipment.MasterAttributes(equipped)).Concat(_growth.Equipment.SetAttributes(equipped))
                .Where(attribute => attribute.Key == "initialrage").Sum(attribute => attribute.Value);
            var initial = checked(1 + (int)(talents.Where(effect => effect.Attribute == "initialrage").Sum(effect => effect.Value) + equipmentRage));
            var perRound = checked((int)(talents.Where(effect => effect.Attribute == "rageperturn").Sum(effect => effect.Value) +
                DressGrowth.Attributes(world,value.HeroInstanceId,dressPvp).GetValueOrDefault("addanger")));
            return new BattleCombatant(dressPvp ? value.Clone() : value, DungeonBattleSimulation.PositionOf(formation, value.HeroInstanceId),
                skills.Faction, wearingDress ? dress!.ModelId(value) : appearance.ModelId, appearance.DisplayQuality, skills.PhysicalDamage, skills, initial, perRound,
                new BattleRageProfile(1000, 4, wearingDress ? 2 : 1), value.HitPartsPerMillion, value.HeroDefinitionId)
            {
                SoulCoreBase=soulCoreBase,
                Title=TitleEffects.Actor(titleContext,value),
                NightMarketBuffs=nightMarketBuffs,
                DivineWing=DivineWingBattleProfile.Capture(world,value.HeroInstanceId),
                SoulWeapon=SoulWeaponBattleProfile.Capture(world,value.HeroInstanceId),
                Dress=dress,
                EquipmentPassiveSkillIds = equipped.SelectMany(item => _growth.Equipment.PassiveSkills(item)).ToArray(),
                EquipmentResonance=_growth.Equipment.Resonance(equipped),
                SoulBonePassives = bonesByHero[value.HeroInstanceId]
                    .SelectMany(item => _growth.SoulBones.ActiveRefineSkills(item)).Select(SoulBoneBattlePassives.From).ToArray(),
                SuperCombinedActivation = skills.SuperCombined is null ? BattleSuperCombinedActivation.NotApplicable :
                    wearingDress || value.BreakthroughLevel >= 10 ? BattleSuperCombinedActivation.Enabled : BattleSuperCombinedActivation.Disabled
            };
        }).ToArray();
        // PVP-only dress bonuses belong to frozen actors; the published world keeps its normal panel.
        if (dressPvp && world.Dress.Baseline.Dresses.Count > 0)
            _growth.ApplyFormation(world, partners, combatContext);
        var weaponLoadout = HiddenWeaponService.Loadouts(world).SingleOrDefault(row => row.Mode == DLHH.Protocol.HiddenWeapon.V1.HiddenWeaponLoadoutMode.Battle);
        if (weaponLoadout is not null)
        {
            HiddenWeaponService.ValidateState(account, world, _growth.HiddenWeapons);
            var weapon = HiddenWeaponService.Items(world).Single(row => row.HiddenWeaponInstanceId == weaponLoadout.HiddenWeaponInstanceId);
            players = players.Append(HiddenWeaponBattleCatalog.Shared.Create(weapon)).ToArray();
        }
        return (hero, DungeonBattleSimulation.PositionOf(formation, 1), partners, players);
    }

    private void RequireChapter(uint chapterId)
    {
        if (!_catalog.ContainsChapter(chapterId))
            throw new CommandRejectedException(ResultCode.UnsupportedCommand, $"Chapter {chapterId} is not implemented by the local server.");
    }

    private ClientStageDefinition RequireStage(uint stageId)
    {
        if (!_catalog.ContainsStage(stageId))
            throw new CommandRejectedException(ResultCode.UnsupportedCommand, $"Stage {stageId} is not implemented by the local server.");
        return _catalog.GetStage(stageId);
    }

    private (AccountRecord Account, EnterWorldResponse World) ReadRole(SaveData data, ulong accountId)
    {
        var account = data.Accounts.SingleOrDefault(row => row.AccountId == accountId)
            ?? throw new CommandRejectedException(ResultCode.InvalidCredentials, "Dungeon account is absent from the save.");
        if (account.World is null) throw new CommandRejectedException(ResultCode.RoleRequired, "Dungeon requires an existing role.");
        var now=_clock.GetUtcNow();
        BeastService.SettleRankings(data, now, Beasts.Catalog);
        var world = EnterWorldResponse.Parser.ParseFrom(account.World);
        var profile = world.Profile.Baseline;
        if (profile.Role.Level is < 1 or > 180 || (profile.Role.Level == 180
                ? profile.Experience != 0
                : profile.Experience >= RequiredExperience(profile.Role.Level)))
            throw new InvalidDataException("Saved player level/experience does not match the verified experience catalog.");
        ResourceRecovery.Settle(world, now);
        NightMarketBuffEffects.Evaluate(world, now);
        if(account.Titles is not null || NightMarketBuffEffects.Read(world) is not null)
        {
            TitleService.RefreshWorld(data,account,world,now);
            _growth.ApplyFormation(world,GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState!),HeartMethodService.Context(account,now));
        }
        return (account, world);
    }
}

public sealed class SavedDungeonBattle
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public SoulCoreDungeonContext? SoulCoreBefore {get;init;}
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HiddenWeaponRuleVersion { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DungeonMultiwaveAudit? MultiwaveAudit { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BeastDiscoveryRuleVersion { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DropRuleVersion { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? AuditVersion { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? StageId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? ChapterId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceHash { get; init; }
    public required string RuleVersion { get; init; }
    public required byte[] Response { get; init; }
    public required byte[] Protagonist { get; init; }
    public required uint Position { get; init; }
    public required IReadOnlyList<DungeonBattleDraw> Draws { get; init; }
    public required IReadOnlyList<DungeonBattleImpact> Impacts { get; init; }
    public IReadOnlyList<DungeonBattleAttributeDraw>? AttributeDraws { get; init; }
    public byte[]? Formation { get; init; }
    public IReadOnlyList<byte[]>? FormationHeroes { get; init; }
    public IReadOnlyList<byte[]>? FormationCultivation { get; init; }
    public IReadOnlyList<DungeonBattleActorSnapshot>? Actors { get; init; }
    public IReadOnlyList<DungeonBattleRandomDraw>? RandomDraws { get; init; }
    public IReadOnlyList<DungeonBattleTargets>? Targets { get; init; }
    public IReadOnlyList<DungeonBattleEffect>? Effects { get; init; }
}
