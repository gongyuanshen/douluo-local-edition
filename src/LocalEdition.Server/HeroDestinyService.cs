using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.HeroDestiny.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class HeroDestinyService(LocalStore store, TimeProvider clock, HeroDevelopmentService heroes,
    HeroGrowth growth, Func<int, int> draw)
{
    private const string RuleVersion = "personal-main-cultivation-v1";
    private const string PartnerRuleVersion = "personal-partner-cultivation-v1";
    private const string MaterialRuleVersion = "personal-experience-destiny-cultivation-v1";

    public AdvanceHeroDestinyResponse Advance(ulong accountId, AdvanceHeroDestinyRequest request)
    {
        if (request.ActionId.Length != 16 || request.HeroInstanceId == 0 || request.DesiredTotal != 1)
            throw new CommandRejectedException(ResultCode.BadPayload,
                "Destiny requires a 16-byte action ID, hero instance ID and exactly one desired action.");
        var key = $"{accountId}/35/{Convert.ToHexString(request.ActionId.Span)}";
        var hash = Convert.ToHexString(SHA256.HashData(request.ToByteArray()));
        return store.Commit(data =>
        {
            data.Operations.TryGetValue(key, out var committed);
            if (committed is not null && committed.RequestSha256 != hash)
                throw new CommandRejectedException(ResultCode.RequestConflict,
                    "Destiny action ID was committed with different parameters.");
            var (account, world, hero, partners, partner) = heroes.ReadRole(data, accountId, request.HeroInstanceId, allowExperienceCultivation: true);
            var now = clock.GetUtcNow();
            var day = BusinessDay(now);
            if (committed is not null)
            {
                var (audit, response) = ParseReceipt(committed.Response, request.ActionId);
                ValidateMaterialSource(audit, response);
                if (!DivinitySourceCatalog.HistoricalDefinitionMatches(response.Hero, hero))
                    throw new InvalidDataException("Committed destiny response target differs from its request or current owned hero.");
                var originalRule = growth.Cultivation.Destiny(audit.PreviousLevel);
                var originalThreshold = originalRule.DirectUpgrade.LastOrDefault(entry =>
                    (ulong)audit.PreviousProgress * 100 >= (ulong)originalRule.MaxExperience * entry.Threshold);
                if (audit.StoneItemId != originalRule.ItemId || audit.StoneCost != originalRule.ItemCost ||
                    audit.MaxExperience != originalRule.MaxExperience || audit.DirectThreshold != originalThreshold?.Threshold ||
                    audit.DirectProbability != originalThreshold?.Probability)
                    throw new InvalidDataException("Committed destiny audit differs from its verified source level rule.");
                SettleDay(hero, day);
                Reconcile(response, world, hero, audit.StoneItemId);
                response.Replayed = true;
                return response;
            }
            if (hero.HeroInstanceId != 1 && !growth.Partners.ByDefinition(hero.HeroDefinitionId).IsDestinyAllowed)
                throw new CommandRejectedException(ResultCode.UnsupportedCommand,
                    "The selected ordinary partner has no published destiny entry.");
            if (world.Profile.Baseline.Role.Level < 35)
                throw new CommandRejectedException(ResultCode.HeroDestinyLocked,
                    "The original destiny entry requires player level 35.");
            if (hero.DestinyLevel == 18)
                throw new CommandRejectedException(ResultCode.HeroDestinyMaxed,
                    "Destiny has reached the original maximum level 18.");
            var row = growth.Cultivation.Destiny(hero.DestinyLevel);
            var stone = world.Inventory.Baseline.Items.SingleOrDefault(item => item.ItemId == row.ItemId);
            if (stone is null || stone.Quantity < row.ItemCost)
                throw new CommandRejectedException(ResultCode.HeroDestinyStoneNotEnough,
                    $"Destiny level {hero.DestinyLevel} requires {row.ItemCost} stones {row.ItemId}.");

            var investmentCapture=PartnerInvestmentLedger.Capture(account,hero.HeroInstanceId,world,partners);
            SettleDay(hero, day);
            var beforeHero = hero.HeroInstanceId == 1 ? null : hero.ToByteArray();
            var previousLevel = hero.DestinyLevel;
            var previousProgress = hero.DestinyProgress;
            var threshold = row.DirectUpgrade.LastOrDefault(entry =>
                (ulong)previousProgress * 100 >= (ulong)row.MaxExperience * entry.Threshold);
            int? upperBound = null;
            int? sample = null;
            var directlyUpgraded = false;
            if (threshold is not null)
            {
                upperBound = DecimalScale(threshold.Probability);
                sample = draw(upperBound.Value);
                if (sample < 0 || sample >= upperBound)
                    throw new InvalidDataException($"Destiny random sample {sample} is outside [0, {upperBound}).");
                directlyUpgraded = sample < threshold.Probability * upperBound.Value;
            }
            var progress = checked((ulong)previousProgress + row.ItemCost);
            var upgraded = directlyUpgraded || progress >= row.MaxExperience;
            stone.Quantity -= row.ItemCost;
            if (stone.Quantity == 0) world.Inventory.Baseline.Items.Remove(stone);
            if (upgraded)
            {
                hero.DestinyLevel++;
                hero.DestinyProgress = 0;
            }
            else hero.DestinyProgress = checked((uint)progress);
            hero.DestinyDay = day;
            growth.ApplyFormation(world, partners, HeartMethodService.Context(account, now));
            WorldService.ObserveWorldInteractionOnAccount(account, world.Ready.ServerTimeMs, now);
            account.World = world.ToByteArray();
            var result = new AdvanceHeroDestinyResponse
            {
                ActionId = request.ActionId, SealedTotal = 1, ProcessedTotal = 1, AppliedTotal = 1,
                CloseReason = upgraded ? HeroDestinyCloseReason.Upgraded : HeroDestinyCloseReason.SealedTotalReached,
                Upgraded = upgraded, PreviousLevel = previousLevel,
                GainedProgress = upgraded ? 0 : checked((uint)row.ItemCost)
            };
            Reconcile(result, world, hero, row.ItemId);
            var receipt = new DestinyAudit(hero.HeroInstanceId == 1 ? RuleVersion :
                PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId) ? MaterialRuleVersion : PartnerRuleVersion,
                previousLevel, previousProgress, row.ItemId, row.ItemCost, row.MaxExperience,
                threshold?.Threshold, threshold?.Probability, upperBound, sample, result.ToByteArray(),
                beforeHero, hero.HeroInstanceId == 1 ? null : world.Profile.Baseline.Role.Level,
                PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId) ? partner.ToByteArray() : null);
            var receiptBytes = JsonSerializer.SerializeToUtf8Bytes(receipt);
            _ = ParseReceipt(receiptBytes, request.ActionId);
            ValidateMaterialSource(receipt, result);
            data.Operations.Add(key, new OperationRecord
            {
                RequestSha256 = hash,
                Response = receiptBytes,
                CommittedAtMs = now.ToUnixTimeMilliseconds()
            });
            if(hero.HeroInstanceId>1) PartnerInvestmentLedger.Seal(data,key,investmentCapture,"Destiny",PartnerInvestmentLedger.DevelopmentSource);
            return result;
        });
    }

    internal static uint BusinessDay(DateTimeOffset now)
    {
        var local = now.ToOffset(TimeSpan.FromHours(8));
        return checked((uint)(local.Year * 10000 + local.Month * 100 + local.Day));
    }

    internal static bool IsBusinessDay(uint day) => day >= 19700101 &&
        DateOnly.TryParseExact(day.ToString(CultureInfo.InvariantCulture), "yyyyMMdd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out _);

    internal static void SettleDay(HeroSummary hero, uint day)
    {
        // A pristine or legacy undated hero has no proven earlier progress day.
        if (hero.DestinyDay < 19700101 || hero.DestinyDay == day) return;
        if (!IsBusinessDay(hero.DestinyDay) || hero.DestinyDay > day)
            throw new InvalidDataException($"Hero {hero.HeroInstanceId} destiny day {hero.DestinyDay} is invalid at business day {day}.");
        hero.DestinyProgress = 0;
        hero.DestinyDay = day;
    }

    public static void ValidateReceipt(byte[] receipt, ByteString operationId) => ParseReceipt(receipt, operationId);

    private void ValidateMaterialSource(DestinyAudit audit, AdvanceHeroDestinyResponse response)
    {
        if (audit.RuleVersion != MaterialRuleVersion) return;
        var partner = PartnerDevelopmentState.Parser.ParseFrom(audit.MaterialPartnerState);
        var before = HeroSummary.Parser.ParseFrom(audit.HeroBefore);
        growth.Cultivation.Validate(partner, before);
        growth.Cultivation.Validate(partner, response.Hero);
        growth.ValidateMaterialProjection(before, partner);
        growth.ValidateMaterialProjection(response.Hero, partner);
    }

    private static (DestinyAudit Audit, AdvanceHeroDestinyResponse Response) ParseReceipt(byte[] receipt, ByteString operationId)
    {
        DestinyAudit audit;
        AdvanceHeroDestinyResponse response;
        HeroSummary? beforeHero = null;
        try
        {
            audit = JsonSerializer.Deserialize<DestinyAudit>(receipt)
                ?? throw new InvalidDataException("Committed destiny audit is null.");
            if (audit.Response is not { Length: > 0 })
                throw new InvalidDataException("Committed destiny response bytes are absent or empty.");
            response = AdvanceHeroDestinyResponse.Parser.ParseFrom(audit.Response);
            if (audit.RuleVersion is PartnerRuleVersion or MaterialRuleVersion)
            {
                if (audit.HeroBefore is not { Length: > 0 } || audit.PlayerLevel is null or < 35 or > 180)
                    throw new InvalidDataException("Committed ordinary destiny audit is missing its owned hero pre-state or valid player level.");
                beforeHero = HeroSummary.Parser.ParseFrom(audit.HeroBefore);
            }
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Committed destiny audit JSON is invalid.", error);
        }
        catch (InvalidProtocolBufferException error)
        {
            throw new InvalidDataException("Committed destiny response protobuf is invalid.", error);
        }
        if (audit.RuleVersion is not (RuleVersion or PartnerRuleVersion or MaterialRuleVersion) || audit.PreviousLevel is < 1 or > 17 || audit.MaxExperience == 0 ||
            audit.PreviousProgress >= audit.MaxExperience || audit.StoneItemId != 40012 ||
            audit.StoneCost == 0 || audit.StoneCost > audit.MaxExperience)
            throw new InvalidDataException("Committed destiny audit version, input progress or material cost is invalid.");
        var hasDraw = audit.DirectThreshold.HasValue;
        if (hasDraw != audit.DirectProbability.HasValue || hasDraw != audit.DrawUpperBound.HasValue ||
            hasDraw != audit.DrawResult.HasValue)
            throw new InvalidDataException("Committed destiny lottery audit has an incomplete draw tuple.");
        var directlyUpgraded = false;
        if (hasDraw)
        {
            var probability = audit.DirectProbability!.Value;
            var precision = (decimal.GetBits(probability)[3] >> 16) & 0x7F;
            if (audit.DirectThreshold is < 1 or > 100 || probability is <= 0 or >= 1 || precision > 9 ||
                audit.DrawUpperBound != DecimalScale(probability) || audit.DrawResult < 0 ||
                audit.DrawResult >= audit.DrawUpperBound ||
                (ulong)audit.PreviousProgress * 100 < (ulong)audit.MaxExperience * audit.DirectThreshold!.Value)
                throw new InvalidDataException("Committed destiny lottery audit has an invalid threshold, probability or sample.");
            directlyUpgraded = audit.DrawResult < probability * audit.DrawUpperBound!.Value;
        }
        var progressed = (ulong)audit.PreviousProgress + audit.StoneCost;
        var upgraded = directlyUpgraded || progressed >= audit.MaxExperience;
        if (operationId.Length != 16 || !response.ActionId.Equals(operationId) || response.SealedTotal != 1 ||
            response.ProcessedTotal != 1 || response.AppliedTotal != 1 || response.Replayed ||
            response.PreviousLevel != audit.PreviousLevel || response.Upgraded != upgraded ||
            response.CloseReason != (upgraded ? HeroDestinyCloseReason.Upgraded : HeroDestinyCloseReason.SealedTotalReached) ||
            response.GainedProgress != (upgraded ? 0 : audit.StoneCost) ||
            response.DestinyStone?.ItemId != 40012 || response.DestinyStone.ItemId != audit.StoneItemId)
            throw new InvalidDataException("Committed destiny response identity, material or action cursors are invalid.");
        var hero = response.Hero;
        var material = audit.RuleVersion == MaterialRuleVersion;
        var ordinary = audit.RuleVersion is PartnerRuleVersion or MaterialRuleVersion;
        if (hero is null || hero.Level is < 1 or > 180 || hero.AwakeningItemIds.Count != 4 || hero.CombatPower == 0 ||
            (ordinary ? hero.HeroInstanceId <= 1 || hero.HeroDefinitionId is 0 or 20001 or 20101 || hero.Level > audit.PlayerLevel :
                hero.HeroInstanceId != 1 || !DivinitySourceCatalog.IsProtagonistDefinition(hero.HeroDefinitionId) || hero.Level < 35) ||
            hero.DestinyLevel != audit.PreviousLevel + (upgraded ? 1u : 0u) ||
            hero.DestinyProgress != (upgraded ? 0 : progressed))
            throw new InvalidDataException("Committed destiny response has an invalid owned hero or resulting progress.");
        if (material)
        {
            if (!PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId) || audit.MaterialPartnerState is not { Length: > 0 })
                throw new InvalidDataException("Material destiny receipt lacks its exact source definition or frozen soul state.");
            var partner = PartnerDevelopmentState.Parser.ParseFrom(audit.MaterialPartnerState);
            CultivationCatalog.ValidateShape(partner, beforeHero!);
            CultivationCatalog.ValidateShape(partner, hero);
            PartnerCatalog.ValidateMaterialShape(beforeHero!, partner);
            PartnerCatalog.ValidateMaterialShape(hero, partner);
        }
        else if (audit.MaterialPartnerState is not null || PartnerCatalog.IsMaterialDefinition(hero.HeroDefinitionId))
            throw new InvalidDataException("Legacy destiny receipt contains a material-only source extension.");
        if (ordinary && (beforeHero!.HeroInstanceId != hero.HeroInstanceId || beforeHero.HeroDefinitionId != hero.HeroDefinitionId ||
            beforeHero.Level != hero.Level || beforeHero.Experience != hero.Experience ||
            beforeHero.BreakthroughLevel != hero.BreakthroughLevel || beforeHero.AscensionLevel != hero.AscensionLevel ||
            beforeHero.AwakeningLevel != hero.AwakeningLevel || !beforeHero.AwakeningItemIds.SequenceEqual(hero.AwakeningItemIds) ||
            beforeHero.DestinyLevel != audit.PreviousLevel || beforeHero.DestinyProgress != audit.PreviousProgress))
            throw new InvalidDataException("Committed ordinary destiny pre-state and response refer to inconsistent heroes or cultivation cursors.");
        var formation = response.Formation;
        HeroDevelopmentService.ValidateFormationReceipt(formation, hero);
        return (audit, response);
    }

    private static int DecimalScale(decimal probability)
    {
        var precision = (decimal.GetBits(probability)[3] >> 16) & 0x7F;
        var scale = 1;
        for (var place = 0; place < precision; place++) scale = checked(scale * 10);
        return scale;
    }

    private static void Reconcile(AdvanceHeroDestinyResponse response, EnterWorldResponse world, HeroSummary hero, uint itemId)
    {
        response.Hero = hero.Clone();
        response.DestinyStone = new ItemStack
        {
            ItemId = itemId,
            Quantity = world.Inventory.Baseline.Items.SingleOrDefault(item => item.ItemId == itemId)?.Quantity ?? 0
        };
        response.Formation = world.Formation.Baseline.Clone();
        response.Formation.Heroes.Add(world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Select(row => row.Clone()));
    }

    private sealed record DestinyAudit(string RuleVersion, uint PreviousLevel, uint PreviousProgress, uint StoneItemId,
        ulong StoneCost, uint MaxExperience, uint? DirectThreshold, decimal? DirectProbability, int? DrawUpperBound, int? DrawResult,
        byte[] Response,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] byte[]? HeroBefore = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] uint? PlayerLevel = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] byte[]? MaterialPartnerState = null);
}
