using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Community.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    private readonly LocalStore _store;
    private readonly TimeProvider _clock;
    private readonly ArenaCatalog _catalog;
    private readonly AcquisitionRewards _rewards;
    private readonly HeroGrowth _growth;
    private readonly DungeonCatalog _dungeons;
    private readonly DungeonService _battle;
    private readonly uint[] _items;
    private readonly Func<int, int> _rewardDraw;
    private readonly Func<int, int> _battleDraw;
    private uint _homeZoneId = 1;
    private string _homeZoneName = "本地区";
    internal void BindHomeZone(uint zoneId, string name) { _homeZoneId = zoneId; _homeZoneName = name; }
    public ArenaCatalog Catalog => _catalog;
    public ArenaService(LocalStore store, TimeProvider clock, string catalogRoot, Func<int, int>? rewardDraw = null, Func<int, int>? battleDraw = null)
    {
        _store = store;
        _clock = clock;
        _rewardDraw = rewardDraw ?? RandomNumberGenerator.GetInt32;
        _battleDraw = battleDraw ?? RandomNumberGenerator.GetInt32;
        _catalog = new(catalogRoot);
        _rewards = new(catalogRoot);
        _growth = new(Path.Combine(catalogRoot, "formation-catalog.json"), Path.Combine(catalogRoot, "partner-development-catalog.json"));
        _dungeons = new(catalogRoot);
        _battle = new(store, clock, _dungeons, Path.Combine(catalogRoot, "ItemCatalog.bytes"), _growth);
        _items = ClientItems(catalogRoot);
    }
    private static uint[] ClientItems(string root) => DLHH.Protocol.Catalog.V1.ClientItemCatalog.Parser.ParseFrom(File.ReadAllBytes(Path.Combine(root, "ItemCatalog.bytes"))).Definitions.Select(v => v.DefinitionId).ToArray();
    public static ArenaWorldState NewWorld() => new()
    {
        RuleVersion = ArenaCatalog.Version,
        SourceSha256 = ArenaCatalog.ManifestSha256,
        NextRank = 5001,
        NextBattleSequence = 1,
        NextPurchaseSequence = 1,
        Ranks = Enumerable.Range(1, 5000).ToDictionary(i => (uint)i, i => new ArenaSeat(true, (ulong)i)),
        Settlements = []
    };
    public static void RequireCurrent(SaveData data)
    {
        if (data.Arena is null)
            throw new InvalidDataException("Arena is not activated. Run --migrate-arena <explicit-save-path>; historical ranks, rewards and task events will not be inferred.");
        ValidateShape(data);
    }
    private static AccountRecord Account(SaveData data, ulong id) => data.Accounts.SingleOrDefault(a => a.AccountId == id) ?? throw Reject(ResultCode.InvalidCredentials, "The arena account does not exist.");
    private static EnterWorldResponse World(AccountRecord account) => account.World is null ? throw Reject(ResultCode.RoleRequired, "Arena requires an actual created role.") : EnterWorldResponse.Parser.ParseFrom(account.World);
    private (AccountRecord Account, EnterWorldResponse World) Read(SaveData data, ulong id, DateTimeOffset now,
        IReadOnlyList<string>? equipmentKeys = null, DungeonService.BattleTrainingInputs? training = null) =>
        ReadPrepared(data, id, now, out _, equipmentKeys, training);

    private (AccountRecord Account, EnterWorldResponse World) ReadPrepared(SaveData data, ulong id, DateTimeOffset now,
        out IReadOnlyList<BattleCombatant> actors, IReadOnlyList<string>? equipmentKeys = null, DungeonService.BattleTrainingInputs? training = null)
    {
        RequireCurrent(data);
        var account = Account(data, id);
        var world = World(account);
        var profile = world.Profile.Baseline;
        if (profile.Role.PlayerId != id || profile.Role.Level is < 1 or > 180 ||
            (profile.Role.Level == 180 ? profile.Experience != 0 : profile.Experience >= _dungeons.Experience.Levels.Single(l => l.Level == profile.Role.Level + 1).EffectiveExperience))
            throw new InvalidDataException("Arena saved player identity/level/experience differs from the actual published progression source.");
        if (world.Profile.Baseline.Role.Level < 10)
            throw Reject(ResultCode.UnsupportedCommand, "普通竞技场10级开启。");
        if (world.Wallet.Baseline.Currencies.Count(c => c.CurrencyId == 59) != 1)
            throw new InvalidDataException("Arena requires an explicit reputation59 balance; run the backed-up arena migration.");
        ResourceRecovery.Settle(world, now);
        actors = Prepare(data, account, world, now, equipmentKeys: equipmentKeys, training: training);
        return (account, world);
    }
    private void Enroll(SaveData data, AccountRecord account, EnterWorldResponse world, long now)
    {
        if (account.Arena is not null)
            return;
        ValidateQuotaState(world.Shop.Baseline, LegacyPurchases(data, account.AccountId), null, 0, now, null);
        var state = data.Arena!;
        var rank = state.NextRank;
        state.NextRank = checked(rank + 1);
        state.Ranks.Add(rank, new(false, account.AccountId));
        account.Arena = new()
        {
            InitialShop = world.Shop.Baseline.ToByteArray(),
            InitialRank = rank,
            Rank = rank,
            HighestRank = rank,
            EnrolledAtMs = now,
            Candidates = []
        };
    }
    public GetArenaSnapshotResponse Snapshot(ulong accountId) => _store.CommitWithBattleEquipmentOwners((data, equipmentKeys) =>
    {
        var now = _clock.GetUtcNow();
        SettleDue(data, now);
        var (account, world) = ReadPrepared(data, accountId, now, out var selfActors, equipmentKeys(accountId));
        Enroll(data, account, world, now.ToUnixTimeMilliseconds());
        RecruitService.Settle(world.Shop.Baseline, now);
        var state = Projection(data, account, world, true, now, equipmentKeys, selfActors);
        account.World = world.ToByteArray();
        return new GetArenaSnapshotResponse { State = state };
    });
    public ListArenaRankingsResponse Rankings(ulong accountId) => _store.CommitWithBattleEquipmentOwners((data, equipmentKeys) =>
    {
        var now = _clock.GetUtcNow();
        SettleDue(data, now);
        var (account, world) = ReadPrepared(data, accountId, now, out var selfActors, equipmentKeys(accountId));
        Enroll(data, account, world, now.ToUnixTimeMilliseconds());
        RecruitService.Settle(world.Shop.Baseline, now);
        var response = new ListArenaRankingsResponse { State = Projection(data, account, world, true, now, equipmentKeys, selfActors) };
        response.Rankings.Add(data.Arena!.Ranks.Where(p => p.Key <= 1000).OrderBy(p => p.Key)
            .Select(p => WithLiveRankingTitle(data, Player(data, p.Value, p.Key, false, now, equipmentKeys), now)));
        account.Arena!.RankingCandidates = data.Arena.Ranks.Where(p => p.Key <= 1000).ToDictionary(p => p.Key, p => p.Value);
        account.World = world.ToByteArray();
        return response;
    });
    private static ArenaPlayer WithLiveRankingTitle(SaveData data, ArenaPlayer player, DateTimeOffset now)
    {
        if (!player.Robot)
            player.ActiveTitleId = TitleService.RankingTitleId(data, Account(data, player.PlayerId), now);
        return player;
    }
    public GetPublicPlayerFormationResponse Formation(ulong accountId, GetPublicPlayerFormationRequest request) => _store.CommitWithBattleEquipmentOwners((data, equipmentKeys) =>
    {
        if (request.TargetZoneId != 0 && request.TargetZoneId != _homeZoneId || request.TargetRank == 0 || !request.TargetRobot && request.TargetPlayerId == 0)
            throw Reject(ResultCode.BadPayload, "竞技阵容目标身份不完整或不属于本地区。");
        var now = _clock.GetUtcNow();
        SettleDue(data, now);
        var (account, world) = Read(data, accountId, now, equipmentKeys(accountId));
        if (account.Arena is null)
            throw Reject(ResultCode.RequestConflict, "先读取真实竞技候选。");
        var seat = Target(data, account, request.TargetRank, request.TargetRobot, request.TargetPlayerId, inspect: true);
        var result = new GetPublicPlayerFormationResponse { Player = Player(data, seat, request.TargetRank, true, now, equipmentKeys) };
        account.World = world.ToByteArray();
        return result;
    });

    internal ArenaPlayer InspectPublicPlayer(SaveData data, ulong roleAccountId, uint zoneId, string zoneName, uint rank,
        DateTimeOffset now, IReadOnlyList<string> equipmentKeys)
    {
        var account = Account(data, roleAccountId);
        var world = World(account);
        var player = PlayerForWorld(data, account, world, rank, lineup: true, now, equipmentKeys: equipmentKeys);
        player.ZoneId = zoneId;
        player.ZoneName = zoneName;
        return player;
    }
    private ArenaState Projection(SaveData data, AccountRecord account, EnterWorldResponse world, bool publish, DateTimeOffset now,
        Func<ulong,IReadOnlyList<string>>? equipmentKeys = null, IReadOnlyList<BattleCombatant>? selfActors = null)
    {
        var record = account.Arena!;
        var result = new ArenaState
        {
            Rank = record.Rank,
            HighestRank = record.HighestRank,
            Prestige = Currency(world, 59),
            Energy = Currency(world, 8),
            SeriesVisible = true,
            RulerOpen = data.Ruler is not null,
            SeriesUnlocked = world.Profile.Baseline.Role.Level >= 40 || world.Profile.Baseline.VipLevel >= 4
        };
        var ranks = new HashSet<uint> { record.Rank };
        foreach (var delta in new[] { 1, 2, 5, 10, 20, 50, 100 })
            foreach (var sign in new[] { -1, 1 })
            {
                var r = (long)record.Rank + delta * sign;
                if (r >= 1 && r < data.Arena!.NextRank && (r > 10 || record.Rank <= 20))
                    ranks.Add((uint)r);
            }
        var half = record.Rank / 2;
        if (half >= 1 && (half > 10 || record.Rank <= 20))
            ranks.Add(half);
        if (publish)
            record.Candidates = ranks.Where(r => r != record.Rank).ToDictionary(r => r, r => data.Arena!.Ranks[r]);
        // Enrollment and recruit settlement do not change the accepted combat inputs.
        result.Opponents.Add(ranks.Order().Select(rank =>
        {
            if (rank != record.Rank) return Player(data, data.Arena!.Ranks[rank], rank, false, now, equipmentKeys);
            return selfActors is null
                ? PlayerForWorld(data, account, world, rank, false, now, equipmentKeys: equipmentKeys?.Invoke(account.AccountId))
                : PlayerForPreparedWorld(account, world, rank, false, selfActors);
        }));
        result.RankRewards.Add(_catalog.RankRewards.Select(r => r.Clone()));
        result.PrestigePurchases.Add(_catalog.Products.Values.Select(p => PurchaseState(world, p, now)));
        return PublishPeakRoadEntry(data, world, result);
    }
    private ArenaPlayer Player(SaveData data, ArenaSeat seat, uint rank, bool lineup, DateTimeOffset now,
        Func<ulong,IReadOnlyList<string>>? equipmentKeys = null)
    {
        if (seat.Robot) return NpcPlayer(seat, rank, lineup, _catalog.NpcActors(seat.Identity));
        var account = Account(data, seat.Identity);
        var world = World(account);
        var player = PlayerForWorld(data, account, world, rank, lineup, now, equipmentKeys: equipmentKeys?.Invoke(account.AccountId));
        if (lineup) PublishGear(player, world);
        return player;
    }
    private ArenaPlayer NpcPlayer(ArenaSeat seat, uint rank, bool lineup, IReadOnlyList<BattleCombatant> actors)
    {
        var main = actors.First();
        var value = new ArenaPlayer
        {
            PlayerId = seat.Identity,
            Robot = true,
            Rank = rank,
            Name = _catalog.NpcName(seat.Identity),
            Level = ArenaCatalog.NpcLevel(seat.Identity),
            ModelId = main.ModelId,
            AvatarId = _catalog.MonsterAppearance(main.Hero.HeroDefinitionId).Icon,
            Quality = main.DisplayQuality,
            CombatPower = actors.Aggregate(0uL, (n, a) => checked(n + a.Hero.CombatPower)),
            ZoneId = _homeZoneId,
            ZoneName = _homeZoneName
        };
        if (lineup)
            value.Lineup.Add(actors.Select(actor => new ArenaLineupMember
            {
                Position = actor.Position - 6,
                Hero = actor.Hero.Clone(),
                ModelId = actor.ModelId,
                AvatarId = _catalog.MonsterAppearance(actor.Hero.HeroDefinitionId).Icon,
                Quality = actor.DisplayQuality,
                DisplayName = _catalog.MonsterAppearance(actor.Hero.HeroDefinitionId).Name,
                Faction = actor.Faction,
                Occupation = _catalog.MonsterAppearance(actor.Hero.HeroDefinitionId).Occupation,
                SkillIds = { SkillIds(actor) }
            }));
        if (lineup) PublishGear(value, null);
        return value;
    }
    private ArenaPlayer PlayerForWorld(SaveData data, AccountRecord account, EnterWorldResponse world, uint rank, bool lineup, DateTimeOffset now,
        SoulCoreBattleRoleInputs.HistorySelection? history = null, IReadOnlyList<string>? equipmentKeys = null) =>
        PlayerForPreparedWorld(account, world, rank, lineup, Prepare(data, account, world, now, history, equipmentKeys: equipmentKeys));

    private ArenaPlayer PlayerForPreparedWorld(AccountRecord account, EnterWorldResponse world, uint rank, bool lineup, IReadOnlyList<BattleCombatant> actors)
    {
        var main = actors.Single(a => a.HiddenWeapon is null && a.Hero.HeroInstanceId == 1);
        var role = world.Profile.Baseline.Role;
        var result = new ArenaPlayer
        {
            PlayerId = account.AccountId,
            Robot = false,
            Rank = rank,
            Name = role.Name,
            Level = role.Level,
            CombatPower = world.Formation.Baseline.CombatPower,
            ModelId = main.ModelId,
            AvatarId = role.AvatarId,
            Quality = main.DisplayQuality,
            Sex = (uint)role.Sex,
            ZoneId = _homeZoneId,
            ZoneName = _homeZoneName
        };
        if (lineup)
            result.Lineup.Add(actors.Where(a => a.HiddenWeapon is null).Select(a => new ArenaLineupMember
            {
                Position = a.Position,
                Hero = a.Hero.Clone(),
                ModelId = a.ModelId,
                AvatarId = _catalog.HeroAppearance(a.Hero).Icon,
                Quality = a.DisplayQuality,
                Faction = a.Faction,
                DisplayName = a.Hero.HeroInstanceId == 1 ? role.Name : _catalog.HeroAppearance(a.Hero).Name,
                Occupation = _catalog.HeroAppearance(a.Hero).Occupation,
                SkillIds = { SkillIds(a) },
                Equipment = { world.Equipment.SelectMany(b => b.BaselineChunk.Equipment).Where(e => e.OwnerHeroInstanceId == a.Hero.HeroInstanceId).Select(e => e.Clone()) },
                SoulBones = { world.SoulBones.SelectMany(b => b.BaselineChunk.SoulBones).Where(e => e.OwnerHeroInstanceId == a.Hero.HeroInstanceId).Select(e => e.Clone()) }
            }));
        return result;
    }
    private IReadOnlyList<BattleCombatant> Prepare(SaveData data, AccountRecord account, EnterWorldResponse world, DateTimeOffset now,SoulCoreBattleRoleInputs.HistorySelection? history=null,
        FormationReceiptPolicy.StartupAudit? startupAudit = null, IReadOnlyList<string>? equipmentKeys = null,
        DungeonService.BattleTrainingInputs? training = null)
    {
        // The shared dungeon boundary validates first, then recomputes this actual account at the accepted instant.
        if (equipmentKeys is null)
            return _battle.PrepareCurrentBattlePlayers(data, account, world, now,history,dressPvp:true,startupAudit:startupAudit);
        if (history is not null || startupAudit is not null)
            throw new InvalidOperationException("Current equipment keys cannot stand in for frozen arena source history.");
        return _battle.PrepareCurrentBattlePlayersWithEquipmentKeys(data,account,world,now,equipmentKeys,dressPvp:true,training:training);
    }
    private static IEnumerable<uint> SkillIds(BattleCombatant actor) => new[] { actor.Skills.Normal.Id, actor.Skills.Ultimate.Id }.Concat(actor.Skills.Combined is null ? [] : new[] { actor.Skills.Combined.Id }).Concat(actor.Skills.SuperCombined is null ? [] : new[] { actor.Skills.SuperCombined.Id });
    private static ArenaSeat Target(SaveData data, AccountRecord account, uint rank, bool? robot = null, ulong? identity = null, bool inspect = false)
    {
        var enrolled = account.Arena;
        ArenaSeat? candidate = null;
        if (enrolled is not null)
        {
            enrolled.Candidates.TryGetValue(rank, out candidate);
            if (candidate is null && inspect)
                enrolled.RankingCandidates.TryGetValue(rank, out candidate);
        }
        if (enrolled is null || candidate is null || !data.Arena!.Ranks.TryGetValue(rank, out var current) || candidate != current ||
            robot is not null && robot != current.Robot || identity is not null && identity != current.Identity || !inspect && !current.Robot && current.Identity == account.AccountId)
            throw Reject(ResultCode.RequestConflict, "竞技目标已换位或不在本人真实候选中，请刷新列表；没有扣精力或累计日常。");
        if (!inspect && rank <= 10 && enrolled.Rank > 20)
            throw Reject(ResultCode.RequestConflict, "先进入前20名才能挑战前10名。");
        return current;
    }
    public ArenaChangedPush? Change(ulong accountId)
    {
        return _store.ReadArenaRanks(accountId) is { } state ? new()
        {
            Rank = state.Rank,
            HighestRank = state.HighestRank
        } : null;
    }
    private static ulong Currency(EnterWorldResponse world, uint id) => world.Wallet.Baseline.Currencies.Single(c => c.CurrencyId == id).Balance;
    private static ulong Items(EnterWorldResponse world, uint id) => world.Inventory.Baseline.Items.SingleOrDefault(c => c.ItemId == id)?.Quantity ?? 0;
    private static void SpendItem(EnterWorldResponse world, uint id, ulong count)
    {
        var item = world.Inventory.Baseline.Items.Single(c => c.ItemId == id);
        item.Quantity -= count;
        if (item.Quantity == 0)
            world.Inventory.Baseline.Items.Remove(item);
    }
    private static ArenaPrestigePurchaseState PurchaseState(EnterWorldResponse world, ArenaShopProduct product, DateTimeOffset now)
    {
        var p = world.Shop.Baseline.Purchases.SingleOrDefault(r => r.OfferId == product.OfferId);
        var day = now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        return new()
        {
            ProductId = product.ProductId,
            BusinessDay = uint.Parse(day, CultureInfo.InvariantCulture),
            DailyPurchased = p?.Purchased ?? 0,
            TotalPurchased = p?.TotalPurchased ?? 0
        };
    }
    private static CommandRejectedException Reject(ResultCode code, string reason) => new(code, reason);
}
