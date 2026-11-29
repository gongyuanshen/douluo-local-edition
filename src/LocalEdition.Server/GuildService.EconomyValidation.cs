using System.Globalization;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Resource.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GuildService
{
    private static void ValidateFlipRequest(ExecuteGuildFlipRequest request, GuildExpectation expected)
    {
        var context = request.Context;
        if (context is null || context.OpId.Length != 16 || GuildProtocol.Read(context) != expected ||
            !context.Equals(GuildProtocol.Bind(new GuildCommandContext { OpId = context.OpId }, expected)) ||
            request.Action is < GuildFlipAction.Deal or > GuildFlipAction.ClaimMilestone ||
            request.Action == GuildFlipAction.ClaimMilestone && request.MilestoneId is < 1 or > 5 ||
            request.Action != GuildFlipAction.ClaimMilestone && request.MilestoneId != 0 ||
            !request.Equals(new ExecuteGuildFlipRequest { Context = context, Action = request.Action, MilestoneId = request.MilestoneId }))
            throw Reject(ResultCode.BadPayload, "Guild flip requires the exact original action and16-byte op_id with one canonical captured membership envelope.");
    }
    private static void ValidateFeatureRequest(GuildFeatureActionRequest request, GuildExpectation expected)
    {
        if (request.OpId.Length != 16 || GuildProtocol.Read(request) != expected ||
            !request.Equals(GuildProtocol.Bind(new GuildFeatureActionRequest { OpId = request.OpId, Kind = request.Kind,
                TargetId = request.TargetId, Quantity = request.Quantity }, expected)) ||
            request.Kind == GuildFeatureActionKind.PurchaseShop && (request.TargetId == 0 || request.Quantity == 0))
            throw Reject(ResultCode.BadPayload, "Guild permanent purchase requires exact offer/positive quantity/16-byte op_id and one canonical captured membership envelope.");
    }
    public static void ValidateEconomyOperationSource(OperationRecord operation, ushort command)
    {
        if (GuildDungeonResetService.IsReceipt(operation)) return;
        if (GuildDungeonTreasureService.IsReceipt(operation)) return;
        if (GuildDungeonChapterRewardService.IsReceipt(operation)) return;
        if (GuildTimedShopService.IsReceipt(operation)) return;
        if (GuildDungeonService.IsReceipt(operation)) return;
        if (GuildResearchService.IsReceipt(operation)) return;
        if (IsEconomyMutation(command) != IsEconomyReceipt(operation) || IsEconomyReceipt(operation) &&
            (operation.ReceiptFormat != EconomyVersion || operation.GuildEconomyReceipt?.Command != command))
            throw new InvalidDataException("Original146/234 mutations require their complete protected guild economy receipt.");
    }
    public static void ValidateEconomyCommitted(SaveData data, string key, OperationRecord operation)
    {
        if (operation.GuildEconomyReceipt is not { } receipt) throw new InvalidDataException("Missing protected guild economy receipt.");
        ValidateEconomyOperationSource(operation, receipt.Command);
        if (receipt.Version != EconomyVersion || receipt.SourceSha256 != GuildEconomyCatalog.SubsetSha256 || receipt.AccountId == 0 || receipt.Sequence == 0 || receipt.AtMs <= 0 ||
            receipt.Expected is null || receipt.Expected.GuildId == 0 || receipt.Expected.MembershipGeneration == 0 ||
            !Hex(receipt.BeforeStateSha256) || !Hex(receipt.AfterStateSha256) || receipt.Request is null || receipt.Response is null || receipt.Grant is null || receipt.Costs is null ||
            operation.RequestSha256 != Hash(receipt.Request) || operation.CommittedAtMs != receipt.AtMs || !operation.Response.AsSpan().SequenceEqual(receipt.Response))
            throw new InvalidDataException("Guild economy receipt lost its original request/response, identity, clock or frozen source/state hashes.");
        var grant = ResourceGrantCommit.Parser.ParseFrom(receipt.Grant); var costs = receipt.Costs.Select(ResourceRewardSummary.Parser.ParseFrom).ToArray();
        ByteString op;
        try
        {
            if (receipt.Command == 146)
            {
                var request = ExecuteGuildFlipRequest.Parser.ParseFrom(receipt.Request); ValidateFlipRequest(request, receipt.Expected); op = request.Context.OpId;
                var response = ExecuteGuildFlipResponse.Parser.ParseFrom(receipt.Response);
                if (response.Entry is null || response.Grant is null || !response.Grant.Equals(grant) || response.Replayed ||
                    GuildProtocol.Read(response.Entry) != receipt.Expected || (uint)request.Action != receipt.Action ||
                    (request.Action == GuildFlipAction.ClaimMilestone ? receipt.HandId != 0 : receipt.HandId == 0))
                    throw new InvalidDataException("Committed ordinary guild flip response changed its captured membership, action or exact grant.");
                if (request.Action == GuildFlipAction.ClaimMilestone)
                {
                    var milestone = new GuildCatalog().FlipRules(1).Milestones.Single(row => row.MilestoneId == request.MilestoneId);
                    RequireRewards(costs, [new ResourceRewardSummary { RewardType = 95, Quantity = milestone.DiamondCost }], "Guild milestone changed its original50-diamond price.");
                    RequireRewards(grant.Rewards, milestone.Rewards, "Guild milestone changed its original83 reward.");
                    var day = BusinessDay(DateTimeOffset.FromUnixTimeMilliseconds(receipt.AtMs));
                    var deals = data.GuildEconomy!.Accounts.Values.SelectMany(player => player.Hands.Values).Count(hand => hand.Id < receipt.Sequence && hand.Membership.GuildId == receipt.Expected.GuildId && hand.BusinessDay == day);
                    if (deals < milestone.RequiredRewardCards) throw new InvalidDataException("Guild milestone has no sufficient prior same-day actual guild Deals.");
                }
            }
            else
            {
                var request = GuildFeatureActionRequest.Parser.ParseFrom(receipt.Request); ValidateFeatureRequest(request, receipt.Expected); op = request.OpId;
                var response = GuildFeatureActionResponse.Parser.ParseFrom(receipt.Response);
                if (request.Kind != GuildFeatureActionKind.PurchaseShop || (uint)request.Kind != receipt.Action || receipt.HandId != 0 ||
                    response.Grant is null || !response.Grant.Equals(grant) || response.Replayed || response.JsonPayload.IsEmpty || GuildProtocol.Read(response) != receipt.Expected)
                    throw new InvalidDataException("Committed permanent guild purchase changed its original action, membership or grant.");
                var offer = GuildEconomyCatalog.Shared.Offers[request.TargetId];
                RequireRewards(costs, offer.Costs.Select(cost => Scale(cost, request.Quantity)), "Permanent guild purchase costs differ from its complete original offer.");
                RequireRewards(grant.Rewards, [Scale(offer.Reward, request.Quantity)], "Permanent guild purchase rewards differ from its complete original offer.");
            }
        }
        catch (CommandRejectedException error) { throw new InvalidDataException("Committed guild economy request violates its canonical published contract.", error); }
        if (key != Key(receipt.AccountId, receipt.Command, op) || !data.Accounts.Any(account => account.AccountId == receipt.AccountId && account.World is not null) ||
            !data.Guilds!.MembershipHistory.Any(period => period.AccountId == receipt.AccountId && period.GuildId == receipt.Expected.GuildId &&
                period.Generation == receipt.Expected.MembershipGeneration && period.JoinedAtMs <= receipt.AtMs && (period.LeftAtMs is null || period.LeftAtMs >= receipt.AtMs)))
            throw new InvalidDataException("Guild economy receipt has no actual account/membership period or exact original operation key.");
        if (costs.Any(cost => cost.DefinitionId != 0 || cost.Quantity == 0 || cost.RewardType is not (57 or 95))) throw new InvalidDataException("Guild debit has an unmapped source currency.");
        var diamondDebit = Sum(costs.Where(cost => cost.RewardType == 95)); var contributionDebit = Sum(costs.Where(cost => cost.RewardType == 57));
        var diamondGrant = Sum(grant.Rewards.Where(reward => reward.RewardType == 95)); var contributionGrant = Sum(grant.Rewards.Where(reward => reward.RewardType == 57));
        if (receipt.DiamondBefore < diamondDebit || receipt.ContributionBefore < contributionDebit ||
            receipt.DiamondAfter != checked(receipt.DiamondBefore - diamondDebit + diamondGrant) ||
            receipt.ContributionAfter != checked(receipt.ContributionBefore - contributionDebit + contributionGrant) ||
            grant.CurrencyBalances.Single(row => row.CurrencyId == 3).Balance != receipt.DiamondAfter || grant.CurrencyBalances.Single(row => row.CurrencyId == 57).Balance != receipt.ContributionAfter)
            throw new InvalidDataException("Guild economy receipt changed its actual wallet debit/grant arithmetic or final published balances.");
    }

    public static void ValidateEconomyState(SaveData data)
    {
        var operations = data.Operations.Where(pair => IsEconomyReceipt(pair.Value)).ToArray();
        var roles = data.Accounts.Where(account => account.World is not null).ToArray();
        if (data.GuildEconomy is not { } state)
        {
            if (operations.Length != 0 || roles.Any(account => account.GuildEconomyRuleVersion is not null)) throw new InvalidDataException("Guild economy history/role activation exists without its original domain.");
            return;
        }
        if (data.Guilds is null || data.FriendEnergy is null || state.Version != EconomyVersion || state.ActivatedAtMs <= 0 || state.ObservedAtMs < state.ActivatedAtMs ||
            !Hex(state.ActivationBeforeSha256) || state.Guilds is null || state.Accounts is null || state.NextSequence != checked((ulong)operations.Length + 1) ||
            roles.Any(account => account.GuildEconomyRuleVersion != EconomyVersion || account.FriendEnergyRuleVersion != FriendEnergyMigration.Version ||
                World(account).Wallet.Baseline.Currencies.Count(row => row.CurrencyId == 57) != 1))
            throw new InvalidDataException("Guild economy activation, sequence, role wallet or existing friend/daily prerequisite is invalid.");
        var receipts = operations.Select(pair => { ValidateEconomyCommitted(data, pair.Key, pair.Value); return pair.Value.GuildEconomyReceipt!; }).OrderBy(row => row.Sequence).ToArray();
        var previousHash = EconomyHash(NewEconomyState(state.ActivatedAtMs, state.ActivationBeforeSha256)); var previousAt = state.ActivatedAtMs;
        for (var index = 0; index < receipts.Length; index++)
        {
            var receipt = receipts[index];
            if (receipt.Sequence != checked((ulong)index + 1) || receipt.AtMs < previousAt || receipt.BeforeStateSha256 != previousHash)
                throw new InvalidDataException("Guild economy lost its contiguous protected transition chain.");
            previousHash = receipt.AfterStateSha256; previousAt = receipt.AtMs;
        }
        if (state.ObservedAtMs != previousAt || EconomyHash(state) != previousHash) throw new InvalidDataException("Guild economy state differs from its last actual protected transition.");
        var source = GuildEconomyCatalog.Shared;
        foreach (var account in roles)
        {
            var player = state.Accounts.GetValueOrDefault(account.AccountId);
            if (account.DailyTasks is not { } tasks)
            {
                if (player is { DealCount: not 0 }) throw new InvalidDataException("An actual guild Deal has no persisted daily event state.");
                continue;
            }
            var taskDay = uint.Parse(tasks.BusinessDay.Replace("-", "", StringComparison.Ordinal), CultureInfo.InvariantCulture);
            if (tasks.CounterRuleVersion != DailyTaskService.CurrentCounterVersion(account) ||
                tasks.Counters[DailyTaskService.GuildFlipCounter] != checked((ulong)(player?.Hands.Values.Count(hand => hand.BusinessDay == taskDay) ?? 0)))
                throw new InvalidDataException("The actual D_FacCard daily counter differs from same-day protected successful Deals.");
        }
        GuildWarIncome.History? warPrefixes=null;
        ResearchHistory? history=null;
        foreach (var (id, player) in state.Accounts)
        {
            _ = Account(data, id);
            if (player is null || player.Days is null || player.Hands is null || player.ShopTotalCounts is null || player.MembershipContribution is null ||
                player.DealCount != player.Hands.Count || player.ActiveHand != 0 && !player.Hands.ContainsKey(player.ActiveHand))
                throw new InvalidDataException("Guild economy account counters lost their actual retained hands or daily/lifetime state.");
            var own = receipts.Where(row => row.AccountId == id).ToArray();
            foreach (var (handId, hand) in player.Hands)
                ValidateHand(data,id,handId,hand,own,source,warPrefixes??=new(data),history??=new(data));
            if (own.Where(row => row.Command == 146 && row.Action != (uint)GuildFlipAction.ClaimMilestone).Any(row => !player.Hands.TryGetValue(row.HandId, out var hand) ||
                row.Action == (uint)GuildFlipAction.Deal && row.Sequence != hand.Id ||
                row.Action == (uint)GuildFlipAction.Change && !hand.Draws.Skip(1).Any(draw => draw.Sequence == row.Sequence) ||
                row.Action == (uint)GuildFlipAction.Claim && hand.ClaimedSequence != row.Sequence))
                throw new InvalidDataException("A protected guild flip receipt has no exact retained Deal/Change/Claim action.");
            var milestoneClaims = own.Where(row => row.Command == 146 && row.Action == (uint)GuildFlipAction.ClaimMilestone)
                .ToDictionary(row => MilestoneKey(BusinessDay(DateTimeOffset.FromUnixTimeMilliseconds(row.AtMs)), ExecuteGuildFlipRequest.Parser.ParseFrom(row.Request).MilestoneId), row => row.Sequence);
            if (!Same(player.MilestoneClaims ?? [], milestoneClaims)) throw new InvalidDataException("Guild milestone account/day claim flags differ from actual protected purchases.");
            var claimed = player.Hands.Values.Where(hand => hand.ClaimedSequence != 0).ToArray();
            if (player.RewardCards != claimed.Aggregate(0u, (sum, hand) => checked(sum + (uint)hand.Cards.Count(value => value))) ||
                player.EarnedContribution != claimed.Aggregate(0uL, (sum, hand) => checked(sum + HandContribution(hand))) ||
                player.Hands.Values.Count(hand => hand.ClaimedSequence == 0 && hand.AbandonedSequence == 0) != (player.ActiveHand == 0 ? 0 : 1) ||
                player.ActiveHand != 0 && (player.Hands[player.ActiveHand].ClaimedSequence != 0 || player.Hands[player.ActiveHand].AbandonedSequence != 0))
                throw new InvalidDataException("Guild cumulative claimed lucky cards/contribution or active-hand ownership differs from actual frozen hands.");
            var memberTotals = claimed.GroupBy(hand => EconomyMembershipKey(hand.Membership)).ToDictionary(group => group.Key, group => group.Aggregate(0uL, (sum, hand) => checked(sum + HandContribution(hand))));
            if (!Same(player.MembershipContribution, memberTotals)) throw new InvalidDataException("Guild membership earned contribution was reset or reassigned.");
            var purchases = own.Where(row => row.Command == 234).Select(row => (Receipt: row, Request: GuildFeatureActionRequest.Parser.ParseFrom(row.Request))).ToArray();
            var totals = purchases.GroupBy(row => row.Request.TargetId).ToDictionary(group => group.Key, group => group.Aggregate(0u, (sum, row) => checked(sum + row.Request.Quantity)));
            if (!Same(player.ShopTotalCounts, totals)) throw new InvalidDataException("Guild lifetime purchase limits differ from protected actual purchases.");
            foreach (var (dayKey, day) in player.Days)
            {
                if (day is null || day.ShopCounts is null || day.MembershipContribution is null || day.Deals != player.Hands.Values.Count(hand => hand.BusinessDay == dayKey))
                    throw new InvalidDataException("Guild daily Deal usage was reset independently of the actual account's frozen hands.");
                var dayClaimed = claimed.Where(hand => hand.BusinessDay == dayKey).ToArray();
                var dayMembers = dayClaimed.GroupBy(hand => EconomyMembershipKey(hand.Membership)).ToDictionary(group => group.Key, group => group.Aggregate(0uL, (sum, hand) => checked(sum + HandContribution(hand))));
                var dayPurchases = purchases.Where(row => BusinessDay(DateTimeOffset.FromUnixTimeMilliseconds(row.Receipt.AtMs)) == dayKey).GroupBy(row => row.Request.TargetId)
                    .ToDictionary(group => group.Key, group => group.Aggregate(0u, (sum, row) => checked(sum + row.Request.Quantity)));
                if (day.EarnedContribution != dayClaimed.Aggregate(0uL, (sum, hand) => checked(sum + HandContribution(hand))) || !Same(day.MembershipContribution, dayMembers) || !Same(day.ShopCounts, dayPurchases))
                    throw new InvalidDataException("Guild daily earned contribution or permanent purchase count differs from actual protected actions.");
            }
            var rankingEvents = own.Where(row => row.Command == 146 && (row.Action == (uint)GuildFlipAction.Deal ||
                row.Action == (uint)GuildFlipAction.Claim && player.Hands[row.HandId].Cards.Any(value => value))).ToArray();
            if (player.RankingReachedAtMs != (rankingEvents.Length == 0 ? 0 : rankingEvents[^1].AtMs) ||
                player.RewardCardsReachedSequence != own.Where(row => row.Command == 146 && row.Action == (uint)GuildFlipAction.Claim && player.Hands[row.HandId].Cards.Any(value => value)).Select(row => row.Sequence).DefaultIfEmpty().Max())
                throw new InvalidDataException("Guild actual cumulative ranking tie-break facts differ from protected Deal/Claim events.");
        }
        foreach (var (id, growth) in state.Guilds)
        {
            var earned = state.Accounts.Values.SelectMany(player => player.Hands.Values).Where(hand => hand.Membership.GuildId == id).Aggregate(0uL, (sum, hand) => checked(sum + hand.Experience));
            if (!data.Guilds.Guilds.ContainsKey(id) || growth is null || growth.EarnedExperience != earned || growth.ResearchFunds != 0)
                throw new InvalidDataException("Guild growth experience or separate unspent research funds differ from actual successful Deals.");
        }
        if (receipts.Any(receipt => !state.Accounts.ContainsKey(receipt.AccountId)) || state.Accounts.Values.SelectMany(player => player.Hands.Values).Any(hand => !state.Guilds.ContainsKey(hand.Membership.GuildId)))
            throw new InvalidDataException("Guild economy retained operation/hand references an absent actual domain participant.");
    }

    private static void ValidateHand(SaveData data,ulong owner,ulong handId,GuildFlipHand hand,GuildEconomyReceipt[] receipts,GuildEconomyCatalog source,
        GuildWarIncome.History warPrefixes,ResearchHistory history)
    {
        if (hand is null || hand.Id != handId || hand.Level is < 1 or > 10 || hand.Membership is null || hand.Membership.GuildId == 0 ||
            hand.RatePerMillion != source.Rate(hand.Level) || hand.Experience != source.Experience(hand.Level) || hand.Cards is not { Length: 6 } ||
            hand.Draws is null || hand.Draws.Count != checked(hand.Changes + 1) || hand.RewardPools is not { Length: 7 } || hand.ChangeCosts is null ||
            !hand.ChangeCosts.SequenceEqual(source.ChangeCosts()) || hand.ClaimedSequence != 0 && hand.AbandonedSequence != 0 ||
            hand.DungeonSequenceBound is { } dungeonBound && (dungeonBound == 0 || data.GuildDungeon is null || dungeonBound > data.GuildDungeon.NextSequence))
            throw new InvalidDataException("Guild frozen hand lost its actual source level, rate, seven reward pools, swap prices or retained draw history.");
        for (var count = 0; count < 7; count++)
        {
            var pool = GuildFlipRewardPool.Parser.ParseFrom(hand.RewardPools[count]);
            if (pool.RewardCardCount != count) throw new InvalidDataException("Frozen guild hand reward pool has another lucky-card index.");
            RequireRewards(pool.Rewards, source.Rewards(hand.Level, count), "Frozen guild hand prize differs from its original Deal-level source pool.");
        }
        var deal = receipts.Single(row => row.Command == 146 && row.Sequence == handId);
        if (deal.Action != (uint)GuildFlipAction.Deal || deal.HandId != handId || deal.Expected != hand.Membership ||
            BusinessDay(DateTimeOffset.FromUnixTimeMilliseconds(deal.AtMs)) != hand.BusinessDay) throw new InvalidDataException("Frozen guild hand has no actual matching original Deal.");
        var priorResearchSpend=history.Debits[hand.Membership.GuildId].Where(row=>row.EconomyNextSequence<=handId)
            .Aggregate(0UL,(sum,row)=>checked(sum+row.FundsBefore-row.FundsAfter));
        var researchBound=checked(history.Debits.SelectMany(group=>group).Where(row=>row.EconomyNextSequence<=handId)
            .Select(row=>row.Sequence).DefaultIfEmpty().Max()+1);
        var expectedLevel=ResearchProgress(data,hand.Membership.GuildId,handId,priorResearchSpend,researchBound,hand.DungeonSequenceBound??0,
            warPrefixes.Before(deal.AccountId,deal.Command,deal.Request),history).Rule.Level;
        if (hand.Level != expectedLevel || data.GuildEconomy!.Accounts[owner].Hands.Values.Count(row => row.Id < handId && row.BusinessDay == hand.BusinessDay) >= source.FreeDeals(expectedLevel))
            throw new InvalidDataException("Frozen guild Deal level/free allowance differs from actual previous guild XP and same-account/day Deals.");
        var cards = new bool[6];
        for (var index = 0; index < hand.Draws.Count; index++)
        {
            var draw = hand.Draws[index]; var positions = index == 0 ? Enumerable.Range(0, 6).ToArray() : Enumerable.Range(0, 6).Where(position => !cards[position]).ToArray();
            if (draw is null || draw.Positions is null || draw.Samples is null || !draw.Positions.SequenceEqual(positions) || positions.Length == 0 ||
                draw.Samples.Length != positions.Length || draw.Samples.Any(sample => sample is < 0 or >= 1000000))
                throw new InvalidDataException("Guild independent draw samples changed their range/positions or rerolled a retained lucky card.");
            var receipt = receipts.Single(row => row.Sequence == draw.Sequence);
            if (receipt.Command != 146 || receipt.HandId != handId || receipt.Expected != hand.Membership ||
                receipt.Action != (uint)(index == 0 ? GuildFlipAction.Deal : GuildFlipAction.Change) ||
                BusinessDay(DateTimeOffset.FromUnixTimeMilliseconds(receipt.AtMs)) != hand.BusinessDay || index == 0 && draw.Sequence != handId ||
                index != 0 && draw.Sequence <= hand.Draws[index - 1].Sequence)
                throw new InvalidDataException("Guild frozen sample has no actual ordered same-day/member Deal/Change receipt.");
            var cost = index == 0 ? 0 : hand.ChangeCosts[Math.Min(index - 1, hand.ChangeCosts.Length - 1)];
            RequireRewards(receipt.Costs.Select(ResourceRewardSummary.Parser.ParseFrom), cost == 0 ? [] : [new() { RewardType = 95, Quantity = cost }], "Guild frozen swap charged a different source price step.");
            if (ResourceGrantCommit.Parser.ParseFrom(receipt.Grant).Rewards.Count != 0) throw new InvalidDataException("Deal/Change fabricated a reward grant before Claim.");
            for (var sample = 0; sample < positions.Length; sample++) cards[positions[sample]] = draw.Samples[sample] < hand.RatePerMillion;
        }
        if (!hand.Cards.SequenceEqual(cards)) throw new InvalidDataException("Guild saved cards differ from their complete frozen independent samples.");
        if (hand.ClaimedSequence != 0)
        {
            var claim = receipts.Single(row => row.Sequence == hand.ClaimedSequence);
            if (claim.Command != 146 || claim.Action != (uint)GuildFlipAction.Claim || claim.HandId != handId || claim.Expected != hand.Membership ||
                claim.Sequence <= hand.Draws[^1].Sequence || BusinessDay(DateTimeOffset.FromUnixTimeMilliseconds(claim.AtMs)) != hand.BusinessDay || claim.Costs.Length != 0)
                throw new InvalidDataException("Guild actual Claim changed its same-day frozen membership/hand or charged an invented cost.");
            RequireRewards(ResourceGrantCommit.Parser.ParseFrom(claim.Grant).Rewards, source.Rewards(hand.Level, cards.Count(value => value)), "Guild Claim reward differs from frozen original Deal-level/current actual lucky-card prize.");
        }
        if (hand.AbandonedSequence != 0)
        {
            var next = receipts.Single(row => row.Sequence == hand.AbandonedSequence);
            if (next.Action != (uint)GuildFlipAction.Deal || next.Command != 146 || next.Sequence <= hand.Draws[^1].Sequence ||
                next.Expected == hand.Membership && BusinessDay(DateTimeOffset.FromUnixTimeMilliseconds(next.AtMs)) == hand.BusinessDay)
                throw new InvalidDataException("A retained abandoned guild hand has no actual new Deal after date/member change.");
        }
    }
    private static ulong HandContribution(GuildFlipHand hand) => Sum(GuildFlipRewardPool.Parser.ParseFrom(hand.RewardPools[hand.Cards.Count(value => value)]).Rewards.Where(reward => reward.RewardType == 57));
    private static ulong Sum(IEnumerable<ResourceRewardSummary> values) => values.Aggregate(0uL, (sum, row) => checked(sum + row.Quantity));
    private static bool Same<TKey, TValue>(Dictionary<TKey, TValue> left, Dictionary<TKey, TValue> right) where TKey : notnull =>
        left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var value) && EqualityComparer<TValue>.Default.Equals(pair.Value, value));
    private static void RequireRewards(IEnumerable<ResourceRewardSummary> actual, IEnumerable<ResourceRewardSummary> expected, string message)
    { if (!actual.SequenceEqual(expected)) throw new InvalidDataException(message); }
    public void ValidateEconomySourceReceipts(SaveData data)
    {
        ValidateEconomyState(data);
        if (data.GuildEconomy is null) return;
        var source = GuildEconomyCatalog.Shared;
        economyRewards.Value.Validate(source.Offers.Values.Select(row => row.Reward));
        economyRewards.Value.Validate(Enumerable.Range(1, 10).SelectMany(level => Enumerable.Range(0, 7).SelectMany(count => source.Rewards((uint)level, count))));
    }
}
