using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class SoulDevelopmentService(LocalStore store, TimeProvider clock, HeroDevelopmentService heroes,
    HeroGrowth growth, Func<int, int> draw)
{
    private const string AlgorithmVersion = "personal-main-cultivation-v1";
    private const string PartnerAlgorithmVersion = "personal-partner-cultivation-v1";
    private const string MaterialAlgorithmVersion = "personal-experience-soul-cultivation-v1";
    private const string LevelRule = PartnerInvestmentLedger.DevelopmentSource + "/" + CultivationCatalog.LevelSource;
    private static readonly uint[] MaterialIds = [40004, 40313, 40314];
    private static readonly uint[] CriticalMultipliers = [1, 2, 2, 3];

    public ExecutePartnerDevelopmentResponse Execute(ulong accountId, ExecutePartnerDevelopmentRequest request)
    {
        ValidateRequest(request);
        var key = $"{accountId}/228/{Convert.ToHexString(request.OperationId.Span)}";
        var hash = Convert.ToHexString(SHA256.HashData(request.ToByteArray()));
        return store.Commit(data =>
        {
            data.Operations.TryGetValue(key, out var committed);
            if (committed is not null && committed.RequestSha256 != hash)
                throw new CommandRejectedException(ResultCode.RequestConflict,
                    "Soul development operation ID was committed with different parameters.");
            var (account, world, hero, partners, partner) = heroes.ReadRole(data, accountId, request.HeroInstanceId, allowExperienceCultivation: true);
            if (committed is not null)
            {
                var (audit, replay) = ReadReceipt(committed.Response, request.OperationId);
                ValidateMaterialSource(audit, replay);
                if (replay.Action != request.Action || !DivinitySourceCatalog.HistoricalDefinitionMatches(replay.HeroUpserts[0], hero))
                    throw new InvalidDataException("Committed soul-development response action or target differs from its request.");
                Reconcile(replay, world, hero, partner);
                replay.Replayed = true;
                return replay;
            }
            if (hero.HeroInstanceId != 1 && !growth.Partners.ByDefinition(hero.HeroDefinitionId).IsSoulAllowed)
                throw new CommandRejectedException(ResultCode.UnsupportedCommand,
                    "The selected ordinary partner has no published soul-grid entry.");
            if (world.Profile.Baseline.Role.Level < 10)
                throw new CommandRejectedException(ResultCode.UnsupportedCommand,
                    "The original soul-grid entry requires player level 10.");

            var counted = request.Action is PartnerDevelopmentAction.SoulStarUpgrade or
                PartnerDevelopmentAction.SoulStarUpgradeLevel or PartnerDevelopmentAction.SoulGridUpgrade;
            if (counted) DailyTaskService.EnsureDay(account, world, clock.GetUtcNow());
            ulong paidAttempts = 0;

            var investmentCapture=PartnerInvestmentLedger.Capture(account,hero.HeroInstanceId,world,partners);
            var beforePartner = partner.ToByteArray();
            var beforeHero = hero.ToByteArray();
            var beforeMaterials = MaterialIds.ToDictionary(id => id,
                id => world.Inventory.Baseline.Items.SingleOrDefault(item => item.ItemId == id)?.Quantity ?? 0);
            var costs = new Dictionary<uint, ulong>();
            var draws = new List<SoulDraw>();
            if (partner.SoulStars.Count == 0)
                for (uint position = 1; position <= 7; position++)
                    partner.SoulStars.Add(new PartnerSoulStarState { Position = position });
            var response = new ExecutePartnerDevelopmentResponse { OperationId = request.OperationId, Action = request.Action };

            switch (request.Action)
            {
                case PartnerDevelopmentAction.SoulStarUpgrade:
                case PartnerDevelopmentAction.SoulStarUpgradeLevel:
                {
                    var star = partner.SoulStars.Single(row => row.Position == request.Position);
                    var minimum = partner.SoulStars.Min(row => row.Level);
                    if (star.Level == CultivationCatalog.MaximumLevel)
                        throw new CommandRejectedException(ResultCode.UnsupportedCommand, "Soul star is already at maximum level 7.");
                    if (star.Level > minimum)
                        throw new CommandRejectedException(ResultCode.UnsupportedCommand,
                            "Soul star is above the seven-star minimum; train the other stars first.");
                    response.PreviousLevel = star.Level;
                    var targetLevel = checked(star.Level + 1);
                    do
                    {
                        var row = growth.Cultivation.SoulStar(star.Position, targetLevel);
                        Spend(world, row.Costs, costs);
                        paidAttempts++;
                        var multiplier = Critical(row.CriticalWeights, $"star/{star.Position}/{targetLevel}", draws);
                        var gained = checked(row.AddExperience * multiplier);
                        response.ExperienceGained = checked(response.ExperienceGained + gained);
                        // The legacy one-key response has one multiplier field. Each draw remains in the audit.
                        response.CriticalMultiplier = multiplier;
                        star.Experience = checked(star.Experience + gained);
                        if (star.Experience >= row.MaxExperience)
                        {
                            star.Level = targetLevel;
                            star.Experience = targetLevel == CultivationCatalog.MaximumLevel ? 0 : star.Experience - row.MaxExperience;
                        }
                    }
                    while (request.Action == PartnerDevelopmentAction.SoulStarUpgradeLevel && star.Level < targetLevel);
                    response.Level = star.Level;
                    response.Upgraded = star.Level > response.PreviousLevel;
                    var unlocked = Math.Min(CultivationCatalog.GridCount, partner.SoulStars.Min(row => row.Level));
                    if (unlocked > partner.SoulGrids.Count)
                    {
                        var type = GridType($"unlock/{unlocked}", draws);
                        partner.SoulGrids.Add(new PartnerSoulGridState { Position = unlocked, Type = type });
                        response.UnlockedGridPosition = unlocked;
                        response.UnlockedGridType = type;
                    }
                    break;
                }
                case PartnerDevelopmentAction.SoulGridUpgrade:
                {
                    var grid = partner.SoulGrids.SingleOrDefault(row => row.Position == request.Position)
                        ?? throw new CommandRejectedException(ResultCode.BadPayload, "The selected soul grid has not been unlocked.");
                    if (grid.Level == CultivationCatalog.MaximumLevel)
                        throw new CommandRejectedException(ResultCode.UnsupportedCommand, "Soul grid is already at maximum level 7.");
                    response.PreviousLevel = grid.Level;
                    var row = growth.Cultivation.SoulGrid(grid.Type, checked(grid.Level + 1));
                    Spend(world, row.Costs, costs);
                    paidAttempts++;
                    response.CriticalMultiplier = Critical(row.CriticalWeights, $"grid/{grid.Position}/{grid.Type}/{row.Level}", draws);
                    response.ExperienceGained = checked(row.AddExperience * response.CriticalMultiplier);
                    grid.Experience = checked(grid.Experience + response.ExperienceGained);
                    if (grid.Experience >= row.MaxExperience)
                    {
                        grid.Level++;
                        grid.Experience = grid.Level == CultivationCatalog.MaximumLevel ? 0 : grid.Experience - row.MaxExperience;
                    }
                    response.Level = grid.Level;
                    response.Upgraded = grid.Level > response.PreviousLevel;
                    break;
                }
                case PartnerDevelopmentAction.SoulGridWash:
                {
                    var locked = request.RetainedPositions.ToHashSet();
                    if (partner.SoulGrids.Count == 0 || locked.Count >= partner.SoulGrids.Count ||
                        locked.Any(position => partner.SoulGrids.All(grid => grid.Position != position)))
                        throw new CommandRejectedException(ResultCode.BadPayload,
                            "Soul wash requires unlocked grids, valid retained positions and at least one unlocked selection.");
                    Spend(world, [new CultivationCost(40314, checked((ulong)locked.Count + 1))], costs);
                    foreach (var grid in partner.SoulGrids.Where(grid => !locked.Contains(grid.Position)))
                        grid.Type = GridType($"wash/{grid.Position}", draws);
                    break;
                }
            }

            growth.ApplyFormation(world, partners, HeartMethodService.Context(account, clock.GetUtcNow()));
            if (counted) DailyTaskService.Record(account, DailyTaskService.SoulCultivationCounter, paidAttempts);
            account.World = world.ToByteArray();
            account.PartnerState = partners.ToByteArray();
            Reconcile(response, world, hero, partner);
            var auditCosts = costs.OrderBy(row => row.Key)
                .Select(row => new SoulCost(row.Key, beforeMaterials[row.Key], row.Value,
                    world.Inventory.Baseline.Items.SingleOrDefault(item => item.ItemId == row.Key)?.Quantity ?? 0)).ToArray();
            var receipt = new SoulOperationAudit(hero.HeroInstanceId == 1 ? AlgorithmVersion :
                PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId) ? MaterialAlgorithmVersion : PartnerAlgorithmVersion,
                response.ToByteArray(), beforeHero, beforePartner,
                world.Profile.Baseline.Role.Level, auditCosts, draws.ToArray(), CultivationCatalog.LevelSource);
            var receiptBytes = JsonSerializer.SerializeToUtf8Bytes(receipt);
            _ = ReadReceipt(receiptBytes, request.OperationId);
            ValidateMaterialSource(receipt, response);
            data.Operations.Add(key, new OperationRecord
            {
                RequestSha256 = hash, Response = receiptBytes,
                CommittedAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds(),
                TaskRuleVersion = counted ? TaskCatalog.Version : null,
                TaskSourceSha256 = counted ? TaskCatalog.ManifestSha256 : null
            });
            if(hero.HeroInstanceId>1) PartnerInvestmentLedger.Seal(data,key,investmentCapture,request.Action.ToString(),LevelRule);
            return response;
        });
    }

    internal static void ValidateReceipt(byte[] receipt, ByteString operationId) => _ = ReadReceipt(receipt, operationId);

    internal static string InvestmentSource(byte[] receipt)
    {
        using var source = JsonDocument.Parse(receipt);
        if (!source.RootElement.TryGetProperty(nameof(SoulOperationAudit.LevelSource), out var level))
            return PartnerInvestmentLedger.DevelopmentSource; // Original five-level receipts predate the extension.
        if (level.GetString() != CultivationCatalog.LevelSource)
            throw new InvalidDataException("Unrecognized soul investment source.");
        return LevelRule;
    }

    private void ValidateMaterialSource(SoulOperationAudit audit, ExecutePartnerDevelopmentResponse response)
    {
        if (audit.AlgorithmVersion != MaterialAlgorithmVersion) return;
        var beforeHero = HeroSummary.Parser.ParseFrom(audit.HeroBefore);
        var beforePartner = PartnerDevelopmentState.Parser.ParseFrom(audit.PartnerBefore);
        growth.Cultivation.Validate(beforePartner, beforeHero);
        growth.Cultivation.Validate(response.States.Single(), response.HeroUpserts.Single());
        growth.ValidateMaterialProjection(beforeHero, beforePartner);
        growth.ValidateMaterialProjection(response.HeroUpserts.Single(), response.States.Single());
    }

    private static (SoulOperationAudit Audit, ExecutePartnerDevelopmentResponse Response) ReadReceipt(byte[] receipt, ByteString operationId)
    {
        SoulOperationAudit audit;
        ExecutePartnerDevelopmentResponse response;
        HeroSummary beforeHero;
        PartnerDevelopmentState beforePartner;
        try
        {
            audit = JsonSerializer.Deserialize<SoulOperationAudit>(receipt)
                ?? throw new InvalidDataException("Committed soul-development audit is null.");
            if (audit.AlgorithmVersion is not (AlgorithmVersion or PartnerAlgorithmVersion or MaterialAlgorithmVersion) || audit.Response is not { Length: > 0 } ||
                audit.HeroBefore is not { Length: > 0 } || audit.PartnerBefore is not { Length: > 0 } ||
                audit.Costs is not { Length: > 0 } || audit.Draws is not { Length: > 0 })
                throw new InvalidDataException("Committed soul-development audit has incomplete response, pre-state, costs or draws.");
            response = ExecutePartnerDevelopmentResponse.Parser.ParseFrom(audit.Response);
            beforeHero = HeroSummary.Parser.ParseFrom(audit.HeroBefore);
            beforePartner = PartnerDevelopmentState.Parser.ParseFrom(audit.PartnerBefore);
        }
        catch (Exception error) when (error is JsonException or InvalidProtocolBufferException)
        {
            throw new InvalidDataException("Committed soul-development audit contains invalid JSON or protobuf.", error);
        }
        if (operationId.Length != 16 || !response.OperationId.Equals(operationId) ||
            response.Action is not (PartnerDevelopmentAction.SoulStarUpgrade or PartnerDevelopmentAction.SoulStarUpgradeLevel or
                PartnerDevelopmentAction.SoulGridUpgrade or PartnerDevelopmentAction.SoulGridWash) ||
            response.Replayed || response.HeroUpserts.Count != 1 || response.States.Count != 1 ||
            response.RemovedHeroInstanceIds.Count != 0 || response.Rewards.Count != 0 ||
            response.ResetPreviewToken.Length != 0 || response.ResetCosts.Count != 0 || response.ResetRefunds.Count != 0)
            throw new InvalidDataException("Committed soul-development response identity, action or mutation shape is invalid.");
        var hero = response.HeroUpserts[0];
        var partner = response.States[0];
        var material = audit.AlgorithmVersion == MaterialAlgorithmVersion;
        var ordinary = audit.AlgorithmVersion is PartnerAlgorithmVersion or MaterialAlgorithmVersion;
        if (!ValidHero(hero, material) || !ValidHero(beforeHero, material) || (hero.HeroInstanceId != 1) != ordinary ||
            hero.HeroInstanceId != beforeHero.HeroInstanceId || partner.HeroInstanceId != hero.HeroInstanceId ||
            beforePartner.HeroInstanceId != hero.HeroInstanceId || audit.PlayerLevel is < 10 or > 180 ||
            (ordinary ? beforeHero.Level > audit.PlayerLevel : audit.PlayerLevel != beforeHero.Level) ||
            hero.Level != beforeHero.Level || hero.Experience != beforeHero.Experience ||
            hero.HeroDefinitionId != beforeHero.HeroDefinitionId || hero.BreakthroughLevel != beforeHero.BreakthroughLevel ||
            hero.AscensionLevel != beforeHero.AscensionLevel || hero.DestinyLevel != beforeHero.DestinyLevel ||
            hero.DestinyProgress != beforeHero.DestinyProgress || hero.DestinyDay != beforeHero.DestinyDay ||
            hero.AwakeningLevel != beforeHero.AwakeningLevel || !hero.AwakeningItemIds.SequenceEqual(beforeHero.AwakeningItemIds) ||
            partner.SoulStars.Count != 7)
            throw new InvalidDataException("Committed soul-development hero or partner pre-state/response is invalid.");
        if (material)
        {
            PartnerCatalog.ValidateMaterialShape(beforeHero, beforePartner);
            PartnerCatalog.ValidateMaterialShape(hero, partner);
        }
        var maximum = audit.LevelSource switch
        {
            null => CultivationCatalog.LegacyMaximumLevel,
            CultivationCatalog.LevelSource => CultivationCatalog.MaximumLevel,
            _ => throw new InvalidDataException("Unknown soul cultivation level source.")
        };
        CultivationCatalog.ValidateShape(beforePartner, beforeHero, maximum);
        CultivationCatalog.ValidateShape(partner, hero, maximum);
        var formation = response.Formation;
        HeroDevelopmentService.ValidateFormationReceipt(formation, hero);
        if (response.ItemStacks.Count != MaterialIds.Length ||
            !response.ItemStacks.Select(item => item.ItemId).Order().SequenceEqual(MaterialIds.Order()) ||
            response.CurrencyBalances.Any(currency => currency.CurrencyId == 0) ||
            response.CurrencyBalances.Select(currency => currency.CurrencyId).Distinct().Count() != response.CurrencyBalances.Count ||
            new uint[] { 2, 3, 5, 8 }.Any(id => response.CurrencyBalances.Count(currency => currency.CurrencyId == id) != 1) ||
            audit.Costs.Any(cost => cost is null || !MaterialIds.Contains(cost.ItemId) || cost.Spent == 0 ||
                cost.Spent > cost.Before || cost.After != cost.Before - cost.Spent) ||
            audit.Costs.Select(cost => cost.ItemId).Distinct().Count() != audit.Costs.Length ||
            audit.Costs.Any(cost => response.ItemStacks.Single(item => item.ItemId == cost.ItemId).Quantity != cost.After))
            throw new InvalidDataException("Committed soul-development resource absolutes or conserved cost audit is invalid.");
        var critical = new List<SoulDraw>();
        var types = new List<SoulDraw>();
        foreach (var sample in audit.Draws)
        {
            if (sample is null || sample.Purpose is null || sample.UpperBound <= 0 || sample.Sample < 0 || sample.Sample >= sample.UpperBound)
                throw new InvalidDataException("Committed soul-development draw has an invalid sample interval.");
            if (sample.Purpose.StartsWith("star/", StringComparison.Ordinal) || sample.Purpose.StartsWith("grid/", StringComparison.Ordinal))
            {
                if (sample.UpperBound is not (950 or 1000) || sample.Outcome is < 1 or > 3 ||
                    (response.Action is PartnerDevelopmentAction.SoulStarUpgrade or PartnerDevelopmentAction.SoulStarUpgradeLevel ?
                        !sample.Purpose.StartsWith("star/", StringComparison.Ordinal) :
                        response.Action != PartnerDevelopmentAction.SoulGridUpgrade || !sample.Purpose.StartsWith("grid/", StringComparison.Ordinal)))
                    throw new InvalidDataException("Committed soul-development critical draw is incompatible with its action.");
                critical.Add(sample);
            }
            else
            {
                if (sample.UpperBound != 800 || sample.Outcome is < 1 or > 20 ||
                    (response.Action == PartnerDevelopmentAction.SoulGridWash ? !sample.Purpose.StartsWith("wash/", StringComparison.Ordinal) :
                        response.Action is not (PartnerDevelopmentAction.SoulStarUpgrade or PartnerDevelopmentAction.SoulStarUpgradeLevel) ||
                        !sample.Purpose.StartsWith("unlock/", StringComparison.Ordinal)))
                    throw new InvalidDataException("Committed soul-development type draw is incompatible with its action.");
                types.Add(sample);
            }
        }
        if (response.Action == PartnerDevelopmentAction.SoulGridWash)
        {
            if (critical.Count != 0 || types.Count == 0 || types.Count > partner.SoulGrids.Count ||
                response.ExperienceGained != 0 || response.CriticalMultiplier != 0 || response.PreviousLevel != 0 ||
                response.Level != 0 || response.Upgraded || response.UnlockedGridPosition != 0 || response.UnlockedGridType != 0 ||
                audit.Costs.Length != 1 || audit.Costs[0].ItemId != 40314 || audit.Costs[0].Spent > 5)
                throw new InvalidDataException("Committed soul wash carries invalid training fields or material costs.");
        }
        else if (critical.Count == 0 || response.ExperienceGained == 0 || response.CriticalMultiplier != critical[^1].Outcome ||
            response.PreviousLevel >= maximum || response.Level < response.PreviousLevel || response.Level > response.PreviousLevel + 1 ||
            response.Upgraded != (response.Level > response.PreviousLevel) || types.Count > 1 ||
            (types.Count == 0 ? response.UnlockedGridPosition != 0 || response.UnlockedGridType != 0 :
                response.UnlockedGridPosition is < 1 or > 5 || response.UnlockedGridType != types[0].Outcome) ||
            (response.Action == PartnerDevelopmentAction.SoulGridUpgrade ?
                critical.Count != 1 || types.Count != 0 || audit.Costs.Length != 2 ||
                    !audit.Costs.Select(cost => cost.ItemId).Order().SequenceEqual(new uint[] { 40004, 40313 }) :
                audit.Costs.Length != 1 || audit.Costs[0].ItemId != 40004 ||
                    response.Action == PartnerDevelopmentAction.SoulStarUpgrade && critical.Count != 1 ||
                    response.Action == PartnerDevelopmentAction.SoulStarUpgradeLevel && !response.Upgraded))
            throw new InvalidDataException("Committed soul cultivation carries invalid level, EXP, draw or cost fields.");
        // Historic transactions used the old five-level end condition. Never infer extra draws on replay.
        if (audit.LevelSource != null && response.Action != PartnerDevelopmentAction.SoulGridWash &&
            (types.Count != partner.SoulGrids.Count - beforePartner.SoulGrids.Count ||
             types.Count == 1 && (response.UnlockedGridPosition != partner.SoulGrids.Count ||
                response.UnlockedGridPosition != response.Level || !response.Upgraded ||
                partner.SoulGrids.Single(g => g.Position == response.UnlockedGridPosition).Type != response.UnlockedGridType)))
            throw new InvalidDataException("Soul unlock receipt disagrees with the number or type of new slots.");
        return (audit, response);
    }

    private static bool ValidHero(HeroSummary hero, bool material) =>
        (hero.HeroInstanceId == 1 ? DivinitySourceCatalog.IsProtagonistDefinition(hero.HeroDefinitionId) && hero.BreakthroughLevel <= 18 && hero.AscensionLevel == 0 :
            hero.HeroInstanceId > 1 && hero.HeroDefinitionId is not (0 or 20001 or 20101) && hero.BreakthroughLevel <= 18 && hero.AscensionLevel <= 24) &&
        hero.Level is >= 1 and <= 180 && hero.DestinyLevel is >= 1 and <= 18 &&
        hero.AwakeningItemIds.Count == 4 && hero.Attack != 0 && hero.Health != 0 &&
        (material ? PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId) :
            !PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId) && hero.PhysicalDefense != 0 && hero.MagicDefense != 0) && hero.CombatPower != 0;

    private static void ValidateRequest(ExecutePartnerDevelopmentRequest request)
    {
        if (request.OperationId.Length != 16 || request.HeroInstanceId == 0)
            throw new CommandRejectedException(ResultCode.BadPayload,
                "Soul development requires a 16-byte operation ID and a hero instance ID.");
        if (request.Action is not (PartnerDevelopmentAction.SoulStarUpgrade or PartnerDevelopmentAction.SoulStarUpgradeLevel or
            PartnerDevelopmentAction.SoulGridUpgrade or PartnerDevelopmentAction.SoulGridWash))
            throw new CommandRejectedException(ResultCode.UnsupportedCommand,
                "Only soul-star cultivation, one-level cultivation, grid cultivation and grid wash are implemented here.");
        if (request.MaterialHeroInstanceIds.Count != 0 || request.Method != 0 || request.Times != 0 || request.DefinitionId != 0 ||
            request.Quantity != 0 || request.TargetHeroInstanceIds.Count != 0 || request.ResetPreviewToken.Length != 0 ||
            (request.Action is PartnerDevelopmentAction.SoulStarUpgrade or PartnerDevelopmentAction.SoulStarUpgradeLevel &&
                request.Position is < 1 or > 7) ||
            (request.Action == PartnerDevelopmentAction.SoulGridUpgrade && request.Position is < 1 or > 5) ||
            (request.Action != PartnerDevelopmentAction.SoulGridWash && request.RetainedPositions.Count != 0) ||
            (request.Action == PartnerDevelopmentAction.SoulGridWash && (request.Position != 0 ||
                request.RetainedPositions.Any(position => position is < 1 or > 5) ||
                request.RetainedPositions.Distinct().Count() != request.RetainedPositions.Count)))
            throw new CommandRejectedException(ResultCode.BadPayload, "Soul development request has invalid action-specific fields.");
    }

    private uint Critical(IReadOnlyList<int> weights, string purpose, List<SoulDraw> draws)
    {
        var bound = weights.Sum();
        var sample = Draw(bound);
        var cumulative = 0;
        for (var index = 0; index < weights.Count; index++)
        {
            cumulative = checked(cumulative + weights[index]);
            if (sample >= cumulative) continue;
            var multiplier = CriticalMultipliers[index];
            draws.Add(new SoulDraw(purpose, bound, sample, multiplier));
            return multiplier;
        }
        throw new InvalidDataException("Soul critical weights did not contain the sampled interval.");
    }

    private uint GridType(string purpose, List<SoulDraw> draws)
    {
        var weights = growth.Cultivation.SoulGridTypeWeights;
        var bound = weights.Sum(row => row.Weight);
        var sample = Draw(bound);
        var cumulative = 0;
        foreach (var (type, weight) in weights)
        {
            cumulative = checked(cumulative + weight);
            if (sample >= cumulative) continue;
            draws.Add(new SoulDraw(purpose, bound, sample, type));
            return type;
        }
        throw new InvalidDataException("Soul grid type weights did not contain the sampled interval.");
    }

    private int Draw(int bound)
    {
        var sample = draw(bound);
        if (sample < 0 || sample >= bound)
            throw new InvalidDataException($"Soul sampler returned {sample} outside [0,{bound}).");
        return sample;
    }

    private static void Spend(EnterWorldResponse world, IReadOnlyList<CultivationCost> required, Dictionary<uint, ulong> spent)
    {
        foreach (var cost in required)
        {
            var item = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == cost.ItemId);
            if (item is null || item.Quantity < cost.Quantity)
                throw new CommandRejectedException(ResultCode.ItemNotEnough,
                    $"Soul development requires item {cost.ItemId} quantity {cost.Quantity} for the next actual cultivation step.");
        }
        foreach (var cost in required)
        {
            var item = world.Inventory.Baseline.Items.Single(row => row.ItemId == cost.ItemId);
            item.Quantity -= cost.Quantity;
            if (item.Quantity == 0) world.Inventory.Baseline.Items.Remove(item);
            spent[cost.ItemId] = checked(spent.GetValueOrDefault(cost.ItemId) + cost.Quantity);
        }
    }

    private static void Reconcile(ExecutePartnerDevelopmentResponse response, EnterWorldResponse world, HeroSummary hero,
        PartnerDevelopmentState partner)
    {
        response.HeroUpserts.Clear(); response.HeroUpserts.Add(hero.Clone());
        response.RemovedHeroInstanceIds.Clear();
        response.States.Clear(); response.States.Add(partner.Clone());
        response.ItemStacks.Clear();
        foreach (var itemId in MaterialIds)
            response.ItemStacks.Add(new ItemStack
            {
                ItemId = itemId,
                Quantity = world.Inventory.Baseline.Items.SingleOrDefault(item => item.ItemId == itemId)?.Quantity ?? 0
            });
        response.CurrencyBalances.Clear(); response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(row => row.Clone()));
        response.Formation = world.Formation.Baseline.Clone();
        response.Formation.Heroes.Add(world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Select(row => row.Clone()));
    }

    private sealed record SoulDraw(string Purpose, int UpperBound, int Sample, uint Outcome);
    private sealed record SoulCost(uint ItemId, ulong Before, ulong Spent, ulong After);
    private sealed record SoulOperationAudit(string AlgorithmVersion, byte[] Response, byte[] HeroBefore, byte[] PartnerBefore,
        uint PlayerLevel, SoulCost[] Costs, SoulDraw[] Draws, string? LevelSource = null);
}
