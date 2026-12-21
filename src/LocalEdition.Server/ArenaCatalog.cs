using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Shop.V1;

namespace LocalEdition.Server;

public sealed record ArenaCardBranch(uint SourceItemIndex, int Weight, uint RewardType, uint DefinitionId, ulong Quantity);
public sealed record ArenaCardPool(uint SourcePoolId, uint MinimumLevel, int WeightTotal, uint[] InactiveEmptyPlaceholders, ArenaCardBranch[] Branches);
public sealed record ArenaShopProduct(uint ProductId, uint OfferId, uint Tab, uint SortWeight, uint MinimumPlayerLevel,
    uint Condition, uint DailyLimit, uint TotalLimit, ArenaReward Reward, ArenaReward[] Costs);
public sealed class ArenaCatalog
{
    public const string Version = "personal-arena-source-v1";
    public const string ManifestSha256 = "0B5BC9F6B22F50E2D5291BA053AE59F981010D35375856999F036F2D47387897";
    private readonly Dictionary<uint, uint[]> _teams;
    private readonly Dictionary<uint, JsonElement> _monsters;
    private readonly Dictionary<uint, BattleSkillDefinition> _skills;
    private readonly (string First, string Last)[] _names;
    private readonly Dictionary<uint, uint> _fusion;
    private readonly Dictionary<uint, (string Name, uint Face, uint Up, uint Color, uint[] Breakthrough, uint Occupation)> _portraits;
    public IReadOnlyDictionary<uint, ArenaShopProduct> Products
    {
        get;
    }
    public IReadOnlyList<ArenaCardPool> CardPools
    {
        get;
    }
    public IReadOnlyList<ArenaRankReward> RankRewards
    {
        get;
    }
    public ArenaCatalog(string catalogRoot)
    {
        var root = Path.Combine(catalogRoot, "arena-v1");
        using var manifest = JsonDocument.Parse(Read(root, "manifest.json", ManifestSha256));
        var outputs = manifest.RootElement.GetProperty("outputs");
        using var doc = JsonDocument.Parse(Read(root, "ArenaRules.json", outputs.GetProperty("ArenaRules.json").GetString()!));
        _ = Read(root, "source-audit.json", outputs.GetProperty("source-audit.json").GetString()!);
        var rules = doc.RootElement;
        if (rules.GetProperty("schemaVersion").GetInt32() != 1 || rules.GetProperty("ruleVersion").GetString() != Version)
            throw new InvalidDataException("Arena source schema/version is not the frozen approved complete source.");
        _teams = rules.GetProperty("teams").EnumerateArray().ToDictionary(row => U(row, "teamId"), row => row.GetProperty("slots").EnumerateArray().Select(v => v.GetUInt32()).ToArray());
        _monsters = rules.GetProperty("monsters").EnumerateArray().ToDictionary(row => U(row, "monsterId"), row => row.GetProperty("rawFields").Clone());
        _fusion = rules.GetProperty("monsters").EnumerateArray().ToDictionary(row => U(row, "monsterId"), row => U(row, "fusionIdentityId"));
        _skills = rules.GetProperty("skills").EnumerateArray().ToDictionary(row => U(row, "skillId"), row =>
            PartnerBattleCatalog.CompileSource(U(row, "skillId"), U(row, "tier"), row.GetProperty("sourceDescription").GetString()!, "arena-source-grow0-or1") with
            {
                RuleVersion = Version
            });
        _names = rules.GetProperty("names").EnumerateArray().Select(row => (row.GetProperty("robot_firstname").GetString()!, row.GetProperty("robot_othername").GetString()!)).ToArray();
        Products = rules.GetProperty("shops").EnumerateArray().Select(row => new ArenaShopProduct(U(row, "productId"), U(row, "offerId"), U(row, "tab"), U(row, "sortWeight"), U(row, "minimumPlayerLevel"), U(row, "condition"), U(row, "dailyLimit"), U(row, "totalLimit"), Reward(row.GetProperty("reward")), row.GetProperty("costs").EnumerateArray().Select(Reward).ToArray())).ToDictionary(row => row.ProductId);
        CardPools = rules.GetProperty("cardPools").EnumerateArray().Select(row => new ArenaCardPool(U(row, "sourcePoolId"), U(row, "minimumLevel"), row.GetProperty("weightTotal").GetInt32(), row.GetProperty("inactiveEmptyPlaceholders").EnumerateArray().Select(v => v.GetUInt32()).ToArray(), row.GetProperty("branches").EnumerateArray().Select(v => new ArenaCardBranch(U(v, "sourceItemIndex"), v.GetProperty("weight").GetInt32(), U(v, "rewardType"), U(v, "definitionId"), v.GetProperty("quantity").GetUInt64())).ToArray())).ToArray();
        RankRewards = rules.GetProperty("rankRewards").EnumerateArray().Select(row => new ArenaRankReward { StartRank = U(row, "from"), EndRank = U(row, "to"), Rewards = { row.GetProperty("rewards").EnumerateArray().Select(Reward) } }).ToArray();
        if (_teams.Count != 2 || _monsters.Count != 4 || _skills.Count != 9 || _names.Length != 418 || Products.Count != 39 || RankRewards.Count != 8 ||
            !CardPools.Select(row => (row.MinimumLevel, row.Branches.Length, row.WeightTotal)).SequenceEqual(new[] { (10u, 218, 10008), (30u, 238, 9975), (50u, 239, 10045), (80u, 239, 10017) }) ||
            CardPools.Sum(row => row.InactiveEmptyPlaceholders.Length) != 22 || CardPools.Any(row => row.Branches.Sum(v => v.Weight) != row.WeightTotal))
            throw new InvalidDataException("Arena source requires exactly2teams/4monsters/9skills/39shops/8ranks/934cardbranches and22empty slots.");
        var rewards = new AcquisitionRewards(catalogRoot);
        rewards.Validate(Products.Values.Select(row => Summary(row.Reward)).Concat(RankRewards.SelectMany(row => row.Rewards).Select(Summary))
            .Concat(CardPools.SelectMany(row => row.Branches).Select(row => new ResourceRewardSummary { RewardType = row.RewardType, DefinitionId = row.DefinitionId, Quantity = row.Quantity == 0 ? 500 : row.Quantity })));
        using var formation = JsonDocument.Parse(Read(catalogRoot, "formation-catalog.json", "5AB72898C14C304E0234AE624A5DB244CB2F3A272E48B31FDE17CE3001DDB1BD"));
        _portraits = formation.RootElement.GetProperty("partners").EnumerateArray().ToDictionary(r => U(r, "definitionId"), r => (r.GetProperty("name").GetString()!, U(r, "faceId"), U(r, "upFaceId"), U(r, "color"), r.GetProperty("breakthroughFaces").EnumerateArray().Select(x => x.GetUInt32()).ToArray(), U(r, "occupation")));
        foreach (var (rainbowId, name) in new[] { (DivinitySourceCatalog.MaleRainbowDefinitionId, "主将男(彩)"), (DivinitySourceCatalog.FemaleRainbowDefinitionId, "主将女(彩)") })
        {
            var fallback = _portraits[DivinitySourceCatalog.GrowthFallbackDefinition(rainbowId)];
            _portraits.Add(rainbowId, (name, fallback.Face, fallback.Up, DivinitySourceCatalog.RainbowProtagonistQuality, fallback.Breakthrough, fallback.Occupation));
        }
    }
    public ArenaCardPool Pool(uint level) => CardPools.Last(row => row.MinimumLevel <= level);
    public static uint NpcLevel(ulong identity)
    {
        if (identity is < 1 or > 5000)
            throw new InvalidDataException("Arena NPC identity must be an actual one of the5000 persistent source seats.");
        return checked(10u + (uint)((5000 - identity) * 90 / 4999));
    }
    public string NpcName(ulong identity)
    {
        _ = NpcLevel(identity);
        var first = _names[(int)((identity - 1) % 418)].First;
        var last = _names[(int)(((identity - 1) / 418) % 418)].Last;
        return $"机器人·{first}{last}#{identity}";
    }
    public (string Name, uint Icon, uint Occupation) MonsterAppearance(uint id)
    {
        var r = _monsters[id];
        return (r.GetProperty("name").GetString()!, U(r, "iconid"), U(r, "occupation"));
    }
    public (string Name, uint Icon, uint Occupation) HeroAppearance(HeroSummary hero)
    {
        var source = _portraits[hero.HeroDefinitionId];
        // Exact original FormationPartnerDefinition.ResolveFaceId, including its source face-array length rule.
        var face = hero.GoldAdvanced ? SoulSpiritCatalog.Shared.Partners[hero.HeroDefinitionId].Face : source.Color == 5 && hero.AscensionLevel >= 12 && source.Up > 0 ? source.Up :
            hero.BreakthroughLevel == 0 || source.Breakthrough.Length == 0 ? source.Face : source.Breakthrough[Math.Min(checked((int)hero.BreakthroughLevel), source.Breakthrough.Length) - 1];
        return (source.Name, face, source.Occupation);
    }
    public IReadOnlyList<BattleCombatant> NpcActors(ulong identity)
    {
        var level = NpcLevel(identity);
        var slots = _teams[identity % 2 == 1 ? 100001u : 100002u];
        return slots.Select((id, i) => (id, position: (uint)i + 7)).Where(pair => pair.id != 0).Select(pair =>
        {
            var r = _monsters[pair.id];
            var ids = r.GetProperty("skilllist").EnumerateObject().Select(p => p.Value.GetUInt32()).ToArray();
            var occupation = U(r, "occupation");
            var physical = occupation is 1 or 3;
            var hero = new HeroSummary
            {
                HeroInstanceId = pair.position,
                HeroDefinitionId = pair.id,
                Level = level,
                DestinyLevel = 1,
                Health = checked(r.GetProperty("maxhp").GetUInt64() * level),
                Attack = checked(r.GetProperty("atk").GetUInt64() * level),
                PhysicalDefense = checked(r.GetProperty("def").GetUInt64() * level),
                MagicDefense = checked(r.GetProperty("mdef").GetUInt64() * level),
                AdvancedAttributesConfirmed = true
            };
            hero.AwakeningItemIds.Add(new uint[4]);
            hero.CombatPower = HeroCombatPower.Calculate(hero);
            var combined = ids.Length == 3 ? _skills[ids[2]] : null;
            var skills = new BattlePartnerSkillSet(pair.id, U(r, "faction"), physical, ids.Length == 3 ? new[] { 21131u } : [], _skills[ids[0]], _skills[ids[1]], combined);
            return new BattleCombatant(hero, pair.position, U(r, "faction"), U(r, "modelID"), U(r, "color"), physical, skills, 1, 0, new(1000, 4, 2), 0, _fusion[pair.id])
            {
                SuperCombinedActivation = BattleSuperCombinedActivation.NotApplicable
            };
        }).ToArray();
    }
    public IEnumerable<ShopRuntimeOffer> RuntimeOffers() => Products.Values.Select(row => new ShopRuntimeOffer
    {
        OfferId = row.OfferId,
        Enabled = true,
        ShopKey = "arena",
        OriginalShopType = 1,
        Tab = row.Tab,
        SortWeight = row.SortWeight,
        MinimumPlayerLevel = row.MinimumPlayerLevel,
        Condition = row.Condition,
        DailyLimit = row.DailyLimit,
        TotalLimit = row.TotalLimit,
        Reward = new() { RewardType = row.Reward.RewardType, DefinitionId = row.Reward.DefinitionId, Quantity = row.Reward.Quantity },
        Costs = { row.Costs.Select(c => new ShopCostDefinition { RewardType = c.RewardType, DefinitionId = c.DefinitionId, Quantity = c.Quantity }) }
    });
    public static ResourceRewardSummary Summary(ArenaReward row) => new() { RewardType = row.RewardType, DefinitionId = row.DefinitionId, Quantity = row.Quantity };
    public static ArenaReward Reward(JsonElement row) => new() { RewardType = U(row, "rewardType"), DefinitionId = U(row, "definitionId"), Quantity = row.GetProperty("quantity").GetUInt64() };
    private static uint U(JsonElement value, string name) => value.GetProperty(name).GetUInt32();
    private static byte[] Read(string root, string name, string sha)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root, name));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(sha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Arena source SHA mismatch: {name}");
        return bytes;
    }
}
