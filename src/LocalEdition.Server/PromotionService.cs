using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record PromotionInvestmentStep(uint Position, uint Level, uint ItemId, ulong Quantity, string OperationId);
public sealed class PromotionInvestment
{
    public string Version { get; set; } = PromotionCatalog.Version;
    public string SourceSha256 { get; set; } = PromotionCatalog.SourceSha256;
    public List<PromotionInvestmentStep> Steps { get; set; } = [];
}

public sealed class PromotionService(LocalStore store, TimeProvider clock, HeroDevelopmentService heroes, HeroGrowth growth)
{
    public const string Format = PromotionCatalog.Version;
    private static readonly uint[] Materials = [40446, 40447];

    public ExecutePartnerDevelopmentResponse Execute(ulong accountId, ExecutePartnerDevelopmentRequest request)
    {
        ValidateRequest(request);
        if (request.Action == PartnerDevelopmentAction.PromotionResetPreview)
        {
            var data = store.Read();
            var (account, world, hero, _, partner) = heroes.ReadRole(data, accountId, request.HeroInstanceId);
            RequireEligible(hero, world.Profile.Baseline.Role.Level);
            var result = Response(request);
            if (hero.Promotions.Count != 0)
            {
                var investment = account.PromotionInvestments![hero.HeroInstanceId];
                result.ResetRefunds.Add(Refunds(investment));
                var preview = new ResetPreview(accountId, hero.HeroInstanceId, hero.HeroDefinitionId,
                    clock.GetUtcNow().AddMinutes(5).ToUnixTimeMilliseconds(), PromotionCatalog.Version,
                    PromotionCatalog.SourceSha256, Fingerprint(hero, investment));
                var payload = JsonSerializer.SerializeToUtf8Bytes(preview);
                result.ResetPreviewToken = Convert.ToBase64String(payload.Concat(HMACSHA256.HashData(data.TicketSigningKey, payload)).ToArray());
            }
            // Native MapResetRewards removes zero-quantity entries; an empty cost list is the approved free reset.
            Reconcile(result, world, hero, partner);
            return result;
        }

        var key = $"{accountId}/228/{Convert.ToHexString(request.OperationId.Span)}";
        var hash = Hash(request.ToByteArray());
        return store.Commit(data =>
        {
            if (data.Operations.TryGetValue(key, out var committed) && committed.RequestSha256 != hash)
                throw Reject(ResultCode.RequestConflict, "晋升操作编号已经用于其他请求。");
            var (account, world, hero, partners, partner) = heroes.ReadRole(data, accountId, request.HeroInstanceId);
            if (committed is not null)
            {
                var audit = ReadCommitted(committed, request.OperationId);
                var replay = ExecutePartnerDevelopmentResponse.Parser.ParseFrom(audit.Response);
                if (!DivinitySourceCatalog.HistoricalDefinitionMatches(replay.HeroUpserts.Single(), hero))
                    throw Reject(ResultCode.RequestConflict, "晋升目标已改变，请重新读取当前伙伴。");
                Reconcile(replay, world, hero, partner);
                replay.Replayed = true;
                return replay;
            }

            var investmentCapture=PartnerInvestmentLedger.Capture(account,hero.HeroInstanceId,world,partners);
            var beforeHero = hero.ToByteArray();
            var beforeInvestment = Investment(account, hero.HeroInstanceId);
            var before = Materials.ToDictionary(id => id, id => Quantity(world, id));
            var response = Response(request);
            if (request.Action == PartnerDevelopmentAction.PromotionTalentUpgrade)
            {
                var next = growth.Promotion.Upgrade(hero, world.Profile.Baseline.Role.Level, request.Position);
                var material = world.Inventory.Baseline.Items.SingleOrDefault(item => item.ItemId == next.ItemId);
                if (material is null || material.Quantity < next.Quantity)
                    throw Reject(ResultCode.ItemNotEnough, $"晋升需要物品{next.ItemId}数量{next.Quantity}。");
                material.Quantity -= next.Quantity;
                if (material.Quantity == 0) world.Inventory.Baseline.Items.Remove(material);
                var state = hero.Promotions.SingleOrDefault(row => row.Position == request.Position);
                response.PreviousLevel = next.Level - 1; response.Level = next.Level; response.Upgraded = true;
                if (state is null) { state = new HeroPromotionState { Position = request.Position }; hero.Promotions.Add(state); }
                state.Level = next.Level;
                account.PromotionInvestments ??= [];
                if (!account.PromotionInvestments.TryGetValue(hero.HeroInstanceId, out var investment))
                { investment = new PromotionInvestment(); account.PromotionInvestments.Add(hero.HeroInstanceId, investment); }
                investment.Steps.Add(new PromotionInvestmentStep(request.Position, next.Level, next.ItemId, next.Quantity,
                    Convert.ToHexString(request.OperationId.Span)));
            }
            else
            {
                RequireEligible(hero, world.Profile.Baseline.Role.Level);
                var preview = ReadPreview(data, request.ResetPreviewToken);
                var investment = Investment(account, hero.HeroInstanceId);
                if (preview.AccountId != accountId || preview.HeroId != hero.HeroInstanceId || preview.DefinitionId != hero.HeroDefinitionId ||
                    preview.StateFingerprint != Fingerprint(hero, investment))
                    throw Reject(ResultCode.RequestConflict, "晋升节点或实际投入已改变，请重新获取重置预览。");
                if (investment is null || hero.Promotions.Count == 0)
                    throw Reject(ResultCode.RequestConflict, "该伙伴没有可重置的真实晋升投入。");
                var refunds = Refunds(investment);
                foreach (var refund in refunds)
                {
                    var item = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == refund.DefinitionId);
                    if (item is null) { item = new ItemStack { ItemId = refund.DefinitionId }; world.Inventory.Baseline.Items.Add(item); }
                    item.Quantity = checked(item.Quantity + refund.Quantity);
                }
                response.ResetRefunds.Add(refunds);
                hero.Promotions.Clear();
                account.PromotionInvestments!.Remove(hero.HeroInstanceId);
            }

            growth.ApplyFormation(world, partners, HeartMethodService.Context(account, clock.GetUtcNow()));
            Reconcile(response, world, hero, partner);
            account.World = world.ToByteArray();
            var receipt = new PromotionAudit(PromotionCatalog.Version, PromotionCatalog.SourceSha256, request.ToByteArray(),
                response.ToByteArray(), beforeHero, beforeInvestment, Investment(account, hero.HeroInstanceId), before);
            data.Operations.Add(key, new OperationRecord
            {
                ReceiptFormat = Format, RequestSha256 = hash, Response = JsonSerializer.SerializeToUtf8Bytes(receipt),
                CommittedAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds()
            });
            var claims=request.Action==PartnerDevelopmentAction.PromotionResetConfirm ? PartnerInvestmentLedger.Outstanding(data,accountId,hero.HeroInstanceId,"PromotionTalentUpgrade",_=>"Refunded") : [];
            if(hero.HeroInstanceId>1) PartnerInvestmentLedger.Seal(data,key,investmentCapture,request.Action.ToString(),PromotionCatalog.SourceSha256,claims:claims);
            return response;
        });
    }

    internal static void ValidateInvestmentShape(AccountRecord account, EnterWorldResponse world)
    {
        var owned = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToDictionary(hero => hero.HeroInstanceId);
        if (account.PromotionInvestments is not null)
            foreach (var (id, investment) in account.PromotionInvestments)
            {
                if (investment is null || !owned.TryGetValue(id, out var hero)) throw new InvalidDataException($"Promotion investment {id} is null or has no owned hero.");
                ValidateShape(hero, investment);
            }
        foreach (var hero in owned.Values)
            if (hero.Promotions.Count != 0 && (account.PromotionInvestments is null || !account.PromotionInvestments.ContainsKey(hero.HeroInstanceId)))
                throw new InvalidDataException($"Promoted hero {hero.HeroInstanceId} lacks actual investment; historical spending cannot be inferred.");
    }

    internal static void ValidateInvestments(AccountRecord account, EnterWorldResponse world, PromotionCatalog catalog)
    {
        ValidateInvestmentShape(account, world);
        if (account.PromotionInvestments is null) return;
        var owned = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToDictionary(hero => hero.HeroInstanceId);
        foreach (var (id, investment) in account.PromotionInvestments)
        {
            var hero = owned[id];
            var reconstructed = new HeroSummary { HeroInstanceId = hero.HeroInstanceId, HeroDefinitionId = hero.HeroDefinitionId, Level = hero.Level };
            foreach (var step in investment.Steps)
            {
                PromotionLevel row;
                try { row = catalog.Upgrade(reconstructed, world.Profile.Baseline.Role.Level, step.Position); }
                catch (CommandRejectedException error) { throw new InvalidDataException($"Promotion investment {id} has an invalid source step order.", error); }
                if (row.Level != step.Level || row.ItemId != step.ItemId || row.Quantity != step.Quantity)
                    throw new InvalidDataException($"Promotion investment {id} differs from the actual source cost and next level.");
                var cursor = reconstructed.Promotions.SingleOrDefault(value => value.Position == step.Position);
                if (cursor is null) { cursor = new HeroPromotionState { Position = step.Position }; reconstructed.Promotions.Add(cursor); }
                cursor.Level = step.Level;
            }
        }
    }

    internal static void ValidateCommitted(OperationRecord record, ByteString operationId) => _ = ReadCommitted(record, operationId);

    private static PromotionAudit ReadCommitted(OperationRecord record, ByteString operationId)
    {
        PromotionAudit audit;
        ExecutePartnerDevelopmentRequest request;
        ExecutePartnerDevelopmentResponse response;
        HeroSummary beforeHero;
        try
        {
            audit = JsonSerializer.Deserialize<PromotionAudit>(record.Response) ?? throw new InvalidDataException("Promotion receipt is null.");
            if (record.ReceiptFormat != Format || audit.Version != PromotionCatalog.Version || audit.SourceSha256 != PromotionCatalog.SourceSha256 ||
                audit.Request is not { Length: > 0 } || audit.Response is not { Length: > 0 } || audit.HeroBefore is not { Length: > 0 } || audit.ItemsBefore is null)
                throw new InvalidDataException("Promotion receipt provenance or content is incomplete.");
            request = ExecutePartnerDevelopmentRequest.Parser.ParseFrom(audit.Request);
            response = ExecutePartnerDevelopmentResponse.Parser.ParseFrom(audit.Response);
            beforeHero = HeroSummary.Parser.ParseFrom(audit.HeroBefore);
            ValidateRequest(request);
        }
        catch (Exception error) when (error is JsonException or InvalidProtocolBufferException or CommandRejectedException)
        { throw new InvalidDataException("Promotion receipt contains invalid JSON, protocol or request fields.", error); }
        if (Hash(audit.Request) != record.RequestSha256 || !request.OperationId.Equals(operationId) ||
            !response.OperationId.Equals(operationId) || response.Action != request.Action || response.Replayed ||
            request.Action == PartnerDevelopmentAction.PromotionResetPreview || response.HeroUpserts.Count != 1 || response.States.Count != 1 ||
            response.RemovedHeroInstanceIds.Count != 0 || response.Rewards.Count != 0 || response.ResetPreviewToken.Length != 0)
            throw new InvalidDataException("Promotion receipt operation identity or response shape is invalid.");
        var hero = response.HeroUpserts.Single();
        if (hero.HeroInstanceId != request.HeroInstanceId || beforeHero.HeroInstanceId != hero.HeroInstanceId ||
            beforeHero.HeroDefinitionId != hero.HeroDefinitionId || response.States.Single().HeroInstanceId != hero.HeroInstanceId ||
            beforeHero.Level != hero.Level || beforeHero.BreakthroughLevel != hero.BreakthroughLevel || beforeHero.AscensionLevel != hero.AscensionLevel)
            throw new InvalidDataException("Promotion receipt target differs from the request or changes unrelated progression.");
        HeroDevelopmentService.ValidateFormationReceipt(response.Formation, hero);
        ValidateShape(beforeHero, audit.InvestmentBefore);
        ValidateShape(hero, audit.InvestmentAfter);
        if (!audit.ItemsBefore.Keys.Order().SequenceEqual(Materials) || response.ItemStacks.Count != Materials.Length ||
            !response.ItemStacks.Select(item => item.ItemId).Order().SequenceEqual(Materials))
            throw new InvalidDataException("Promotion receipt lacks its two exact inventory absolutes.");
        var expectedNodes = beforeHero.Promotions.ToDictionary(row => row.Position, row => row.Level);
        var expectedItems = new Dictionary<uint, ulong>(audit.ItemsBefore);
        if (request.Action == PartnerDevelopmentAction.PromotionTalentUpgrade)
        {
            var previousSteps = audit.InvestmentBefore?.Steps ?? [];
            if (audit.InvestmentAfter is null || audit.InvestmentAfter.Steps.Count != previousSteps.Count + 1 ||
                !audit.InvestmentAfter.Steps.Take(previousSteps.Count).SequenceEqual(previousSteps) ||
                response.ResetRefunds.Count != 0 || response.ResetCosts.Count != 0)
                throw new InvalidDataException("Promotion upgrade receipt did not append exactly one actual investment step.");
            var step = audit.InvestmentAfter.Steps[^1];
            if (step.OperationId != Convert.ToHexString(operationId.Span) || step.Position != request.Position || step.Level != expectedNodes.GetValueOrDefault(step.Position) + 1 ||
                response.PreviousLevel != step.Level - 1 || response.Level != step.Level || !response.Upgraded || expectedItems[step.ItemId] < step.Quantity)
                throw new InvalidDataException("Promotion upgrade receipt has invalid cursor or payment.");
            expectedNodes[step.Position] = step.Level;
            expectedItems[step.ItemId] -= step.Quantity;
        }
        else
        {
            if (audit.InvestmentBefore is null || audit.InvestmentAfter is not null ||
                !response.ResetRefunds.SequenceEqual(Refunds(audit.InvestmentBefore)) || response.ResetCosts.Count != 0 ||
                response.PreviousLevel != 0 || response.Level != 0 || response.Upgraded)
                throw new InvalidDataException("Promotion reset receipt does not refund and clear exactly its actual investment.");
            expectedNodes.Clear();
            foreach (var refund in response.ResetRefunds) expectedItems[refund.DefinitionId] = checked(expectedItems[refund.DefinitionId] + refund.Quantity);
        }
        if (!hero.Promotions.OrderBy(row => row.Position).Select(row => (row.Position, row.Level)).SequenceEqual(expectedNodes.OrderBy(row => row.Key).Select(row => (row.Key, row.Value))) ||
            response.ItemStacks.Any(item => item.Quantity != expectedItems[item.ItemId]))
            throw new InvalidDataException("Promotion receipt does not conserve source nodes and materials.");
        return audit;
    }

    private static void ValidateShape(HeroSummary hero, PromotionInvestment? investment)
    {
        if (investment is null)
        {
            if (hero.Promotions.Count != 0) throw new InvalidDataException("Promotion nodes have no actual investment ledger.");
            return;
        }
        if (investment.Version != PromotionCatalog.Version || investment.SourceSha256 != PromotionCatalog.SourceSha256 ||
            investment.Steps is null || investment.Steps.Count == 0 || hero.Promotions.Count == 0 ||
            investment.Steps.Any(row => row is null || !PromotionCatalog.SupportedPosition(row.Position) || row.Level is 0 or > 5 ||
                row.ItemId is not (40446 or 40447) || row.Quantity == 0 || row.OperationId is not { Length: 32 } ||
                row.OperationId.Any(character => !char.IsAsciiHexDigit(character))) ||
            investment.Steps.Select(row => row.OperationId).Distinct().Count() != investment.Steps.Count ||
            hero.Promotions.Any(row => !PromotionCatalog.SupportedPosition(row.Position) || row.Level is 0 or > 5) ||
            hero.Promotions.Select(row => row.Position).Distinct().Count() != hero.Promotions.Count)
            throw new InvalidDataException($"Hero {hero.HeroInstanceId} has invalid promotion investment provenance or shape.");
        var steps = investment.Steps.GroupBy(row => row.Position).ToDictionary(group => group.Key, group => group.ToArray());
        if (steps.Count != hero.Promotions.Count || hero.Promotions.Any(row => !steps.ContainsKey(row.Position) ||
            !steps[row.Position].Select(step => step.Level).SequenceEqual(Enumerable.Range(1, checked((int)row.Level)).Select(level => (uint)level))))
            throw new InvalidDataException($"Hero {hero.HeroInstanceId} promotion investment does not account for each owned node level exactly once.");
    }

    private static void ValidateRequest(ExecutePartnerDevelopmentRequest request)
    {
        if (request.Action is not (PartnerDevelopmentAction.PromotionTalentUpgrade or PartnerDevelopmentAction.PromotionResetPreview or PartnerDevelopmentAction.PromotionResetConfirm))
            throw Reject(ResultCode.UnsupportedCommand, "该操作不是晋升升级或重置。");
        var expected = new ExecutePartnerDevelopmentRequest { OperationId = request.OperationId, Action = request.Action,
            HeroInstanceId = request.HeroInstanceId, Position = request.Position, ResetPreviewToken = request.ResetPreviewToken };
        if (request.OperationId.Length != 16 || request.HeroInstanceId == 0 || !request.Equals(expected) ||
            (request.Action == PartnerDevelopmentAction.PromotionTalentUpgrade ? request.Position == 0 || request.ResetPreviewToken.Length != 0 :
                request.Position != 0 || (request.Action == PartnerDevelopmentAction.PromotionResetConfirm ? request.ResetPreviewToken.Length == 0 : request.ResetPreviewToken.Length != 0)))
            throw Reject(ResultCode.BadPayload, "晋升请求身份、位置、重置令牌或附带字段无效。");
    }

    private void RequireEligible(HeroSummary hero, uint playerLevel)
    {
        if (!growth.Promotion.Eligible(hero, playerLevel))
            throw Reject(ResultCode.UnsupportedCommand, "晋升重置需要玩家及伙伴100级，普通伙伴原生橙色以上且有已发布方案。");
    }

    private ResetPreview ReadPreview(SaveData data, string token)
    {
        byte[] bytes;
        try { bytes = Convert.FromBase64String(token); }
        catch (FormatException error) { throw new CommandRejectedException(ResultCode.BadPayload, "晋升重置令牌格式无效：" + error.Message); }
        if (bytes.Length <= 32 || !CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(data.TicketSigningKey, bytes.AsSpan(0, bytes.Length - 32)), bytes.AsSpan(bytes.Length - 32)))
            throw Reject(ResultCode.BadPayload, "晋升重置令牌签名无效。");
        var preview = JsonSerializer.Deserialize<ResetPreview>(bytes.AsSpan(0, bytes.Length - 32))
            ?? throw new InvalidDataException("Authenticated promotion preview is null.");
        if (preview.Version != PromotionCatalog.Version || preview.SourceSha256 != PromotionCatalog.SourceSha256 ||
            preview.ExpiresAtMs <= clock.GetUtcNow().ToUnixTimeMilliseconds())
            throw Reject(ResultCode.RequestConflict, "晋升重置预览已过期或规则来源已变更，请重新获取。");
        return preview;
    }

    private static PromotionInvestment? Investment(AccountRecord account, ulong heroId) =>
        account.PromotionInvestments is not null && account.PromotionInvestments.TryGetValue(heroId, out var investment)
            ? new PromotionInvestment { Version = investment.Version, SourceSha256 = investment.SourceSha256, Steps = [.. investment.Steps] } : null;
    private static string Fingerprint(HeroSummary hero, PromotionInvestment? investment) => Hash(JsonSerializer.SerializeToUtf8Bytes(new
    { hero.HeroInstanceId, hero.HeroDefinitionId, Nodes = hero.Promotions.OrderBy(row => row.Position).Select(row => new { row.Position, row.Level }).ToArray(), Investment = investment }));
    private static ResourceRewardSummary[] Refunds(PromotionInvestment investment) => investment.Steps.GroupBy(row => row.ItemId).OrderBy(group => group.Key)
        .Select(group => new ResourceRewardSummary { RewardType = 4, DefinitionId = group.Key, Quantity = group.Aggregate(0uL, (sum, row) => checked(sum + row.Quantity)) }).ToArray();
    private static ExecutePartnerDevelopmentResponse Response(ExecutePartnerDevelopmentRequest request) => new() { OperationId = request.OperationId, Action = request.Action };
    private static ulong Quantity(EnterWorldResponse world, uint id) => world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == id)?.Quantity ?? 0;
    private static void Reconcile(ExecutePartnerDevelopmentResponse response, EnterWorldResponse world, HeroSummary hero, PartnerDevelopmentState partner)
    {
        response.HeroUpserts.Clear(); response.HeroUpserts.Add(hero.Clone());
        response.States.Clear(); response.States.Add(partner.Clone());
        response.ItemStacks.Clear(); response.ItemStacks.Add(Materials.Select(id => new ItemStack { ItemId = id, Quantity = Quantity(world, id) }));
        response.CurrencyBalances.Clear(); response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(row => row.Clone()));
        response.Formation = world.Formation.Baseline.Clone();
        response.Formation.Heroes.Add(world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Select(row => row.Clone()));
    }
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
    private sealed record ResetPreview(ulong AccountId, ulong HeroId, uint DefinitionId, long ExpiresAtMs, string Version, string SourceSha256, string StateFingerprint);
    private sealed record PromotionAudit(string Version, string SourceSha256, byte[] Request, byte[] Response, byte[] HeroBefore,
        PromotionInvestment? InvestmentBefore, PromotionInvestment? InvestmentAfter, Dictionary<uint, ulong> ItemsBefore);
}
