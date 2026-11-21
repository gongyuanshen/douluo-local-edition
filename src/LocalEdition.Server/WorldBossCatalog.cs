using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed record WorldBossProgressReward(uint DefinitionId, ulong Condition, IReadOnlyList<ResourceRewardSummary> Rewards);
public sealed record WorldBossRankReward(uint StartRank, uint EndRank, IReadOnlyList<ResourceRewardSummary> HonorRewards,
    IReadOnlyList<ResourceRewardSummary> DamageRewards);

public sealed class WorldBossCatalog
{
    public const string Version = "local-world-boss-v1";
    public const string ManifestSha256 = "85011B398056DA8F23DB3BF6F14E1367E742AB569B0B9AC5CF6E479C0DB55185";
    public IReadOnlyList<WorldBossProgressReward> HonorRewards { get; }
    public IReadOnlyList<WorldBossProgressReward> KillRewards { get; }
    public IReadOnlyList<WorldBossRankReward> RankRewards { get; }
    public IReadOnlyDictionary<uint,uint> GuildRankRewards { get; }
    public IReadOnlyList<ResourceRewardSummary> LastHitMaterials { get; }
    public JsonElement Rules { get; }
    private readonly Dictionary<uint, uint> _maximumBuyTimes;
    private readonly Dictionary<(uint Type, uint Id), ResourceRewardSummary> _rewardMappings;
    private readonly (uint Through, ulong Price)[] _prices;
    private readonly JsonElement _monster;
    private readonly JsonElement _enemy;

    public WorldBossCatalog(string catalogRoot)
    {
        var root = Path.Combine(catalogRoot, "world-boss-v1");
        using var manifest = JsonDocument.Parse(Read(root, "manifest.json", ManifestSha256));
        var outputs = manifest.RootElement.GetProperty("outputs");
        using var sourceDocument = JsonDocument.Parse(Read(root, "SourceRules.json", outputs.GetProperty("SourceRules.json").GetString()!));
        using var policy = JsonDocument.Parse(Read(root, "ExecutionPolicy.json", outputs.GetProperty("ExecutionPolicy.json").GetString()!));
        var source = sourceDocument.RootElement;
        Rules = policy.RootElement.Clone();
        if (Rules.GetProperty("version").GetString() != Version || source.GetProperty("ruleVersion").GetString() != Version ||
            !manifest.RootElement.GetProperty("reusedBeastManifestSha256").GetString()!.Equals(BeastCatalog.ManifestSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("World-Boss source and approved local-rule identities differ.");
        _enemy = Rules.GetProperty("enemy").Clone();
        _monster = source.GetProperty("reusedMonster").GetProperty("fields").Clone();
        _maximumBuyTimes = Rows(source, "vipTimes").ToDictionary(row => U(row, "defineid"), row => U(row, "mboss"));
        _prices = Rules.GetProperty("buyPrices").EnumerateArray().Select(row => (U(row, "through"), row.GetProperty("price").GetUInt64())).ToArray();
        var mappings = source.GetProperty("rewardMappings").EnumerateArray().ToArray();
        _rewardMappings = mappings.ToDictionary(row => (U(row, "sourceRewardType"), U(row, "sourceDefinitionId")),
            row => new ResourceRewardSummary { RewardType = U(row, "nativeRewardType"), DefinitionId = U(row, "nativeDefinitionId"), Quantity = 1 });
        HonorRewards = Rows(source, "progressRewards").Select(row => new WorldBossProgressReward(U(row, "defineid"),
            row.GetProperty("ryneed").GetUInt64(), [Reward(row.GetProperty("rygive"))])).OrderBy(row => row.DefinitionId).ToArray();
        KillRewards = Rows(source, "progressRewards").Where(row => U(row, "jsneed") > 0).Select(row => new WorldBossProgressReward(U(row, "defineid"),
            row.GetProperty("jsneed").GetUInt64(), [Reward(row.GetProperty("jsgive"))])).OrderBy(row => row.DefinitionId).ToArray();
        RankRewards = Rows(source, "rankRewards").Select(row => new WorldBossRankReward(U(row, "defineid"), U(row, "defineid"),
            Rewards(row.GetProperty("rygives")), Rewards(row.GetProperty("shgives")))).OrderBy(row => row.StartRank).ToArray();
        GuildRankRewards=Rows(source,"rankRewards").Where(row=>U(row,"defineid")<=3).ToDictionary(row=>U(row,"defineid"),row=>
        {
            var raw=row.GetProperty("facgives").EnumerateObject().Single().Value;
            var reward=new ResourceRewardSummary {RewardType=checked((uint)Unsigned(raw.GetProperty("1"))),DefinitionId=checked((uint)Unsigned(raw.GetProperty("2"))),Quantity=Unsigned(raw.GetProperty("3"))};
            if(reward.RewardType!=4 || reward.DefinitionId!=40150+U(row,"defineid") || reward.Quantity!=1)throw new InvalidDataException("World Boss source guild rank must retain its exact three boxes.");
            return reward.DefinitionId;
        });
        LastHitMaterials = Rules.GetProperty("lastHitSourceItemIds").EnumerateArray().Select(id => MappedReward(4, id.GetUInt32(), 1)).ToArray();
        if (HonorRewards.Count != 36 || KillRewards.Count != 16 || RankRewards.Count != 20 || _maximumBuyTimes.Count != 21 ||
            _prices.Length != 8 || LastHitMaterials.Count != 4 || U(_enemy, "formationId") != 9000001 || U(_enemy, "position") != 7 ||
            U(_enemy, "definitionId") != 90001 || U(_monster, "defineid") != 90001 || U(_monster, "modelID") != 22031 ||
            U(_monster, "occupation") != 0 || U(_monster, "maxanger") != 1000 || _monster.GetProperty("skills").GetString() != "6506-6501-6601-6603-9306")
            throw new InvalidDataException("World-Boss source rewards, purchase limits or explicitly reused enemy template are incomplete.");
        var items = new InventoryCatalog(catalogRoot).Items.Definitions;
        foreach (var mapping in mappings.Where(row => U(row, "nativeRewardType") == 4))
            if (items.Single(row => row.DefinitionId == U(mapping, "nativeDefinitionId")).Name != mapping.GetProperty("nativeName").GetString())
                throw new InvalidDataException("World-Boss native material identity differs from its explicit source mapping.");
        var acquisition = new AcquisitionRewards(catalogRoot);
        acquisition.Validate(HonorRewards.SelectMany(row => row.Rewards).Concat(KillRewards.SelectMany(row => row.Rewards))
            .Concat(RankRewards.SelectMany(row => row.HonorRewards.Concat(row.DamageRewards))).Concat(LastHitMaterials)
            .Concat(GuildRankRewards.Values.Select(id=>new ResourceRewardSummary {RewardType=4,DefinitionId=id,Quantity=1}))
            .Append(MappedReward(51, 0, 5)).Append(MappedReward(60, 0, 50)));
        var growth = acquisition.Growth;
        if (growth.Awakening.Level(1).PillItemId != 40043 || growth.Cultivation.Destiny(1).ItemId != 40012 ||
            growth.Equipment.RefineMaterialExperience(40011) == 0 || growth.SoulBones.Source.RefineStoneItemId != 40017)
            throw new InvalidDataException("A World-Boss material has no existing cultivation consumer.");
    }

    public uint MaximumBuyTimes(uint vip) => _maximumBuyTimes[vip];

    public ulong PurchasePrice(uint boughtTimes)
    {
        var next = (ulong)boughtTimes + 1;
        foreach (var band in _prices)
            if (next <= band.Through) return band.Price;
        // The source consumer explicitly keeps the final 250-diamond price above purchase55.
        return _prices[^1].Price;
    }

    public IReadOnlyList<BattleCombatant> CreateEnemies(uint level, IReadOnlyList<ulong>? currentHp = null)
    {
        var health = checked(_enemy.GetProperty("healthPerLevel").GetUInt64() * level);
        if (level == 0 || currentHp is not null && (currentHp.Count != 1 || currentHp[0] > health))
            throw new ArgumentException("World-Boss enemies require a positive Boss level and one HP cursor within its actual maximum.");
        uint Ppm(string name) => checked((uint)decimal.Round(Number(_monster, name) * 1_000_000m, 0, MidpointRounding.ToEven));
        var hero = new HeroSummary
        {
            HeroInstanceId = 7, HeroDefinitionId = U(_monster, "defineid"), Level = level, DestinyLevel = 1,
            Health = health, Attack = checked(_enemy.GetProperty("attackPerLevel").GetUInt64() * level),
            PhysicalDefense = checked(_enemy.GetProperty("defensePerLevel").GetUInt64() * level),
            MagicDefense = checked(_enemy.GetProperty("defensePerLevel").GetUInt64() * level),
            DodgePartsPerMillion = Ppm("dodge"), CriticalChancePartsPerMillion = Ppm("crichance"),
            AntiCriticalChancePartsPerMillion = Ppm("anticrichance"), DamageAddPartsPerMillion = Ppm("damadd"),
            DamageReducePartsPerMillion = Ppm("hurtsub"), AdvancedAttributesConfirmed = true
        };
        return [new BattleCombatant(hero, U(_enemy, "position"), U(_monster, "faction"), U(_monster, "modelID"), U(_monster, "color"), true,
            BeastCatalog.Skills(hero.HeroDefinitionId, U(_monster, "faction")), checked((int)U(_monster, "anger")), 0, new(1000, 4, 1),
            checked((long)((Number(_monster, "hit") - 1m) * 1_000_000m)), U(_monster, "bothmark"), _enemy.GetProperty("boss").GetBoolean())
        {
            InitialCurrentHp = currentHp is null ? health : currentHp[0],
            EffectImmunities = [BattleEffectType.DecreaseAnger, BattleEffectType.Stun, BattleEffectType.Lethal]
        }];
    }

    private ResourceRewardSummary MappedReward(uint type, uint id, ulong quantity)
    {
        var reward = _rewardMappings[(type, id)].Clone(); reward.Quantity = quantity; return reward;
    }
    private ResourceRewardSummary Reward(JsonElement row) => MappedReward(checked((uint)Unsigned(row.GetProperty("1"))),
        checked((uint)Unsigned(row.GetProperty("2"))), Unsigned(row.GetProperty("3")));
    private IReadOnlyList<ResourceRewardSummary> Rewards(JsonElement row) => row.EnumerateObject().Select(value => Reward(value.Value)).ToArray();
    private static JsonElement[] Rows(JsonElement source, string name) => source.GetProperty(name).EnumerateArray().Select(row => row.GetProperty("fields")).ToArray();
    private static uint U(JsonElement row, string name) => row.GetProperty(name).GetUInt32();
    private static ulong Unsigned(JsonElement row) => row.ValueKind == JsonValueKind.String ? ulong.Parse(row.GetString()!, CultureInfo.InvariantCulture) : row.GetUInt64();
    private static decimal Number(JsonElement row, string name) => row.GetProperty(name).ValueKind == JsonValueKind.String
        ? decimal.Parse(row.GetProperty(name).GetString()!, CultureInfo.InvariantCulture) : row.GetProperty(name).GetDecimal();
    private static byte[] Read(string root, string name, string expected)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root, name));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("World-Boss catalog differs from its frozen source: " + name);
        return bytes;
    }
}
