using System.Globalization;
using System.Security.Cryptography;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Community.V1;
using DLHH.Protocol.Profile.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

internal sealed class CrossPushQueueFullException(long token)
    : IOException($"Cross-zone push outbox for session {token} exceeded its capacity.");

public sealed class CrossSessionHub
{
    private const int MaxPendingFrames = 256;
    private const int MaxPendingBytes = 1024 * 1024;

    private sealed class SessionEntry(uint zoneId, ulong crossPlayerId, uint level)
    {
        public uint ZoneId { get; } = zoneId;
        public ulong CrossPlayerId { get; } = crossPlayerId;
        public uint Level { get; } = level;
        public Queue<(ushort CommandId, byte[] Payload, Action? AfterWrite)> Outbox { get; } = new();
        public int PendingBytes { get; set; }
        public bool Overflowed { get; private set; }

        public bool Enqueue(ushort commandId, byte[] payload, Action? afterWrite)
        {
            if (Overflowed) return false;
            if (Outbox.Count == MaxPendingFrames || payload.Length > MaxPendingBytes - PendingBytes)
            {
                // End the connection on its next drain rather than keep it live with a skipped push.
                Overflowed = true;
                Outbox.Clear();
                PendingBytes = 0;
                return false;
            }
            Outbox.Enqueue((commandId, payload, afterWrite));
            PendingBytes += payload.Length;
            return true;
        }
    }

    private readonly object _gate = new();
    private long _nextToken;
    private readonly Dictionary<long, SessionEntry> _byToken = new();
    private readonly Dictionary<ulong, HashSet<long>> _byPlayer = new();

    public long Enter(uint zoneId, ulong crossPlayerId, uint level = 0)
    {
        lock (_gate)
        {
            var token = ++_nextToken;
            _byToken[token] = new SessionEntry(zoneId, crossPlayerId, level);
            if (!_byPlayer.TryGetValue(crossPlayerId, out var set))
            {
                set = new HashSet<long>();
                _byPlayer[crossPlayerId] = set;
            }
            set.Add(token);
            return token;
        }
    }

    public void Leave(long token)
    {
        if (token == 0) return;
        lock (_gate)
        {
            if (!_byToken.Remove(token, out var entry)) return;
            if (_byPlayer.TryGetValue(entry.CrossPlayerId, out var set))
            {
                set.Remove(token);
                if (set.Count == 0)
                    _byPlayer.Remove(entry.CrossPlayerId);
            }
        }
    }

    public bool IsOnline(ulong crossPlayerId)
    {
        lock (_gate)
            return _byPlayer.TryGetValue(crossPlayerId, out var set) && set.Count > 0;
    }

    public int EnqueuePush(ulong crossPlayerId, ushort commandId, byte[] payload, Action? afterWrite = null, uint minimumLevel = 0)
    {
        ArgumentNullException.ThrowIfNull(payload);
        lock (_gate)
        {
            if (!_byPlayer.TryGetValue(crossPlayerId, out var tokens)) return 0;
            var count = 0;
            foreach (var token in tokens)
            {
                if (_byToken.TryGetValue(token, out var entry) && entry.Level >= minimumLevel && entry.Enqueue(commandId, payload, afterWrite))
                    count++;
            }
            return count;
        }
    }

    public IReadOnlyList<(ulong CrossPlayerId, uint Level)> Snapshot()
    {
        lock (_gate) return _byToken.Values.Select(entry => (entry.CrossPlayerId, entry.Level)).ToArray();
    }

    public int BroadcastPush(ushort commandId, byte[] payload, uint? onlyZoneId = null, uint minimumLevel = 0)
    {
        ArgumentNullException.ThrowIfNull(payload);
        lock (_gate)
        {
            var count = 0;
            foreach (var entry in _byToken.Values)
            {
                if ((onlyZoneId is { } z && entry.ZoneId != z) || entry.Level < minimumLevel) continue;
                if (entry.Enqueue(commandId, payload, null)) count++;
            }
            return count;
        }
    }

    public IReadOnlyList<(ushort CommandId, byte[] Payload, Action? AfterWrite)> DrainPendingPushes(long token)
    {
        if (token == 0) return [];
        lock (_gate)
        {
            if (!_byToken.TryGetValue(token, out var entry)) return [];
            if (entry.Overflowed) throw new CrossPushQueueFullException(token);
            if (entry.Outbox.Count == 0) return [];
            var batch = entry.Outbox.ToArray();
            entry.Outbox.Clear();
            entry.PendingBytes = 0;
            return batch;
        }
    }
}

public sealed class ZoneRuntime
{
    public ZoneCatalogEntry Entry { get; }
    public ZoneSummary Summary { get; }
    public LocalStore Store { get; }
    public WorldService Worlds { get; }
    public ShopService Shop { get; }
    public DungeonService Dungeon { get; }
    public HeroDevelopmentService Heroes { get; }

    internal ZoneRuntime(
        ZoneCatalogEntry entry,
        LocalStore store,
        WorldService worlds,
        ShopService shop,
        DungeonService dungeon,
        HeroDevelopmentService heroes)
    {
        Entry = entry;
        Summary = new ZoneSummary
        {
            ZoneId = entry.ZoneId,
            Name = entry.Name,
            RegionId = entry.RegionId,
            RegionName = entry.RegionName,
            RegionPrefix = entry.RegionPrefix,
            OpensAtMs = entry.OpensAtMs,
            Selectable = entry.Selectable
        };
        Store = store;
        Worlds = worlds;
        Shop = shop;
        Dungeon = dungeon;
        Heroes = heroes;
    }
}

public static class ZoneStoreBootstrap
{
    public static LocalStore CreateSecondaryZoneStore(string zonePath, SaveData primaryReference, DateTimeOffset now, string catalogRoot)
    {
        zonePath = Path.GetFullPath(zonePath);
        Directory.CreateDirectory(Path.GetDirectoryName(zonePath)!);
        var existing = File.Exists(zonePath) ? LocalStore.Open(zonePath).Read() : null;
        if (existing is null) _ = LocalStore.Create(zonePath);
        else if (existing.Accounts.Count != 0 || existing.Operations.Count != 0 || existing.FormationReceiptAudit?.CrossFoundation is not null)
            throw new InvalidDataException("Cannot bootstrap a secondary zone over an existing gameplay or primary store.");

        static string Sha(string p) => FormationReceiptPolicy.Hash(File.ReadAllBytes(p));

        var zoneDir = Path.GetDirectoryName(zonePath)!;
        if (primaryReference.PublicationState is not null && existing?.PublicationState is null)
            _ = WorldPublicationMigration.Apply(zonePath, Sha(zonePath), Path.Combine(zoneDir, "backups", "publication"), now);
        if ((primaryReference.FriendEnergy is not null || primaryReference.Chat is not null) && existing?.FriendEnergy is null)
            _ = FriendEnergyMigration.Apply(zonePath, catalogRoot, Path.Combine(zoneDir, "backups", "friend-energy"), new FixedBootstrapClock(now));
        if (primaryReference.Chat is not null && existing?.Chat is null)
            _ = ChatMigration.Apply(zonePath, Sha(zonePath), now);
        if (primaryReference.UserBarrages is not null)
            _ = UserBarrageMigration.Apply(zonePath, Sha(zonePath), now);
        if (primaryReference.Guilds is not null)
            _ = GuildMigration.Apply(zonePath, Sha(zonePath), now);
        if (primaryReference.GuildEconomy is not null)
            _ = GuildEconomyMigration.Apply(zonePath, Sha(zonePath), now);
        if (primaryReference.GuildResearch is not null)
            _ = GuildResearchMigration.Apply(zonePath, Sha(zonePath), now);
        if (primaryReference.FormationReceiptAudit?.GuildAutoDissolve is not null && primaryReference.Guilds is not null)
            _ = GuildAutoDissolveMigration.Apply(zonePath, Sha(zonePath), now);
        if (primaryReference.GroupDup is not null)
            _ = GroupDupMigration.Apply(zonePath, Sha(zonePath), now);
        if (primaryReference.GroupDupMatch is not null)
            _ = GroupDupMatchMigration.Apply(zonePath, Sha(zonePath), now);
        if (primaryReference.DragonLegend is not null)
            _ = DragonLegendMigration.Apply(zonePath, Sha(zonePath), now);
        if (primaryReference.DragonLegendTeamP2bActivation is not null && primaryReference.DragonLegend is not null)
            _ = DragonLegendTeamP2bMigration.Apply(zonePath, Sha(zonePath), now);
        if (primaryReference.DragonLegendBotFillActivation is not null && primaryReference.DragonLegendTeamP2bActivation is not null && primaryReference.DragonLegend is not null)
            _ = DragonLegendBotFillMigration.Apply(zonePath, Sha(zonePath), now);
        if (primaryReference.FieldFight is not null)
            _ = FieldFightMigration.Apply(zonePath, Sha(zonePath), now, catalogRoot);
        if (primaryReference.FormationReceiptAudit?.SoulBonePvp is not null)
            _ = SoulBoneRobPvpMigration.Apply(zonePath, Sha(zonePath), now);
        if (primaryReference.FormationReceiptAudit?.FestivalExchange is not null)
            _ = FestivalActivityMigration.Apply(zonePath, Sha(zonePath), now);
        if (primaryReference.FormationReceiptAudit?.LuckyDraw is not null && existing?.FormationReceiptAudit?.LuckyDraw is null)
        {
            var ldBak = SaveManagement.WriteExactBackup(File.ReadAllBytes(zonePath), Path.Combine(zoneDir, "backups", "luckydraw-init"), now);
            _ = LuckyDrawMigration.Apply(zonePath, ldBak, Sha(ldBak), now);
        }
        if (primaryReference.FormationReceiptAudit?.FestivalSend is not null && existing?.FormationReceiptAudit?.FestivalSend is null)
        {
            var fsBak = SaveManagement.WriteExactBackup(File.ReadAllBytes(zonePath), Path.Combine(zoneDir, "backups", "festivalsend-init"), now);
            _ = FestivalPlayerSendMigration.Apply(zonePath, fsBak, Sha(fsBak), now);
        }
        if (primaryReference.SevenDayRebate is not null)
            _ = SevenDayRebateMigration.Apply(zonePath, Sha(zonePath), now, catalogRoot);
        ApplyRemainingZoneActivations(zonePath, primaryReference, now, catalogRoot);
        if (primaryReference.FormationReceiptAudit?.BanxiaRetirement is not null)
            _ = BanxiaRetirement.Apply(zonePath, Sha(zonePath), now);

        return LocalStore.Open(zonePath);
    }

    // Every other zone-scoped activation the primary carries, in the order accepted on the live Zone 2
    // (2026-11-24 parity rehearsal). Each migration returns without writing when already active, so a
    // re-run over an empty zone store is safe. Primary-only cross activations stay on Zone 1.
    private static void ApplyRemainingZoneActivations(string zonePath, SaveData primary, DateTimeOffset now, string catalogRoot)
    {
        static string Sha(string p) => FormationReceiptPolicy.Hash(File.ReadAllBytes(p));
        var zoneDir = Path.GetDirectoryName(zonePath)!;
        var audit = primary.FormationReceiptAudit;
        // Zone 2 received these from the cross team activations; a later new zone needs them here.
        if (primary.DragonLegendPurchaseActivation is not null) _ = DragonLegendPurchaseMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.DragonLegendShopActivation is not null) _ = DragonLegendShopMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.DragonLegendWeekMail is not null) _ = DragonLegendWeekMailMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.DragonLegendTitleActivation is not null) _ = DragonLegendTitleMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.GroupDupPurchaseActivation is not null) _ = GroupDupPurchaseMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.GroupDupWeekMail is not null) _ = GroupDupWeekMailMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.GroupDupTitleActivation is not null) _ = GroupDupTitleMigration.Apply(zonePath, Sha(zonePath), now);
        if (audit?.NightMarket is not null) _ = NightMarketMigration.Apply(zonePath, Sha(zonePath), now);
        if (audit?.NightMarketBuffs is not null) _ = NightMarketBuffMigration.Apply(zonePath, Sha(zonePath), now);
        if (audit?.NightMarketVouchers is not null) _ = VoucherChainMigration.Apply(zonePath, Sha(zonePath), now);
        if (audit?.Titles is not null) _ = TitleMigration.Apply(zonePath, Sha(zonePath), Path.Combine(zoneDir, "backups", "titles"), now);
        if (audit?.TitleAcquisition is not null) _ = TitleAcquisitionMigration.Apply(zonePath, Sha(zonePath), Path.Combine(zoneDir, "backups", "title-sources"), now);
        if (audit?.Mine is not null) _ = MineMigration.Apply(zonePath, Sha(zonePath), Path.Combine(zoneDir, "backups", "mine"), now);
        if (primary.SeaTrialRuleVersion is not null) _ = SeaTrialMigration.Apply(zonePath, Sha(zonePath), catalogRoot, now);
        if (primary.SignInAdvancedActivation is not null) _ = SignInAdvancedMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.PremiumRouletteActivation is not null) _ = PremiumRouletteMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.LevelGiftExchange is not null) _ = LevelGiftExchangeMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.Ruler is not null) _ = ArenaRulerMigration.Apply(zonePath, Sha(zonePath), catalogRoot, now);
        if (primary.GodKing is not null) _ = GodKingMigration.Apply(zonePath, Sha(zonePath), catalogRoot, now);
        if (primary.PeakRoad is not null) _ = PeakRoadMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.HorseRacing is not null) _ = HorseRacingMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.HorseRacingPhase2 is not null) _ = HorseRacingPhase2Migration.Apply(zonePath, Sha(zonePath), now);
        if (primary.FunAnswer is not null) _ = FunAnswerMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.GuildDungeon is not null) _ = GuildDungeonMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.GuildTimedShop is not null) _ = GuildTimedShopMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.GuildDungeonChapterRewards is not null) _ = GuildDungeonChapterRewardMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.GuildDungeonTreasure is not null) _ = GuildDungeonTreasureMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.GuildDungeonReset is not null) _ = GuildDungeonResetMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.GuildBoss is not null) _ = GuildBossMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.GuildBossRewards is not null) _ = GuildBossRewardMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.WorldBossGuild is not null) _ = WorldBossGuildMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.GuildWar is not null) _ = GuildWarMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.ForbiddenDailyActivation is not null) _ = ForbiddenDailyMigration.Apply(zonePath, Sha(zonePath), now);
        if (audit?.SausageFeast is not null) _ = SausageFeastMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.DailyDungeon is not null) _ = DailyDungeonMigration.Apply(zonePath, Sha(zonePath), now);
        if (audit?.OpeningFund is not null) _ = OpeningFundMigration.Apply(zonePath, Sha(zonePath), now);
        if (audit?.ZeroPurchase is not null) _ = ZeroPurchaseMigration.Apply(zonePath, Sha(zonePath), now);
        if (audit?.SourceMine is not null) _ = SourceMineMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.WonderlandCheckpoints is not null) _ = WonderlandCheckpointMigration.Apply(zonePath, Sha(zonePath), now, catalogRoot);
        if (primary.WeekendRouletteActivation is not null) _ = WeekendRouletteMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.TemporaryVipActivation is not null) _ = TemporaryVipMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.WeekendDiamondRouletteActivation is not null) _ = WeekendDiamondRouletteMigration.Apply(zonePath, Sha(zonePath), now);
        if (primary.LevelGiftDiamondActivation is not null) _ = LevelGiftDiamondMigration.Apply(zonePath, Sha(zonePath), now);
    }
    private sealed class FixedBootstrapClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

public sealed class ZoneRegistry
{
    private readonly LocalStore _primaryStore;
    private readonly TimeProvider _clock;
    private readonly string _catalogRoot;
    private readonly Dictionary<uint, ZoneRuntime> _zones;

    public CrossWorldStore CrossStore { get; }
    internal TimeProvider Clock => _clock;
    internal string CatalogRoot => _catalogRoot;
    private CrossTourneyRuntime? _tourney;
    internal CrossTourneyRuntime Tourney => LazyInitializer.EnsureInitialized(ref _tourney, () => new CrossTourneyRuntime(this));
    public CrossSessionHub Sessions { get; } = new();
    public IReadOnlyList<ZoneRuntime> Zones { get; }

    private CrossGroupDupService? _crossGroupDup;
    public CrossGroupDupService CrossGroupDup => LazyInitializer.EnsureInitialized(ref _crossGroupDup, () =>
    {
        var z1Dungeon = RequireZone(1u).Dungeon;
        return new CrossGroupDupService(this, _clock, _catalogRoot, z1Dungeon.EnemyCatalog, z1Dungeon.BattleDraw);
    });
    private SeaTrialTeamService? _crossSeaTrialTeam;
    public SeaTrialTeamService CrossSeaTrialTeam => LazyInitializer.EnsureInitialized(ref _crossSeaTrialTeam, () =>
    {
        var z1Dungeon = RequireZone(1u).Dungeon;
        return new SeaTrialTeamService(this, _clock, _catalogRoot, z1Dungeon.EnemyCatalog, z1Dungeon.BattleDraw);
    });
    private CrossDragonLegendService? _crossDragonLegend;
    public CrossDragonLegendService CrossDragonLegend => LazyInitializer.EnsureInitialized(ref _crossDragonLegend, () =>
    {
        var z1Dungeon = RequireZone(1u).Dungeon;
        return new CrossDragonLegendService(this, _clock, _catalogRoot, z1Dungeon.BattleDraw);
    });
    private CrossFieldFightService? _crossFieldFight;
    public CrossFieldFightService CrossFieldFight => LazyInitializer.EnsureInitialized(ref _crossFieldFight, () =>
    {
        var z1Dungeon = RequireZone(1u).Dungeon;
        return new CrossFieldFightService(this, _clock, z1Dungeon.BattleDraw);
    });

    private ZoneRegistry(
        LocalStore primaryStore,
        TimeProvider clock,
        string catalogRoot,
        CrossWorldStore crossStore,
        IReadOnlyList<ZoneRuntime> zones)
    {
        _primaryStore = primaryStore;
        _clock = clock;
        _catalogRoot = catalogRoot;
        CrossStore = crossStore;
        Zones = zones;
        _zones = zones.ToDictionary(z => z.Entry.ZoneId);
    }

    public static ZoneRegistry OpenFromPrimary(
        LocalStore primaryStore,
        TimeProvider clock,
        string catalogRoot,
        WorldService? primaryWorlds = null,
        ShopService? primaryShop = null,
        DungeonService? primaryDungeon = null,
        HeroDevelopmentService? primaryHeroes = null)
    {
        var (activation, primaryIdentity, primaryRank, primaryBanxiaRetired) = primaryStore.ReadUnsettledProjection(data =>
        {
            var active = data.FormationReceiptAudit?.CrossFoundation
                ?? throw new InvalidDataException("ZoneRegistry requires activated CrossFoundation on Zone 1.");
            return (active with { Zones = active.Zones.ToArray() },
                FormationReceiptPolicy.Identity(data), data.FormationReceiptAudit?.DragonTreasureRank, data.FormationReceiptAudit?.BanxiaRetirement is not null);
        });
        var saveDir = Path.GetDirectoryName(primaryStore.SavePath)!;
        var crossStore = CrossWorldStore.Open(CrossWorldStore.DefaultPathForPrimary(primaryStore.SavePath), primaryIdentity);
        var crossData = crossStore.Read();
        if (crossData.CrossStoreIdentity != activation.CrossStoreIdentity || !crossData.Zones.SequenceEqual(activation.Zones))
            throw new InvalidDataException("CrossWorldStore identity or catalog disagrees with Zone 1 CrossFoundationActivation.");
        if (primaryRank != crossData.DragonTreasureRank)
            throw new InvalidDataException("F15 rank activation differs between the primary and shared save.");

        var growth = new HeroGrowth(
            Path.Combine(catalogRoot, "formation-catalog.json"),
            Path.Combine(catalogRoot, "partner-development-catalog.json"));
        var dungeonCatalog = new DungeonCatalog(catalogRoot);
        var shopCatalogPath = Path.Combine(catalogRoot, "ShopCatalog.bytes");
        var itemCatalogPath = Path.Combine(catalogRoot, "ItemCatalog.bytes");

        var runtimes = new List<ZoneRuntime>();
        foreach (var entry in activation.Zones.OrderBy(z => z.ZoneId))
        {
            if (entry.ZoneId == 1u)
            {
                var w1 = primaryWorlds ?? new WorldService(primaryStore, clock, catalogRoot);
                var s1 = primaryShop ?? new ShopService(primaryStore, clock, shopCatalogPath, itemCatalogPath);
                var d1 = primaryDungeon ?? new DungeonService(primaryStore, clock, dungeonCatalog, itemCatalogPath, growth, w1.Forbidden);
                var h1 = primaryHeroes ?? new HeroDevelopmentService(primaryStore, clock, growth);
                runtimes.Add(new ZoneRuntime(entry, primaryStore, w1, s1, d1, h1));
            }
            else
            {
                var zPath = Path.GetFullPath(Path.Combine(saveDir, entry.RelativeSavePath));
                var zStore = LocalStore.Open(zPath);
                if (zStore.UsesCheckpointStorage != primaryStore.UsesCheckpointStorage)
                    throw new InvalidDataException("Cross-server home storage mode differs; recover or restore the complete save group, never an individual home.");
                var rankActivatedAt = zStore.ReadUnsettledProjection(data =>
                {
                    CrossFoundationMigration.RequireHomeZoneBinding(data, entry.ZoneId, crossData);
                    if ((data.FormationReceiptAudit?.BanxiaRetirement is not null) != primaryBanxiaRetired)
                        throw new InvalidDataException($"Banxia retirement differs between Zone 1 and Zone {entry.ZoneId}; verify the complete paired home save set before starting.");
                    return data.FormationReceiptAudit?.DragonTreasureRank?.AtMs;
                });
                if (rankActivatedAt != crossData.DragonTreasureRank?.AtMs)
                    throw new InvalidDataException("F15 rank activation differs between a secondary home and the shared save.");
                var wz = new WorldService(zStore, clock, catalogRoot);
                var sz = new ShopService(zStore, clock, shopCatalogPath, itemCatalogPath);
                var dz = new DungeonService(zStore, clock, dungeonCatalog, itemCatalogPath, growth, wz.Forbidden);
                var hz = new HeroDevelopmentService(zStore, clock, growth);
                runtimes.Add(new ZoneRuntime(entry, zStore, wz, sz, dz, hz));
            }
        }

        var registry = new ZoneRegistry(primaryStore, clock, catalogRoot, crossStore, runtimes);
        foreach (var rt in runtimes)
        {
            rt.Worlds.BindZoneRegistry(registry, rt.Entry.ZoneId);
            rt.Dungeon.BindZoneRegistry(registry, rt.Entry.ZoneId);
            rt.Worlds.Arena.BindHomeZone(rt.Entry.ZoneId, rt.Summary.Name);
            // Activation is explicit and offline. Do not take the cross lock
            // from a shop callback already holding the home store lock.
            var peakEnabled = crossData.PeakArenaActivation is not null;
            var hegemonyEnabled = crossData.CrossHegemonyActivation is not null;
            rt.Shop.IsPeakArenaShopEnabled = () => peakEnabled;
            rt.Shop.IsCrossHegemonyShopEnabled = () => hegemonyEnabled;
        }
        return registry;
    }

    public ZoneRuntime RequireZone(uint zoneId) =>
        _zones.TryGetValue(zoneId, out var zone)
            ? zone
            : throw new CommandRejectedException(ResultCode.InvalidZone, $"Zone {zoneId} does not exist.");

    public bool TryGetZone(uint zoneId, out ZoneRuntime? zone) => _zones.TryGetValue(zoneId, out zone);

    public ListZonesResponse ListZones(ulong baseAccountId)
    {
        var primaryZone = RequireZone(1);
        var primaryRole = _primaryStore.ReadUnsettledProjection(data =>
            RecentRole(WorldService.RequireAccount(data, baseAccountId), primaryZone.Entry));

        var response = new ListZonesResponse();
        var recent = new List<RecentRoleSummary>();

        foreach (var z in Zones)
        {
            response.Zones.Add(z.Summary.Clone());
            var roleAccountId = CrossRoleKey.Encode(z.Entry.ZoneId, baseAccountId);
            var role = z.Entry.ZoneId == 1u ? primaryRole : z.Store.ReadUnsettledProjection(data =>
                RecentRole(data.Accounts.SingleOrDefault(a => a.AccountId == roleAccountId), z.Entry));
            if (role is not null) recent.Add(role);
        }

        response.RecentRoles.AddRange(recent
            .OrderByDescending(r => r.LastLoginAtMs)
            .ThenBy(r => r.ZoneId)
            .Take(4));
        return response;
    }

    private static RecentRoleSummary? RecentRole(AccountRecord? account, ZoneCatalogEntry zone)
    {
        if (account?.World is null) return null;
        var (profile, ready) = WorldService.ReadSavedRoleHeader(account);
        var role = profile.Baseline.Role;
        var lastLoginAtMs = account.ObservedWorldInteractionAtMs
            ?? (ready.ServerTimeMs > 0 ? ready.ServerTimeMs : zone.OpensAtMs);
        if (role.PlayerId == 0 || string.IsNullOrWhiteSpace(role.Name) || role.Level == 0 || lastLoginAtMs == 0) return null;
        return new RecentRoleSummary { ZoneId = zone.ZoneId, Role = role, LastLoginAtMs = lastLoginAtMs };
    }

    public (ZoneRuntime Zone, SelectZoneResponse Response) SelectZone(ulong baseAccountId, uint zoneId)
    {
        _ = _primaryStore.ReadUnsettledProjection(data => WorldService.RequireAccount(data, baseAccountId).AccountId);

        if (!_zones.TryGetValue(zoneId, out var zone) || !zone.Entry.Selectable)
            throw new CommandRejectedException(ResultCode.InvalidZone, $"Zone {zoneId} is invalid or not selectable.");

        var roleAccountId = CrossRoleKey.Encode(zoneId, baseAccountId);
        if (zoneId >= 2u)
        {
            if (!zone.Store.ReadUnsettledProjection(data =>
                    data.Accounts.SingleOrDefault(a => a.AccountId == roleAccountId)?.World is not null))
                return (zone, new SelectZoneResponse { HasRole = false });
        }

        var response = zone.Store.Commit(data =>
        {
            var account = WorldService.RequireAccount(data, roleAccountId);
            if (account.World is null)
                return new SelectZoneResponse { HasRole = false };
            var (profile, ready) = WorldService.ReadSavedRoleHeader(account);
            WorldService.ObserveWorldInteractionOnAccount(account, ready.ServerTimeMs, _clock.GetUtcNow());
            return new SelectZoneResponse { HasRole = true, Role = profile.Baseline.Role };
        });
        return (zone, response);
    }

    public GetZoneInfoResponse GetZoneInfo(uint zoneId)
    {
        var zone = RequireZone(zoneId);
        return new GetZoneInfoResponse
        {
            ZoneId = zone.Summary.ZoneId,
            Name = zone.Summary.Name
        };
    }

    public ulong EnsureZoneAccountProvisioned(uint zoneId, ulong baseAccountId)
    {
        var roleAccountId = CrossRoleKey.Encode(zoneId, baseAccountId);
        if (zoneId == 1u) return roleAccountId;

        var primaryUsername = _primaryStore.ReadUnsettledProjection(data => WorldService.RequireAccount(data, baseAccountId).Username);
        var zone = RequireZone(zoneId);
        if (zone.Store.ReadUnsettledProjection(data => data.Accounts.Any(a => a.AccountId == roleAccountId)))
            return roleAccountId;

        zone.Store.Commit(data =>
        {
            if (data.Accounts.Any(a => a.AccountId == roleAccountId))
                return false;
            var username = data.Accounts.Any(a => string.Equals(a.Username, primaryUsername, StringComparison.Ordinal))
                ? $"{primaryUsername}@z{zoneId}"
                : primaryUsername;
            data.Accounts.Add(new AccountRecord
            {
                AccountId = roleAccountId,
                Username = username,
                // Secondary homes own gameplay roles, not the primary authentication material.
                PasswordSalt = [],
                PasswordHash = [],
                ResumeCredential = [],
                RegistrationId = [],
                RegistrationRequestHash = string.Empty
            });
            if (data.NextAccountId <= roleAccountId)
                data.NextAccountId = checked(roleAccountId + 1);
            return true;
        });
        return roleAccountId;
    }

    public GetPublicPlayerFormationResponse GetPublicPlayerFormation(uint callerZoneId, ulong callerRoleAccountId, GetPublicPlayerFormationRequest request)
    {
        var callerZone = RequireZone(callerZoneId);
        if (request.TargetRobot || (request.TargetRank != 0 && (request.TargetZoneId == 0 || request.TargetZoneId == callerZoneId)))
            return callerZone.Worlds.Arena.Formation(callerRoleAccountId, request);

        if (request.TargetPlayerId == 0)
            throw new CommandRejectedException(ResultCode.BadPayload, "查看跨服玩家阵容必须提供目标角色标识。");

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

        if (!_zones.TryGetValue(targetZoneId, out var targetZone))
            throw new CommandRejectedException(ResultCode.InvalidZone, $"目标角色所属区服 {targetZoneId} 不存在。");

        var (targetData, equipmentKeys) = targetZone.Store.ReadBusinessBattleHistory(targetRoleAccountId);
        var player = targetZone.Worlds.Arena.InspectPublicPlayer(
            targetData,
            targetRoleAccountId,
            targetZoneId,
            targetZone.Summary.Name,
            request.TargetRank,
            _clock.GetUtcNow(),
            equipmentKeys);
        return new GetPublicPlayerFormationResponse { Player = player };
    }

    public CrossParticipantSnapshot? TryCaptureParticipant(uint zoneId, ulong roleAccountId)
    {
        if (!_zones.TryGetValue(zoneId, out var zone)) return null;
        var data = zone.Store.Read();
        var account = data.Accounts.SingleOrDefault(a => a.AccountId == roleAccountId);
        if (account?.World is null) return null;
        var (_, baseAccountId, _) = CrossRoleKey.Decode(roleAccountId);
        var world = WorldService.ReadSavedWorld(account);
        var profile = world.Profile.Baseline;
        var role = profile.Role;
        var mainHero = world.Heroes.SelectMany(b => b.BaselineChunk.Heroes).SingleOrDefault(h => h.HeroInstanceId == 1);
        var growth = new HeroGrowth(
            Path.Combine(_catalogRoot, "formation-catalog.json"),
            Path.Combine(_catalogRoot, "partner-development-catalog.json"));
        var appearance = mainHero is null
            ? new BattlePartnerAppearance(role.Sex == RoleSex.Female ? 2u : 1u, 3u)
            : growth.PartnerBattle.Appearance(mainHero.HeroDefinitionId, mainHero.BreakthroughLevel, mainHero.AscensionLevel);
        var now = _clock.GetUtcNow();
        var titleId = account.Titles is { } title
            ? TitleService.Project(title, now).ActiveTitleId
            : world.Title.Baseline.ActiveTitleId;
        return new CrossParticipantSnapshot(
            zoneId,
            baseAccountId,
            roleAccountId,
            zone.Summary.Name,
            role.Name,
            role.Level,
            profile.VipLevel,
            role.AvatarId,
            profile.VipLevel,
            appearance.DisplayQuality,
            (uint)role.Sex,
            appearance.ModelId,
            world.Formation.Baseline.CombatPower,
            titleId);
    }
}

public sealed class CrossFoundationService(LocalStore store, TimeProvider clock, string catalogRoot, WorldService ownerWorlds)
{
    public const string MirrorReceiptFormat = "cross-home-mirror-v1";
    public const string MirrorNamespacePrefix = "cross.";

    public bool IsActivated => store.Read().FormationReceiptAudit?.CrossFoundation is not null;

    public static bool IsMirrorNamespace(string segment) =>
        segment == FieldFightService.CrossEventNamespace ||
        (segment.StartsWith(MirrorNamespacePrefix, StringComparison.Ordinal) &&
         segment.Length > MirrorNamespacePrefix.Length &&
         segment[MirrorNamespacePrefix.Length..].All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));

    public static bool IsMirrorReceipt(OperationRecord record) =>
        record.ReceiptFormat == MirrorReceiptFormat || record.CrossMirrorReceipt is not null;

    public static bool IsFieldFightClaimMirror(OperationRecord record) =>
        IsMirrorReceipt(record) && record.CrossMirrorReceipt?.FieldFightClaim is not null;

    public static string ExpectedMirrorSegment(string feature) =>
        feature == FieldFightService.CrossEventNamespace ? FieldFightService.CrossEventNamespace : $"{MirrorNamespacePrefix}{feature}";

    public static string MirrorOperationKey(ulong roleAccountId, string feature, string hex32)
    {
        if (string.IsNullOrWhiteSpace(feature) || hex32 is not { Length: 32 } || !hex32.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Cross mirror operation key requires feature name and 32-char hex ID.");
        return string.Create(CultureInfo.InvariantCulture, $"{roleAccountId}/{ExpectedMirrorSegment(feature)}/{hex32.ToUpperInvariant()}");
    }

    public static string RecordHomeMirror(
        SaveData homeData,
        uint homeZoneId,
        ulong roleAccountId,
        string feature,
        string hex32,
        string crossOperationKey,
        string crossOperationSha256,
        long committedAtMs,
        byte[] beforeAccount,
        byte[] afterAccount,
        byte[] responseBytes,
        CrossFieldFightClaimFact? fieldFightClaim = null)
    {
        var audit = homeData.FormationReceiptAudit
            ?? throw new InvalidDataException("Cross-server home mirror requires an activated formation receipt audit.");
        var key = MirrorOperationKey(roleAccountId, feature, hex32);
        var mirror = new CrossHomeMirrorReceipt(
            CrossWorldStore.RuleVersion,
            feature,
            crossOperationKey,
            crossOperationSha256,
            homeZoneId,
            roleAccountId,
            committedAtMs,
            beforeAccount,
            afterAccount,
            audit.CurrentReceipts.Length,
            FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts),
            fieldFightClaim);
        var record = new OperationRecord
        {
            ReceiptFormat = MirrorReceiptFormat,
            RequestSha256 = crossOperationSha256,
            CommittedAtMs = committedAtMs,
            Response = responseBytes,
            CrossMirrorReceipt = mirror
        };
        homeData.Operations.Add(key, record);
        FormationReceiptPolicy.AddCurrent(homeData, key, record);
        return key;
    }

    public static string RecordCrossFieldFightClaimMirror(
        SaveData homeData,
        uint homeZoneId,
        ulong roleAccountId,
        string hex32,
        string crossOperationKey,
        string crossOperationSha256,
        long committedAtMs,
        ulong createdAtMs,
        ulong soulCoins,
        ulong diamonds,
        string title,
        string description)
    {
        if (soulCoins == 0 || diamonds == 0)
            throw new InvalidDataException("Cross field-fight claim mirror requires positive soulCoins and diamonds.");
        var account = WorldService.RequireAccount(homeData, roleAccountId);
        var beforeAccount = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(account);
        var key = MirrorOperationKey(roleAccountId, FieldFightService.CrossEventNamespace, hex32);
        var reward = new CommunityClaimReward
        {
            EntryId = ClaimCenterService.FieldFightEntryId(roleAccountId, key),
            Title = title,
            Description = description,
            CreatedAtMs = createdAtMs,
            Diamonds = diamonds
        };
        ClaimCenterService.AppendFieldFight(account, reward, key);
        var afterAccount = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(account);
        var rewardWire = reward.ToByteArray();
        var claimFact = new CrossFieldFightClaimFact(rewardWire, soulCoins, diamonds);
        return RecordHomeMirror(
            homeData,
            homeZoneId,
            roleAccountId,
            FieldFightService.CrossEventNamespace,
            hex32,
            crossOperationKey,
            crossOperationSha256,
            committedAtMs,
            beforeAccount,
            afterAccount,
            rewardWire,
            claimFact);
    }

    public static void ValidateCrossMirrorOperation(OperationRecord operation, string key, ushort command)
    {
        var parts = key.Split('/');
        var isMirrorRec = IsMirrorReceipt(operation);
        if (!isMirrorRec)
        {
            if (parts.Length == 3 && parts[1].StartsWith(MirrorNamespacePrefix, StringComparison.Ordinal))
                throw new InvalidDataException("Cross-server mirror namespace and receipt format disagree: " + key);
            return;
        }

        if (parts.Length != 3 || !IsMirrorNamespace(parts[1]) ||
            command != 0 || operation.ReceiptFormat != MirrorReceiptFormat || operation.CrossMirrorReceipt is not { } m ||
            m.Version != CrossWorldStore.RuleVersion || ExpectedMirrorSegment(m.Feature) != parts[1] ||
            string.IsNullOrWhiteSpace(m.CrossOperationKey) || m.CrossOperationSha256 is not { Length: 64 } ||
            operation.RequestSha256 != m.CrossOperationSha256 || m.CommittedAtMs != operation.CommittedAtMs ||
            m.BeforeAccount is not { Length: > 0 } || m.AfterAccount is not { Length: > 0 } ||
            m.RoleAccountId.ToString(CultureInfo.InvariantCulture) != parts[0])
            throw new InvalidDataException("Cross-server home mirror receipt failed structural verification: " + key);

        if (m.FieldFightClaim is { } ff &&
            (m.Feature != FieldFightService.CrossEventNamespace || ff.SoulCoins == 0 || ff.Diamonds == 0 || ff.RewardWire is not { Length: > 0 }))
            throw new InvalidDataException("Cross-server field-fight claim mirror fact is invalid: " + key);
    }

    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, startup: false, out _);

    internal CrossSaveData? ValidateStartupSourceReceipts(SaveData data) => ValidateSourceReceipts(data, startup: true, out _);

    internal CrossDragonLegendService.VerifiedBattleSources? ValidateSourceReceiptsForRestore(SaveData data,
        CrossDragonLegendService.VerifiedBattleSources? prior)
    {
        _ = ValidateSourceReceipts(data, startup: false, out var verified, forRestore: true, prior);
        return verified;
    }

    private CrossSaveData? ValidateSourceReceipts(SaveData data, bool startup,
        out CrossDragonLegendService.VerifiedBattleSources? verifiedDragon, bool forRestore = false,
        CrossDragonLegendService.VerifiedBattleSources? prior = null)
    {
        verifiedDragon = null;
        CrossFoundationMigration.ValidateState(data);
        var activation = data.FormationReceiptAudit?.CrossFoundation;
        // Only Zone 1 owns the cross-store and secondary-zone fan-out audit.
        if (activation is null || ownerWorlds.ZoneId != 1u)
        {
            if (forRestore) throw new InvalidDataException("Cross restore source audit requires the activated primary home.");
            return null;
        }

        var primaryIdentity = FormationReceiptPolicy.Identity(data);
        var saveDir = Path.GetDirectoryName(store.SavePath)!;
        var registry = startup
            ? ownerWorlds.TryResolveZoneRegistry() ?? throw new InvalidDataException("Activated startup audit needs the owning zone registry.")
            : null;
        if (registry is not null &&
            (registry.RequireZone(1).Store != store || registry.RequireZone(1).Worlds != ownerWorlds))
            throw new InvalidDataException("Cross-foundation startup audit does not own its primary store.");
        var crossStore = registry?.CrossStore ?? CrossWorldStore.Open(CrossWorldStore.DefaultPathForPrimary(store.SavePath), primaryIdentity);
        var crossData = crossStore.Read();
        if (crossData.PrimaryStoreIdentity != primaryIdentity || crossData.CrossStoreIdentity != activation.CrossStoreIdentity ||
            !crossData.Zones.SequenceEqual(activation.Zones))
            throw new InvalidDataException("CrossWorldStore metadata or zone catalog differs from Zone 1 activation.");

        ValidateZoneMirrorsAgainstCross(data, 1u, crossData);
        var zoneSnapshots = new Dictionary<uint, SaveData> { [1u] = data };

        foreach (var z in activation.Zones.Where(z => z.ZoneId >= 2).OrderBy(z => z.ZoneId))
        {
            var zPath = Path.GetFullPath(Path.Combine(saveDir, z.RelativeSavePath));
            var runtime = registry?.RequireZone(z.ZoneId);
            if (runtime is not null && (runtime.Entry != z || runtime.Store.SavePath != zPath))
                throw new InvalidDataException("Cross-foundation startup audit found a mismatched home store.");
            var zStore = runtime?.Store ?? LocalStore.Open(zPath);
            var zData = zStore.Read();
            zStore.ValidateOwnedAuthority();
            FormationReceiptPolicy.Validate(zData);
            CrossFoundationMigration.RequireHomeZoneBinding(zData, z.ZoneId, crossData);

            foreach (var acc in zData.Accounts)
            {
                var (decodedZone, _, _) = CrossRoleKey.Decode(acc.AccountId);
                if (decodedZone != z.ZoneId)
                    throw new InvalidDataException($"Zone {z.ZoneId} contains account {acc.AccountId} with mismatched CrossRoleKey zone {decodedZone}.");
            }

            ValidateZoneMirrorsAgainstCross(zData, z.ZoneId, crossData);

            var zWorlds = runtime?.Worlds ?? new WorldService(zStore, clock, catalogRoot);
            if (runtime is null) zWorlds.BindZoneIdentityOnly(z.ZoneId);
            zWorlds.DragonTreasure.ValidateZoneSourceReceipts(zData, z.ZoneId, crossData);
            var zDungeon = runtime?.Dungeon ?? new DungeonService(zStore, clock, new DungeonCatalog(catalogRoot),
                Path.Combine(catalogRoot, "ItemCatalog.bytes"),
                new HeroGrowth(Path.Combine(catalogRoot, "formation-catalog.json"),
                    Path.Combine(catalogRoot, "partner-development-catalog.json")), zWorlds.Forbidden);
            zDungeon.FieldFight.ValidateSourceReceipts(zData);
            zDungeon.GroupDup.ValidateSourceReceipts(zData);
            zWorlds.SoulCore.ValidateSecondaryGroupDupCarryovers(zData);
            GroupDupWeekMailService.ValidateSourceReceipts(zData);
            GroupDupTitleService.ValidateSourceReceipts(zData);
            zDungeon.DragonLegend.ValidateSourceReceipts(zData);
            DragonLegendWeekMailService.ValidateSourceReceipts(zData);
            zWorlds.ClaimCenter.ValidateSourceReceipts(zData);
            zWorlds.VoucherCampaigns.ValidateSourceReceipts(zData);
            if (zData.SevenDayRebate is not null) zWorlds.SevenDayRebate.ValidateSourceReceipts(zData);
            if (zData.Accounts.Any(a => a.World is not null)) zWorlds.Mail.ValidateZeroPurchaseSourceReceipts(zData);
            zoneSnapshots[z.ZoneId] = zData;
        }

        VoucherIssueService.ValidateCrossBatches(crossData, zoneSnapshots);
        if (crossData.GroupDup is not null || crossData.SeaTrialTeam is not null || crossData.DragonLegend is not null || crossData.FieldFight is not null || prior is not null ||
            zoneSnapshots.Values.Any(z => z.Operations.Values.Any(SeaTrialTeamService.IsHomeReceipt)))
        {
            var reg = registry ?? ownerWorlds.TryResolveZoneRegistry() ?? ZoneRegistry.OpenFromPrimary(store, clock, catalogRoot, primaryWorlds: ownerWorlds);
            crossStore.ValidateGroupDupSource(crossData, zoneSnapshots);
            reg.CrossSeaTrialTeam.ValidateCrossStore(crossData, zoneSnapshots);
            if (forRestore)
                verifiedDragon = CrossDragonLegendService.VerifiedBattleSources.Validate(reg.CrossDragonLegend, crossData, zoneSnapshots, prior);
            else reg.CrossDragonLegend.ValidateCrossStore(crossData, zoneSnapshots);
            reg.CrossFieldFight.ValidateCrossStore(crossData, zoneSnapshots);
        }
        return crossData;
    }

    private static void ValidateZoneMirrorsAgainstCross(SaveData zoneData, uint zoneId, CrossSaveData crossData)
    {
        var audit = zoneData.FormationReceiptAudit;
        foreach (var (key, op) in zoneData.Operations.Where(p => IsMirrorReceipt(p.Value)))
        {
            var m = op.CrossMirrorReceipt!;
            if (m.HomeZoneId != zoneId ||
                !crossData.Operations.TryGetValue(m.CrossOperationKey, out var crossOp) ||
                crossOp.PayloadSha256 != m.CrossOperationSha256)
                throw new InvalidDataException($"Home-zone {zoneId} mirror receipt {key} has no matching signed CrossWorldStore operation.");

            if (audit is not null &&
                (m.BeforeReceiptCount < 0 || m.BeforeReceiptCount >= audit.CurrentReceipts.Length ||
                 audit.CurrentReceipts[m.BeforeReceiptCount].OperationKey != key ||
                 FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..m.BeforeReceiptCount]) != m.BeforeReceiptSha256))
                throw new InvalidDataException($"Home-zone {zoneId} mirror receipt {key} prefix hash mismatch.");
        }
    }
}
