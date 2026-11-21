using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SixBoxDependencyService
{
    public const string WorkshopVersion = "wonderland-workshop-local-v1";
    public const string WorkshopSourceSha256 = WonderlandExplorationCatalog.SourceSha256;
    private static readonly IReadOnlyDictionary<string, DependencyOffer> ProtectionOffers = ReadProtectionOffers();
    private static bool IsWorkshop(string action) => action is "exchange-protection" or "occult-batch";
    private static IReadOnlyDictionary<string, DependencyOffer> OffersFor(string action, IReadOnlyDictionary<string, DependencyOffer> existing)
        => action == "exchange-protection" ? ProtectionOffers : existing;

    public static void ValidateWorkshopViewWire(GetFeatureViewRequest request, byte[] wire)
    {
        if (request.Feature != Feature || request.View != "wonderland" || !request.Equals(new GetFeatureViewRequest { Feature = Feature, View = "wonderland" }) || !wire.AsSpan().SequenceEqual(request.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "Wonderland workshop view requires the exact canonical feature/view fields.");
    }

    public static void ValidateWorkshopWire(ExecuteFeatureActionRequest request, byte[] wire)
    {
        if (request.Feature != Feature || !IsWorkshop(request.Action) || request.OperationId.Length != 16 || !request.Equals(new ExecuteFeatureActionRequest
            { Feature = Feature, Action = request.Action, OperationId = request.OperationId, PayloadJson = request.PayloadJson }) || !wire.AsSpan().SequenceEqual(request.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "Wonderland workshop action requires exact canonical selectors and a16-byte operation ID.");
    }

    private static IReadOnlyDictionary<string, DependencyOffer> ReadProtectionOffers()
    {
        // The original frozen economy already contains these exact three rows, deliberately unpublished until gathering exists.
        using var economy = JsonDocument.Parse(SixBoxDependencyCatalog.FrozenEconomy);
        var rows = economy.RootElement.GetProperty("shopOffers").EnumerateArray().Where(row => row.GetProperty("sourceRow").GetUInt32() is >= 6 and <= 8).ToArray();
        if (rows.Length != 3 || rows.Any(row => row.GetProperty("enabled").GetBoolean())) throw new InvalidDataException("Protection offers must be the three original unpublished source rows.");
        ResourceRewardSummary[] Rewards(JsonElement value) => value.EnumerateArray().Select(row => new ResourceRewardSummary
        { RewardType = row.GetProperty("rewardType").GetUInt32(), DefinitionId = row.GetProperty("definitionId").GetUInt32(), Quantity = row.GetProperty("quantity").GetUInt64() }).ToArray();
        var offers = rows.Select(row => new DependencyOffer(row.GetProperty("id").GetString()!, row.GetProperty("sourceRow").GetUInt32(),
            row.GetProperty("dailyLimit").GetUInt32(), true, row.GetProperty("minimumLevel").GetUInt32(), Rewards(row.GetProperty("costs")), Rewards(row.GetProperty("rewards")))).ToDictionary(row => row.Id, StringComparer.Ordinal);
        foreach (var row in offers.Values)
            if (row.Limit != 100 || row.MinimumLevel != 60 || row.Costs.Count != 1 || row.Costs[0].RewardType != 95 || row.Costs[0].DefinitionId != 0 || row.Costs[0].Quantity != (row.SourceRow - 5) * 10000uL ||
                row.Rewards.Count != 1 || row.Rewards[0].RewardType != 4 || row.Rewards[0].DefinitionId != 42254 + row.SourceRow || row.Rewards[0].Quantity != 1)
                throw new InvalidDataException("Protection offer differs from its source price/item/quota.");
        return offers;
    }

    private ExecuteFeatureActionResponse? ResolveWorkshopReplay(SaveData data, ulong owner, ExecuteFeatureActionRequest request, string key, string hash)
    {
        if (!data.Operations.TryGetValue(key, out var saved)) return null;
        if (saved.DependencyRuleVersion != SixBoxDependencyCatalog.Version || saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "Workshop operation ID belongs to another committed request.");
        ValidateCommitted(saved, request.OperationId, 259);
        var (_, world, progress) = Read(data, owner); var now = clock.GetUtcNow();
        ResourceRecovery.Settle(world, now);
        var receipt = JsonSerializer.Deserialize<SixBoxDependencyReceipt>(saved.Response)!;
        var reply = ExecuteFeatureActionResponse.Parser.ParseFrom(receipt.Response);
        grants.Reconcile(reply.Grant, world); Absolute(reply, world);
        var result = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(reply.ResultJson.Span)!;
        result["replayed"] = JsonSerializer.SerializeToElement(true);
        result["projection"] = JsonSerializer.SerializeToElement(WorkshopProjection(world, progress, now));
        reply.ResultJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(result));
        return reply;
    }

    private GetFeatureViewResponse GetWonderlandWorkshop(ulong accountId) => store.ReadActivityProjection(data =>
    {
        var (_, world, progress) = Read(data, accountId);
        return new GetFeatureViewResponse { ProjectionJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(WorkshopProjection(world, progress, clock.GetUtcNow()))) };
    });

    private object WorkshopProjection(EnterWorldResponse world, SixBoxDependencyProgress progress, DateTimeOffset now)
    {
        var day = Day(now);
        if (string.CompareOrdinal(day, progress.ShopBusinessDay) < 0) throw new InvalidDataException("Workshop business clock moved backwards.");
        object ViewOffer(DependencyOffer offer)
        {
            var counters = offer.SourceRow is >= 6 and <= 8 ? progress.WonderlandProtectionDailyBought : progress.ShopDailyBought;
            var used = day == progress.ShopBusinessDay && counters is not null ? counters[offer.Id] : 0;
            var remaining = offer.Limit - used;
            var maximum = Math.Min(remaining, offer.Costs.Min(row => Count(world, row.RewardType, row.DefinitionId) / row.Quantity));
            if (world.Profile.Baseline.Role.Level < 60) maximum = 0;
            return new { id = offer.Id, source_row = offer.SourceRow, limit = offer.Limit, used, remaining, max_purchase_count = maximum, daily = true,
                minimum_level = offer.MinimumLevel, costs = offer.Costs, rewards = offer.Rewards, action = offer.SourceRow <= 5 ? "exchange" : "exchange-protection" };
        }
        return new { feature = Feature, view = "wonderland", policy_id = WorkshopVersion, source_sha256 = WorkshopSourceSha256,
            state_version = progress.Revision, server_time = now.ToUnixTimeSeconds(), shop_business_day = day,
            resource_balances = SixBoxDependencyCatalog.ResourceWalletIds.Select(id => new { currency_id = id, balance = Count(world, id, 0).ToString(CultureInfo.InvariantCulture) }).ToArray(),
            shop_offers = catalog.Offers.Values.Where(row => row.Id.StartsWith("qjtx-", StringComparison.Ordinal)).Concat(ProtectionOffers.Values).OrderBy(row => row.SourceRow).Select(ViewOffer).ToArray(),
            energy_inputs = catalog.EnergyInputs.Values.ToArray(), maximum_energy_slots = 3, maximum_batch_times = ushort.MaxValue };
    }

    private static Dictionary<string, uint> InitializeProtectionCounters(SixBoxDependencyProgress progress)
        => progress.WonderlandProtectionDailyBought ??= ProtectionOffers.Keys.ToDictionary(id => id, _ => 0u, StringComparer.Ordinal);

    private static void ValidateWorkshopPayload(string action, SixBoxDependencyPayload payload)
    {
        if (payload.items is null || payload.offer_id is null) throw Reject(ResultCode.BadPayload, "Workshop selectors must not be null.");
        if (action == "exchange-protection")
        {
            if (payload.quantity == 0 || payload.times != 0 || payload.items.Length != 0 || !ProtectionOffers.ContainsKey(payload.offer_id))
                throw Reject(ResultCode.BadPayload, "Protection exchange requires exact source row6..8, positive quantity and no ritual selectors.");
        }
        else if (payload.quantity != 0 || payload.offer_id.Length != 0 || payload.times == 0 || payload.items.Length is < 1 or > 3 || payload.items.Any(id => !SixBoxDependencyCatalog.ExpectedEnergyInputs.ContainsKey(id)))
            throw Reject(ResultCode.BadPayload, "Batch ritual requires1..65535 times and one-to-three actual source crystals.");
    }

    private static ResourceRewardSummary[] OccultCosts(uint[] items, int times) => items.GroupBy(id => id).Select(group => new ResourceRewardSummary
    { RewardType = 4, DefinitionId = group.Key, Quantity = checked((ulong)group.Count() * (ulong)times) }).ToArray();

    private static ResourceRewardSummary[] OccultRewards(DependencyEnergyDraw[] draws, int slots, IReadOnlyList<DependencyEnergyResult> results)
        => draws.Chunk(slots).SelectMany(ritual => results.Single(row => ritual.Sum(draw => draw.Value) >= row.Minimum && ritual.Sum(draw => draw.Value) <= row.Maximum).Rewards)
            .GroupBy(row => (row.RewardType, row.DefinitionId)).Select(group => new ResourceRewardSummary
            { RewardType = group.Key.RewardType, DefinitionId = group.Key.DefinitionId, Quantity = group.Aggregate(0uL, (sum, row) => checked(sum + row.Quantity)) }).ToArray();

    private static void ValidateProtectionLedger(SaveData data, AccountRecord account, SixBoxDependencyProgress progress)
    {
        var records = data.Operations.Where(row => row.Key.StartsWith(account.AccountId.ToString(CultureInfo.InvariantCulture) + "/", StringComparison.Ordinal) && row.Value.DependencyRuleVersion == SixBoxDependencyCatalog.Version)
            .Select(row => (Operation: row.Value, Receipt: JsonSerializer.Deserialize<SixBoxDependencyReceipt>(row.Value.Response) ?? throw new InvalidDataException("Null dependency receipt.")))
            .Select(row => (row.Operation, Request: ExecuteFeatureActionRequest.Parser.ParseFrom(row.Receipt.Request)))
            .Where(row => row.Request.Action == "exchange-protection").ToArray();
        if (progress.WonderlandProtectionDailyBought is null)
        { if (records.Length != 0) throw new InvalidDataException("Protection purchases lack their persisted quota ledger."); return; }
        var expected = ProtectionOffers.Keys.ToDictionary(id => id, _ => 0u, StringComparer.Ordinal);
        foreach (var row in records.Where(row => Day(DateTimeOffset.FromUnixTimeMilliseconds(row.Operation.CommittedAtMs)) == progress.ShopBusinessDay))
        {
            var payload = JsonSerializer.Deserialize<SixBoxDependencyPayload>(row.Request.PayloadJson.Span, PayloadJson) ?? throw new InvalidDataException("Null protection purchase payload.");
            ValidateWorkshopPayload(row.Request.Action, payload); expected[payload.offer_id] = checked(expected[payload.offer_id] + payload.quantity);
        }
        if (!progress.WonderlandProtectionDailyBought.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(expected.Keys) || expected.Any(row => row.Value > ProtectionOffers[row.Key].Limit || progress.WonderlandProtectionDailyBought[row.Key] != row.Value))
            throw new InvalidDataException("Protection daily quota differs from its complete committed source ledger.");
    }

    private static void ValidateWorkshopCommitted(OperationRecord operation, ByteString operationId, ushort command, SixBoxDependencyReceipt receipt, ExecuteFeatureActionRequest request)
    {
        if (command != 259 || !receipt.WireRequest.AsSpan().SequenceEqual(receipt.Request) || receipt.LocalPolicyVersion != WorkshopVersion || receipt.LocalPolicySha256 != WorkshopSourceSha256)
            throw new InvalidDataException("Workshop receipt lacks its canonical259 and exact source policy.");
        var payload = JsonSerializer.Deserialize<SixBoxDependencyPayload>(request.PayloadJson.Span, PayloadJson) ?? throw new InvalidDataException("Null workshop payload.");
        ValidateWorkshopPayload(request.Action, payload);
        ResourceRewardSummary[] costs, rewards;
        if (request.Action == "exchange-protection")
        {
            var offer = ProtectionOffers[payload.offer_id];
            if (receipt.EnergyDraws.Length != 0 || payload.quantity > offer.Limit) throw new InvalidDataException("Protection purchase carries impossible quantity or RNG.");
            costs = Multiply(offer.Costs, payload.quantity); rewards = Multiply(offer.Rewards, payload.quantity);
        }
        else
        {
            if (receipt.EnergyDraws.Length != checked(payload.items.Length * payload.times)) throw new InvalidDataException("Batch receipt lacks every source ritual draw.");
            for (var i = 0; i < receipt.EnergyDraws.Length; i++)
            {
                var input = SixBoxDependencyCatalog.ExpectedEnergyInputs[payload.items[i % payload.items.Length]]; var sample = receipt.EnergyDraws[i];
                if (sample.ItemId != input.ItemId || sample.Minimum != input.Minimum || sample.Maximum != input.Maximum || sample.Sample < 0 || sample.Sample > input.Maximum - input.Minimum || sample.Value != input.Minimum + sample.Sample)
                    throw new InvalidDataException("Batch frozen draw differs from its exact source crystal interval.");
            }
            costs = OccultCosts(payload.items, payload.times); rewards = OccultRewards(receipt.EnergyDraws, payload.items.Length, SixBoxDependencyCatalog.ExpectedEnergyResults);
        }
        var response = ExecuteFeatureActionResponse.Parser.ParseFrom(receipt.Response);
        if (!receipt.Costs.SequenceEqual(costs) || !receipt.Rewards.SequenceEqual(rewards) || response.Grant is null || !response.Grant.Rewards.SequenceEqual(rewards) ||
            response.Grant.HeroUpserts.Count != 0 || response.Grant.EquipmentUpserts.Count != 0 || response.Grant.SoulBoneUpserts.Count != 0 || response.Grant.GrantedHeroes.Count != 0 || response.Grant.GrantedEquipment.Count != 0 ||
            response.Grant.VipExperience != 0 || response.Grant.VipLevel != 0 || !response.ItemStacks.Equals(response.Grant.ItemStacks) ||
            response.ItemStacks.Select(row => row.ItemId).Distinct().Count() != response.ItemStacks.Count || response.CurrencyBalances.Select(row => row.CurrencyId).Distinct().Count() != response.CurrencyBalances.Count ||
            !response.CurrencyBalances.Select(row => (row.CurrencyId, row.Balance)).SequenceEqual(response.Grant.CurrencyBalances.Select(row => (row.CurrencyId, row.Balance))))
            throw new InvalidDataException("Workshop receipt differs from its complete source debit/grant response.");
        var touched = costs.Concat(rewards).Select(row => (row.RewardType, row.DefinitionId)).ToHashSet();
        if (receipt.Balances.Length != touched.Count || !receipt.Balances.Select(row => (row.RewardType, row.DefinitionId)).ToHashSet().SetEquals(touched)) throw new InvalidDataException("Workshop before/after balance domain is incomplete.");
        foreach (var balance in receipt.Balances)
        {
            var paid = costs.Where(row => row.RewardType == balance.RewardType && row.DefinitionId == balance.DefinitionId).Aggregate(0uL, (sum, row) => checked(sum + row.Quantity));
            var award = rewards.Where(row => row.RewardType == balance.RewardType && row.DefinitionId == balance.DefinitionId).Aggregate(0uL, (sum, row) => checked(sum + row.Quantity));
            if (balance.Before < paid || ulong.MaxValue - (balance.Before - paid) < award || balance.After != balance.Before - paid + award) throw new InvalidDataException("Workshop balance delta differs from its exact source price/reward.");
            var actual = balance.RewardType == 4 ? response.ItemStacks.SingleOrDefault(row => row.ItemId == balance.DefinitionId)?.Quantity : response.CurrencyBalances.SingleOrDefault(row => row.CurrencyId == (balance.RewardType == 95 ? 3 : balance.RewardType))?.Balance;
            if (actual != balance.After) throw new InvalidDataException("Workshop absolute balance differs from its source debit/grant audit.");
        }
        using var document = JsonDocument.Parse(response.ResultJson.Memory); var result = document.RootElement;
        if (result.GetProperty("policy_id").GetString() != WorkshopVersion || result.GetProperty("source_sha256").GetString() != WorkshopSourceSha256 || result.GetProperty("action").GetString() != request.Action || result.GetProperty("replayed").GetBoolean() ||
            result.GetProperty("energy").GetInt32() != receipt.EnergyDraws.Sum(row => row.Value)) throw new InvalidDataException("Workshop result differs from its frozen source receipt.");
    }
}
