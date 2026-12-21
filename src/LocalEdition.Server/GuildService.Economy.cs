using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GuildService
{
    public const string EconomyVersion = "local-guild-economy-v1";
    private readonly Func<int, int> economyDraw = RandomNumberGenerator.GetInt32;
    private readonly Lazy<AcquisitionRewards> economyRewards = new(() => new(catalogRoot));
    public GuildService(LocalStore store, TimeProvider clock, string catalogRoot, Func<int, int> draw) : this(store, clock, catalogRoot) => economyDraw = draw;
    public static bool IsEconomyMutation(ushort command) => command is 146 or 234;
    public static bool IsEconomyReceipt(OperationRecord operation) => operation.GuildEconomyReceipt is not null || operation.ReceiptFormat == EconomyVersion;
    public static GuildEconomyWorldState NewEconomyState(long at, string hash) => new()
        { Version = EconomyVersion, ActivatedAtMs = at, ObservedAtMs = at, ActivationBeforeSha256 = hash };

    public ExecuteGuildFlipResponse ExecuteFlip(ulong accountId, ExecuteGuildFlipRequest request, GuildExpectation expected)
    {
        ValidateFlipRequest(request, expected);
        SettleNow();
        return EconomyCommit(accountId, 146, request, expected, request.Context.OpId,
            (data, state, account, world, at, sequence) =>
            {
                var player = EconomyAccount(state, accountId); var dayKey = BusinessDay(DateTimeOffset.FromUnixTimeMilliseconds(at));
                if (request.Action == GuildFlipAction.ClaimMilestone)
                {
                    var milestone = catalog.FlipRules(EconomyLevel(data, expected.GuildId).Level).Milestones.Single(row => row.MilestoneId == request.MilestoneId);
                    var milestoneKey = MilestoneKey(dayKey, request.MilestoneId);
                    if (player.MilestoneClaims?.ContainsKey(milestoneKey) == true) throw Reject(ResultCode.RequestConflict, "This account has already claimed the actual business-day milestone; membership changes do not reset it.");
                    if (GuildDayDeals(data, expected.GuildId, dayKey) < milestone.RequiredRewardCards) throw Reject((ResultCode)235, "The actual guild's same-day successful Deal count has not reached this original milestone.");
                    var milestoneCosts = new[] { new ResourceRewardSummary { RewardType = 95, Quantity = milestone.DiamondCost } };
                    economyRewards.Value.Validate(milestone.Rewards); Debit(world, milestoneCosts);
                    var milestoneGrant = economyRewards.Value.Grant(account, world, DateTimeOffset.FromUnixTimeMilliseconds(at), milestone.Rewards);
                    player.MilestoneClaims ??= []; player.MilestoneClaims.Add(milestoneKey, sequence);
                    return (new ExecuteGuildFlipResponse { Entry = Entry(data, accountId), Grant = milestoneGrant }, milestoneGrant, milestoneCosts, (uint)request.Action, 0uL);
                }
                var costs = Array.Empty<ResourceRewardSummary>(); ResourceGrantCommit grant;
                GuildFlipHand hand;
                if (request.Action == GuildFlipAction.Deal)
                {
                    if (player.ActiveHand != 0)
                    {
                        var old = player.Hands[player.ActiveHand];
                        if (old.Membership == expected && old.BusinessDay == dayKey) throw Reject((ResultCode)235, "Claim the actual pending hand before another Deal.");
                        old.AbandonedSequence = sequence; player.ActiveHand = 0;
                    }
                    var day = EconomyDay(player, dayKey); var level = EconomyLevel(data, expected.GuildId).Level;
                    var source = GuildEconomyCatalog.Shared;
                    if (day.Deals >= source.FreeDeals(level)) throw Reject((ResultCode)234, "The actual account has used this day's source free Deals; extra Deals have no restored eligibility or price.");
                    hand = new GuildFlipHand { Id = sequence, Membership = expected, BusinessDay = dayKey, Level = level,
                        DungeonSequenceBound = data.GuildDungeon?.NextSequence,
                        RatePerMillion = source.Rate(level), Experience = source.Experience(level), Cards = new bool[6],
                        RewardPools = Enumerable.Range(0, 7).Select(count => new GuildFlipRewardPool { RewardCardCount = (uint)count,
                            Rewards = { source.Rewards(level, count) } }.ToByteArray()).ToArray(), ChangeCosts = source.ChangeCosts() };
                    Draw(hand, sequence, Enumerable.Range(0, 6).ToArray());
                    player.Hands.Add(hand.Id, hand); player.ActiveHand = hand.Id; day.Deals = checked(day.Deals + 1); player.DealCount = checked(player.DealCount + 1);
                    player.RankingReachedAtMs = at;
                    if (!state.Guilds.TryGetValue(expected.GuildId, out var growth)) { growth = new(); state.Guilds.Add(expected.GuildId, growth); }
                    growth.EarnedExperience = checked(growth.EarnedExperience + hand.Experience);
                    DailyTaskService.EnsureDay(account, world, DateTimeOffset.FromUnixTimeMilliseconds(at)); DailyTaskService.Record(account, DailyTaskService.GuildFlipCounter, 1);
                    grant = new(); economyRewards.Value.Reconcile(grant, world);
                }
                else
                {
                    hand = PendingHand(player, expected, dayKey);
                    if (request.Action == GuildFlipAction.Change)
                    {
                        var positions = Enumerable.Range(0, 6).Where(index => !hand.Cards[index]).ToArray();
                        if (positions.Length == 0) throw Reject((ResultCode)235, "The actual six-lucky-card hand has no unlucky card to redraw.");
                        var cost = hand.ChangeCosts[Math.Min(hand.Changes, checked((uint)hand.ChangeCosts.Length - 1))];
                        costs = cost == 0 ? [] : [new() { RewardType = 95, Quantity = cost }];
                        Debit(world, costs); Draw(hand, sequence, positions); hand.Changes = checked(hand.Changes + 1);
                        grant = new(); economyRewards.Value.Reconcile(grant, world);
                    }
                    else
                    {
                        var count = hand.Cards.Count(value => value); var rewards = GuildFlipRewardPool.Parser.ParseFrom(hand.RewardPools[count]).Rewards;
                        economyRewards.Value.Validate(rewards); grant = economyRewards.Value.Grant(account, world, DateTimeOffset.FromUnixTimeMilliseconds(at), rewards);
                        var contribution = rewards.Where(row => row.RewardType == 57).Aggregate(0uL, (sum, row) => checked(sum + row.Quantity));
                        var memberKey = EconomyMembershipKey(expected); var earnedDay = EconomyDay(player, hand.BusinessDay);
                        player.EarnedContribution = checked(player.EarnedContribution + contribution); earnedDay.EarnedContribution = checked(earnedDay.EarnedContribution + contribution);
                        player.MembershipContribution[memberKey] = checked(player.MembershipContribution.GetValueOrDefault(memberKey) + contribution);
                        earnedDay.MembershipContribution[memberKey] = checked(earnedDay.MembershipContribution.GetValueOrDefault(memberKey) + contribution);
                        player.RewardCards = checked(player.RewardCards + (uint)count);
                        if (count != 0) { player.RewardCardsReachedSequence = sequence; player.RankingReachedAtMs = at; }
                        hand.ClaimedSequence = sequence; player.ActiveHand = 0;
                    }
                }
                return (new ExecuteGuildFlipResponse { Entry = Entry(data, accountId), Grant = grant }, grant, costs, (uint)request.Action, hand.Id);
            }, (data, old) =>
            {
                var response = ExecuteGuildFlipResponse.Parser.ParseFrom(old.Response); response.Entry = Entry(data, accountId); response.Replayed = true;
                economyRewards.Value.Reconcile(response.Grant, World(Account(data, accountId))); return response;
            });
    }

    public GuildFeatureActionResponse FeatureAction(ulong accountId, GuildFeatureActionRequest request, GuildExpectation expected)
    {
        SettleNow();
        if(request.Kind==GuildFeatureActionKind.SetDungeonResetTarget)return new GuildDungeonResetService(store,clock,catalogRoot).Set(accountId,request,expected);
        if(request.Kind==GuildFeatureActionKind.OpenDungeonEgg)return new GuildDungeonTreasureService(store,clock,catalogRoot).Open(accountId,request,expected);
        if(request.Kind==GuildFeatureActionKind.ClaimDungeonReward)return new GuildDungeonChapterRewardService(store,clock,catalogRoot).Claim(accountId,request,expected);
        if(GuildTimedShopService.IsActionRequest(request))return new GuildTimedShopService(store,clock,catalogRoot).FeatureAction(accountId,request,expected);
        if(request.Kind==GuildFeatureActionKind.BuyDungeonAttempts) return new GuildDungeonService(store,clock,catalogRoot).Purchase(accountId,request,expected);
        if (GuildResearchService.IsActionRequest(request)) return new GuildResearchService(store, clock, catalogRoot).FeatureAction(accountId, request, expected);
        ValidateFeatureRequest(request, expected);
        if (request.Kind != GuildFeatureActionKind.PurchaseShop) throw Reject(ResultCode.UnsupportedCommand, "Only the original28-row permanent guild shop is implemented in N11b.");
        return EconomyCommit(accountId, 234, request, expected, request.OpId,
            (data, state, account, world, at, sequence) =>
            {
                var source = GuildEconomyCatalog.Shared;
                if (!source.Offers.TryGetValue(request.TargetId, out var offer)) throw Reject(ResultCode.BadPayload, "The selected permanent guild offer has no original Huanghun row.");
                if (world.Profile.Baseline.Role.Level < offer.PlayerLevel || EconomyLevel(data, expected.GuildId).Level < offer.GuildLevel)
                    throw Reject((ResultCode)29, "The actual player/guild level does not satisfy this source offer.");
                var player = EconomyAccount(state, accountId); var day = EconomyDay(player, BusinessDay(DateTimeOffset.FromUnixTimeMilliseconds(at)));
                var daily = checked(day.ShopCounts.GetValueOrDefault(offer.Id) + request.Quantity);
                var total = checked(player.ShopTotalCounts.GetValueOrDefault(offer.Id) + request.Quantity);
                if (offer.DailyLimit != 0 && daily > offer.DailyLimit || offer.TotalLimit != 0 && total > offer.TotalLimit)
                    throw Reject(ResultCode.RequestConflict, "The actual account's permanent shop daily or lifetime purchase limit is exhausted.");
                var costs = offer.Costs.Select(cost => Scale(cost, request.Quantity)).ToArray(); var rewards = new[] { Scale(offer.Reward, request.Quantity) };
                economyRewards.Value.Validate(rewards); Debit(world, costs);
                var grant = economyRewards.Value.Grant(account, world, DateTimeOffset.FromUnixTimeMilliseconds(at), rewards);
                day.ShopCounts[offer.Id] = daily; player.ShopTotalCounts[offer.Id] = total;
                var response = GuildProtocol.Bind(new GuildFeatureActionResponse { Grant = grant,
                    JsonPayload = EconomyFeatureView(data, accountId, expected, world).JsonPayload }, expected);
                return (response, grant, costs, (uint)request.Kind, 0uL);
            }, (data, old) =>
            {
                var response = GuildFeatureActionResponse.Parser.ParseFrom(old.Response); response.JsonPayload = EconomyFeatureView(data, accountId, expected).JsonPayload; response.Replayed = true;
                economyRewards.Value.Reconcile(response.Grant, World(Account(data, accountId))); return response;
            });
    }

    private T EconomyCommit<T>(ulong id, ushort command, IMessage request, GuildExpectation expected, ByteString op,
        Func<SaveData, GuildEconomyWorldState, AccountRecord, EnterWorldResponse, long, ulong, (T Response, ResourceGrantCommit Grant, ResourceRewardSummary[] Costs, uint Action, ulong HandId)> execute,
        Func<SaveData, GuildEconomyReceipt, T> replay) where T : IMessage<T>
    {
        var raw = request.ToByteArray(); var key = Key(id, command, op); var requestHash = Hash(raw);
        return store.Commit(data =>
        {
            var state = RequireEconomy(data); var account = Account(data, id); var world = World(account); var at = clock.GetUtcNow().ToUnixTimeMilliseconds();
            CheckClock(Require(data), world, at); if (at < state.ObservedAtMs) throw new InvalidDataException("Guild economy clock moved behind a durable actual observation.");
            if (data.Operations.TryGetValue(key, out var old))
            {
                if (!IsEconomyReceipt(old)) throw Reject(ResultCode.RequestConflict, "This op_id is already committed by a different actual guild feature.");
                ValidateEconomyCommitted(data, key, old);
                if (old.RequestSha256 != requestHash || old.GuildEconomyReceipt!.Expected != expected) throw Reject(ResultCode.RequestConflict, "Guild economy op_id is already committed with different exact parameters.");
                GuildProtocol.Require(data, id, expected); return replay(data, old.GuildEconomyReceipt);
            }
            Gate(world); GuildProtocol.Require(data, id, expected); _ = Own(Require(data), id, expected.GuildId);
            if (account.GuildEconomyRuleVersion != EconomyVersion) throw new InvalidDataException("The role has not been explicitly activated for the guild economy wallet and daily counter.");
            var before = EconomyHash(state); var diamonds = Money(world); var contribution = Contribution(world); var sequence = state.NextSequence;
            var result = execute(data, state, account, world, at, sequence);
            state.ObservedAtMs = at; state.NextSequence = checked(sequence + 1); account.ObservedWorldInteractionAtMs = checked((ulong)at); account.World = world.ToByteArray();
            var responseBytes = result.Response.ToByteArray();
            var receipt = new GuildEconomyReceipt(EconomyVersion, GuildEconomyCatalog.SubsetSha256, id, command, sequence, at, expected,
                before, EconomyHash(state), raw, responseBytes, result.Grant.ToByteArray(), result.Costs.Select(cost => cost.ToByteArray()).ToArray(),
                diamonds, Money(world), contribution, Contribution(world), result.Action, result.HandId);
            var record = new OperationRecord { RequestSha256 = requestHash, Response = responseBytes, CommittedAtMs = at, ReceiptFormat = EconomyVersion, GuildEconomyReceipt = receipt };
            data.Operations.Add(key, record); FormationReceiptPolicy.AddCurrent(data, key, record); return result.Response;
        });
    }

    private void Draw(GuildFlipHand hand, ulong sequence, int[] positions)
    {
        var samples = positions.Select(_ => economyDraw(1000000)).ToArray();
        if (samples.Any(sample => sample is < 0 or >= 1000000)) throw new InvalidDataException("Guild independent card sampler returned a value outside[0,1000000).");
        for (var index = 0; index < positions.Length; index++) hand.Cards[positions[index]] = samples[index] < hand.RatePerMillion;
        hand.Draws.Add(new(sequence, positions, samples));
    }
    private static GuildEconomyWorldState RequireEconomy(SaveData data) => data.GuildEconomy is { Version: EconomyVersion } state ? state
        : throw Reject(ResultCode.UnsupportedCommand, "Guild economy requires explicit backed-up --activate-guild-economy.");
    private static GuildEconomyAccount EconomyAccount(GuildEconomyWorldState state, ulong id)
    { if (!state.Accounts.TryGetValue(id, out var value)) { value = new(); state.Accounts.Add(id, value); } return value; }
    private static GuildEconomyDay EconomyDay(GuildEconomyAccount player, uint day)
    { if (!player.Days.TryGetValue(day, out var value)) { value = new(); player.Days.Add(day, value); } return value; }
    private static GuildFlipHand PendingHand(GuildEconomyAccount player, GuildExpectation expected, uint day)
    {
        if (player.ActiveHand == 0) throw Reject((ResultCode)236, "There is no actual unclaimed guild hand.");
        var hand = player.Hands[player.ActiveHand];
        if (hand.Membership != expected) throw Reject((ResultCode)44, "This frozen guild hand belongs to an earlier membership; it cannot be changed or claimed in another membership.");
        if (hand.BusinessDay != day) throw Reject((ResultCode)237, "The previous day's unclaimed guild hand expired at the actual business-day boundary.");
        return hand;
    }
    private static string EconomyMembershipKey(GuildExpectation expected) => $"{expected.GuildId}/{expected.MembershipGeneration}";
    private static string MilestoneKey(uint day, uint id) => $"{day}/{id}";
    private static uint GuildDayDeals(SaveData data, ulong guildId, uint day) => checked((uint)data.GuildEconomy!.Accounts.Values.SelectMany(player => player.Hands.Values)
        .Count(hand => hand.Membership.GuildId == guildId && hand.BusinessDay == day));
    private static string EconomyHash(GuildEconomyWorldState state) => Hash(JsonSerializer.SerializeToUtf8Bytes(state));
    private static ulong Contribution(EnterWorldResponse world) => world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 57).Balance;
    private static ResourceRewardSummary Scale(ResourceRewardSummary reward, uint quantity) => new()
        { RewardType = reward.RewardType, DefinitionId = reward.DefinitionId, Quantity = checked(reward.Quantity * quantity) };
    private static void Debit(EnterWorldResponse world, IEnumerable<ResourceRewardSummary> costs)
    {
        var totals = new Dictionary<uint, ulong>();
        var order = new List<uint>();
        foreach (var cost in costs)
        {
            if (cost.Quantity == 0) continue;
            var id = cost.RewardType switch { 95 or 51 or 3 => 3u, 57 => 57u, 52 or 2 => 2u, _ => throw new InvalidDataException("Guild source cost has no mapped actual wallet.") };
            if (!totals.TryGetValue(id, out var prior))
            {
                order.Add(id);
                totals[id] = cost.Quantity;
            }
            else
            {
                totals[id] = checked(prior + cost.Quantity);
            }
        }
        foreach (var id in order)
        {
            var balance = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == id);
            if (balance.Balance < totals[id])
            {
                var label = id switch { 57u => "公会贡献", 3u => "钻石", 2u => "魂币", _ => $"货币{id}" };
                throw Reject((ResultCode)32, $"斗罗，您的{label}不足，无法完成支付");
            }
        }
        foreach (var id in order)
        {
            var balance = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == id);
            balance.Balance -= totals[id];
        }
    }
}
