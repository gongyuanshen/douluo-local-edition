using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;

namespace LocalEdition.Server;

public sealed record PromotionBonuses(IReadOnlyDictionary<string, decimal> Attributes,
    decimal StrengthenMasterBonus, decimal RefineMasterBonus, decimal DomainAuraBonus, decimal HiddenWeaponGuardBonus = 0);
public sealed record PromotionDependency(uint Position, uint Level);
public sealed record PromotionLevel(uint Level, uint ItemId, ulong Quantity, IReadOnlyDictionary<string, decimal> Attributes);
public sealed record PromotionNode(uint Position, uint MaximumLevel, uint TitleId,
    IReadOnlyList<PromotionDependency> Prerequisites, IReadOnlyList<PromotionDependency> Mutex,
    IReadOnlyDictionary<uint, PromotionLevel> Levels);

public sealed class PromotionCatalog
{
    public const string Version = "personal-promotion-v1";
    public const string SourceSha256 = "07AA8F8EFD7B94337315EDA93D4C2EC16356ADBADC35BA88913C19D199EAB430";
    private readonly Dictionary<uint, (uint Profile, uint Color, bool Starter)> _partners;
    private readonly Dictionary<uint, Dictionary<uint, PromotionNode>> _profiles;
    public static bool SupportedPosition(uint position) => position is >= 1 and <= 22;
    public uint MinimumPartnerLevel { get; }
    public uint MinimumOrdinaryColor { get; }

    // HeroGrowth has already verified the exact Huanghun source hash.
    public PromotionCatalog(JsonElement development)
    {
        var policy = development.GetProperty("partnerEvolutionPolicy").GetProperty("promotion");
        MinimumPartnerLevel = policy.GetProperty("minimumPartnerLevel").GetUInt32();
        MinimumOrdinaryColor = policy.GetProperty("nonMainMinimumColor").GetUInt32();
        if (!policy.GetProperty("mainPartnerAllowed").GetBoolean() || policy.GetProperty("resetUnboundDiamondCost").GetUInt64() != 0 ||
            policy.GetProperty("resetRefundMode").GetString() != "actual_promotion_investment_v1")
            throw new InvalidDataException("Promotion source policy differs from the approved entry and actual-investment reset contract.");
        _partners = development.GetProperty("partners").EnumerateArray().ToDictionary(row => row.GetProperty("definitionId").GetUInt32(),
            row => (row.GetProperty("promotionProfileId").GetUInt32(), row.GetProperty("color").GetUInt32(), row.GetProperty("isStarter").GetBoolean()));
        foreach (var rainbowId in new[] { DivinitySourceCatalog.MaleRainbowDefinitionId, DivinitySourceCatalog.FemaleRainbowDefinitionId })
        {
            var fallback = _partners[DivinitySourceCatalog.GrowthFallbackDefinition(rainbowId)];
            _partners.Add(rainbowId, (fallback.Profile, DivinitySourceCatalog.RainbowProtagonistQuality, fallback.Starter));
        }
        _profiles = development.GetProperty("promotionProfiles").EnumerateArray().ToDictionary(row => row.GetProperty("profileId").GetUInt32(),
            profile => profile.GetProperty("nodes").EnumerateArray().ToDictionary(row => row.GetProperty("position").GetUInt32(), row =>
            {
                var position = row.GetProperty("position").GetUInt32();
                PromotionDependency[] Dependencies(string name) => row.GetProperty(name).EnumerateArray()
                    .Select(value => new PromotionDependency(value.GetProperty("position").GetUInt32(), value.GetProperty("level").GetUInt32())).ToArray();
                var levels = row.GetProperty("levels").EnumerateArray().ToDictionary(value => value.GetProperty("level").GetUInt32(), value =>
                {
                    var cost = value.GetProperty("costs").EnumerateArray().Single();
                    if (cost.GetProperty("rewardType").GetUInt32() != 4 || cost.GetProperty("definitionId").GetUInt32() is not (40446 or 40447))
                        throw new InvalidDataException("Promotion source contains an unsupported cost type.");
                    var attributes = value.GetProperty("attributes").EnumerateArray().ToDictionary(a => a.GetProperty("name").GetString()!, a => a.GetProperty("value").GetDecimal());
                    // Explicit approved correction to the shared profile: the native page describes hit at all five levels.
                    if (profile.GetProperty("profileId").GetUInt32() == 10001 && position == 8)
                    {
                        var hit = attributes["crichance"]; attributes.Remove("crichance"); attributes.Add("hit", hit);
                    }
                    return new PromotionLevel(value.GetProperty("level").GetUInt32(), cost.GetProperty("definitionId").GetUInt32(),
                        cost.GetProperty("quantity").GetUInt64(), attributes);
                });
                return new PromotionNode(position, row.GetProperty("maximumLevel").GetUInt32(), row.GetProperty("titleId").GetUInt32(),
                    Dependencies("prerequisites"), Dependencies("mutex"), levels);
            }));
    }

    public uint ProfileId(uint definitionId) => _partners[definitionId].Profile;
    public PromotionNode Node(uint definitionId, uint position) => _profiles[ProfileId(definitionId)][position];
    public bool Eligible(HeroSummary hero, uint playerLevel) => _partners.TryGetValue(hero.HeroDefinitionId, out var source) &&
        playerLevel >= MinimumPartnerLevel && hero.Level >= MinimumPartnerLevel && source.Profile != 0 &&
        (source.Starter || source.Color >= MinimumOrdinaryColor);

    public void Validate(HeroSummary hero, uint playerLevel)
    {
        if (hero.Promotions.Count == 0) return;
        if (!Eligible(hero, playerLevel) || hero.Promotions.Select(row => row.Position).Distinct().Count() != hero.Promotions.Count ||
            hero.Promotions.Any(row => !SupportedPosition(row.Position) || row.Level == 0 || row.Level > Node(hero.HeroDefinitionId, row.Position).MaximumLevel))
            throw new InvalidDataException($"Hero {hero.HeroInstanceId} has ineligible, repeated, unsupported or out-of-range promotion nodes.");
        var reached = new Dictionary<uint, uint>();
        foreach (var state in hero.Promotions.OrderBy(row => row.Position))
        {
            if (!CanStart(Node(hero.HeroDefinitionId, state.Position), reached))
                throw new InvalidDataException($"Hero {hero.HeroInstanceId} promotion {state.Position} violates source prerequisites or directional mutex.");
            reached.Add(state.Position, state.Level);
        }
    }

    public PromotionLevel Upgrade(HeroSummary hero, uint playerLevel, uint position)
    {
        if (!SupportedPosition(position))
            throw new CommandRejectedException(position is >= 1 and <= 22 ? ResultCode.UnsupportedCommand : ResultCode.BadPayload,
                "晋升节点位置无效。");
        if (!Eligible(hero, playerLevel))
            throw new CommandRejectedException(ResultCode.UnsupportedCommand, "晋升需要玩家及伙伴100级，普通伙伴原生橙色以上且有已发布方案。");
        var node = Node(hero.HeroDefinitionId, position);
        var reached = hero.Promotions.ToDictionary(row => row.Position, row => row.Level);
        var current = reached.GetValueOrDefault(position);
        if (current == node.MaximumLevel || current == 0 && !CanStart(node, reached))
            throw new CommandRejectedException(ResultCode.BadPayload, "晋升节点已满级、前置未达成或源配置互斥节点已激活。");
        return node.Levels[current + 1];
    }

    private static bool CanStart(PromotionNode node, IReadOnlyDictionary<uint, uint> reached) => node.Position == 1 ||
        node.Prerequisites.Any(row => reached.GetValueOrDefault(row.Position) >= row.Level) &&
        !node.Mutex.Any(row => reached.GetValueOrDefault(row.Position) >= row.Level);

    public PromotionBonuses GetAttributes(HeroSummary hero)
    {
        var attributes = new Dictionary<string, decimal>();
        foreach (var node in hero.Promotions)
            foreach (var value in Node(hero.HeroDefinitionId, node.Position).Levels[node.Level].Attributes)
                attributes[value.Key] = attributes.GetValueOrDefault(value.Key) + value.Value;
        var strengthen = attributes.GetValueOrDefault("eqgmaddper"); attributes.Remove("eqgmaddper");
        var refine = attributes.GetValueOrDefault("eqjladdper"); attributes.Remove("eqjladdper");
        var domain = attributes.GetValueOrDefault("lyghaddper"); attributes.Remove("lyghaddper");
        var guard = attributes.GetValueOrDefault("aqaddper"); attributes.Remove("aqaddper");
        return new PromotionBonuses(attributes, strengthen, refine, domain, guard);
    }
}
