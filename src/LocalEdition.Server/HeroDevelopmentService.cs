using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.HeroBreakthrough.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record PlayerLevelSetRequest(string OpId, uint Level);
public sealed record HeroDevelopmentSummary(string InstanceId, uint DefinitionId, uint Level, uint BreakthroughLevel,
    string Attack, string Health, string PhysicalDefense, string MagicDefense, string CombatPower,
    uint DestinyLevel, uint DestinyProgress, uint DestinyDay, uint AwakeningLevel, IReadOnlyList<uint> AwakeningItemIds);
public sealed record SoulStarSummary(uint Position, uint Level, uint Experience);
public sealed record SoulGridSummary(uint Position, uint Type, uint Level, uint Experience);
public sealed record PartnerTalentSummary(uint Id, string Name, string Description);
public sealed record OrdinaryPartnerSummary(string InstanceId, uint DefinitionId, string Name, uint Level, string Experience,
    uint BreakthroughLevel, uint FengshenLevel, string Attack, string Health, string PhysicalDefense, string MagicDefense,
    string CombatPower, uint DestinyLevel, uint DestinyProgress, uint AwakeningLevel, IReadOnlyList<uint> AwakeningItemIds,
    IReadOnlyList<SoulStarSummary> SoulStars, IReadOnlyList<SoulGridSummary> SoulGrids, IReadOnlyList<PartnerTalentSummary> Talents);
public sealed record PartnerCollectionSummary(int Capacity, int OwnedCount, IReadOnlyList<OrdinaryPartnerSummary> Partners);
public sealed record HeroDevelopmentState(string AccountId, string PlayerId, string Name, uint PlayerLevel, string Experience,
    HeroDevelopmentSummary Hero, string? OpId, uint? PreviousLevel, bool Replayed,
    IReadOnlyList<SoulStarSummary> SoulStars, IReadOnlyList<SoulGridSummary> SoulGrids);

public sealed class HeroDevelopmentService
{
    private readonly LocalStore store;
    private readonly TimeProvider clock;
    private readonly HeroGrowth growth;
    public SoulDevelopmentService Soul { get; }
    public HeroDestinyService Destiny { get; }
    public HeroAwakeningService Awakening { get; }
    public PartnerDevelopmentService Partners { get; }
    public PartnerRecoveryService Recovery { get; }
    public HeroMirrorService Mirror { get; }
    public FormationService Formation { get; }
    public EquipmentService Equipment { get; }
    public SoulBoneService SoulBones { get; }
    public TrainingService Training { get; }
    public PromotionService Promotion { get; }
    public SoulSpiritService SoulSpirit { get; }
    public PartnerStarService Stars { get; }
    public DomainAuraService DomainAura { get; }
    public HeartMethodService HeartMethods { get; }
    internal HeartMethodContext? CurrentHeartMethods(AccountRecord account) => HeartMethodService.Context(account, clock.GetUtcNow());

    public HeroDevelopmentService(LocalStore store, TimeProvider clock, HeroGrowth growth)
    {
        this.store = store; this.clock = clock; this.growth = growth;
        Soul = new(store, clock, this, growth, RandomNumberGenerator.GetInt32);
        Destiny = new(store, clock, this, growth, RandomNumberGenerator.GetInt32);
        Awakening = new(store, clock, this, growth);
        Partners = new(store, clock, this, growth);
        Recovery = new(store, clock, this, growth);
        Mirror = new(store, clock, this, growth);
        Formation = new(store, this, growth);
        Equipment = new(store, clock, this, growth);
        SoulBones = new(store, clock, this, growth);
        Training = new(store, clock, this, growth, RandomNumberGenerator.GetInt32);
        Promotion = new(store, clock, this, growth);
        SoulSpirit = new(store, clock, this, growth, RandomNumberGenerator.GetInt32);
        Stars = new();
        DomainAura = new(store, clock, this, growth);
        HeartMethods = new(store, clock, this, growth, RandomNumberGenerator.GetInt32);
    }

    public HeroDevelopmentState Read(ulong accountId)
    {
        var (_, world, hero, _, partner) = ReadRole(store.ReadBusiness(), accountId);
        return Summary(accountId, world, hero, partner, null, null, false);
    }

    public PartnerCollectionSummary ReadPartners(ulong accountId)
    {
        var (_, world, _, states, _) = ReadRole(store.ReadBusiness(), accountId);
        var owned = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToArray();
        var statesById = PartnerDevelopmentService.IndexStatesById(states.States);
        return new(PartnerCatalog.MaximumOwnedCount, owned.Length, owned.Where(hero => hero.HeroInstanceId != 1).OrderBy(hero => hero.HeroInstanceId)
            .Select(hero =>
            {
                var state = PartnerDevelopmentService.GetSingleState(statesById, hero.HeroInstanceId);
                return new OrdinaryPartnerSummary(Number(hero.HeroInstanceId), hero.HeroDefinitionId,
                    growth.Partners.ByDefinition(hero.HeroDefinitionId).Name, hero.Level, Number(hero.Experience), hero.BreakthroughLevel,
                    hero.AscensionLevel, Number(hero.Attack), Number(hero.Health), Number(hero.PhysicalDefense), Number(hero.MagicDefense),
                    Number(hero.CombatPower), hero.DestinyLevel, hero.DestinyProgress, hero.AwakeningLevel, hero.AwakeningItemIds.ToArray(),
                    state.SoulStars.Select(star => new SoulStarSummary(star.Position, star.Level, star.Experience)).ToArray(),
                    state.SoulGrids.Select(grid => new SoulGridSummary(grid.Position, grid.Type, grid.Level, grid.Experience)).ToArray(),
                    growth.Partners.ActiveTalentIds(hero).Select(id => growth.Partners.Talents.Talent(id))
                        .Select(talent => new PartnerTalentSummary(talent.Id, talent.Name, talent.Description)).ToArray());
            }).ToArray());
    }

    public HeroDevelopmentState SetPlayerLevel(ulong accountId, PlayerLevelSetRequest request)
    {
        if (!Guid.TryParseExact(request.OpId, "D", out var operationId) || request.Level is < 1 or > 180)
            throw new CommandRejectedException(ResultCode.BadPayload, "Manual level requires a UUID operation ID and level 1 through 180.");
        var canonical = new PlayerLevelSetRequest(operationId.ToString("D"), request.Level);
        var key = $"{accountId}/admin.level.set/{Convert.ToHexString(operationId.ToByteArray())}";
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(canonical)));
        return store.CommitWithBattleEquipmentKeys(accountId, (data, equipmentKeys) =>
        {
            var (account, world, hero, partners, partner) = ReadRole(data, accountId, committedEquipmentKeys: equipmentKeys);
            if (data.Operations.TryGetValue(key, out var committed))
            {
                if (committed.RequestSha256 != hash)
                    throw new CommandRejectedException(ResultCode.RequestConflict, "Manual level operation ID was committed with different parameters.");
                var original = JsonSerializer.Deserialize<HeroDevelopmentState>(committed.Response)
                    ?? throw new InvalidDataException("Committed manual-level audit is null.");
                return Summary(accountId, world, hero, partner, canonical.OpId, original.PreviousLevel, true);
            }
            var previous = world.Profile.Baseline.Role.Level;
            var higher = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes)
                .FirstOrDefault(row => row.HeroInstanceId != 1 && row.Level > request.Level);
            if (higher is not null)
                throw new CommandRejectedException(ResultCode.BadPayload,
                    $"目标玩家等级低于已持有伙伴 {higher.HeroInstanceId}（当前{higher.Level}级），请保留不低于该伙伴的等级。");
            var formationError = FormationRules.Error(world.Formation.Baseline.Formations[0],
                world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToArray(), request.Level);
            if (formationError is not null) throw new CommandRejectedException(ResultCode.InvalidFormation, formationError);
            world.Profile.Baseline.Role.Level = request.Level;
            world.Profile.Baseline.Experience = 0;
            hero.Level = request.Level;
            hero.Experience = 0;
            growth.ApplyFormation(world, partners, HeartMethodService.Context(account, clock.GetUtcNow()));
            account.World = world.ToByteArray();
            _ = ReadRole(data, accountId, committedEquipmentKeys: equipmentKeys);
            var response = Summary(accountId, world, hero, partner, canonical.OpId, previous, false);
            data.Operations.Add(key, new OperationRecord
            {
                RequestSha256 = hash, Response = JsonSerializer.SerializeToUtf8Bytes(response),
                CommittedAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds()
            });
            return response;
        });
    }

    public BreakthroughHeroResponse Breakthrough(ulong accountId, BreakthroughHeroRequest request)
    {
        if (request.OperationId.Length != 16 || request.HeroInstanceId == 0)
            throw new CommandRejectedException(ResultCode.BadPayload, "Breakthrough requires a 16-byte operation ID and hero instance ID.");
        if (request.HeroInstanceId != 1) return Partners.Breakthrough(accountId, request);
        var key = $"{accountId}/73/{Convert.ToHexString(request.OperationId.Span)}";
        var hash = Convert.ToHexString(SHA256.HashData(request.ToByteArray()));
        return store.CommitWithBattleEquipmentKeys(accountId, (data, equipmentKeys) =>
        {
            var (account, world, hero, partners, partner) = ReadRole(data, accountId, committedEquipmentKeys: equipmentKeys);
            if (data.Operations.TryGetValue(key, out var committed))
            {
                if (committed.RequestSha256 != hash)
                    throw new CommandRejectedException(ResultCode.RequestConflict, "Breakthrough operation ID was committed with different parameters.");
                var response = BreakthroughHeroResponse.Parser.ParseFrom(committed.Response);
                if (hero.BreakthroughLevel != response.PreviousLevel + 1)
                    throw new CommandRejectedException(ResultCode.RequestConflict,
                        $"Historical breakthrough +{response.PreviousLevel} cannot describe current +{hero.BreakthroughLevel}; refresh hero state.");
                Reconcile(response, world, hero);
                response.Replayed = true;
                return response;
            }
            if (request.HeroInstanceId != hero.HeroInstanceId)
                throw new CommandRejectedException(ResultCode.InvalidRoleSelection, "Only the saved protagonist instance 1 is supported.");
            if (hero.BreakthroughLevel >= growth.Partners.MaximumBreakthrough(hero.HeroDefinitionId))
                throw new CommandRejectedException(ResultCode.UnsupportedCommand, "Protagonist breakthrough is already at its source definition limit.");
            var row = growth.Partners.Breakthrough(hero.HeroDefinitionId, hero.BreakthroughLevel + 1);
            if (world.Profile.Baseline.Role.Level < 5 || hero.Level < row.MinimumLevel)
                throw new CommandRejectedException(ResultCode.HeroBreakthroughLevelNotEnough,
                    $"Breakthrough +{row.Level} requires player level 5 and hero level {row.MinimumLevel}.");
            var stone = world.Inventory.Baseline.Items.SingleOrDefault(item => item.ItemId == 40005);
            if (stone is null || stone.Quantity < row.StoneCost)
                throw new CommandRejectedException(ResultCode.HeroBreakthroughStoneNotEnough, $"Breakthrough requires {row.StoneCost} stones.");
            var coins = world.Wallet.Baseline.Currencies.Single(currency => currency.CurrencyId == 2);
            if (coins.Balance < row.CoinCost)
                throw new CommandRejectedException(ResultCode.HeroBreakthroughSoulCoinNotEnough, $"Breakthrough requires {row.CoinCost} soul coins.");
            stone.Quantity -= row.StoneCost;
            if (stone.Quantity == 0) world.Inventory.Baseline.Items.Remove(stone);
            coins.Balance -= row.CoinCost;
            var previous = hero.BreakthroughLevel;
            hero.BreakthroughLevel++;
            growth.ApplyFormation(world, partners, HeartMethodService.Context(account, clock.GetUtcNow()));
            account.World = world.ToByteArray();
            var result = new BreakthroughHeroResponse { OperationId = request.OperationId, PreviousLevel = previous };
            Reconcile(result, world, hero);
            data.Operations.Add(key, new OperationRecord
            {
                RequestSha256 = hash, Response = result.ToByteArray(), CommittedAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds()
            });
            return result;
        });
    }

    internal (AccountRecord Account, EnterWorldResponse World, HeroSummary Hero,
        GetPartnerDevelopmentStateResponse Partners, PartnerDevelopmentState Partner) ReadRole(SaveData data, ulong accountId, ulong heroId = 1,
            bool allowExperienceCultivation = false, DateTimeOffset? projectionTime = null, bool soulToolAuditAlreadyChecked = false,
            IReadOnlyList<string>? committedEquipmentKeys = null, bool usePublishedPaidHistory = false)
    {
        if (accountId == 0)
            throw new CommandRejectedException(ResultCode.AuthenticationRequired, "Hero management requires an authenticated account.");
        var account = data.Accounts.SingleOrDefault(row => row.AccountId == accountId)
            ?? throw new CommandRejectedException(ResultCode.InvalidCredentials, "Hero account is absent from the save.");
        if (account.World is null)
            throw new CommandRejectedException(ResultCode.RoleRequired, "Hero management requires an existing role.");
        var world = EnterWorldResponse.Parser.ParseFrom(account.World);
        var profile = world.Profile?.Baseline;
        if (profile?.Role?.PlayerId != accountId || profile.Role.Level is < 1 or > 180 ||
            (profile.Role.Level == 180 ? profile.Experience != 0 : profile.Experience >= growth.RequiredExperience(profile.Role.Level)))
            throw new InvalidDataException("Saved player identity or level/experience cursor is invalid.");
        var heroes = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToArray();
        if (heroes.Length > PartnerCatalog.MaximumOwnedCount)
            throw new InvalidDataException("Saved protagonist, partner capacity or allocation cursor is invalid.");
        var heroesById = new Dictionary<ulong, HeroSummary>(heroes.Length);
        var hasOutOfCursor = false;
        var nextHeroId = account.NextHeroInstanceId;
        foreach (var row in heroes)
        {
            if (row.HeroInstanceId == 0 || !heroesById.TryAdd(row.HeroInstanceId, row))
                throw new InvalidDataException("Saved protagonist, partner capacity or allocation cursor is invalid.");
            if (nextHeroId is not null && row.HeroInstanceId >= nextHeroId.Value)
                hasOutOfCursor = true;
        }
        heroesById.TryGetValue(1, out var hero);
        if (hero is null || !DivinitySourceCatalog.IsProtagonistDefinition(hero.HeroDefinitionId) ||
            (nextHeroId is null ? heroes.Length != 1 : nextHeroId.Value < 2 || hasOutOfCursor))
            throw new InvalidDataException("Saved protagonist, partner capacity or allocation cursor is invalid.");
        DivinitySourceCatalog.ValidateWorld(world);
        var rawOffensive = DivinityWireProtocol.ReadRawOffensiveAura(hero);
        if (account.ProtagonistOffensiveAura != rawOffensive ||
            account.ProtagonistOffensiveAura && !DivinitySourceCatalog.IsRainbowProtagonistDefinition(hero.HeroDefinitionId))
            throw new InvalidDataException("Saved protagonist rainbow aura state disagrees with hero identity.");
        var litDivinity = world.Divinity.Baseline.LitNodeCount;
        if (account.DivinityFailedAttempts != 0 &&
            (litDivinity < DivinitySourceCatalog.LegacyMaxNodeLevel || litDivinity >= DivinitySourceCatalog.MaxNodeLevel))
            throw new InvalidDataException("Saved divinity failure counter is non-zero outside extended nodes 81..130.");
        if (hero.Level != profile.Role.Level || hero.Experience != 0)
            throw new InvalidDataException("Saved protagonist and player levels are inconsistent or protagonist experience is nonzero.");
        var formations = world.Formation.Baseline.Formations;
        if (world.Formation.Baseline.Heroes.Count != 0 || formations.Count != 1)
            throw new InvalidDataException("Saved login formation does not match the complete formation contract.");
        var formationError = FormationRules.Error(formations[0], heroes, profile.Role.Level);
        if (formationError is not null) throw new InvalidDataException(formationError);
        if (hero.StarLevel != 0 || hero.AscensionLevel != 0 || hero.GoldAdvanced || hero.SoulSpirits.Count != 0)
            throw new CommandRejectedException(ResultCode.UnsupportedCommand, "Protagonist star, fengshen, gold and soul-spirit systems are not implemented.");
        growth.Partners.ValidateBreakthrough(hero, profile.Role.Level);
        var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState!);
        if (partners.States.Count != heroes.Length)
            throw new InvalidDataException("Saved ordinary partners and development states have different identities.");
        var statesById = new Dictionary<ulong, PartnerDevelopmentState>(partners.States.Count);
        foreach (var row in partners.States)
            if (!heroesById.ContainsKey(row.HeroInstanceId) || !statesById.TryAdd(row.HeroInstanceId, row))
                throw new InvalidDataException("Saved ordinary partners and development states have different identities.");
        foreach (var ordinary in heroes)
        {
            if (ordinary.HeroInstanceId == 1) continue;
            var state = statesById[ordinary.HeroInstanceId];
            growth.Partners.Validate(ordinary, profile.Role.Level, state);
            growth.Cultivation.Validate(state, ordinary);
            if (!PartnerCatalog.IsMaterialDefinition(ordinary.HeroDefinitionId))
            {
                growth.Awakening.Validate(ordinary);
            }
            growth.ValidateMaterialProjection(ordinary, state);
        }
        InventoryRewards.ValidateEquipment(account, world);
        foreach (var item in world.Equipment.SelectMany(block => block.BaselineChunk.Equipment)) growth.Equipment.Validate(item);
        EquipmentService.ValidateInvestments(account, world, growth.Equipment);
        if (committedEquipmentKeys is null) EquipmentService.ValidatePaidHistory(data,account,world,growth.Equipment);
        else EquipmentService.ValidatePaidHistoryWithCommittedKeys(data,account,world,growth.Equipment,committedEquipmentKeys);
        SoulBoneService.ValidateShape(account, world);
        SoulBoneService.ValidateInvestments(account, world, growth.SoulBones);
        HiddenWeaponService.ValidateState(account, world, growth.HiddenWeapons);
        SoulToolService.ValidateInvestments(account,world);
        DivineWingService.ValidateInvestments(account,world);
        if (soulToolAuditAlreadyChecked) store.ValidateDraftPaidSoulToolHistory(data, account, world);
        else if (usePublishedPaidHistory) store.ValidatePublishedPaidSoulToolHistory(data, account, world);
        else SoulToolService.ValidateHistory(data,account,world);
        foreach (var owned in heroes)
        {
            growth.Training.Validate(owned, statesById[owned.HeroInstanceId]);
            growth.Promotion.Validate(owned, profile.Role.Level);
        }
        TrainingService.ValidateInvestments(account, world, partners, growth.Training);
        PromotionService.ValidateInvestments(account, world, growth.Promotion);
        SoulSpiritService.ValidateState(data, accountId, world);
        PartnerStarService.ValidateState(data,accountId,world);
        var partner = statesById[1];
        growth.Cultivation.Validate(partner, hero);
        growth.Awakening.Validate(hero);
        var marks = world.Formation.Baseline.MarkedAwakeningItemIds;
        if (marks.Distinct().Count() != marks.Count || marks.Any(id => !growth.Awakening.Items.Any(item => item.DefinitionId == id)))
            throw new InvalidDataException("Saved awakening marks contain repeated or unknown material IDs.");
        if (!heroesById.TryGetValue(heroId, out var target))
            throw new CommandRejectedException(ResultCode.InvalidRoleSelection, $"Hero instance {heroId} is not currently owned.");
        if (PartnerCatalog.IsMaterialDefinition(target.HeroDefinitionId) && !allowExperienceCultivation)
            throw new CommandRejectedException(ResultCode.UnsupportedCommand,
                "This entry is not open to experience-material partners.");
        // A complete publication supplies one captured time for both panel and Growth projection.
        growth.ApplyFormation(world, partners, HeartMethodService.Context(account, projectionTime ?? clock.GetUtcNow()));
        return (account, world, target, partners, statesById[heroId]);
    }

    private static void Reconcile(BreakthroughHeroResponse response, EnterWorldResponse world, HeroSummary hero)
    {
        response.Hero = hero.Clone();
        response.BreakthroughStone = new ItemStack
        {
            ItemId = 40005,
            Quantity = world.Inventory.Baseline.Items.SingleOrDefault(item => item.ItemId == 40005)?.Quantity ?? 0
        };
        response.SoulCoin = world.Wallet.Baseline.Currencies.Single(currency => currency.CurrencyId == 2).Clone();
        response.RemovedHeroInstanceIds.Clear();
        response.Formation = world.Formation.Baseline.Clone();
        response.Formation.Heroes.Add(world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Select(row => row.Clone()));
    }

    internal static void ValidateFormationReceipt(FormationBaseline formation, HeroSummary target)
    {
        if (formation is null || formation.Heroes.Count is < 1 or > PartnerCatalog.MaximumOwnedCount || formation.Formations.Count != 1)
            throw new InvalidDataException("Cultivation receipt lacks a complete, unique authoritative hero collection and protagonist power.");
        var seenIds = new HashSet<ulong>(formation.Heroes.Count);
        HeroSummary? protagonist = null;
        var hasTarget = false;
        foreach (var row in formation.Heroes)
        {
            if (row.HeroInstanceId == 0 || !seenIds.Add(row.HeroInstanceId) || row.HeroDefinitionId == 0 ||
                row.Level is < 1 or > 180 || row.AwakeningItemIds.Count != 4 || row.CombatPower == 0)
                throw new InvalidDataException("Cultivation receipt lacks a complete, unique authoritative hero collection and protagonist power.");
            if (row.HeroInstanceId == 1) protagonist = row;
            if (!hasTarget && row.HeroInstanceId == target.HeroInstanceId && row.Equals(target)) hasTarget = true;
        }
        if (!hasTarget)
            throw new InvalidDataException("Cultivation receipt lacks a complete, unique authoritative hero collection and protagonist power.");
        if (protagonist is null || !DivinitySourceCatalog.IsProtagonistDefinition(protagonist.HeroDefinitionId))
            throw new InvalidDataException("Cultivation receipt lacks its protagonist.");
        var lineup = formation.Formations[0];
        var error = FormationRules.Error(lineup, formation.Heroes, protagonist.Level);
        if (error is not null) throw new InvalidDataException(error);
        var active = lineup.MainHeroInstanceIds.Where(id => id != 0).ToHashSet();
        ulong power = 0;
        foreach (var hero in formation.Heroes)
            if (active.Contains(hero.HeroInstanceId))
                power = checked(power + hero.CombatPower);
        if (formation.CombatPower != checked(power + FormationHiddenWeaponPower.Contribution(formation)))
            throw new InvalidDataException("Cultivation receipt formation power does not match its active heroes.");
    }

    internal static void ValidateBreakthroughReceipt(byte[] receipt, ByteString operationId)
    {
        BreakthroughHeroResponse value;
        try { value = BreakthroughHeroResponse.Parser.ParseFrom(receipt); }
        catch (InvalidProtocolBufferException error) { throw new InvalidDataException("Saved protagonist breakthrough receipt is invalid protobuf.", error); }
        if (value.Hero is null || value.Hero.HeroInstanceId != 1 || !DivinitySourceCatalog.IsProtagonistDefinition(value.Hero.HeroDefinitionId) ||
            value.PreviousLevel >= 18 || value.Hero.BreakthroughLevel != value.PreviousLevel + 1 || value.Replayed ||
            !value.OperationId.Equals(operationId) || value.RemovedHeroInstanceIds.Count != 0 ||
            value.BreakthroughStone?.ItemId != 40005 || value.SoulCoin?.CurrencyId != 2)
            throw new InvalidDataException("Saved protagonist breakthrough receipt has invalid identity or mutation fields.");
        ValidateFormationReceipt(value.Formation, value.Hero);
    }

    private static HeroDevelopmentState Summary(ulong accountId, EnterWorldResponse world, HeroSummary hero, PartnerDevelopmentState partner,
        string? operationId, uint? previousLevel, bool replayed) => new(Number(accountId), Number(world.Profile.Baseline.Role.PlayerId),
        world.Profile.Baseline.Role.Name, world.Profile.Baseline.Role.Level, Number(world.Profile.Baseline.Experience),
        new HeroDevelopmentSummary(Number(hero.HeroInstanceId), hero.HeroDefinitionId, hero.Level, hero.BreakthroughLevel,
            Number(hero.Attack), Number(hero.Health), Number(hero.PhysicalDefense), Number(hero.MagicDefense), Number(hero.CombatPower),
            hero.DestinyLevel, hero.DestinyProgress, hero.DestinyDay, hero.AwakeningLevel, hero.AwakeningItemIds.ToArray()),
        operationId, previousLevel, replayed,
        partner.SoulStars.OrderBy(row => row.Position).Select(row => new SoulStarSummary(row.Position, row.Level, row.Experience)).ToArray(),
        partner.SoulGrids.OrderBy(row => row.Position).Select(row => new SoulGridSummary(row.Position, row.Type, row.Level, row.Experience)).ToArray());

    private static string Number(ulong value) => value.ToString(CultureInfo.InvariantCulture);
}
