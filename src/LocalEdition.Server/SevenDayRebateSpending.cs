using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.DivineWing.V1;
using DLHH.Protocol.Dress.V1;
using DLHH.Protocol.Dungeon.V1;
using DLHH.Protocol.Equipment.V1;
using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.Growth.V1;
using DLHH.Protocol.HiddenWeapon.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.SeaTrial.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.SoulBone.V1;
using DLHH.Protocol.SoulWeapon.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record SevenDayRebateShopCost(ulong DiamondCost, ulong[] Prices);
public sealed record SevenDayRebateRecruitCost(uint Token, uint FreeLimit, ulong Single, ulong Ten);
public sealed record SevenDayRebateMinePrice(int First, int Last, ulong Cost);
public sealed record SevenDayRebateSpendingRules(string Version,
    Dictionary<uint, SevenDayRebateShopCost> Shops, Dictionary<uint, SevenDayRebateRecruitCost> Recruit,
    Dictionary<uint, ulong> RuinBoxes, Dictionary<string, ulong> Patrol, byte[] SoulBones,
    ulong EquipmentRebirth, ulong EquipmentDecompose, ulong BoneRecovery, uint[] GuildWarPrices,
    Dictionary<MineMeterKind, SevenDayRebateMinePrice[]> MinePrices, Dictionary<string, ulong> MineStore, ulong[] WorldBossPrices, string SourceSha256);

// Counts the actual paid side of the one newly committed receipt; credits/refunds never offset it.
public static class SevenDayRebateSpending
{
    public const string RulesVersion = "SD-gross-cost-v1";

    public static SevenDayRebateSpendingRules CaptureRules(string catalogRoot)
    {
        var resources = new BanxiaResourceCatalog(catalogRoot);
        var baseShop = ShopCatalog.Parser.ParseFrom(resources.ReadCatalog("ShopCatalog.bytes"));
        // These additive offers have independent source receipts and must not
        // rewrite the signed price table of older seven-day windows.
        var shops = new NormalShopCatalog(catalogRoot).Offers.Where(x => x.Value.RuleVersion is not (
            FestivalSendSupplyCatalog.Version or LuckyDrawSupplyCatalog.Version or TimedDressSupplyCatalog.Version or
            TemporaryVipSupplyCatalog.Version or PermanentDressSupplyCatalog.Version or
            PeakArenaCatalog.ShopVersion or CrossServerHegemonyCatalog.ShopVersion or SoulCoreCatalog.Version)).OrderBy(x => x.Key).ToDictionary(x => x.Key,
            x => new SevenDayRebateShopCost(Sum(x.Value.Runtime.Costs.Select(c => (c.RewardType, c.Quantity))), x.Value.Prices));
        foreach (var id in new[] { 40002u, 40003u })
        {
            var offer = baseShop.Offers.Single(x => x.OfferId == id);
            shops.Add(id, new(Sum(offer.Costs.Select(c => (c.RewardType, c.Quantity))),
                id == 40002 ? new BanxiaShopCatalog(catalogRoot).Prices.ToArray() : offer.PriceSchedule.ToArray()));
        }
        var recruit = new RecruitCatalog(catalogRoot).Pools.OrderBy(x => x.Key).ToDictionary(x => x.Key,
            x => new SevenDayRebateRecruitCost(x.Value.TokenItemId, x.Value.FreeDailyLimit, x.Value.SingleDiamondCost, x.Value.TenDiamondCost));
        var forbidden = new ForbiddenCatalog(catalogRoot);
        var styles = forbidden.Rules.GetProperty("historicalCandidateRulesNotRuntimeDispatch").EnumerateArray().Single(x => x.GetProperty("id").GetString() == "B02").GetProperty("candidate").GetProperty("styles");
        var patrol = new Dictionary<string, ulong>(StringComparer.Ordinal);
        foreach (var style in styles.EnumerateArray())
            foreach (var (fee, index) in style.GetProperty("costsByTimeType").EnumerateArray().Select((x, i) => (x, i)))
                patrol.Add(style.GetProperty("id").GetUInt32() + "/" + (index + 1), fee.GetProperty("type").GetUInt32() == 8 ? 0 : fee.GetProperty("quantity").GetUInt64());
        var inventory = new InventoryCatalog(catalogRoot);
        if (inventory.Recipes.Values.Any(x => x.Cost.RewardType == 95))
            throw new InvalidDataException("An inventory composition acquired a diamond cost without a spend-request receipt decoder.");
        if (new BeastCatalog(catalogRoot).PublishedShopOffers.Values.SelectMany(x => x.Costs).Any(x => x.RewardType is 3 or 95))
            throw new InvalidDataException("A beast shop acquired a diamond cost without a spend decoder.");
        var equipment = new EquipmentCatalog(catalogRoot);
        var bone = new SoulBoneCatalog(catalogRoot);
        var war = new GuildWarCatalog(catalogRoot);
        var mine = new MineCatalog(catalogRoot);
        var boss = new WorldBossCatalog(catalogRoot);
        var result = new SevenDayRebateSpendingRules(RulesVersion, shops, recruit,
            new AncientRuinsCatalog(catalogRoot).Boxes.OrderBy(x => x.DefinitionId).ToDictionary(x => x.DefinitionId, x => x.DiamondCost),
            patrol, bone.Source.ToByteArray(), equipment.RebirthDiamondCost, equipment.DecomposeDiamondCost, bone.RecoveryDiamondCost,
            Enumerable.Range(0, 32).Select(x => war.PurchasePrice((uint)x)).ToArray(),
            Enum.GetValues<MineMeterKind>().ToDictionary(kind => kind, kind => mine.PriceTiers.Select(x => new SevenDayRebateMinePrice(x.Ranges[kind].Min, x.Ranges[kind].Max, checked((ulong)x.Prices[kind]))).ToArray()),
            mine.StoreOffers.ToDictionary(x => x.Kind + "/" + x.Id, x => CheckedSum(x.Costs.Where(c => c.RewardType == 51).Select(c => checked((ulong)c.Count)))),
            Enumerable.Range(0, checked((int)Enumerable.Range(0, 21).Max(x => boss.MaximumBuyTimes((uint)x)))).Select(x => boss.PurchasePrice((uint)x)).ToArray(), "");
        return result with { SourceSha256 = RuleHash(result) };
    }

    public static void ValidateRules(SevenDayRebateSpendingRules rules)
    {
        if (rules.Version != RulesVersion || rules.Shops.Count == 0 || !rules.Shops.ContainsKey(40002) || !rules.Shops.ContainsKey(40003) ||
            !rules.Recruit.Keys.Order().SequenceEqual(new[] { 1u, 2u }) || rules.Patrol.Count != 9 || rules.RuinBoxes.Count == 0 ||
            rules.SoulBones.Length == 0 || rules.GuildWarPrices.Length != 32 || rules.MinePrices.Count != 4 || rules.MineStore.Count == 0 || rules.WorldBossPrices.Length == 0 || rules.SourceSha256 != RuleHash(rules))
            throw new InvalidDataException("Seven-day gross-cost rules lost their frozen source tables or exact digest.");
        if (Convert.ToHexString(SHA256.HashData(rules.SoulBones)) != SoulBoneCatalog.CatalogSha256)
            throw new InvalidDataException("Seven-day soul-bone expense source differs from the verified original catalog.");
    }

    public static ulong GrossCost(string key, OperationRecord record, AccountRecord beforeAccount, SevenDayRebateSpendingRules rules)
    {
        ValidateRules(rules);
        return DecodeGrossCost(key, record, beforeAccount, rules);
    }

    internal static ulong DecodeGrossCost(string key, OperationRecord record, AccountRecord beforeAccount, SevenDayRebateSpendingRules rules)
    {
        var parts = key.Split('/');
        if (parts.Length != 3 || !ulong.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var owner) || owner != beforeAccount.AccountId)
            throw new InvalidDataException("Seven-day expense key is not the exact source account identity.");
        if (parts[1].StartsWith("admin.", StringComparison.Ordinal)) return 0;
        if (!ushort.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var command))
        {
            if (parts[1] == ForbiddenService.SweepStepNamespace)
            {
                NeedFormat(record, ForbiddenService.SweepStepFormat);
                var step = record.ForbiddenSweepStep ?? throw Missing("sweep step identity");
                if (step.Kind != "box") return 0;
                var source = record.ForbiddenReceipt ?? throw Missing("sweep paid-box source");
                var world = EnterWorldResponse.Parser.ParseFrom(source.BeforeAccount.World);
                var quote = ForbiddenProtocol.BoxBinding(world.ForbiddenLand.Baseline);
                if (quote.Phase != step.OpenCount || quote.TreasureId != step.BoxId) throw Missing("sweep paid-box quote binding");
                return quote.QuotedDiamondCost;
            }
            if (parts[1] is MineService.WeeklyNamespace or ArenaService.RulerEventNamespace or ArenaService.GodKingEventNamespace or ArenaService.PeakRoadEventNamespace or ForbiddenService.PatrolSystemNamespace or ForbiddenService.SweepStepNamespace or ZeroPurchaseService.EventNamespace or SourceMineService.EventNamespace or FieldFightService.EventNamespace or CrossFieldFightService.CrossEventNamespace or TemporaryVipService.EventNamespace or TianMaRacingRules.SettleEventNamespace) return 0;
            if (CrossFoundationService.IsMirrorNamespace(parts[1]) && CrossFoundationService.IsMirrorReceipt(record)) return record.CrossDragonLegendMirror?.DiamondCost ?? 0;
            if (record.P3cHomeCrossReceipt is { } tourney && parts[1] == $"cross.{tourney.Feature}") return 0;
            throw new InvalidDataException("Unknown seven-day system receipt namespace: " + parts[1]);
        }
        switch (command)
        {
            case 68: return Shop(record, EnterWorldResponse.Parser.ParseFrom(beforeAccount.World), rules);
            case 69:
                // B06: the VIP super-value gift debits its source diamond price (user decision: counts as spending).
                NeedFormat(record, ShopService.VipGiftReceiptFormat);
                return (record.ShopVipGiftClaim ?? throw Missing(key)).Price;
            case 70: return Recruit(record, EnterWorldResponse.Parser.ParseFrom(beforeAccount.World), rules);
            case 45: return Bone(record, EnterWorldResponse.Parser.ParseFrom(beforeAccount.World), rules);
            case 52:
                if (record.SoulBoneRuleVersion != SoulBoneCatalog.Version || record.ReceiptFormat != SoulBoneCatalog.Version) throw Missing(key);
                using (var boneJson = JsonDocument.Parse(record.Response))
                {
                    var recoveryRequest = ConfirmSoulBoneRecoveryRequest.Parser.ParseFrom(boneJson.RootElement.GetProperty("Request").GetBytesFromBase64());
                    using var preview = JsonDocument.Parse(recoveryRequest.PreviewToken.Span[..^32].ToArray());
                    return checked((ulong)preview.RootElement.GetProperty("Items").GetArrayLength() * rules.BoneRecovery);
                }
            case 80:
            {
                NeedFormat(record, HiddenWeaponSourceCatalog.Version, HiddenWeaponService.HeartContextReceiptFormat, HiddenWeaponService.CoreContextReceiptFormat);
                var fact = Read<HiddenWeaponReceipt>(record.Response);
                return Sum(ConfirmHiddenWeaponLifecycleResponse.Parser.ParseFrom(fact.Response).Costs.Select(x => (x.RewardType, x.Quantity)));
            }
            case 81:
            {
                NeedFormat(record, HiddenWeaponSourceCatalog.Version, HiddenWeaponService.HeartContextReceiptFormat, HiddenWeaponService.CoreContextReceiptFormat);
                var request = PurchaseHiddenWeaponAncientShopRequest.Parser.ParseFrom(Read<HiddenWeaponReceipt>(record.Response).Request);
                return checked(HiddenWeaponSourceCatalog.AncientShopDiamondCost(request.ProductId) * request.Count);
            }
            case 92: return WingGemRemoval(record);
            case 95:
            {
                NeedFormat(record, DivineWingService.Version);
                return Sum(ConfirmDivineWingLifecycleResponse.Parser.ParseFrom(Read<DivineWingReceipt>(record.Response).Response).Costs.Select(x => (x.RewardType, x.Quantity)));
            }
            case 96:
            {
                NeedFormat(record, DivineWingService.Version);
                var request = DecomposeDivineWingGemRequest.Parser.ParseFrom(Read<DivineWingReceipt>(record.Response).Request);
                var source = DivineWingSourceCatalog.Shared.Source;
                var gem = DivineWingSourceCatalog.Shared.Gem(request.GemDefinitionId);
                return checked((ulong)source.GemDecomposeDiamondFactor * (gem.Level * gem.Level + 1) * request.Count);
            }
            case DivineWingService.ConvertGemCommand: return DivineWingService.GemConvertGrossDiamondCost(record);
            case 103: return SoulWeaponWash(record);
            case 108:
            {
                NeedFormat(record, SoulWeaponService.Version);
                var request = PurchaseSoulWeaponShopRequest.Parser.ParseFrom(Read<SoulWeaponReceipt>(record.Response).Request);
                var row = SoulWeaponSourceCatalog.Shared.ShopRule(request.OfferId);
                return row.GetProperty("mtype1").GetUInt32() == 95 ? checked(row.GetProperty("mnum1").GetUInt64() * request.Quantity) : 0;
            }
            case 116:
                if (record.ReceiptFormat is not null) throw Missing("116 source format");
                return PurchaseDungeonAttemptsResponse.Parser.ParseFrom(DungeonBytes(record)).DiamondCost;
            case 117:
                if (record.ReceiptFormat == DungeonService.PrivilegeSweepFormat)
                    return CheckedSum((record.PrivilegeSweepAudit ?? throw Missing(key)).Runs.Select(x => x.AttemptPurchaseCost));
                if (record.ReceiptFormat is not null) throw Missing("117 source format");
                return 0;
            case 119:
            {
                NeedFormat(record, EquipmentService.PaidHistoryFormat);
                var fact = Read<EquipmentPaidReceipt>(record.Response);
                var response = ConfirmEquipmentRecoveryResponse.Parser.ParseFrom(fact.Response);
                var request = ConfirmEquipmentRecoveryRequest.Parser.ParseFrom(fact.Request);
                using var preview = JsonDocument.Parse(request.PreviewToken.Span[..^32].ToArray());
                return checked((ulong)response.RemovedEquipmentInstanceIds.Count * (preview.RootElement.GetProperty("Mode").GetUInt32() == (uint)EquipmentRecoveryMode.Rebirth ? rules.EquipmentRebirth : rules.EquipmentDecompose));
            }
            case 39: return EquipmentGrowth(record);
            case 138: return Forbidden(record, rules);
            case 142: return Mine(record, rules);
            case 146:
                NeedFormat(record, GuildService.EconomyVersion);
                return Sum((record.GuildEconomyReceipt ?? throw Missing(key)).Costs.Select(x => ResourceRewardSummary.Parser.ParseFrom(x)).Select(x => (x.RewardType, x.Quantity)));
            case 148:
            {
                NeedFormat(record, DressService.Version, DressService.TimedUseFormat, DressService.TimedEventFormat);
                DressService.ValidateOperationSource(record, 148);
                var fact = Read<DressReceipt>(record.Response);
                var dressRequest = OperateDressRequest.Parser.ParseFrom(fact.Request);
                if (record.ReceiptFormat == DressService.TimedEventFormat)
                {
                    if ((uint)dressRequest.Operation != 8) throw Missing("148 timed expiry operation");
                    return 0; // Expiry is a signed internal148 event, never a paid action or a permissive namespace.
                }
                return dressRequest.Operation == DLHH.Protocol.Dress.V1.DressOperation.ConfirmReset ? DressSourceCatalog.Shared.Data.ResetUnboundDiamondCost : 0;
            }
            case 18:
                NeedFormat(record, GuildService.Version);
                if (record.GuildReceipt is not { Command: 18 }) throw Missing(key);
                return 500;
            case 159:
                NeedFormat(record, GuildService.Version);
                if (record.GuildReceipt is not { Command: 159 }) throw Missing(key);
                return 200;
            case 160:
                NeedFormat(record, GuildService.Version);
                if (record.GuildReceipt is not { Command: 160 }) throw Missing(key);
                return 200;
            case 158:
                if (record.ReceiptFormat == FestivalActivityCatalog.Version)
                {
                    FestivalActivityService.ValidateOperation(record, key, 158);
                    return 0; // F06 personal festival exchange spends only bag tokens (40269/40275/64081), 0 diamonds.
                }
                NeedFormat(record, SixBoxDependencyCatalog.Version);
                return Sum(Read<SixBoxDependencyReceipt>(record.Response).Costs.Select(x => (x.RewardType, x.Quantity)));
            case 166:
                NeedFormat(record, GuildBossService.Version);
                var boss = record.GuildBossReceipt ?? throw Missing(key);
                return checked(50UL * DLHH.Protocol.Guild.V1.GuildBossTargetRequest.Parser.ParseFrom(boss.Request).Quantity);
            case 172: return GuildWar(record, rules);
            case 179: return Activity(record, beforeAccount);
            case 190 when record.ReceiptFormat == HeroMirrorService.Version:
                return HeroMirrorService.PaidDiamonds(record);
            case 185:
            case 190:
                if (record.PartnerRecovery is not { } recovery || record.ReceiptFormat != PartnerRecoveryService.Version) throw Missing(key);
                return recovery.Plan.Cost;
            case 188:
                NeedFormat(record, SoulWeaponService.Version);
                return Sum(ConfirmSoulWeaponLifecycleResponse.Parser.ParseFrom(Read<SoulWeaponReceipt>(record.Response).Response).Costs.Select(x => (x.RewardType, x.Quantity)));
            case 193:
                NeedFormat(record, SeaTrialCatalog.Version, SeaTrialService.CoreContextReceiptFormat);
                return PurchaseSeaTrialProductResponse.Parser.ParseFrom((record.SeaTrialReceipt ?? throw Missing(key)).Response).Cost;
            case 195:
                NeedFormat(record, DragonTreasureCatalog.Version);
                return DragonTreasureService.DecodeGrossDiamondCost(key, record, beforeAccount);
            case 200:
                if (record.PrivateShopAudit is not { Command: 200, Good: { } good } || record.PrivateShopRuleVersion != PrivateShopCatalog.Version || record.ReceiptFormat is not null) throw Missing(key);
                return good.MoneyType == 2 ? good.Price : 0;
            case 203:
                if (record.DragonLegendReceipt is not { } dragon || record.ReceiptFormat is not (DragonLegendService.Version or DragonLegendService.PurchaseVersion or DragonLegendService.ShopVersion)) throw Missing(key);
                return dragon.Purchase?.Cost ?? 0;
            case 209:
                if (record.GodKingReceipt is not { } king || record.ReceiptFormat != ArenaService.GodKingReceiptFormat) throw Missing(key);
                return Sum(DLHH.Protocol.GodKing.V1.BuyGodKingMatchCountResponse.Parser.ParseFrom(king.Response).Costs.Select(x => (x.RewardType, x.Quantity)));
            case 219: return Horse(record);
            case 221:
                if (CrossGroupDupService.IsLeaderReceipt(record)) return 0;
                if (record.GroupDupReceipt is not { } group || record.ReceiptFormat != GroupDupCatalog.Version) throw Missing(key);
                return group.Purchase?.Cost ?? 0;
            case 224: return Growth(record);
            case 226: return ShrekAcademyService.DecodeGrossDiamondCost(key, record);
            case 228: return Partner(record);
            case 234: return GuildFeature(record);
            case 242:
                if (record.MidasRuleVersion != MidasCatalog.Version || record.MidasDraw is not { } midas || record.ReceiptFormat is not null) throw Missing(key);
                return midas.DiamondCost;
            case 250:
                if (record.RecruitU06Receipt is not { Command: 250 } prayer || record.ReceiptFormat != RecruitU06Catalog.Version) throw Missing(key);
                var count = DLHH.Protocol.ShenYu.V1.PrayShenYuRequest.Parser.ParseFrom(prayer.Request).Count;
                return prayer.After.PaidCount == prayer.Before.PaidCount ? 0 : count == 1 ? 488UL : 4880UL;
            case 245:
                NeedFormat(record, OpeningFundService.Version);
                if (record.OpeningFundTransaction is null) throw Missing(key);
                return 0; // Refundable investment principal is not consumption under SD-refund-local-v1.
            case 259:
                if (record.ReceiptFormat == DungeonService.FoeReceiptFormat)
                {
                    DungeonService.ValidateFoeBattle(record,key);
                    var fact=record.FoeBattle!;
                    var before=WorldService.ReadSavedWorld(beforeAccount);
                    ResourceRecovery.Settle(before,DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs));
                    var wallet=before.Wallet.Baseline.Currencies;
                    if (before.Profile.Baseline.Role.Level!=fact.Level || wallet.Single(x=>x.CurrencyId==3).Balance!=fact.DiamondsBefore ||
                        wallet.Single(x=>x.CurrencyId==2).Balance!=fact.CoinsBefore || wallet.Single(x=>x.CurrencyId==5).Balance!=fact.StaminaBefore ||
                        (before.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==40043)?.Quantity??0)!=fact.ItemBefore)
                        throw new InvalidDataException("External invasion expense does not match the real pre-transaction wallet, inventory or level.");
                    return 0;
                }
                return Feature(record, rules);
            case 271:
                NeedFormat(record, AncientRuinsService.ReceiptFormat);
                var ruin = record.AncientRuinsReceipt ?? throw Missing(key);
                var ruinRequest = DLHH.Protocol.AncientRuins.V1.ExecuteAncientRuinsRequest.Parser.ParseFrom(ruin.Request);
                return ruinRequest.Action switch
                {
                    DLHH.Protocol.AncientRuins.V1.AncientRuinsAction.ClaimBox => rules.RuinBoxes[ruinRequest.BoxId],
                    DLHH.Protocol.AncientRuins.V1.AncientRuinsAction.Reset => ruin.BeforeAccount.AncientRuins!.FreeResetUsed < AncientRuinsCatalog.FreeResetLimit ? 0 : AncientRuinsCatalog.PaidResetCost,
                    DLHH.Protocol.AncientRuins.V1.AncientRuinsAction.Enter or DLHH.Protocol.AncientRuins.V1.AncientRuinsAction.Challenge => 0,
                    _ => throw Missing("271 source action")
                };
            case 214:
            {
                var peakTx = record.PeakArenaHomeTx ?? throw Missing("214 PeakArena cheer source");
                if (record.ReceiptFormat != PeakArenaCatalog.Version || peakTx.Command != 214 || peakTx.DiamondSpent != PeakArenaCatalog.CheerCostDiamonds)
                    throw Missing("214 PeakArena cheer diamond cost");
                return peakTx.DiamondSpent;
            }
            case 135:
                UserBarrageService.ValidateOperationSource(record, command);
                return 0;
            case SocialMailService.Command:
                NeedFormat(record, SocialMailService.Version);
                if (record.SocialMail is null) throw Missing(key);
                return 0;
            // These concrete existing commands have no diamond-debit path in the pinned parent sources.
            case 7: case 10: case 12: case 13: case 14: case 15: case 16: case 17: case 19: case 20: case 21: case 22: case 23: case 24: case 25: case 26: case 27: case 28: case 29: case 30:
            case 33: case 34: case 35: case 36: case 37: case 38: case 41: case 42: case 43: case 44: case 46: case 48: case 49: case 50:
            case 53: case 54: case 55: case 56: case 61: case 62: case 64: case 67: case 71: case 72: case 73: case 74: case 75: case 76: case 77:
            case 82: case 83: case 85: case 86: case 87: case 88: case 89: case 90: case 91: case 93: case 97: case 98: case 99: case 100: case 101: case 102: case 104: case 105: case 106: case 107: case 109: case 110: case 111: case 112: case 113: case 114: case 115: case 120:
            case 122: case 123: case 125: case 126: case 127: case 129: case 130: case 133: case 139: case 150: case 151: case 152: case 155: case 156: case 157: case 167: case 168: case 171: case 173: case 174: case 175: case 176: case 177: case 178:
            case 197: case 199: case 201: case 208: case 210: case 213: case 220: case 223: case 229: case 231: case 232: case 235: case 237: case 243: case 246: case 247: case 248: case 251: case 255: case 257: case 261: case 266: case 267: case 269: case 273: case 277:
                if (!KnownNonSpendingFormat(command, record.ReceiptFormat)) throw Missing("nonspending command/format " + key + ":" + record.ReceiptFormat);
                return 0;
            default: throw new InvalidDataException($"Seven-day gross expense has no exact command/format decoder: {key}, {record.ReceiptFormat ?? "legacy-null"}.");
        }
    }

    private static ulong Shop(OperationRecord record, EnterWorldResponse before, SevenDayRebateSpendingRules rules)
    {
        if (record.ArenaReceipt is not null) return 0;
        var bytes = record.SoulCoreReceipt is { Command: 68 } core ? core.Response : record.Response;
        if (record.SoulCoreReceipt is null && record.ReceiptFormat is not null && record.ReceiptFormat != ForbiddenShopCatalog.Version && record.ReceiptFormat != TemporaryVipSupplyCatalog.Version && record.ReceiptFormat != PermanentDressSupplyCatalog.Version && record.ReceiptFormat != TimedDressSupplyCatalog.Version && record.ReceiptFormat != LuckyDrawSupplyCatalog.Version && record.ReceiptFormat != FestivalSendSupplyCatalog.Version) throw Missing("68 format");
        if (FestivalSendSupplyCatalog.IsReceipt(record))
        {
            var fact = record.FestivalSendSupplyPurchase ?? throw Missing("68 FestivalSend supply source");
            var prior = WorldService.ReadSavedWorld(JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!);
            if (record.NormalShopRuleVersion != FestivalSendSupplyCatalog.Version ||
                record.NormalShopSourceSha256 != FestivalSendSupplyCatalog.SourceSha256 ||
                fact.Quantity == 0 ||
                prior.Wallet.Baseline.Currencies.Single(x => x.CurrencyId == 3).Balance != before.Wallet.Baseline.Currencies.Single(x => x.CurrencyId == 3).Balance)
                throw Missing("68 FestivalSend supply gross cost");
            return checked(FestivalSendSupplyCatalog.UnitPrice(fact.OfferId) * fact.Quantity);
        }
        if (LuckyDrawSupplyCatalog.IsReceipt(record))
        {
            var fact = record.LuckyDrawSupplyPurchase ?? throw Missing("68 LuckyDraw supply source");
            var prior = WorldService.ReadSavedWorld(JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!);
            if (record.NormalShopRuleVersion != LuckyDrawSupplyCatalog.Version ||
                record.NormalShopSourceSha256 != LuckyDrawSupplyCatalog.SourceSha256 ||
                fact.Quantity == 0 ||
                prior.Wallet.Baseline.Currencies.Single(x => x.CurrencyId == 3).Balance != before.Wallet.Baseline.Currencies.Single(x => x.CurrencyId == 3).Balance)
                throw Missing("68 LuckyDraw supply gross cost");
            return checked(LuckyDrawSupplyCatalog.UnitPrice(fact.OfferId) * fact.Quantity);
        }
        if (TimedDressSupplyCatalog.IsReceipt(record))
        {
            var fact = record.TimedDressSupplyPurchase ?? throw Missing("68 timed dress source");
            var prior = WorldService.ReadSavedWorld(JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!);
            if (record.NormalShopSourceSha256 != TimedDressSupplyCatalog.SourceSha256 || prior.Wallet.Baseline.Currencies.Single(x => x.CurrencyId == 3).Balance != before.Wallet.Baseline.Currencies.Single(x => x.CurrencyId == 3).Balance) throw Missing("68 timed dress gross cost");
            return TimedDressSupplyCatalog.Offer(fact.OfferId).Runtime.Costs[0].Quantity;
        }
        if (PermanentDressSupplyCatalog.IsReceipt(record))
        {
            var fact = record.PermanentDressSupplyPurchase ?? throw Missing("68 permanent dress supply source");
            var prior = WorldService.ReadSavedWorld(JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!);
            if (!PermanentDressSupplyCatalog.IsAcceptedSourceSha256(record.NormalShopSourceSha256) || prior.Wallet.Baseline.Currencies.Single(x => x.CurrencyId == 3).Balance != before.Wallet.Baseline.Currencies.Single(x => x.CurrencyId == 3).Balance) throw Missing("68 permanent dress gross cost");
            return PermanentDressSupplyCatalog.Shared.Offer(fact.OfferId).Runtime.Costs[0].Quantity;
        }
        if (TemporaryVipSupplyCatalog.IsReceipt(record))
        {
            var fact = record.TemporaryVipSupplyPurchase ?? throw Missing("68 temporary VIP supply source");
            var prior = WorldService.ReadSavedWorld(JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!);
            var price = TemporaryVipSupplyCatalog.Shared.Offer(fact.OfferId).Prices[0];
            if (record.NormalShopRuleVersion != TemporaryVipSupplyCatalog.Version || record.NormalShopSourceSha256 != TemporaryVipSupplyCatalog.SourceSha256 ||
                prior.Wallet.Baseline.Currencies.Single(x => x.CurrencyId == 3).Balance != before.Wallet.Baseline.Currencies.Single(x => x.CurrencyId == 3).Balance)
                throw Missing("68 temporary VIP gross cost");
            return price;
        }
        var response = PurchaseShopItemResponse.Parser.ParseFrom(bytes);
        var changed = response.Mutation.Shop.Baseline.Purchases.Select(x => (After: x, Before: before.Shop.Baseline.Purchases.SingleOrDefault(y => x.OfferId == y.OfferId)))
            .Where(x => x.After.TotalPurchased > (x.Before?.TotalPurchased ?? 0)).ToArray();
        if (changed.Length != 1) throw Missing("68 unique purchased offer");
        var row = changed[0]; var quantity = checked(row.After.TotalPurchased - (row.Before?.TotalPurchased ?? 0));
        if (!rules.Shops.TryGetValue(row.After.OfferId, out var cost))
        {
            if (SoulCoreCatalog.IsScoreOffer(row.After.OfferId)) return 0;
            if (AncientDragonShopCatalog.IsOffer(row.After.OfferId) &&
                record.NormalShopRuleVersion == AncientDragonShopCatalog.Version &&
                record.NormalShopSourceSha256 == AncientDragonShopCatalog.SourceSha256)
                return 0;
            if (PeakArenaCatalog.IsShopOffer(row.After.OfferId) &&
                record.NormalShopRuleVersion == PeakArenaCatalog.ShopVersion && record.NormalShopSourceSha256 == PeakArenaCatalog.SourceSha256)
                return 0;
            if (CrossServerHegemonyCatalog.IsShopOffer(row.After.OfferId) &&
                record.NormalShopRuleVersion == CrossServerHegemonyCatalog.ShopVersion &&
                record.NormalShopSourceSha256 == CrossServerHegemonyCatalog.SourceSha256)
                return 0;
            throw Missing("68 frozen offer " + row.After.OfferId);
        }
        if (cost.Prices.Length == 0) return checked(cost.DiamondCost * quantity);
        var first = before.Shop.Baseline.BusinessDay == response.Mutation.Shop.Baseline.BusinessDay
            ? row.Before?.Purchased ?? 0 : 0u;
        if (row.After.Purchased < first || row.After.Purchased - first != quantity)
            throw Missing($"68 offer {row.After.OfferId} frozen quote predecessor");
        return CheckedSum(QuoteIndices(first, quantity, cost.Prices.Length, $"68 offer {row.After.OfferId}").Select(i => cost.Prices[i]));
    }

    private static ulong Recruit(OperationRecord record, EnterWorldResponse before, SevenDayRebateSpendingRules rules)
    {
        if (record.RecruitU06Receipt is { } special)
        {
            NeedFormat(record, RecruitU06Catalog.Version);
            return EnterWorldResponse.Parser.ParseFrom(special.WorldBefore).Inventory.Baseline.Items.Any(x => x.ItemId == 50037 && x.Quantity > 0) ? 0UL : 500UL;
        }
        if (record.ReceiptFormat is not null || record.RecruitRuleVersion != RecruitCatalog.Version) throw Missing("70 original recruitment");
        RecruitService.Settle(before.Shop.Baseline, DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs));
        var response = RecruitShopResponse.Parser.ParseFrom(record.Response);
        var changed = response.Mutation.Shop.Baseline.RecruitPools.Select(x => (After: x, Before: before.Shop.Baseline.RecruitPools.Single(y => x.PoolId == y.PoolId)))
            .Where(x => x.After.DrawCount > x.Before.DrawCount).ToArray();
        if (changed.Length != 1) throw Missing("70 unique recruit pool");
        var row = changed[0]; var quantity = checked(row.After.DrawCount - row.Before.DrawCount); var rule = rules.Recruit[row.After.PoolId];
        if (quantity == 1 && row.Before.FreeUsed < rule.FreeLimit && row.Before.FreeReadyAtMs <= (ulong)record.CommittedAtMs) return 0;
        if (before.Inventory.Baseline.Items.Any(x => x.ItemId == rule.Token && x.Quantity >= quantity)) return 0;
        if (row.After.PoolId != 2 || quantity is not (1 or 10)) throw Missing("70 paid premium batch");
        return quantity == 1 ? rule.Single : rule.Ten;
    }

    private static ulong Bone(OperationRecord record, EnterWorldResponse before, SevenDayRebateSpendingRules rules)
    {
        if (record.SoulBoneRuleVersion != SoulBoneCatalog.Version || record.ReceiptFormat != SoulBoneCatalog.Version) throw Missing("45 source");
        var result = TransformSoulBoneResponse.Parser.ParseFrom(DungeonBytes(record));
        var source = SoulBoneClientCatalog.Parser.ParseFrom(rules.SoulBones);
        if (source.FusionRules.SingleOrDefault(x => x.TargetSoulBoneDefinitionId == result.TargetSoulBoneDefinitionId) is { } fusion && result.Mutation.RemovedSoulBoneInstanceIds.Count != 0)
            return fusion.UnboundDiamondCost;
        var target = result.Mutation.SoulBoneUpserts.Single();
        var prior = before.SoulBones.SelectMany(x => x.BaselineChunk.SoulBones).Single(x => x.SoulBoneInstanceId == target.SoulBoneInstanceId);
        var rule = source.SoulUpgrades.Concat(source.SoulTransforms).Single(x => x.SourceDefinitionId == result.SourceSoulBoneDefinitionId && x.TargetDefinitionId == result.TargetSoulBoneDefinitionId);
        ulong copies = 1;
        for (uint level = 1; level <= prior.RefineLevel; level++) copies = checked(copies + source.RefineLevels.Single(x => x.Level == level).SelfCountByQuality[checked((int)prior.Quality - 1)]);
        return checked(copies * rule.UnboundDiamondCost);
    }

    private static ulong WingGemRemoval(OperationRecord record)
    {
        NeedFormat(record, DivineWingService.Version);
        var fact = Read<DivineWingReceipt>(record.Response);
        var request = InlayDivineWingGemRequest.Parser.ParseFrom(fact.Request);
        var before = EnterWorldResponse.Parser.ParseFrom(fact.WorldBefore);
        var item = before.DivineWings.Single().BaselineChunk.DivineWings.Single(x => x.DivineWingInstanceId == request.DivineWingInstanceId);
        if (request.Slot == 0 || request.Slot > item.GemDefinitionIds.Count)
            throw Missing($"92 divine-wing gem slot {request.Slot}");
        var old = item.GemDefinitionIds[(int)request.Slot - 1];
        if (old == 0) return 0;
        var gem = DivineWingSourceCatalog.Shared.Gem(old);
        return Sum(DivineWingSourceCatalog.Shared.RemoveCost(gem.Level).Costs.Select(x => (x.RewardType, x.Quantity)));
    }

    private static ulong SoulWeaponWash(OperationRecord record)
    {
        NeedFormat(record, SoulWeaponService.Version);
        var fact = Read<SoulWeaponReceipt>(record.Response);
        var before = Read<SoulWeaponState>(fact.StateBefore);
        var after = Read<SoulWeaponState>(fact.StateAfter);
        return CheckedSum(after.Investments.SelectMany(x => x.Value.Costs.Where(y => y.RewardType == 95)
            .Select(cost => checked(cost.Quantity - (before.Investments.GetValueOrDefault(x.Key)?.Costs.SingleOrDefault(y => y.Kind == cost.Kind && y.RewardType == cost.RewardType && y.DefinitionId == cost.DefinitionId)?.Quantity ?? 0)))));
    }

    private static ulong EquipmentGrowth(OperationRecord record)
    {
        if (record.ReceiptFormat != EquipmentService.PaidHistoryFormat) throw Missing("39 paid-history format");
        var fact = Read<EquipmentPaidReceipt>(record.Response);
        var before = Read<Dictionary<ulong, EquipmentInvestment>>(fact.InvestmentBefore);
        var after = Read<Dictionary<ulong, EquipmentInvestment>>(fact.InvestmentAfter);
        return CheckedSum(after.SelectMany(x => x.Value.LateSteps.Skip(before.GetValueOrDefault(x.Key)?.LateSteps.Count ?? 0)).Select(x => x.Currencies.GetValueOrDefault(3u)));
    }

    private static ulong Forbidden(OperationRecord record, SevenDayRebateSpendingRules rules)
    {
        if (record.ReceiptFormat == ForbiddenService.SweepRequestFormat && record.ForbiddenSweepPlan is not null) return 0;
        NeedFormat(record, ForbiddenCatalog.Version);
        var fact = record.ForbiddenReceipt ?? throw Missing("138 receipt");
        var request = ExecuteForbiddenLandActionRequest.Parser.ParseFrom(fact.Request);
        if (request.ActionCase == ExecuteForbiddenLandActionRequest.ActionOneofCase.StartPatrol)
            return CheckedSum(request.StartPatrol.Plan.Select(x => rules.Patrol[x.PatrolType + "/" + x.TimeType]));
        if (request.ActionCase is ExecuteForbiddenLandActionRequest.ActionOneofCase.BuySecret or ExecuteForbiddenLandActionRequest.ActionOneofCase.BuyAttempt or ExecuteForbiddenLandActionRequest.ActionOneofCase.BuyExtremeAttempt or ExecuteForbiddenLandActionRequest.ActionOneofCase.ResolveBox)
            return ForbiddenProtocol.ExpectedBinding(request).QuotedDiamondCost;
        return 0;
    }

    private static ulong Mine(OperationRecord record, SevenDayRebateSpendingRules rules)
    {
        if (record.MineReceipt is not { } fact || record.ReceiptFormat != MineService.ReceiptFormat) throw Missing("142 receipt");
        var request = DLHH.Protocol.Mine.V1.ExecuteMineCommandRequest.Parser.ParseFrom(fact.Request);
        if (request.Mode is not (DLHH.Protocol.Mine.V1.MineMode.Normal or DLHH.Protocol.Mine.V1.MineMode.High))
            throw Missing("142 mine price mode");
        var kind = request.Mode == DLHH.Protocol.Mine.V1.MineMode.Normal ? MineMapKind.Normal : MineMapKind.High;
        if (request.Action == DLHH.Protocol.Mine.V1.MineCommandAction.BuyStore)
        {
            if (request.Quantity == 0 || !rules.MineStore.TryGetValue(kind + "/" + request.DefinitionId, out var cost))
                throw Missing($"142 {kind} mine store offer {request.DefinitionId}");
            return checked(cost * request.Quantity);
        }
        if (request.Action == DLHH.Protocol.Mine.V1.MineCommandAction.BuyAttempts)
        {
            if (request.DefinitionId is not (1 or 2)) throw Missing($"142 mine meter {request.DefinitionId}");
            var meter = kind == MineMapKind.Normal ? request.DefinitionId == 1 ? MineMeterKind.NormalDig : MineMeterKind.NormalBattle : request.DefinitionId == 1 ? MineMeterKind.HighDig : MineMeterKind.HighBattle;
            var context = $"142 {meter} mine attempts";
            var before = 0;
            if (fact.Before.BusinessDay == fact.After.BusinessDay &&
                (!fact.Before.PurchasedToday.TryGetValue(meter, out before) || before < 0))
                throw Missing(context + " predecessor");
            if (!rules.MinePrices.TryGetValue(meter, out var tiers) || tiers.Length == 0)
                throw Missing(context + " price tiers");

            return CheckedSum(QuoteIndices((uint)before, request.Quantity, tiers[^1].Last, context).Select(index =>
            {
                var ordinal = index + 1;
                SevenDayRebateMinePrice? matched = null;
                foreach (var tier in tiers)
                {
                    if (ordinal < tier.First || ordinal > tier.Last) continue;
                    if (matched is not null) throw Missing($"{context} price for ordinal {ordinal}");
                    matched = tier;
                }
                return matched?.Cost ?? throw Missing($"{context} price for ordinal {ordinal}");
            }));
        }
        return 0;
    }

    private static ulong GuildWar(OperationRecord record, SevenDayRebateSpendingRules rules)
    {
        if (record.GuildWarReceipt is not { Command: 172 } fact || record.ReceiptFormat != GuildWarService.Version) throw Missing("172 receipt");
        var request = DLHH.Protocol.Guild.V1.GuildWarTargetRequest.Parser.ParseFrom(fact.Request);
        var before = Read<GuildWarWorldState>(fact.BeforeState);
        var purchased = before.Accounts.GetValueOrDefault(fact.AccountId)?.GetValueOrDefault(fact.BusinessDay)?.Purchased ?? 0;
        return CheckedSum(QuoteIndices(purchased, request.Quantity, rules.GuildWarPrices.Length, "172 guild-war attempts")
            .Select(x => (ulong)rules.GuildWarPrices[x]));
    }

    private static ulong Activity(OperationRecord record, AccountRecord beforeAccount)
    {
        if (record.VoucherCampaignFact is { } f25 && record.ReceiptFormat == VoucherCampaignService.Format)
            return f25.DiamondCost;
        if (record.ReceiptFormat is null && (record.SignInRuleVersion == SignInCatalog.Version || record.LevelGiftRuleVersion == LevelGiftCatalog.Version || record.WeekTargetRuleVersion == WeekTargetService.Version)) return 0;
        NeedFormat(record, SourceMineService.Version, NightMarketService.Version, NightMarketBuffService.Version, NightMarketVoucherService.Version,
            SausageFeastService.Version, LevelGiftService.ExchangeReceiptFormat, LevelGiftService.DiamondReceiptFormat, PremiumRouletteService.Version, PremiumRouletteService.WeekendVersion, PremiumRouletteService.WeekendDiamondVersion, LuckyCarnivalService.Version, MonthCardService.Version, PrivilegeInvestmentService.Version, SignInAdvancedMigration.ClaimFormat);
        var response = ExecuteActivityActionResponse.Parser.ParseFrom(record.Response);
        if (record.LuckyCarnivalHit is { } lucky)
        {
            if (record.ReceiptFormat != LuckyCarnivalService.Version ||
                lucky.SourceSha256 != LuckyCarnivalCatalog.SourceSha256 ||
                lucky.DiamondCost != checked((ulong)lucky.HitSlots.Length * LuckyCarnivalCatalog.DiamondCostPerHit) ||
                lucky.DiamondsBefore != EnterWorldResponse.Parser.ParseFrom(beforeAccount.World).Wallet.Baseline.Currencies.Single(r => r.CurrencyId == 3).Balance)
                throw Missing("179 lucky carnival gross-cost source");
            return lucky.DiamondCost;
        }
        if (record.SourceMineTransaction is { } mine)
        {
            var request = ExecuteActivityActionRequest.Parser.ParseFrom(mine.Request);
            if ((uint)request.ActionKind is 32 or 33 or 34 || (uint)request.ActionKind == 35 && request.Choice == 0) return 0;
            if ((uint)request.ActionKind != 35 || request.Choice != 1) throw Missing("source-mine action/choice");
            var account = Read<AccountRecord>(mine.BeforeAccount);
            var pending = account.SourceMine!.Attempts.Single(x => x.Offer?.Decision == "pending").Offer!;
            return SourceMineCatalog.Shared.DiscountCost(pending.BandId).Quantity;
        }
        if (PremiumRouletteService.IsWeekendDiamondReceipt(record))
        {
            var roulette = record.WeekendDiamondRouletteDraw ?? throw Missing("179 weekend diamond paid fact");
            if (record.ReceiptFormat != PremiumRouletteService.WeekendDiamondVersion || roulette.DiamondCost != PremiumRouletteService.WeekendDiamondCost(roulette.TierId) ||
                roulette.SourceSha256 != PremiumRouletteService.WeekendDiamondSourceSha256 ||
                roulette.DiamondsBefore != EnterWorldResponse.Parser.ParseFrom(beforeAccount.World).Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3).Balance)
                throw Missing("179 weekend diamond gross-cost source");
            return roulette.DiamondCost;
        }
        if (record.SausageFeastClaim is { } meal) return meal.DiamondCost;
        if (record.LevelGiftExchangePurchase is { } gift) return gift.Price;
        if (record.LevelGiftDiamondPurchase is { } diamondGift)
        {
            if (diamondGift.Price != LevelGiftDiamondCatalog.Price || diamondGift.SourceSha256 != LevelGiftDiamondCatalog.SourceSha256 ||
                diamondGift.DiamondsBefore != EnterWorldResponse.Parser.ParseFrom(beforeAccount.World).Wallet.Baseline.Currencies.Single(r => r.CurrencyId == 3).Balance)
                throw Missing("179 level gift diamond gross-cost source");
            return diamondGift.Price;
        }
        if (response.ActionKind != ActivityActionKind.NightMarketBuy) return 0;
        if (record.ReceiptFormat == NightMarketBuffService.Version)
            return checked(NightMarketBuffCatalog.Shared.Goods[(response.TargetType, response.ActionId)].DiamondCost * record.NightMarketBuffTransaction!.Quantity);
        if (record.ReceiptFormat == NightMarketVoucherService.Version)
            return checked(NightMarketVoucherCatalog.Shared.Goods[(response.TargetType, response.ActionId)].DiamondCost * record.NightMarketVoucherTransaction!.Quantity);
        return checked(NightMarketService.PurchaseDiamondCost(response.TargetType, response.ActionId) * record.NightMarketTransaction!.Quantity);
    }

    private static ulong Horse(OperationRecord record)
    {
        if (record.HorseRacingBet is { } bet && record.ReceiptFormat == "HR-local-race-v1") return bet.Amount;
        if (record.ReceiptFormat == HorseRacingPhase2Migration.ChatVersion) return 0;
        if (record.HorseRacingExtra is not { } extra || record.ReceiptFormat != HorseRacingPhase2Migration.ItemsVersion) throw Missing("219 receipt");
        var request = DLHH.Protocol.HorseRacing.V1.ExecuteHorseRacingActionRequest.Parser.ParseFrom(extra.Request);
        var item = HorseRacingPhase2Catalog.Items.Value.Single(x => x.Id == request.ItemId);
        return item.Wallet == 3 ? item.Price : 0;
    }

    private static ulong Growth(OperationRecord record)
    {
        if (record.SoulCoreReceipt is { Command: 224 } core && record.ReceiptFormat == SoulCoreService.ReceiptFormat)
        {
            var request = ExecuteGrowthActionRequest.Parser.ParseFrom(core.Request);
            return (uint)request.Action switch
            {
                5 => request.Quantity == 1 && core.AtMs >= core.Before!.NextFreeAtMs ? 0UL : request.Quantity == 5 ? 888UL : 200UL,
                7 => core.After.Offers.Single(x => x.SourceId == request.DefinitionId && x.Purchased) is { CurrencyId: 3 } offer ? offer.Price : 0,
                8 => core.After.TargetRefreshes switch { 1 => 0UL, >= 2 => 100UL, _ => throw Missing("core target-refresh counter") },
                21 => 5UL,
                (uint)GrowthAction.GodspeedUpgrade => 0UL, // 神佑只消耗魂币及材料，不计钻石消费。
                23 => request.GroupId != 0 ? DivineBlessing.RebirthDiamondCost : 0UL,
                2 or 3 or 4 or 6 or 22 => 0UL,
                _ => throw Missing("unknown core action")
            };
        }
        NeedFormat(record, HeartMethodCatalog.Version, HeartMethodService.CoreContextReceiptFormat);
        var heart = Read<HeartMethodReceipt>(record.Response);
        var action = ExecuteGrowthActionRequest.Parser.ParseFrom(heart.Request);
        if (action.Action == GrowthAction.HeartMethodActivatePrivilege) return action.PrivilegeId == 1 ? 3000uL : 5000;
        if (action.Action is GrowthAction.HeartMethodUpgrade or GrowthAction.HeartMethodWash or GrowthAction.HeartMethodWashPreview or GrowthAction.HeartMethodWashReplace or GrowthAction.HeartMethodWashDiscard or GrowthAction.HeartMethodSwitchAttributes or HeartMethodService.AutoWashAction or HeartMethodService.ResetAction) return 0;
        if (action.Action != GrowthAction.HeartMethodBreakthrough) throw Missing("heart-method action");
        var state = GrowthState.Parser.ParseFrom(heart.Before!.State);
        return HeartMethodCatalog.BreakthroughCost(state.HeartMethods.Single(x => x.HeroInstanceId == action.HeroInstanceId).BreakthroughLevel).Diamonds;
    }

    private static ulong Partner(OperationRecord record)
    {
        if (record.ReceiptFormat is null)
        {
            using var json = JsonDocument.Parse(record.Response);
            var algorithm = json.RootElement.GetProperty("AlgorithmVersion").GetString();
            var response = ExecutePartnerDevelopmentResponse.Parser.ParseFrom(json.RootElement.GetProperty("Response").GetBytesFromBase64());
            if (algorithm is not ("personal-main-cultivation-v1" or "personal-partner-cultivation-v1" or "personal-experience-soul-cultivation-v1") ||
                response.Action is not (PartnerDevelopmentAction.SoulStarUpgrade or PartnerDevelopmentAction.SoulStarUpgradeLevel or PartnerDevelopmentAction.SoulGridUpgrade or PartnerDevelopmentAction.SoulGridWash))
                throw Missing("228 unversioned soul algorithm/action");
            return 0; // SoulDevelopmentService.Spend debits only the three frozen inventory material IDs.
        }
        if (record.ReceiptFormat == TrainingService.Format)
        {
            using var json = JsonDocument.Parse(record.Response);
            var batch = json.RootElement.GetProperty("Batch");
            return batch.ValueKind == JsonValueKind.Null ? 0 : batch.GetProperty("Diamonds").GetUInt64();
        }
        if (record.ReceiptFormat is SoulSpiritService.Format or PartnerDevelopmentService.FengshenResetFormat)
        {
            using var json = JsonDocument.Parse(record.Response);
            var response = ExecutePartnerDevelopmentResponse.Parser.ParseFrom(json.RootElement.GetProperty("Response").GetBytesFromBase64());
            return Sum(response.ResetCosts.Select(x => (x.RewardType, x.Quantity)));
        }
        if (record.ReceiptFormat is PartnerDevelopmentService.RuleVersion or PartnerDevelopmentService.MaterialRuleVersion or PartnerDevelopmentService.RefundRuleVersion or PromotionService.Format) return 0;
        throw Missing("228 format");
    }

    internal static GuildDungeonReceipt? GuildDungeonPurchase(OperationRecord record) =>
        record.ReceiptFormat == GuildDungeonService.Version && record.GuildDungeonReceipt is { Command: 234 } purchase ? purchase : null;

    private static ulong GuildFeature(OperationRecord record)
    {
        if (GuildDungeonPurchase(record) is { } dungeon)
        {
            if (dungeon.DiamondAfter >= dungeon.DiamondBefore) throw Missing("234 positive diamond debit");
            return dungeon.DiamondBefore - dungeon.DiamondAfter;
        }
        if (record.GuildTimedShopReceipt is { Command: 234 } shop && record.ReceiptFormat == GuildTimedShopService.Version)
        {
            var cost = GuildTimedShopCatalog.Shared.Offers[shop.SourceId].Cost;
            return cost.RewardType == 95 ? cost.Quantity : 0;
        }
        if (record.ReceiptFormat is GuildService.EconomyVersion or GuildResearchService.Version or GuildDungeonChapterRewardService.Version or GuildDungeonTreasureService.Version or GuildDungeonResetService.Version) return 0;
        throw Missing("234 format");
    }

    private static ulong Feature(OperationRecord record, SevenDayRebateSpendingRules rules)
    {
        if (WonderlandCheckpointService.IsExplorationReceipt(record))
        {
            var fact = record.WonderlandCheckpointTransaction ?? throw Missing("259 exact EXP-local-v1 source");
            var request = Dlhh.FeatureView.V1.ExecuteFeatureActionRequest.Parser.ParseFrom(fact.Request);
            WonderlandCheckpointService.ValidateOperation(record,
                $"{fact.AccountId}/259/{Convert.ToHexString(request.OperationId.Span)}", 259);
            // These five validated EXP actions pay only item40002 or wallets1095..1097, never diamonds.
            return 0;
        }
        if (WonderlandCheckpointService.IsReceipt(record))
        {
            var fact = record.WonderlandCheckpointTransaction ?? throw Missing("259 Wonderland source");
            var request = Dlhh.FeatureView.V1.ExecuteFeatureActionRequest.Parser.ParseFrom(fact.Request);
            WonderlandCheckpointService.ValidateOperation(record,
                $"{fact.AccountId}/259/{Convert.ToHexString(request.OperationId.Span)}", 259);
            return 0;
        }
        if (ArenaService.IsPeakRoadReceipt(record) && record.PeakRoadReceipt is { } peak)
        {
            NeedFormat(record, "peak-road-receipt-v1");
            return peak.Purchase?.Price ?? 0;
        }
        if (record.ReceiptFormat == ZeroPurchaseService.Version)
        {
            if (record.ZeroPurchaseTransaction is null) throw Missing("259 principal source");
            return 0;
        }
        if (record.ReceiptFormat == SixBoxDependencyCatalog.Version)
            return Sum(Read<SixBoxDependencyReceipt>(record.Response).Costs.Select(x => (x.RewardType, x.Quantity)));
        if (record.ReceiptFormat == WorldBossService.ReceiptFormat)
        {
            var fact = Read<WorldBossOperationReceipt>(record.Response);
            var request = Dlhh.FeatureView.V1.ExecuteFeatureActionRequest.Parser.ParseFrom(fact.Request);
            if (request.Action != "buy-world-times") return 0;
            using var payload = JsonDocument.Parse(request.PayloadJson.ToByteArray());
            if (!fact.Before.Participants.TryGetValue(fact.AccountId, out var participant) ||
                !payload.RootElement.TryGetProperty("count", out var value) || !value.TryGetUInt32(out var count))
                throw Missing("259 world-boss attempts predecessor or count");
            return CheckedSum(QuoteIndices(participant.BoughtTimes, count, rules.WorldBossPrices.Length, "259 world-boss attempts")
                .Select(x => rules.WorldBossPrices[x]));
        }
        if (record.ReceiptFormat == LuckyDrawService.Version)
        {
            if (record.LuckyDrawTransaction is null) throw Missing("259 LuckyDraw item-draw source");
            return 0;
        }
        if (record.ReceiptFormat == CrossServerHegemonyCatalog.Version)
        {
            var hegTx = record.HegemonyHomeAction ?? throw Missing("259 CrossServerHegemony source");
            return hegTx.DiamondSpent;
        }
        if (record.ReceiptFormat == DivineWingService.Version) return DivineWingService.GemConvertGrossDiamondCost(record);
        if (record.ReceiptFormat == SoulWeaponService.CastUpgradeVersion) return SoulWeaponService.CastUpgradeDiamondCost;
        if (record.ReceiptFormat == SoulWeaponService.SyncMirrorVersion) return 0;
        if (record.ReceiptFormat is DressService.StrengthenAllFormat or BeastCatalog.Version or BeastService.CoreContextReceiptFormat or SourceSalesService.Version or TitleAcquisitionService.ReceiptFormat or PartnerStarService.Version or PartnerStarRetirement.Version or FunAnswerRules.Version or CrossFieldFightService.Version or MedalShopService.ReceiptFormat or HeroAwakeningService.ResetVersion or SoulSpiritService.BatchFormat or TianMaRacingRules.BetVersion or TianMaRacingRules.ItemsVersion or TianMaRacingRules.ChatVersion) return 0;
        throw Missing("259 feature format");
    }

    private static byte[] DungeonBytes(OperationRecord record)
    {
        using var json = JsonDocument.Parse(record.Response);
        return json.RootElement.GetProperty("Response").GetBytesFromBase64();
    }
    private static bool KnownNonSpendingFormat(ushort command, string? format) => format is null || (command, format) switch
    {
        (155, SevenDayRebateCatalog.Version) => true,
        (VoucherRedemptionService.Command, VoucherRedemptionService.Version or VoucherRedemptionService.GiftVersion) => true,
        (201 or 223 or 261, SoulCoreService.ReceiptFormat or SoulCoreService.BattleReceiptFormat) => true,
        (33, SeaTrialTeamService.Version) => true,
        (72, TitleService.ReceiptFormat or TitleService.LegacyReceiptFormat) => true,
        (266, TitleService.BadgeReceiptFormat) => true,
        (133, ChatService.Version or ChatService.GuildVersion or ChatService.TeamVersion) => true,
        (19 or 20 or 23 or 24 or 25 or 26 or 27 or 28 or 29 or 30, GuildService.Version) => true,
        (171 or 173 or 174 or 175 or 176 or 177 or 178, GuildWarService.Version) => true,
        (167, GuildBossService.Version) => true,
        (168, GuildBossRewardService.Version) => true,
        (235, GuildDungeonService.Version) => true,
        (61 or 62 or 71, ArenaCatalog.Version or ArenaService.CoreContextReceiptFormat) => true,
        (64, ArenaService.RulerReceiptFormat) => true,
        (208 or 210, ArenaService.GodKingReceiptFormat) => true,
        (213 or 232, PeakArenaCatalog.Version) => true,
        (37 or 120, EquipmentService.PaidHistoryFormat) => true,
        (41 or 42 or 43 or 44 or 46, SoulBoneCatalog.Version) => true,
        (48 or 49 or 50, SoulBoneRobCatalog.Version or SoulBoneRobService.CoreContextReceiptFormat or SoulBoneRobService.PvpReceiptFormat) => true,
        (74 or 75 or 76 or 77 or 81, HiddenWeaponSourceCatalog.Version or HiddenWeaponService.HeartContextReceiptFormat or HiddenWeaponService.CoreContextReceiptFormat) => true,
        (82 or 83 or 85, SoulToolService.Version or SoulToolService.HeartContextReceiptFormat or SoulToolService.CoreContextReceiptFormat) => true,
        (86 or 87 or 88 or 89 or 90 or 91 or 93, DivineWingService.Version) => true,
        (97 or 98 or 99 or 100 or 101 or 102 or 104 or 105 or 106 or 109, SoulWeaponService.Version) => true,
        (107, SourceSalesService.Version) => true,
        (15, DivinitySourceCatalog.Version or DivinityService.CoreContextReceiptFormat) => true,
        (223, HeartMethodCatalog.Version or HeartMethodService.CoreContextReceiptFormat) => true,
        (73, PartnerDevelopmentService.RuleVersion or PartnerDevelopmentService.MaterialRuleVersion) => true,
        (53 or 152, MonthCardService.Version) => true,
        (MonthCardService.PurchaseCommand, MonthCardService.PurchaseVersion) => true,
        (VoucherCommerceService.Command, VoucherCommerceService.Version) => true,
        (53, TemporaryVipService.ReceiptFormat) => true,
        (53, LuckyDrawService.BoxUseReceiptFormat) => true,
        (53, FestivalPlayerSendService.Version) => true,
        (53, FestivalPlayerSendService.CandyUseReceiptFormat) => true,
        (123 or 157, ZeroPurchaseService.ClaimFormat or DragonLegendWeekMailService.Version or GroupDupWeekMailService.Version) => true,
        (125 or 126 or 127 or 129 or 130, FriendEnergyMigration.Version or ForbiddenFriendService.Version) => true,
        (139, ForbiddenCatalog.Version) => true,
        (54 or 55 or 56, RemainingInventoryCatalog.ReceiptFormat) => true,
        (237, SignInAdvancedMigration.QualifierFormat) => true,
        (197, DragonTreasureWireSchema.RankVersion) => true,
        (246 or 247, OpeningFundService.Version) => true,
        (257, ClaimCenterService.Version or ClaimCenterService.FieldFightVersion or ClaimCenterService.VoucherClaimVersion) => true,
        (251, RecruitU06Catalog.Version) => true,
        (33 or 67 or 237, SeaTrialCatalog.Version or SeaTrialService.CoreContextReceiptFormat) => true,
        (33, DailyDungeonCatalog.Version) => true,
        (33, DungeonService.CoreContextReceiptFormat) => true,
        _ => false
    };
    private static T Read<T>(byte[] bytes) => JsonSerializer.Deserialize<T>(bytes) ?? throw Missing(typeof(T).Name);
    private static ulong Sum(IEnumerable<(uint Type, ulong Quantity)> costs) => CheckedSum(costs.Where(x => x.Type == 95).Select(x => x.Quantity));
    private static ulong CheckedSum(IEnumerable<ulong> values) => values.Aggregate(0UL, (sum, value) => checked(sum + value));
    private static string RuleHash(SevenDayRebateSpendingRules rules) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(rules with { SourceSha256 = "" })));
    private static void NeedFormat(OperationRecord record, params string[] formats)
    {
        if (record.ReceiptFormat is null || !formats.Contains(record.ReceiptFormat, StringComparer.Ordinal)) throw Missing("receipt format " + record.ReceiptFormat);
    }
    private static IEnumerable<int> QuoteIndices(uint first, uint count, int size, string context)
    {
        if (size <= 0 || count == 0 || first >= (uint)size || count > (uint)size - first)
            throw Missing($"{context} frozen quote range ({first}+{count}, prices={size})");
        return Enumerable.Range((int)first, (int)count);
    }

    private static InvalidDataException Missing(string context) => new("Seven-day exact gross-cost evidence is absent or ambiguous: " + context);
}
