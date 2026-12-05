using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class WorldBossService
{
    private readonly LocalStore store;
    private readonly TimeProvider clock;
    private readonly DungeonService dungeon;
    private readonly BeastService beasts;
    private readonly AcquisitionRewards rewards;
    private readonly Func<int, int> draw;
    public WorldBossCatalog Catalog { get; }
    private static readonly JsonSerializerOptions PayloadJson = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    public const string ReceiptFormat = "local-world-boss-receipt-v1";
    public static bool IsAction(string action) => action is "select-faction" or "world-attack" or "buy-world-times" or "claim-world-kill" or "claim-world-honor" or "settle-world-rank";

    public WorldBossService(LocalStore store, TimeProvider clock, string catalogRoot, DungeonService dungeon,
        BeastService beasts, Func<int, int>? draw = null)
    {
        this.store = store; this.clock = clock; this.dungeon = dungeon; this.beasts = beasts;
        this.draw = draw ?? RandomNumberGenerator.GetInt32;
        Catalog = new(catalogRoot); rewards = new(catalogRoot);
        rewards.Validate(Catalog.HonorRewards.Concat(Catalog.KillRewards).SelectMany(x => x.Rewards)
            .Concat(Catalog.RankRewards.SelectMany(x => x.HonorRewards.Concat(x.DamageRewards))).Concat(Catalog.LastHitMaterials));
    }

    public static WorldBossWorldState NewWorld(long atMs, string beforeHash) => new()
    { RuleVersion = WorldBossCatalog.Version, SourceSha256 = WorldBossCatalog.ManifestSha256,
        ActivatedAtMs = atMs, ObservedAtMs = atMs, ActivationBeforeSha256 = beforeHash };

    public ExecuteFeatureActionResponse Execute(ulong accountId, ExecuteFeatureActionRequest request)
    {
        if (request.Feature != "large-pve" || !IsAction(request.Action) || request.OperationId.Length != 16)
            throw Reject(ResultCode.BadPayload, "World-Boss action requires its exact action and16-byte operation ID.");
        var payload = Parse(request);
        var key = $"{accountId}/259/{Convert.ToHexString(request.OperationId.Span)}";
        var hash = FormationReceiptPolicy.Hash(request.ToByteArray());
        return store.CommitWithBattleEquipmentKeys(accountId,(data,equipmentKeys) =>
        {
            var state = RequireState(data);
            var now = clock.GetUtcNow();
            SettleDue(data, now, Catalog);
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.Settle(world, now);
            if (data.Operations.TryGetValue(key, out var prior))
            {
                ValidateOperation(key, prior);
                if (prior.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "World-Boss operation ID has different parameters.");
                var receipt = JsonSerializer.Deserialize<WorldBossOperationReceipt>(prior.Response)!;
                var replay = ExecuteFeatureActionResponse.Parser.ParseFrom(receipt.Response);
                rewards.Reconcile(replay.Grant, world);
                var body = JsonNode.Parse(replay.ResultJson.Span)!.AsObject();
                body["large_pve"] = JsonSerializer.SerializeToNode(beasts.Projection(data, account, world, data.Beasts!, now));
                body["replayed"] = true;
                replay.ResultJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(body));
                Absolute(replay, world); account.World = world.ToByteArray(); return replay;
            }
            if (world.Profile.Baseline.Role.Level < 65) throw Reject(ResultCode.ActivityUnavailable, "Local world Boss opens at level65.");
            var period = CurrentPeriod(state, now, request.Action != "settle-world-rank");
            if (period is null) throw Reject(ResultCode.ActivityUnavailable, "There is no world-Boss period to settle.");
            var before = Copy(period);
            var currenciesBefore=world.Wallet.Baseline.Currencies.ToDictionary(x=>x.CurrencyId,x=>x.Balance);
            var itemsBefore=world.Inventory.Baseline.Items.ToDictionary(x=>x.ItemId,x=>x.Quantity);
            var at = now.ToUnixTimeMilliseconds();
            var grants = new List<ResourceRewardSummary>();
            var samples = new List<WorldBossRewardDraw>();
            WorldBossBattleRun? battle = null;
            SoulCoreDungeonContext? core = null; TitleCombatContext? title = null;
            ulong honor = 0, warMerit = 0, diamondCost = 0;
            if (request.Action == "settle-world-rank")
            {
                if (!period.Settled) throw Reject(ResultCode.ActivityUnavailable, "This world-Boss period has not ended.");
            }
            else if (request.Action == "select-faction")
            {
                if (period.Participants.ContainsKey(accountId)) throw Reject(ResultCode.RequestConflict, "The period faction is already frozen.");
                period.Participants.Add(accountId, new() { AccountId = accountId, Faction = checked((uint)payload.faction) });
            }
            else
            {
                if (!period.Participants.TryGetValue(accountId, out var participant))
                    throw Reject(ResultCode.RequestConflict, "Choose a faction before this world-Boss action.");
                switch (request.Action)
                {
                    case "buy-world-times":
                        var count = checked((uint)payload.count);
                        if (checked(participant.BoughtTimes + count) > Catalog.MaximumBuyTimes(world.Profile.Baseline.VipLevel))
                            throw Reject(ResultCode.ShopPurchaseLimit, "World-Boss source VIP purchase limit exceeded.");
                        for (uint i = 0; i < count; i++) diamondCost = checked(diamondCost + Catalog.PurchasePrice(participant.BoughtTimes + i));
                        var diamonds = world.Wallet.Baseline.Currencies.Single(x => x.CurrencyId == 3);
                        if (diamonds.Balance < diamondCost) throw Reject(ResultCode.ItemNotEnough, "Insufficient diamonds for world-Boss attempts.");
                        diamonds.Balance -= diamondCost; participant.BoughtTimes += count; break;
                    case "claim-world-kill":
                    case "claim-world-honor":
                        if (participant.Attacks == 0) throw Reject(ResultCode.RequestConflict, "An actual attack is required before progress rewards.");
                        var kill = request.Action == "claim-world-kill";
                        var definitions = kill ? Catalog.KillRewards : Catalog.HonorRewards;
                        var claimed = kill ? participant.KillClaims : participant.HonorClaims;
                        var progress = kill ? period.KillCount : participant.Honor;
                        foreach (var id in payload.definition_ids)
                        {
                            var rule = definitions.SingleOrDefault(x => x.DefinitionId == id)
                                ?? throw Reject(ResultCode.BadPayload, "Unknown world-Boss progress reward.");
                            if (progress < rule.Condition || !claimed.Add(id)) throw Reject(ResultCode.RequestConflict, "World-Boss progress reward is locked or already claimed.");
                            grants.AddRange(rule.Rewards.Select(x => x.Clone()));
                        }
                        break;
                    case "world-attack":
                        if (period.CurrentHp[0] == 0 || at < period.RespawnsAtMs) throw Reject(ResultCode.ActivityUnavailable, "World Boss is waiting to respawn.");
                        if (participant.Attacks >= MaximumAttempts(period, participant, now)) throw Reject(ResultCode.ItemNotEnough, "World-Boss attack attempts exhausted.");
                        core = DungeonService.CoreContext(account); title = TitleEffects.Capture(account, world, now);
                        var players = dungeon.PrepareCurrentBattlePlayersWithEquipmentKeys(data, account, world, now, equipmentKeys);
                        battle = WorldBossBattleSimulation.Run(checked((ulong)data.Operations.Count + 1), Catalog,
                            period.Level, period.CurrentHp, players, participant.Faction, draw);
                        period.CurrentHp = battle.RemainingHp.ToArray();
                        participant.Attacks = checked(participant.Attacks + 1);
                        honor = battle.Damage / 1000;
                        participant.Honor = checked(participant.Honor + honor);
                        participant.Damage = checked(participant.Damage + battle.Damage);
                        if (honor > 0) participant.HonorReachedSequence = Next(state);
                        if (battle.Damage > participant.MaximumDamage)
                        { participant.MaximumDamage = battle.Damage; participant.DamageReachedSequence = Next(state); }
                        int Sample(string kind, int upper)
                        {
                            var value = draw(upper);
                            if (value < 0 || value >= upper) throw new InvalidDataException("World-Boss random sample outside its frozen range.");
                            samples.Add(new(kind, upper, value)); return value;
                        }
                        var meritRoll = Sample("war-merit", 10000);
                        warMerit = meritRoll < 8000 ? 50UL : meritRoll < 9500 ? 100UL : 200UL;
                        grants.Add(Reward(60, 0, warMerit));
                        if (Sample("lucky-diamonds", 10000) < 1000) grants.Add(Reward(95, 0, checked(5UL * period.Level)));
                        if (period.Reports.Count == 0) period.Reports.Add(new(period.Level, accountId, "first-attack", at, [],battle.Damage,honor,warMerit));
                        if (period.CurrentHp[0] == 0)
                        {
                            var material = Catalog.LastHitMaterials[Sample("last-hit-material", Catalog.LastHitMaterials.Count)].Clone();
                            material.Quantity = checked(material.Quantity * period.Level); grants.Add(material);
                            period.Reports.Add(new(period.Level, accountId, "last-hit", at, [material.Clone()],battle.Damage,honor,warMerit));
                            period.KillCount = checked(period.KillCount + 1); period.Level = checked(period.Level + 1);
                            period.RespawnsAtMs = checked(at + 10000);
                        }
                        break;
                }
            }
            period.LastOperationKey = key;
            state.StateVersion = checked(state.StateVersion + 1);
            var grant = rewards.Grant(account, world, now, grants);
            account.World = world.ToByteArray();
            var actionBody = JsonSerializer.SerializeToNode(new
            {
                version = state.StateVersion, action = request.Action, damage = battle?.Damage ?? 0, honor,
                merit = 0, war_merit = warMerit, attack_type = 0, attack_cost = battle is null ? 0 : 1,
                auto_used_token_items = 0, diamond_cost = diamondCost, defeated = battle is not null && battle.RemainingHp[0] == 0,
                rewards = grants.Select(GrantView).ToArray(),
                battle_result_base64 = battle is null ? "" : Convert.ToBase64String(battle.Result.ToByteArray()),
                script_signature = battle is null ? "" : Convert.ToHexString(battle.Result.FrozenScriptSha256.Span),
                nonce = Convert.ToHexString(request.OperationId.Span)
            })!.AsObject();
            var result = new ExecuteFeatureActionResponse { Grant = grant, ResultJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(actionBody)) };
            Absolute(result, world);
            var saved = new WorldBossOperationReceipt(WorldBossCatalog.Version, WorldBossCatalog.ManifestSha256,
                accountId, at, period.Id, request.ToByteArray(), result.ToByteArray(), before, Copy(period), samples,
                battle?.Run.Actors, battle?.Run.RandomDraws, core, title,world.Profile.Baseline.Role.Level,world.Profile.Baseline.VipLevel,currenciesBefore,itemsBefore);
            var operation = new OperationRecord { ReceiptFormat = ReceiptFormat, RequestSha256 = hash,
                Response = JsonSerializer.SerializeToUtf8Bytes(saved), CommittedAtMs = at, TitleContext = title };
            data.Operations.Add(key, operation); FormationReceiptPolicy.AddCurrent(data, key, operation);
            WorldBossGuildService.Capture(data,key,operation);
            // The guild contribution seals the action receipt and must exist before projecting the live ranks.
            actionBody["large_pve"] = JsonSerializer.SerializeToNode(beasts.Projection(data, account, world, data.Beasts!, now));
            result.ResultJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(actionBody));
            return result;
        });
    }

    internal void Settle(SaveData data, DateTimeOffset now) => SettleDue(data, now, Catalog);
    public void SettleNow()
    {
        var now = clock.GetUtcNow();
        if (!store.ReadSettlementDecision(data => data.WorldBosses?.Periods.Values.Any(x => !x.Settled && x.ClosesAtMs <= now.ToUnixTimeMilliseconds()) == true)) return;
        store.Commit(data => { SettleDue(data, now, Catalog); return true; });
    }

    internal static void SettleDue(SaveData data, DateTimeOffset now, WorldBossCatalog catalog) =>
        SettleDue(data, now, catalog, currentClock: true);

    private static void SettleDue(SaveData data, DateTimeOffset now, WorldBossCatalog catalog, bool currentClock)
    {
        if (data.WorldBosses is not { } state) return;
        var at = now.ToUnixTimeMilliseconds();
        if (at < state.ObservedAtMs)
        {
            if (currentClock)
                throw new DurableClockBehindException("World Boss", at, state.ObservedAtMs);
            throw new InvalidDataException("World-Boss clock moved behind committed observation; no progress was reset.");
        }
        state.ObservedAtMs=at;
        foreach (var period in state.Periods.Values.Where(x => !x.Settled && x.ClosesAtMs <= at).OrderBy(x => x.OpensAtMs))
        {
            foreach (var honor in new[] { true, false })
            foreach (var faction in Enumerable.Range(1, 4))
            foreach (var row in Ranked(period, checked((uint)faction), honor).Select((p, i) => (Participant: p, Rank: checked((uint)i + 1))))
            {
                var rule = catalog.RankRewards.SingleOrDefault(x => row.Rank >= x.StartRank && row.Rank <= x.EndRank);
                if (rule is not null) AddMail(data, period, row.Participant.AccountId, honor ? "honor-rank" : "damage-rank", row.Rank,
                    honor ? rule.HonorRewards : rule.DamageRewards);
            }
            foreach (var participant in period.Participants.Values.Where(x => x.Attacks > 0))
            {
                var unclaimed = catalog.HonorRewards.Where(x => x.Condition <= participant.Honor && !participant.HonorClaims.Contains(x.DefinitionId))
                    .Concat(catalog.KillRewards.Where(x => x.Condition <= period.KillCount && !participant.KillClaims.Contains(x.DefinitionId))).ToArray();
                if (unclaimed.Length != 0) AddMail(data, period, participant.AccountId, "unclaimed-progress", 0, unclaimed.SelectMany(x => x.Rewards).ToArray());
            }
            period.Settled = true; state.StateVersion = checked(state.StateVersion + 1);
        }
        WorldBossGuildService.Settle(data,now,catalog);
    }

    internal static uint MailDefinitionId(ResourceRewardSummary item) => item.RewardType switch {52=>50001,60=>50005,95=>50038,_=>item.DefinitionId};
    private static void AddMail(SaveData data, WorldBossPeriod period, ulong accountId, string kind, uint rank, IReadOnlyList<ResourceRewardSummary> items)
    {
        if (period.MailAwards.Any(x => x.AccountId == accountId && x.Kind == kind)) throw new InvalidDataException("Duplicate world-Boss mail settlement.");
        var account = WorldService.RequireAccount(data, accountId); var world = WorldService.ReadSavedWorld(account);
        var id = checked(world.Mailbox.Baseline.Mails.Select(x => x.MailId).DefaultIfEmpty().Max() + 1);
        var mail = new MailEntry { MailId = id, Category = MailCategory.Battle, Title = "本地世界Boss奖励",
            Content = $"本地世界Boss {period.Id} {kind}，势力内排名{rank}。宗门榜未开放；奖励长期保留。",
            CreatedAtMs = checked((ulong)period.ClosesAtMs), ExpiresAtMs = BeastService.PermanentRankMailExpiryMs };
        foreach (var item in items) mail.Attachments.Add(new MailAttachment { RewardType = item.RewardType, DefinitionId = MailDefinitionId(item), Quantity = item.Quantity });
        world.Mailbox.Baseline.Mails.Add(mail); MailService.ValidateMailbox(world.Mailbox);
        account.World = world.ToByteArray(); period.MailAwards.Add(new(accountId, kind, rank, id, items.Select(x => x.Clone()).ToArray()));
    }

    internal static WorldBossWorldState RequireState(SaveData data) => data.WorldBosses
        ?? throw Reject(ResultCode.ActivityUnavailable, "World Boss requires explicit backed-up --migrate-world-boss activation.");
    internal static WorldBossPeriod? CurrentPeriod(WorldBossWorldState state, DateTimeOffset now, bool requireActive)
    {
        var local = now.ToOffset(TimeSpan.FromHours(8));
        var active = local.DayOfWeek is DayOfWeek.Wednesday or DayOfWeek.Friday && local.Hour is >= 12 and < 20;
        if (requireActive && !active) throw Reject(ResultCode.ActivityUnavailable, "World Boss is active only Wednesday/Friday12:00–20:00 UTC+8.");
        if (!active) return state.Periods.Values.MaxBy(x => x.OpensAtMs);
        var id = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (!state.Periods.TryGetValue(id, out var period))
        {
            var opens = new DateTimeOffset(local.Year, local.Month, local.Day, 12, 0, 0, TimeSpan.FromHours(8));
            period = new() { Id = id, OpensAtMs = opens.ToUnixTimeMilliseconds(), ClosesAtMs = opens.AddHours(8).ToUnixTimeMilliseconds() };
            state.Periods.Add(id, period);
        }
        if (period.CurrentHp[0] == 0 && period.RespawnsAtMs <= now.ToUnixTimeMilliseconds()) period.CurrentHp = [checked(40000UL * period.Level)];
        return period;
    }
    internal static uint MaximumAttempts(WorldBossPeriod period, WorldBossParticipant participant, DateTimeOffset now) =>
        checked(10u + participant.BoughtTimes + (uint)Math.Clamp((now.ToUnixTimeMilliseconds() - period.OpensAtMs) / 3600000, 0, 7));
    internal static IEnumerable<WorldBossParticipant> Ranked(WorldBossPeriod period, uint faction, bool honor) => period.Participants.Values
        .Where(x => x.Faction == faction && x.Attacks > 0 && (honor ? x.Honor : x.MaximumDamage) > 0)
        .OrderByDescending(x => honor ? x.Honor : x.MaximumDamage).ThenBy(x => honor ? x.HonorReachedSequence : x.DamageReachedSequence).ThenBy(x => x.AccountId);
    private static BeastActionPayload Parse(ExecuteFeatureActionRequest request)
    {
        BeastActionPayload value;
        try { value = JsonSerializer.Deserialize<BeastActionPayload>(request.PayloadJson.Span, PayloadJson) ?? throw new JsonException("Null payload."); }
        catch (JsonException error) { throw Reject(ResultCode.BadPayload, "Invalid world-Boss payload: " + error.Message); }
        if (value.invasion_id != "" || value.attack_type != 0 || value.definition_ids is null ||
            value.faction != (request.Action == "select-faction" ? value.faction : 0) ||
            request.Action == "select-faction" && value.faction is not (>= 1 and <= 4) ||
            request.Action == "buy-world-times" && value.count < 1 ||
            request.Action != "buy-world-times" && value.count != 0 ||
            request.Action is "claim-world-kill" or "claim-world-honor" && (value.definition_ids.Length == 0 || value.definition_ids.Distinct().Count() != value.definition_ids.Length) ||
            request.Action is not ("claim-world-kill" or "claim-world-honor") && value.definition_ids.Length != 0)
            throw Reject(ResultCode.BadPayload, "World-Boss action contains unrelated or invalid fields.");
        return value;
    }
    private static void Absolute(ExecuteFeatureActionResponse response, EnterWorldResponse world)
    { response.CurrencyBalances.Clear(); response.CurrencyBalances.AddRange(world.Wallet.Baseline.Currencies.Select(x => x.Clone())); response.ItemStacks.Clear(); response.ItemStacks.AddRange(world.Inventory.Baseline.Items.Select(x => x.Clone())); }
    private static ResourceRewardSummary Reward(uint type, uint id, ulong quantity) => new() { RewardType = type, DefinitionId = id, Quantity = quantity };
    internal static object GrantView(ResourceRewardSummary item) => new { reward_type = item.RewardType, definition_id = item.DefinitionId, quantity = checked((int)item.Quantity) };
    private static ulong Next(WorldBossWorldState state) { var value = state.NextSequence; state.NextSequence = checked(value + 1); return value; }
    internal static T Copy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value))!;
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}

public sealed class WorldBossSettlementWorker(DungeonService dungeon, ILogger<WorldBossSettlementWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ZoneSettlement.TickDungeons(logger, nameof(WorldBossSettlementWorker), dungeon, zone => zone.WorldBosses.SettleNow());
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken)) ZoneSettlement.TickDungeons(logger, nameof(WorldBossSettlementWorker), dungeon, zone => zone.WorldBosses.SettleNow());
    }
}
