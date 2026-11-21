using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record TrainingDraw(uint Attempt, int Attribute, int WeightUpperBound, int WeightSample, int Band,
    int UniformUpperBound, int UniformSample, int Millis, int RawDelta, int Before, int After);
public sealed record TrainingBatch(string OperationId, uint DefinitionId, uint HeroLevel, uint VipLevel,
    uint Method, uint Times, long CreatedAtMs, uint ItemId, ulong ItemCost, ulong SoulCoins, ulong Diamonds,
    int[] Before, int[] Net, TrainingDraw[] Draws);
public sealed class TrainingInvestment
{
    public string Version { get; set; } = TrainingService.Format;
    public string SourceSha256 { get; set; } = TrainingCatalog.SourceSha256;
    public Dictionary<uint, ulong> Materials { get; set; } = [];
    public ulong SoulCoins { get; set; }
    public ulong Diamonds { get; set; }
    public Dictionary<uint, ulong> MethodAttempts { get; set; } = [];
    public int[] Accepted { get; set; } = new int[4];
    public byte[]? Pending { get; set; }
    public string? PendingOperationId { get; set; }
    public string LastOperationId { get; set; } = string.Empty;
}

public sealed class TrainingService(LocalStore store, TimeProvider clock, HeroDevelopmentService heroes,
    HeroGrowth growth, Func<int, int> draw)
{
    public const string Format = "personal-training-v1";
    private const uint PotionId = 40004;

    public ExecutePartnerDevelopmentResponse Execute(ulong accountId, ExecutePartnerDevelopmentRequest request)
    {
        ValidateRequest(request);
        var key = $"{accountId}/228/{Convert.ToHexString(request.OperationId.Span)}";
        var hash = Hash(request.ToByteArray());
        return store.Commit(data =>
        {
            if (data.Operations.TryGetValue(key, out var committed) && committed.RequestSha256 != hash)
                throw Reject(ResultCode.RequestConflict, "训练操作编号已用于其他请求。");
            var (account, world, hero, partners, partner) = heroes.ReadRole(data, accountId, request.HeroInstanceId);
            if (committed is not null)
            {
                var audit = ReadCommitted(committed, request.OperationId);
                ValidateSourceReceipt(audit, growth.Training);
                var replay = ExecutePartnerDevelopmentResponse.Parser.ParseFrom(audit.Response);
                if (!DivinitySourceCatalog.HistoricalDefinitionMatches(replay.HeroUpserts.Single(), hero))
                    throw Reject(ResultCode.RequestConflict, "训练目标已改变，请重新读取当前伙伴。");
                Reconcile(replay, world, hero, partner);
                replay.Replayed = true;
                return replay;
            }
            if (!growth.Training.IsAvailable(hero.HeroDefinitionId))
                throw Reject(ResultCode.UnsupportedCommand, "该伙伴没有已发布的训练来源。");
            var investmentCapture=PartnerInvestmentLedger.Capture(account,hero.HeroInstanceId,world,partners);
            var beforePartner = partner.ToByteArray();
            var beforeHero = hero.ToByteArray();
            var itemBefore = Quantity(world);
            var coin = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 2);
            var diamond = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3);
            var coinBefore = coin.Balance; var diamondBefore = diamond.Balance;
            TrainingBatch? batch = null;
            var result = new ExecutePartnerDevelopmentResponse { OperationId = request.OperationId, Action = request.Action };
            if (request.Action == PartnerDevelopmentAction.TrainingPropose)
            {
                if (world.Profile.Baseline.VipLevel < growth.Training.MinimumVip(request.Times))
                    throw Reject(ResultCode.UnsupportedCommand, "训练次数尚未达到原配置VIP条件。");
                var accepted = TrainingCatalog.Totals(partner);
                var caps = growth.Training.Caps(hero);
                if (accepted.SequenceEqual(caps)) throw Reject(ResultCode.BadPayload, "四项训练属性均已达到当前等级上限。");
                var method = growth.Training.Method(request.Method);
                var itemCost = checked(method.ItemCost * request.Times);
                var coinCost = checked(method.CoinCost * request.Times);
                var diamondCost = checked(method.DiamondCost * request.Times);
                var item = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == method.ItemId);
                if (item is null || item.Quantity < itemCost || coin.Balance < coinCost || diamond.Balance < diamondCost)
                    throw Reject(ResultCode.ItemNotEnough, "训练整批材料或魂币/钻石不足，未执行抽样。");
                item.Quantity -= itemCost;
                if (item.Quantity == 0) world.Inventory.Baseline.Items.Remove(item);
                coin.Balance -= coinCost; diamond.Balance -= diamondCost;
                var provisional = accepted.ToArray();
                var definition = growth.Training.Definition(hero.HeroDefinitionId);
                var tier = growth.Training.Tier(hero.Level);
                var weights = tier.Weights.Sum();
                var samples = new List<TrainingDraw>();
                for (uint attempt = 0; attempt < request.Times; attempt++)
                    for (var attribute = 0; attribute < 4; attribute++)
                    {
                        var weightSample = Draw(weights);
                        var band = SelectBand(tier.Weights, weightSample);
                        var uniformBound = checked(tier.MaximumMillis[band] - tier.MinimumMillis[band] + 1);
                        var uniformSample = Draw(uniformBound);
                        var millis = checked(tier.MinimumMillis[band] + uniformSample);
                        var delta = checked((int)Math.Round(definition.BaseAttributes[attribute] * millis / 1000m, MidpointRounding.ToEven));
                        var before = provisional[attribute];
                        provisional[attribute] = Math.Clamp(checked(before + delta), 0, caps[attribute]);
                        samples.Add(new TrainingDraw(attempt, attribute, weights, weightSample, band, uniformBound,
                            uniformSample, millis, delta, before, provisional[attribute]));
                    }
                var net = provisional.Select((value, index) => checked(value - accepted[index])).ToArray();
                batch = new TrainingBatch(Convert.ToHexString(request.OperationId.Span), hero.HeroDefinitionId, hero.Level,
                    world.Profile.Baseline.VipLevel, request.Method, request.Times, clock.GetUtcNow().ToUnixTimeMilliseconds(),
                    method.ItemId, itemCost, coinCost, diamondCost, accepted, net, samples.ToArray());
                partner.TrainingPending = Pending(batch);
                account.TrainingInvestments ??= [];
                if (!account.TrainingInvestments.TryGetValue(hero.HeroInstanceId, out var investment))
                { investment = new TrainingInvestment(); account.TrainingInvestments.Add(hero.HeroInstanceId, investment); }
                investment.Materials[method.ItemId] = checked(investment.Materials.GetValueOrDefault(method.ItemId) + itemCost);
                investment.SoulCoins = checked(investment.SoulCoins + coinCost);
                investment.Diamonds = checked(investment.Diamonds + diamondCost);
                investment.MethodAttempts[request.Method] = checked(investment.MethodAttempts.GetValueOrDefault(request.Method) + request.Times);
                investment.Pending = partner.TrainingPending.ToByteArray();
                investment.PendingOperationId = batch.OperationId;
                investment.LastOperationId = batch.OperationId;
            }
            else
            {
                var pending = partner.TrainingPending ?? throw Reject(ResultCode.BadPayload, "没有待接受的训练结果。");
                var delta = TrainingCatalog.Deltas(pending);
                partner.TrainingAttack = checked(partner.TrainingAttack + delta[0]);
                partner.TrainingMaxHp = checked(partner.TrainingMaxHp + delta[1]);
                partner.TrainingDefense = checked(partner.TrainingDefense + delta[2]);
                partner.TrainingMagicDefense = checked(partner.TrainingMagicDefense + delta[3]);
                partner.TrainingPending = null;
                var investment = account.TrainingInvestments![hero.HeroInstanceId];
                investment.Accepted = TrainingCatalog.Totals(partner);
                investment.Pending = null; investment.PendingOperationId = null;
                investment.LastOperationId = Convert.ToHexString(request.OperationId.Span);
                result.TrainingAttackDelta = delta[0]; result.TrainingMaxHpDelta = delta[1];
                result.TrainingDefenseDelta = delta[2]; result.TrainingMagicDefenseDelta = delta[3];
            }
            growth.ApplyFormation(world, partners, HeartMethodService.Context(account, clock.GetUtcNow()));
            Reconcile(result, world, hero, partner);
            account.World = world.ToByteArray(); account.PartnerState = partners.ToByteArray();
            var receipt = new TrainingAudit(Format, TrainingCatalog.SourceSha256, request.ToByteArray(), result.ToByteArray(),
                beforeHero, beforePartner, batch, itemBefore, coinBefore, diamondBefore);
            ValidateSourceReceipt(receipt, growth.Training);
            data.Operations.Add(key, new OperationRecord { ReceiptFormat = Format, RequestSha256 = hash,
                Response = JsonSerializer.SerializeToUtf8Bytes(receipt), CommittedAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds() });
            if(hero.HeroInstanceId>1) PartnerInvestmentLedger.Seal(data,key,investmentCapture,request.Action.ToString(),TrainingCatalog.SourceSha256);
            return result;
        });
    }

    internal static void ValidateInvestmentShape(AccountRecord account, EnterWorldResponse world, GetPartnerDevelopmentStateResponse states)
    {
        var owned = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToDictionary(hero => hero.HeroInstanceId);
        var partners = states.States.ToDictionary(state => state.HeroInstanceId);
        if (account.TrainingInvestments is not null)
            foreach (var (id, investment) in account.TrainingInvestments)
            {
                if (!owned.ContainsKey(id) || !partners.TryGetValue(id, out var partner) || investment is null ||
                    investment.Version != Format || investment.SourceSha256 != TrainingCatalog.SourceSha256 || investment.Materials is null ||
                    investment.Materials.Count != 1 || !investment.Materials.TryGetValue(PotionId, out var materials) || materials == 0 ||
                    investment.MethodAttempts is null || investment.MethodAttempts.Count == 0 || investment.MethodAttempts.Any(row => row.Key is < 1 or > 3 || row.Value == 0) ||
                    investment.Accepted is not { Length: 4 } || investment.Accepted.Any(value => value < 0) || !Operation(investment.LastOperationId) ||
                    (investment.Pending is null ? investment.PendingOperationId is not null : investment.Pending.Length == 0 || !Operation(investment.PendingOperationId) ||
                        investment.PendingOperationId != investment.LastOperationId))
                    throw new InvalidDataException($"Training investment {id} has invalid ownership, source, costs, method counts or current-state binding.");
                if (!TrainingCatalog.Totals(partner).SequenceEqual(investment.Accepted) ||
                    (investment.Pending is null ? partner.TrainingPending is not null : partner.TrainingPending is null || !partner.TrainingPending.ToByteArray().SequenceEqual(investment.Pending)))
                    throw new InvalidDataException($"Training investment {id} does not account for accepted totals, current pending and full actual cost.");
            }
        foreach (var partner in partners.Values)
            if ((TrainingCatalog.Totals(partner).Any(value => value != 0) || partner.TrainingPending is not null) &&
                (account.TrainingInvestments is null || !account.TrainingInvestments.ContainsKey(partner.HeroInstanceId)))
                throw new InvalidDataException($"Trained hero {partner.HeroInstanceId} lacks actual paid batch evidence; no historical investment was invented.");
    }

    internal static void ValidateInvestments(AccountRecord account, EnterWorldResponse world, GetPartnerDevelopmentStateResponse states, TrainingCatalog catalog)
    {
        ValidateInvestmentShape(account, world, states);
        if (account.TrainingInvestments is null) return;
        var owned = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToDictionary(hero => hero.HeroInstanceId);
        foreach (var (id, investment) in account.TrainingInvestments)
        {
            if (!catalog.IsAvailable(owned[id].HeroDefinitionId))
                throw new InvalidDataException($"Training investment {id} belongs to a definition with no published training source.");
            ulong items = 0, coins = 0, diamonds = 0;
            foreach (var (methodId, attempts) in investment.MethodAttempts)
            {
                var method = catalog.Method(methodId);
                items = checked(items + checked(method.ItemCost * attempts));
                coins = checked(coins + checked(method.CoinCost * attempts));
                diamonds = checked(diamonds + checked(method.DiamondCost * attempts));
            }
            if (investment.Materials[PotionId] != items || investment.SoulCoins != coins || investment.Diamonds != diamonds)
                throw new InvalidDataException($"Training investment {id} does not match recorded method counts and exact source fees.");
        }
    }

    internal static void ValidateCommitted(OperationRecord record, ByteString operationId) => _ = ReadCommitted(record, operationId);

    private static void ValidateSourceReceipt(TrainingAudit audit, TrainingCatalog catalog)
    {
        var hero = HeroSummary.Parser.ParseFrom(audit.HeroBefore);
        var before = PartnerDevelopmentState.Parser.ParseFrom(audit.PartnerBefore);
        var response = ExecutePartnerDevelopmentResponse.Parser.ParseFrom(audit.Response);
        if (!catalog.IsAvailable(hero.HeroDefinitionId)) throw new InvalidDataException("Training receipt has an unavailable source definition.");
        catalog.Validate(hero, before);
        catalog.Validate(response.HeroUpserts.Single(), response.States.Single());
        if (audit.Batch is not { } batch) return;
        ValidateBatchShape(batch);
        if (batch.VipLevel < catalog.MinimumVip(batch.Times))
            throw new InvalidDataException("Training receipt count differs from its source VIP gate.");
        var method = catalog.Method(batch.Method);
        if (batch.ItemId != method.ItemId || batch.ItemCost != checked(method.ItemCost * batch.Times) ||
            batch.SoulCoins != checked(method.CoinCost * batch.Times) || batch.Diamonds != checked(method.DiamondCost * batch.Times))
            throw new InvalidDataException("Training receipt differs from its exact source payment.");
        var caps = catalog.Caps(hero); var tier = catalog.Tier(hero.Level); var basis = catalog.Definition(hero.HeroDefinitionId).BaseAttributes;
        if (batch.Before.Where((value, index) => value > caps[index]).Any() || batch.Before.SequenceEqual(caps))
            throw new InvalidDataException("Training receipt started above or at all source caps.");
        foreach (var sample in batch.Draws)
            if (sample.WeightUpperBound != tier.Weights.Sum() || sample.Band != SelectBand(tier.Weights, sample.WeightSample) ||
                sample.UniformUpperBound != tier.MaximumMillis[sample.Band] - tier.MinimumMillis[sample.Band] + 1 ||
                sample.Millis != tier.MinimumMillis[sample.Band] + sample.UniformSample ||
                sample.RawDelta != checked((int)Math.Round(basis[sample.Attribute] * sample.Millis / 1000m, MidpointRounding.ToEven)) ||
                sample.After != Math.Clamp(checked(sample.Before + sample.RawDelta), 0, caps[sample.Attribute]))
                throw new InvalidDataException("Training receipt sample differs from source weight, inclusive thousandth band, base multiplier or clamp.");
    }

    private static TrainingAudit ReadCommitted(OperationRecord record, ByteString operationId)
    {
        TrainingAudit audit; ExecutePartnerDevelopmentRequest request; ExecutePartnerDevelopmentResponse response;
        HeroSummary beforeHero; PartnerDevelopmentState before;
        try
        {
            audit = JsonSerializer.Deserialize<TrainingAudit>(record.Response) ?? throw new InvalidDataException("Training receipt is null.");
            if (record.ReceiptFormat != Format || audit.Version != Format || audit.SourceSha256 != TrainingCatalog.SourceSha256 ||
                audit.Request is not { Length: > 0 } || audit.Response is not { Length: > 0 } || audit.HeroBefore is not { Length: > 0 } || audit.PartnerBefore is not { Length: > 0 })
                throw new InvalidDataException("Training receipt source or required content is incomplete.");
            request = ExecutePartnerDevelopmentRequest.Parser.ParseFrom(audit.Request); ValidateRequest(request);
            response = ExecutePartnerDevelopmentResponse.Parser.ParseFrom(audit.Response);
            beforeHero = HeroSummary.Parser.ParseFrom(audit.HeroBefore); before = PartnerDevelopmentState.Parser.ParseFrom(audit.PartnerBefore);
        }
        catch (Exception error) when (error is JsonException or InvalidProtocolBufferException or CommandRejectedException)
        { throw new InvalidDataException("Training receipt has invalid JSON, protocol or request fields.", error); }
        if (record.RequestSha256 != Hash(audit.Request) || !request.OperationId.Equals(operationId) || !response.OperationId.Equals(operationId) ||
            response.Action != request.Action || response.Replayed || response.HeroUpserts.Count != 1 || response.States.Count != 1 ||
            response.RemovedHeroInstanceIds.Count != 0 || response.Rewards.Count != 0 || response.ResetCosts.Count != 0 || response.ResetRefunds.Count != 0 ||
            response.ResetPreviewToken.Length != 0 || response.ItemStacks.Count != 1 || response.ItemStacks[0].ItemId != PotionId)
            throw new InvalidDataException("Training receipt operation or mutation shape is invalid.");
        var hero = response.HeroUpserts[0]; var after = response.States[0];
        if (hero.HeroInstanceId != request.HeroInstanceId || beforeHero.HeroInstanceId != hero.HeroInstanceId || before.HeroInstanceId != hero.HeroInstanceId ||
            after.HeroInstanceId != hero.HeroInstanceId || hero.HeroDefinitionId != beforeHero.HeroDefinitionId || hero.Level != beforeHero.Level ||
            hero.BreakthroughLevel != beforeHero.BreakthroughLevel || hero.AscensionLevel != beforeHero.AscensionLevel)
            throw new InvalidDataException("Training receipt target or unrelated progression changed.");
        HeroDevelopmentService.ValidateFormationReceipt(response.Formation, hero);
        TrainingCatalog.ValidateShape(before); TrainingCatalog.ValidateShape(after);
        var expected = before.Clone();
        var items = audit.ItemBefore; var coins = audit.CoinsBefore; var diamonds = audit.DiamondsBefore;
        if (request.Action == PartnerDevelopmentAction.TrainingPropose)
        {
            var batch = audit.Batch ?? throw new InvalidDataException("Paid training proposal lacks its real random samples.");
            ValidateBatchShape(batch);
            if (batch.OperationId != Convert.ToHexString(operationId.Span) ||
                batch.Method != request.Method || batch.Times != request.Times || batch.DefinitionId != hero.HeroDefinitionId || batch.HeroLevel != hero.Level ||
                !batch.Before.SequenceEqual(TrainingCatalog.Totals(before)) || items < batch.ItemCost || coins < batch.SoulCoins || diamonds < batch.Diamonds)
                throw new InvalidDataException("Training receipt samples or actual cost differ from its request and pre-state.");
            expected.TrainingPending = Pending(batch);
            items -= batch.ItemCost; coins -= batch.SoulCoins; diamonds -= batch.Diamonds;
            if (response.TrainingAttackDelta != 0 || response.TrainingMaxHpDelta != 0 || response.TrainingDefenseDelta != 0 || response.TrainingMagicDefenseDelta != 0)
                throw new InvalidDataException("Proposal receipt presents unaccepted training as a confirmed delta.");
        }
        else
        {
            if (audit.Batch is not null || before.TrainingPending is null)
                throw new InvalidDataException("Training confirmation lacks a proposal or contains a fabricated paid batch.");
            var deltas = TrainingCatalog.Deltas(before.TrainingPending);
            expected.TrainingAttack = checked(expected.TrainingAttack + deltas[0]); expected.TrainingMaxHp = checked(expected.TrainingMaxHp + deltas[1]);
            expected.TrainingDefense = checked(expected.TrainingDefense + deltas[2]); expected.TrainingMagicDefense = checked(expected.TrainingMagicDefense + deltas[3]);
            expected.TrainingPending = null;
            if (response.TrainingAttackDelta != deltas[0] || response.TrainingMaxHpDelta != deltas[1] ||
                response.TrainingDefenseDelta != deltas[2] || response.TrainingMagicDefenseDelta != deltas[3])
                throw new InvalidDataException("Training confirmation receipt does not expose the signed accepted delta.");
        }
        if (!after.Equals(expected) || response.ItemStacks[0].Quantity != items ||
            response.CurrencyBalances.Single(row => row.CurrencyId == 2).Balance != coins || response.CurrencyBalances.Single(row => row.CurrencyId == 3).Balance != diamonds ||
            response.TrainingAttack != after.TrainingAttack || response.TrainingMaxHp != after.TrainingMaxHp ||
            response.TrainingDefense != after.TrainingDefense || response.TrainingMagicDefense != after.TrainingMagicDefense)
            throw new InvalidDataException("Training receipt fails accepted/pending or resource conservation.");
        return audit;
    }

    private static void ValidateBatchShape(TrainingBatch batch)
    {
        if (batch is null || !Operation(batch.OperationId) ||
            batch.DefinitionId == 0 || batch.HeroLevel is < 1 or > 180 || batch.Method is < 1 or > 3 || batch.Times is not (1 or 5 or 10) ||
            batch.CreatedAtMs == 0 || batch.ItemId != PotionId || batch.ItemCost == 0 || batch.Before is not { Length: 4 } || batch.Net is not { Length: 4 } ||
            batch.Before.Any(value => value < 0) || batch.Draws is null || batch.Draws.Length != batch.Times * 4)
            throw new InvalidDataException("Training batch identity, payment, state or sample shape is invalid.");
        var provisional = batch.Before.ToArray();
        for (var index = 0; index < batch.Draws.Length; index++)
        {
            var sample = batch.Draws[index];
            if (sample is null || sample.Attempt != index / 4 || sample.Attribute != index % 4 || sample.Band is < 0 or > 4 ||
                sample.WeightUpperBound <= 0 || sample.WeightSample < 0 || sample.WeightSample >= sample.WeightUpperBound ||
                sample.UniformUpperBound <= 0 || sample.UniformSample < 0 || sample.UniformSample >= sample.UniformUpperBound ||
                sample.Before != provisional[sample.Attribute] || sample.After < 0)
                throw new InvalidDataException("Training sample bounds, order or clamped cursor chain are invalid.");
            provisional[sample.Attribute] = sample.After;
        }
        if (!batch.Net.SequenceEqual(provisional.Select((value, index) => checked(value - batch.Before[index]))))
            throw new InvalidDataException("Training net proposal differs from its full sampled cursor chain.");
    }

    private static void ValidateRequest(ExecutePartnerDevelopmentRequest request)
    {
        if (request.Action is not (PartnerDevelopmentAction.TrainingPropose or PartnerDevelopmentAction.TrainingConfirm))
            throw Reject(ResultCode.UnsupportedCommand, "该操作不是训练生成或接受。");
        var expected = new ExecutePartnerDevelopmentRequest { OperationId = request.OperationId, Action = request.Action,
            HeroInstanceId = request.HeroInstanceId, Method = request.Method, Times = request.Times };
        if (request.OperationId.Length != 16 || request.HeroInstanceId == 0 || !request.Equals(expected) ||
            (request.Action == PartnerDevelopmentAction.TrainingPropose ? request.Method is < 1 or > 3 || request.Times is not (1 or 5 or 10) :
                request.Method != 0 || request.Times != 0))
            throw Reject(ResultCode.BadPayload, "训练请求身份、方式、次数或附带字段无效。");
    }

    private static bool Operation(string? value) => value is { Length: 32 } && value.All(char.IsAsciiHexDigit);

    private int Draw(int bound)
    {
        var sample = draw(bound);
        if (sample < 0 || sample >= bound) throw new InvalidDataException($"Training sampler returned {sample} outside [0,{bound}).");
        return sample;
    }
    private static int SelectBand(int[] weights, int sample)
    {
        var cumulative = 0;
        for (var band = 0; band < weights.Length; band++) { cumulative = checked(cumulative + weights[band]); if (sample < cumulative) return band; }
        throw new InvalidDataException("Training weight sample was not contained in a source interval.");
    }
    private static PartnerTrainingPending Pending(TrainingBatch batch) => new()
    { Attack = batch.Net[0], MaxHp = batch.Net[1], Defense = batch.Net[2], MagicDefense = batch.Net[3], Method = batch.Method, Times = batch.Times, CreatedAtMs = batch.CreatedAtMs };
    private static void Reconcile(ExecutePartnerDevelopmentResponse response, EnterWorldResponse world, HeroSummary hero, PartnerDevelopmentState partner)
    {
        response.HeroUpserts.Clear(); response.HeroUpserts.Add(hero.Clone()); response.States.Clear(); response.States.Add(partner.Clone());
        response.ItemStacks.Clear(); response.ItemStacks.Add(new ItemStack { ItemId = PotionId, Quantity = Quantity(world) });
        response.CurrencyBalances.Clear(); response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(row => row.Clone()));
        response.TrainingAttack = checked((uint)partner.TrainingAttack); response.TrainingMaxHp = checked((uint)partner.TrainingMaxHp);
        response.TrainingDefense = checked((uint)partner.TrainingDefense); response.TrainingMagicDefense = checked((uint)partner.TrainingMagicDefense);
        response.Formation = world.Formation.Baseline.Clone();
        response.Formation.Heroes.Add(world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Select(row => row.Clone()));
    }
    private static ulong Quantity(EnterWorldResponse world) => world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == PotionId)?.Quantity ?? 0;
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
    private sealed record TrainingAudit(string Version, string SourceSha256, byte[] Request, byte[] Response,
        byte[] HeroBefore, byte[] PartnerBefore, TrainingBatch? Batch, ulong ItemBefore, ulong CoinsBefore, ulong DiamondsBefore);
}
