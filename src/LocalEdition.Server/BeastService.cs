using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class BeastService
{
    private readonly LocalStore store;
    private readonly TimeProvider clock;
    private readonly HeroGrowth growth;
    private readonly DungeonService dungeon;
    private readonly BeastCatalog _catalog;
    private readonly AcquisitionRewards _rewards;
    private readonly BanxiaResourceCatalog _resources;
    private readonly Func<int, int> _draw;
    internal BeastCatalog Catalog => _catalog;
    internal Func<WorldBossService>? WorldBosses { get; set; }
    private static readonly JsonSerializerOptions PayloadJson = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public BeastService(LocalStore store, TimeProvider clock, string catalogRoot,
        HeroGrowth growth, DungeonService dungeon, Func<int, int>? draw = null)
    {
        this.store = store; this.clock = clock; this.growth = growth; this.dungeon = dungeon;
        _catalog = new(catalogRoot); _rewards = new(catalogRoot); _resources = new(catalogRoot);
        _draw = draw ?? RandomNumberGenerator.GetInt32;
        _rewards.Validate(_catalog.MeritRewards.SelectMany(rule => rule.Rewards).Where(reward => reward is not null).Select(reward => reward!)
            .Concat(_catalog.PublishedShopOffers.Values.Select(offer => offer.Reward)));
    }

    public static BeastWorldState NewWorld() => new()
    {
        RuleVersion = BeastCatalog.Version, SourceSha256 = BeastCatalog.ManifestSha256,
        StateVersion = 1, NextInvasionId = 1, NextRankSequence = 1, Invasions = [], Days = []
    };

    public static BeastDayState NewDay(DateTimeOffset now) => new()
    {
        RuleVersion = BeastCatalog.Version, SourceSha256 = BeastCatalog.ManifestSha256, BusinessDay = Day(now),
        ClaimedMeritIds = [], ShopDailyPurchases = Enumerable.Range(1, 12).ToDictionary(id => (uint)id, _ => 0uL),
        ShopLifetimePurchases = Enumerable.Range(1, 12).ToDictionary(id => (uint)id, _ => 0uL)
    };

    public GetFeatureViewResponse GetView(ulong accountId, GetFeatureViewRequest request)
    {
        if (request.Feature != "large-pve" || request.View != "state")
            throw Reject(ResultCode.UnsupportedCommand, "Only the source large-pve state view is implemented.");
        return store.Commit(data =>
        {
            var (account, world, state, now) = Read(data, accountId, requireOpen: false);
            account.World = world.ToByteArray();
            return new GetFeatureViewResponse { ProjectionJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(Projection(data, account, world, state, now))) };
        });
    }

    public ExecuteFeatureActionResponse Execute(ulong accountId, ExecuteFeatureActionRequest request)
    {
        if (request.Feature != "large-pve" || request.Action is not ("share" or "beast-attack" or "claim-beast" or "claim-all-beast" or "buy-beast-shop" or "save-beast-settings"))
            throw Reject(ResultCode.UnsupportedCommand, "This large-pve action is not implemented; world-boss and social actions are not simulated.");
        if (request.OperationId.Length != 16) throw Reject(ResultCode.BadPayload, "Beast action requires a16-byte operation ID.");
        BeastActionPayload payload;
        try { payload = JsonSerializer.Deserialize<BeastActionPayload>(request.PayloadJson.Span, PayloadJson) ?? throw new JsonException("Null beast payload."); }
        catch (JsonException error) { throw new CommandRejectedException(ResultCode.BadPayload, "Malformed beast action JSON: " + error.Message); }
        ValidatePayload(request.Action, payload);
        var key = $"{accountId}/259/{Convert.ToHexString(request.OperationId.Span)}";
        var hash = Hash(request.ToByteArray());
        return store.CommitWithBattleEquipmentKeys(accountId, (data, equipmentKeys) =>
        {
            var (account, world, state, now) = Read(data, accountId, requireOpen: true);
            if (data.Operations.TryGetValue(key, out var saved))
            {
                ValidateCommitted(saved, request.OperationId, 259);
                if (saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "Beast operation ID was committed with different parameters.");
                var savedReceipt = JsonSerializer.Deserialize<BeastOperationReceipt>(saved.Response)!;
                var replay = ExecuteFeatureActionResponse.Parser.ParseFrom(savedReceipt.Response);
                _rewards.Reconcile(replay.Grant, world);
                var json = JsonNode.Parse(replay.ResultJson.Span)!.AsObject();
                json["large_pve"] = JsonSerializer.SerializeToNode(Projection(data, account, world, state, now));
                json["replayed"] = true;
                replay.ResultJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(json));
                Absolute(replay, world);
                account.World = world.ToByteArray();
                return replay;
            }
            var coreBefore=request.Action=="beast-attack"?DungeonService.CoreContext(account):null;
            var titleBefore=request.Action=="beast-attack"?TitleEffects.Capture(account,world,now):null;
            var result = new BeastActionOutcome();
            switch (request.Action)
            {
                case "share":
                {
                    var invasion = LiveInvasion(state, payload.invasion_id, now);
                    if (invasion.OwnerAccountId != accountId || invasion.Shared)
                        throw Reject(ResultCode.RequestConflict, "Only the owner can share an unshared living invasion.");
                    DailyTaskService.EnsureDay(account,world,now);
                    invasion.Shared = true;
                    DailyTaskService.Record(account,DailyTaskService.BeastShareCounter,1);
                    break;
                }
                case "beast-attack":
                    AttackAt(data, account, world, state, now, payload, result, checked((ulong)data.Operations.Count + 1), _draw,
                        () => dungeon.PrepareCurrentBattlePlayersWithEquipmentKeys(data, account, world, now, equipmentKeys));
                    break;
                case "claim-beast":
                case "claim-all-beast":
                    Claim(data, account, world, state, payload, request.Action == "claim-all-beast", result);
                    break;
                case "buy-beast-shop":
                    Purchase(account, world, payload, result);
                    break;
                case "save-beast-settings":
                    account.BeastAutoSettings = new BeastAutoSettingsState
                    {
                        Strength = payload.auto_settings!.strength!.ToArray(),
                        AutoUseTokens = payload.auto_settings.auto_use_tokens
                    };
                    break;
            }
            state.StateVersion = checked(state.StateVersion + 1);
            var grant = _rewards.Grant(account, world, clock.GetUtcNow(), result.Rewards);
            var body = new
            {
                version = state.StateVersion, action = request.Action, damage = result.Damage, merit = result.Merit,
                honor = 0, war_merit = result.WarMerit, attack_type = payload.attack_type,
                attack_cost = result.AttackCost, auto_used_token_items = 0, defeated = result.Defeated,
                auto_can_continue = result.CanContinue, diamond_cost = 0,
                rewards = result.Rewards.Select(GrantView).ToArray(), large_pve = Projection(data, account, world, state, now),
                battle_result_base64 = result.Battle is null ? "" : Convert.ToBase64String(result.Battle.Result.ToByteArray()),
                script_signature = result.Battle is null ? "" : Convert.ToHexString(result.Battle.Result.FrozenScriptSha256.Span),
                nonce = Convert.ToHexString(request.OperationId.Span)
            };
            var response = new ExecuteFeatureActionResponse { ResultJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(body)), Grant = grant };
            Absolute(response, world);
            account.World = world.ToByteArray();
            var receipt = new BeastOperationReceipt(BeastCatalog.Version, BeastCatalog.ManifestSha256,
                request.ToByteArray(), response.ToByteArray(), result.BeforeHp, result.Battle?.RemainingHp,
                result.Battle?.Run.Actors, result.Battle?.Run.RandomDraws, result.Battle?.Run.Impacts, result.Battle?.Run.Effects,coreBefore,titleBefore);
            data.Operations.Add(key, new OperationRecord { ReceiptFormat = coreBefore is null?BeastCatalog.Version:CoreContextReceiptFormat, RequestSha256 = hash,
                Response = JsonSerializer.SerializeToUtf8Bytes(receipt),TitleContext=titleBefore, CommittedAtMs = now.ToUnixTimeMilliseconds(),
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = _resources.SourceSha256,
                TaskRuleVersion = request.Action is "share" or "beast-attack" ? TaskCatalog.Version : null,
                TaskSourceSha256 = request.Action is "share" or "beast-attack" ? TaskCatalog.ManifestSha256 : null,
                BeastRuleVersion = BeastCatalog.Version, BeastSourceSha256 = BeastCatalog.ManifestSha256 });
            if(coreBefore is not null||titleBefore is not null)store.RegisterFinalReceipt(data,key,data.Operations[key]);
            return response;
        });
    }

    private void AttackAt(SaveData data, AccountRecord account, EnterWorldResponse world, BeastWorldState state,
        DateTimeOffset now, BeastActionPayload payload, BeastActionOutcome result, ulong battleId, Func<int,int> battleDraw,
        Func<IReadOnlyList<BattleCombatant>> preparePlayers)
    {
        var invasion = LiveInvasion(state, payload.invasion_id, now);
        if (invasion.OwnerAccountId != account.AccountId && !invasion.Shared)
            throw Reject(ResultCode.RequestConflict, "This invasion has not been shared with real local accounts.");
        var cost = payload.attack_type == 1 || HalfCost(now) ? 1uL : 2uL;
        DailyTaskService.EnsureDay(account,world,now);
        SpendCurrency(world, 9, cost);
        var players = preparePlayers();
        var before = invasion.CurrentHp.ToArray();
        var battle = BeastBattleSimulation.Run(battleId, _catalog, invasion.DefinitionId,
            invasion.MonsterLevel, before, players, payload.attack_type == 2, battleDraw);
        invasion.CurrentHp = battle.RemainingHp.ToArray();
        invasion.LastAttackerAccountId = account.AccountId;
        var day = RankingDay(state, Day(now));
        if (!day.Participants.TryGetValue(account.AccountId, out var participant))
        {
            var sequence = NextRank(state);
            participant = new BeastParticipation { AccountId = account.AccountId, FrozenPlayerLevel = world.Profile.Baseline.Role.Level,
                Merit = 0, Damage = 0, MeritReachedSequence = sequence, DamageReachedSequence = sequence };
            day.Participants.Add(account.AccountId, participant);
        }
        var merit = checked(Math.Min(2000uL, battle.Damage / 1000) * (DoubleMerit(now) ? 2uL : 1uL));
        participant.Merit = checked(participant.Merit + merit);
        participant.Damage = checked(participant.Damage + battle.Damage);
        if (merit != 0) participant.MeritReachedSequence = NextRank(state);
        if (battle.Damage != 0) participant.DamageReachedSequence = NextRank(state);
        result.Damage = battle.Damage; result.Merit = merit; result.WarMerit = checked(cost * 50);
        result.AttackCost = cost; result.BeforeHp = before; result.Battle = battle;
        result.Defeated = invasion.CurrentHp.All(hp => hp == 0);
        result.CanContinue = !result.Defeated && Currency(world, 9) >= cost;
        result.Rewards.Add(Reward(60, 0, result.WarMerit));
        DailyTaskService.Record(account,DailyTaskService.BeastAttackCounter,1);
        if (result.Defeated)
        {
            result.Rewards.Add(Reward(95, 0, invasion.OwnerAccountId == account.AccountId ? 40uL : 20uL));
            if (invasion.OwnerAccountId != account.AccountId)
            {
                var owner = data.Accounts.Single(value => value.AccountId == invasion.OwnerAccountId);
                var ownerWorld = EnterWorldResponse.Parser.ParseFrom(owner.World);
                ResourceRecovery.Settle(ownerWorld, now);
                _rewards.Grant(owner, ownerWorld, clock.GetUtcNow(), [Reward(95, 0, 20)]);
                owner.World = ownerWorld.ToByteArray();
            }
        }
    }

    private void Claim(SaveData data, AccountRecord account, EnterWorldResponse world, BeastWorldState state,
        BeastActionPayload payload, bool all, BeastActionOutcome result)
    {
        var day = state.Days.GetValueOrDefault(account.BeastDay!.BusinessDay);
        var participant = day?.Participants.GetValueOrDefault(account.AccountId);
        if (participant is null) throw Reject(ResultCode.RequestConflict, "There is no actual beast participation for today's merit rewards.");
        var tier = _catalog.MeritTier(participant.FrozenPlayerLevel);
        var available = _catalog.MeritRewards.Where(rule => rule.Conditions[tier] > 0 && !account.BeastDay.ClaimedMeritIds.Contains(rule.DefinitionId) &&
            participant.Merit >= rule.Conditions[tier]).ToArray();
        var selected = all ? available : payload.definition_ids.Select(id => available.SingleOrDefault(rule => rule.DefinitionId == id)
            ?? throw Reject(ResultCode.RequestConflict, "A selected merit reward is locked or already claimed.")).ToArray();
        if (selected.Length == 0) throw Reject(ResultCode.RequestConflict, "No source merit reward is currently claimable.");
        foreach (var rule in selected)
        { account.BeastDay.ClaimedMeritIds.Add(rule.DefinitionId); result.Rewards.Add(rule.Rewards[tier]!.Clone()); }
    }

    private void Purchase(AccountRecord account, EnterWorldResponse world, BeastActionPayload payload, BeastActionOutcome result)
    {
        var id = payload.definition_ids.Single();
        if (id == 12) throw Reject(ResultCode.ActivityUnavailable, "兽族商店的本地新增兑换已下架。");
        if (!_catalog.ShopOffers.TryGetValue(id, out var offer)) throw Reject(ResultCode.BadPayload, "Unknown source beast-shop offer.");
        if (world.Profile.Baseline.Role.Level < offer.MinimumLevel) throw Reject(ResultCode.ActivityUnavailable, "The beast-shop source level has not been reached.");
        var quantity = checked((ulong)payload.count); var day = account.BeastDay!;
        if (offer.DailyLimit != 0 && checked(day.ShopDailyPurchases[id] + quantity) > offer.DailyLimit ||
            offer.TotalLimit != 0 && checked(day.ShopLifetimePurchases[id] + quantity) > offer.TotalLimit)
            throw Reject(ResultCode.ShopPurchaseLimit, "The beast-shop source purchase limit would be exceeded.");
        foreach (var cost in offer.Costs)
        {
            var amount = checked(cost.Quantity * quantity);
            if (cost.RewardType == 4) SpendItem(world, cost.DefinitionId, amount);
            else SpendCurrency(world, cost.RewardType, amount);
        }
        day.ShopDailyPurchases[id] = checked(day.ShopDailyPurchases[id] + quantity);
        day.ShopLifetimePurchases[id] = checked(day.ShopLifetimePurchases[id] + quantity);
        result.Rewards.Add(Reward(offer.Reward.RewardType, offer.Reward.DefinitionId, checked(offer.Reward.Quantity * quantity)));
    }

    public BeastDiscoveryResult Discover(SaveData data, AccountRecord account, EnterWorldResponse world, bool won, Func<int,int> discoveryDraw)
    {
        if (!won || world.Profile.Baseline.Role.Level < 35)
            return new(null, null, new(false, won, "ineligible", []));
        return DiscoverAt(data, account, world, won, discoveryDraw, clock.GetUtcNow());
    }

    internal BeastDiscoveryResult DiscoverAt(SaveData data, AccountRecord account, EnterWorldResponse world, bool won, Func<int,int> discoveryDraw, DateTimeOffset now)
    {
        if (!won || world.Profile.Baseline.Role.Level < 35)
            return new(null, null, new(false, won, "ineligible", []));
        var state = RequireState(data, account);
        var timestamp = now.ToUnixTimeMilliseconds();
        var current = state.Invasions.Values.SingleOrDefault(value => value.OwnerAccountId == account.AccountId &&
            value.ExpiresAtMs > timestamp && value.CurrentHp.Any(hp => hp > 0));
        var draws = new List<BeastDiscoveryDraw>();
        int Sample(int upper, string kind)
        {
            var value = discoveryDraw(upper);
            if (value < 0 || value >= upper) throw new InvalidDataException("Beast discovery random source returned an out-of-range sample.");
            draws.Add(new(kind, upper, value)); return value;
        }
        var appeared = Sample(10000, "discovery") < 1500;
        if (current is not null || !appeared)
            return new(current is null ? null : InvasionBytes(data, current), null,
                new(true, won, current is not null ? "existing-live-invasion" : "not-discovered", draws));
        var definition = _catalog.SelectDefinition(world.Profile.Baseline.Role.Level, upper => Sample(upper, "template"));
        var invasionId = state.NextInvasionId; state.NextInvasionId = checked(invasionId + 1);
        var invasion = new BeastInvasionState { InvasionId = invasionId, OwnerAccountId = account.AccountId,
            DefinitionId = definition.Id, MonsterLevel = world.Profile.Baseline.Role.Level,
            CurrentHp = _catalog.CreateEnemies(definition.Id, world.Profile.Baseline.Role.Level).Select(actor => actor.Hero.Health).ToArray(),
            CreatedAtMs = timestamp, ExpiresAtMs = checked(timestamp + (long)_catalog.LifetimeSeconds(definition.Quality) * 1000) };
        state.Invasions.Add(invasion.InvasionId, invasion); state.StateVersion = checked(state.StateVersion + 1);
        var json = InvasionBytes(data, invasion);
        return new(json, json, new(true, won, "created", draws));
    }

    public byte[]? CurrentInvasion(SaveData data, ulong accountId)
    {
        var state = data.Beasts ?? throw new InvalidDataException("Current beast projection requires an explicitly activated shared state.");
        var timestamp = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var current = state.Invasions.Values.SingleOrDefault(invasion => invasion.OwnerAccountId == accountId &&
            invasion.ExpiresAtMs > timestamp && invasion.CurrentHp.Any(hp => hp > 0));
        return current is null ? null : InvasionBytes(data, current);
    }

    private (AccountRecord Account, EnterWorldResponse World, BeastWorldState State, DateTimeOffset Now) Read(SaveData data, ulong id, bool requireOpen)
    {
        var account = data.Accounts.SingleOrDefault(value => value.AccountId == id) ?? throw Reject(ResultCode.InvalidCredentials, "Beast account does not exist.");
        if (account.World is null) throw Reject(ResultCode.RoleRequired, "Beast operations require a real role.");
        var state = RequireState(data, account);
        ValidateShape(data); ValidateSourceState(data, _catalog);
        var now = clock.GetUtcNow();
        WorldBosses?.Invoke().Settle(data,now);
        SettleRankings(data, now, _catalog);
        var world = EnterWorldResponse.Parser.ParseFrom(account.World);
        ResourceRecovery.Settle(world, now);
        growth.ApplyFormation(world, GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState!), HeartMethodService.Context(account, now));
        if (requireOpen && world.Profile.Baseline.Role.Level < 35) throw Reject(ResultCode.ActivityUnavailable, "Beast invasion opens at player level35.");
        ResetDay(account.BeastDay!, now);
        return (account, world, state, now);
    }

    private static BeastWorldState RequireState(SaveData data, AccountRecord account)
    {
        if (data.Beasts is null || account.BeastDay is null)
            throw new InvalidDataException("Beast state is not activated; run the explicit backed-up legacy migration before new beast operations.");
        return data.Beasts;
    }
    private static BeastInvasionState LiveInvasion(BeastWorldState state, string id, DateTimeOffset now)
    {
        if (!ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || !state.Invasions.TryGetValue(value, out var invasion) ||
            invasion.ExpiresAtMs <= now.ToUnixTimeMilliseconds() || invasion.CurrentHp.All(hp => hp == 0))
            throw Reject(ResultCode.RequestConflict, "The invasion does not exist, has expired or was already defeated.");
        return invasion;
    }
    private static BeastRankingDay RankingDay(BeastWorldState state, string day)
    {
        if (!state.Days.TryGetValue(day, out var result))
        { result = new() { BusinessDay = day, Participants = [], AwardMailIds = [] }; state.Days.Add(day, result); }
        if (result.Settled) throw new InvalidDataException("A settled beast ranking day cannot accept new attacks.");
        return result;
    }
    private static void ResetDay(BeastDayState state, DateTimeOffset now)
    {
        var day = Day(now); var comparison = string.CompareOrdinal(day, state.BusinessDay);
        if (comparison < 0) throw new InvalidDataException("Beast business day moved backwards.");
        if (comparison == 0) return;
        state.BusinessDay = day; state.ClaimedMeritIds.Clear();
        foreach (var id in state.ShopDailyPurchases.Keys) state.ShopDailyPurchases[id] = 0;
    }
    private static void ValidatePayload(string action, BeastActionPayload value)
    {
        if (value.invasion_id is null || value.definition_ids is null || value.faction != 0 ||
            value.definition_ids.Any(id => id == 0) || value.definition_ids.Distinct().Count() != value.definition_ids.Length)
            throw Reject(ResultCode.BadPayload, "Beast payload contains invalid or repeated source selectors.");
        var valid = action switch
        {
            "share" => value.auto_settings is null && value.invasion_id.Length != 0 && value.attack_type == 0 && value.definition_ids.Length == 0 && value.count == 0,
            "beast-attack" => value.auto_settings is null && value.invasion_id.Length != 0 && value.attack_type is 1 or 2 && value.definition_ids.Length == 0 && value.count == 0,
            "claim-beast" => value.auto_settings is null && value.invasion_id.Length == 0 && value.attack_type == 0 && value.definition_ids.Length != 0 && value.count == 0,
            "claim-all-beast" => value.auto_settings is null && value.invasion_id.Length == 0 && value.attack_type == 0 && value.definition_ids.Length == 0 && value.count == 0,
            "buy-beast-shop" => value.auto_settings is null && value.invasion_id.Length == 0 && value.attack_type == 0 && value.definition_ids.Length == 1 && value.count > 0,
            "save-beast-settings" => value.invasion_id.Length == 0 && value.attack_type == 0 && value.definition_ids.Length == 0 && value.count == 0 &&
                value.auto_settings is { strength: { Length: 3 } strength } && strength.All(item => item is 0 or 1),
            _ => false
        };
        if (!valid) throw Reject(ResultCode.BadPayload, "Beast action selectors do not match the original client contract.");
    }
    private static void Absolute(ExecuteFeatureActionResponse response, EnterWorldResponse world)
    {
        ResourceRecovery.AfterMutation(world);
        response.CurrencyBalances.Clear(); response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(currency => currency.Clone()));
        response.ItemStacks.Clear(); response.ItemStacks.Add(response.Grant.ItemStacks.Select(item => item.Clone()));
    }
    private static ulong Currency(EnterWorldResponse world, uint id) => world.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == id)?.Balance ?? 0;
    private static void SpendCurrency(EnterWorldResponse world, uint id, ulong quantity)
    {
        if (Currency(world, id) < quantity) throw Reject(ResultCode.ItemNotEnough, "Beast attack or shop source currency is insufficient.");
        world.Wallet.Baseline.Currencies.Single(value => value.CurrencyId == id).Balance -= quantity;
    }
    private static void SpendItem(EnterWorldResponse world, uint id, ulong quantity)
    {
        var item = world.Inventory.Baseline.Items.SingleOrDefault(value => value.ItemId == id);
        if (item is null || item.Quantity < quantity) throw Reject(ResultCode.ItemNotEnough, "Beast-shop composite material is insufficient.");
        item.Quantity -= quantity;
        if (item.Quantity == 0) world.Inventory.Baseline.Items.Remove(item);
    }
    private static ResourceRewardSummary Reward(uint type, uint id, ulong quantity) => new() { RewardType = type, DefinitionId = id, Quantity = quantity };
    private static object GrantView(ResourceRewardSummary reward) => new { reward_type = reward.RewardType, definition_id = reward.DefinitionId, quantity = checked((int)reward.Quantity) };
    private static string Day(DateTimeOffset now) => now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static bool HalfCost(DateTimeOffset now) => now.ToOffset(TimeSpan.FromHours(8)).Hour is 12 or 13;
    private static bool DoubleMerit(DateTimeOffset now) => now.ToOffset(TimeSpan.FromHours(8)).Hour is 18 or 19;
    private static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value));
    private static ulong NextRank(BeastWorldState state)
    { var value = state.NextRankSequence; state.NextRankSequence = checked(value + 1); return value; }
    private static CommandRejectedException Reject(ResultCode code, string detail) => new(code, detail);
}

public sealed class BeastActionPayload
{
    public string invasion_id { get; set; } = "";
    public int attack_type { get; set; }
    public uint[] definition_ids { get; set; } = [];
    public int faction { get; set; }
    public int count { get; set; }
    public BeastAutoSettingsPayload? auto_settings { get; set; }
}
public sealed class BeastAutoSettingsPayload
{
    public int[]? strength { get; set; }
    public bool auto_use_tokens { get; set; }
}
public sealed record BeastDiscoveryDraw(string Kind, int UpperBound, int Value);
public sealed record BeastDiscoveryAudit(bool Eligible, bool Won, string Outcome, IReadOnlyList<BeastDiscoveryDraw> Draws);
public sealed record BeastDiscoveryResult(byte[]? Current, byte[]? Discovered, BeastDiscoveryAudit Audit);
public sealed record BeastOperationReceipt(string Version, string SourceSha256, byte[] Request, byte[] Response,
    ulong[]? BeforeHp, ulong[]? AfterHp, IReadOnlyList<DungeonBattleActorSnapshot>? Actors,
    IReadOnlyList<DungeonBattleRandomDraw>? Draws, IReadOnlyList<DungeonBattleImpact>? Impacts, IReadOnlyList<DungeonBattleEffect>? Effects,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]SoulCoreDungeonContext? SoulCoreBefore=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]TitleCombatContext? TitleBefore=null);
internal sealed class BeastActionOutcome
{
    public ulong Damage { get; set; }
    public ulong Merit { get; set; }
    public ulong WarMerit { get; set; }
    public ulong AttackCost { get; set; }
    public bool Defeated { get; set; }
    public bool CanContinue { get; set; }
    public List<ResourceRewardSummary> Rewards { get; } = [];
    public ulong[]? BeforeHp { get; set; }
    public BeastBattleRun? Battle { get; set; }
}
