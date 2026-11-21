using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed record BeastInvasionDefinition(uint Id, string Name, uint IconId, uint Quality,
    uint MinimumPlayerLevel, uint FormationId, decimal MonsterParameter);
public sealed record BeastMeritRewardRule(uint DefinitionId, ulong[] Conditions, ResourceRewardSummary?[] Rewards);
public sealed record BeastRankRewardRule(uint From, uint To, ulong MeritWarMerit, ulong DamageWarMerit);
public sealed record BeastShopOffer(uint DefinitionId, uint MinimumLevel, uint DailyLimit, uint TotalLimit,
    ResourceRewardSummary Reward, IReadOnlyList<ResourceRewardSummary> Costs);

public sealed class BeastCatalog
{
    public const string Version = "personal-beast-invasion-v1";
    public const string ManifestSha256 = "D1AA58E23591991948C1582BEA08C1DA4A03D693382CFA4B2D6A6BEFCA40F56D";
    public IReadOnlyDictionary<uint, BeastInvasionDefinition> Invasions { get; }
    public IReadOnlyDictionary<uint, uint[]> Formations { get; }
    public IReadOnlyList<BeastMeritRewardRule> MeritRewards { get; }
    public IReadOnlyList<BeastRankRewardRule> RankRewards { get; }
    public IReadOnlyDictionary<uint, BeastShopOffer> ShopOffers { get; }
    public IReadOnlyDictionary<uint,BeastShopOffer> PublishedShopOffers {get;}
    public JsonElement Rules { get; }
    public JsonElement Source { get; }
    private readonly Dictionary<uint, JsonElement> _monsters;
    private readonly Dictionary<uint, int> _qualityWeights;

    public BeastCatalog(string catalogRoot)
    {
        var root = Path.Combine(catalogRoot, "beast-invasion");
        using var manifest = JsonDocument.Parse(ReadVerified(root, "manifest.json", ManifestSha256));
        var outputs = manifest.RootElement.GetProperty("outputs");
        using var source = JsonDocument.Parse(ReadVerified(root, "BeastSource.json", outputs.GetProperty("BeastSource.json").GetString()!));
        using var policy = JsonDocument.Parse(ReadVerified(root, "BeastRules.json", outputs.GetProperty("BeastRules.json").GetString()!));
        Source = source.RootElement.Clone(); Rules = policy.RootElement.Clone();
        if (Rules.GetProperty("version").GetString() != Version)
            throw new InvalidDataException("Beast rules do not match the approved source policy version.");
        Invasions = Rows(Source, "invasions").Select(row => new BeastInvasionDefinition(U(row, "defineid"),
            row.GetProperty("name").GetString()!, uint.Parse(row.GetProperty("icon").GetString()!, CultureInfo.InvariantCulture),
            U(row, "color"), U(row, "playerLevel"), U(row, "formation"), Number(row, "monsterparam"))).ToDictionary(row => row.Id);
        Formations = Rows(Source, "formations").ToDictionary(row => U(row, "defineid"),
            row => Enumerable.Range(0, 6).Select(index => U(row, "pos" + index)).ToArray());
        _monsters = Rows(Source, "monsters").ToDictionary(row => U(row, "defineid"));
        MeritRewards = Rows(Source, "meritRewards").Select(row => new BeastMeritRewardRule(U(row, "defineid"),
            Enumerable.Range(1, 6).Select(tier => row.GetProperty("needgx" + tier).GetUInt64()).ToArray(),
            Enumerable.Range(1, 6).Select(tier => row.GetProperty("item" + tier).EnumerateObject().Any() ? Reward(row.GetProperty("item" + tier)) : null).ToArray())).OrderBy(row => row.DefinitionId).ToArray();
        RankRewards = Rows(Source, "rankRewards").Select(row => new BeastRankRewardRule(U(row, "defineid"), U(row, "nextdefineid"),
            Reward(row.GetProperty("item1")).Quantity, Reward(row.GetProperty("item2")).Quantity)).OrderBy(row => row.From).ToArray();
        ShopOffers = Rows(Source, "beastShop").Select(row => new BeastShopOffer(U(row, "defineid"), U(row, "needlevel"),
            U(row, "maxbuy"), U(row, "totalmaxbuy"), new ResourceRewardSummary
                { RewardType = U(row, "itemtype"), DefinitionId = U(row, "itemid"), Quantity = row.GetProperty("num").GetUInt64() },
            Enumerable.Range(1, 2).Where(index => U(row, "mtype" + index) != 0).Select(index => new ResourceRewardSummary
                { RewardType = U(row, "mtype" + index), DefinitionId = U(row, "mid" + index), Quantity = row.GetProperty("mnum" + index).GetUInt64() }).ToArray())).ToDictionary(row => row.DefinitionId);
        PublishedShopOffers=ShopOffers.Values.Append(new BeastShopOffer(12,35,10,0,
            new ResourceRewardSummary{RewardType=1,DefinitionId=24511,Quantity=1},
            [new ResourceRewardSummary{RewardType=60,Quantity=100}])).ToDictionary(x=>x.DefinitionId);
        _qualityWeights = Rules.GetProperty("qualityWeights").EnumerateObject().ToDictionary(row => uint.Parse(row.Name, CultureInfo.InvariantCulture), row => row.Value.GetInt32());
        if (Invasions.Count != 31 || Formations.Count != 31 || _monsters.Count != 62 || MeritRewards.Count != 60 || RankRewards.Count != 9 || ShopOffers.Count != 11 ||
            Invasions.Values.Any(row => !Formations.ContainsKey(row.FormationId) || !_qualityWeights.ContainsKey(row.Quality)) ||
            Formations.Values.Any(slots => slots.Any(id => !_monsters.ContainsKey(id))) || Rows(Source, "beastShop").Any(row => U(row, "cond") != 0))
            throw new InvalidDataException("Beast source closure or published shop conditions differ from the complete audit.");
        foreach (var row in MeritRewards)
            for (var tier = 0; tier < 6; tier++)
                if ((row.Conditions[tier] == 0) != (row.Rewards[tier] is null) || row.Rewards[tier] is { Quantity: 0 })
                    throw new InvalidDataException($"Beast merit reward {row.DefinitionId}/tier{tier} has inconsistent source eligibility and reward data.");
    }

    public BeastInvasionDefinition SelectDefinition(uint playerLevel, Func<int, int> draw)
    {
        var threshold = Invasions.Values.Where(row => row.MinimumPlayerLevel <= playerLevel).Max(row => row.MinimumPlayerLevel);
        var rows = Invasions.Values.Where(row => row.MinimumPlayerLevel == threshold).OrderBy(row => row.Id).ToArray();
        var total = rows.Sum(row => _qualityWeights[row.Quality]);
        var sample = draw(total);
        if (sample < 0 || sample >= total) throw new InvalidDataException("Beast template random sample is outside its published weighted interval.");
        var cursor = 0;
        foreach (var row in rows)
        {
            cursor += _qualityWeights[row.Quality];
            if (sample < cursor) return row;
        }
        throw new InvalidDataException("Beast template weights contain a gap.");
    }

    public ulong LifetimeSeconds(uint quality) => Rules.GetProperty("qualityLifetimeSeconds").GetProperty(quality.ToString(CultureInfo.InvariantCulture)).GetUInt64();
    public uint MeritTier(uint playerLevel) => checked((uint)Rules.GetProperty("meritTierMinimumLevels").EnumerateArray().Count(value => value.GetUInt32() <= playerLevel) - 1);

    public IReadOnlyList<BattleCombatant> CreateEnemies(uint definitionId, uint level, IReadOnlyList<ulong>? currentHp = null)
    {
        var definition = Invasions[definitionId];
        if (level < definition.MinimumPlayerLevel || level > 180 || currentHp is not null && currentHp.Count != 6)
            throw new ArgumentException("Beast enemies require the frozen discovery level and six persisted HP cursors.");
        return Formations[definition.FormationId].Select((id, index) =>
        {
            var row = _monsters[id];
            ulong Stat(string name, decimal extra = 1m) => checked((ulong)decimal.Ceiling(Number(row, name) * level * definition.MonsterParameter * extra));
            uint Ppm(string name) => checked((uint)decimal.Round(Number(row, name) * 1_000_000m, 0, MidpointRounding.ToEven));
            var hero = new HeroSummary
            {
                HeroInstanceId = checked((ulong)index + 7), HeroDefinitionId = id, Level = level, DestinyLevel = 1,
                Attack = Stat("atk"), Health = Stat("maxhp", 1000m), PhysicalDefense = Stat("def"), MagicDefense = Stat("mdef"),
                DodgePartsPerMillion = Ppm("dodge"), CriticalChancePartsPerMillion = Ppm("crichance"), AntiCriticalChancePartsPerMillion = Ppm("anticrichance"),
                DamageAddPartsPerMillion = Ppm("damadd"), DamageReducePartsPerMillion = Ppm("hurtsub"), AdvancedAttributesConfirmed = true
            };
            if (U(row, "occupation") != 0 || U(row, "maxanger") != 1000 || Number(row, "hurtadd") != 0 || Number(row, "damsub") != 0)
                throw new InvalidDataException($"Beast monster {id} has source fields outside its explicitly approved local mapping.");
            return new BattleCombatant(hero, checked((uint)index + 7), U(row, "faction"), U(row, "modelID"), U(row, "color"), true,
                Skills(id, U(row, "faction")), checked((int)U(row, "anger")), 0, new(1000, 4, 1),
                checked((long)((Number(row, "hit") - 1m) * 1_000_000m)), U(row, "bothmark"), U(row, "isboss") == 1)
            {
                InitialCurrentHp = currentHp is null ? hero.Health : currentHp[index],
                EffectImmunities = [DLHH.Protocol.Battle.V1.BattleEffectType.DecreaseAnger, DLHH.Protocol.Battle.V1.BattleEffectType.Stun, DLHH.Protocol.Battle.V1.BattleEffectType.Lethal]
            };
        }).ToArray();
    }

    internal static BattlePartnerSkillSet Skills(uint id, uint faction)
    {
        var normalEffect = new BattleSkillEffect(BattleSkillEffectKind.Damage, new(BattleTargetKind.MainTargets, 1), 0, 100, 0, 100, 0,
            BattleDurationSource.None, BattleSkillAttribute.None, 0, 0, 0, BattleEffectBasis.SourceAttack, true, false, "skillresult5508: single front100%; source5500 anger+1 supplied by explicit rage profile");
        var fixedEffect = normalEffect with { Kind = BattleSkillEffectKind.FixedDamage, Percent = 0, Flat = 99999999,
            Basis = BattleEffectBasis.None, Target = new(BattleTargetKind.MainTargets, 6), SourceClause = "skillresult5502:type12 fixed99999999; source101 anger cost4 supplied by rage profile" };
        var normal = new BattleSkillDefinition(6506, 1, "加1怒单普攻", "叛军普攻", Version, "Source rows5500/5508; occupation0 physical is an approved local mapping",
            new(BattleTargetKind.EnemiesSingle, 1), [normalEffect], 0, 0, false, false, 0, []);
        var ultimate = normal with { Id = 6501, Tier = 2, Name = "八荒破灭", SourceDescription = "日常副本&叛军",
            PrimaryTarget = new(BattleTargetKind.EnemiesRandom, 6), Effects = [fixedEffect] };
        return new(id, faction, true, [], normal, ultimate, null);
    }

    private static ResourceRewardSummary Reward(JsonElement row) => new()
    {
        RewardType = row.GetProperty("1").GetUInt32(), DefinitionId = row.GetProperty("2").GetUInt32(), Quantity = row.GetProperty("3").GetUInt64()
    };
    private static JsonElement[] Rows(JsonElement source, string name) => source.GetProperty(name).EnumerateArray().Select(row => row.GetProperty("fields")).ToArray();
    private static uint U(JsonElement row, string name) => row.GetProperty(name).GetUInt32();
    private static decimal Number(JsonElement row, string name) => row.GetProperty(name).ValueKind == JsonValueKind.String
        ? decimal.Parse(row.GetProperty(name).GetString()!, CultureInfo.InvariantCulture) : row.GetProperty(name).GetDecimal();
    private static byte[] ReadVerified(string root, string name, string sha)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root, name));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(sha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Beast source {name} differs from its frozen audit.");
        return bytes;
    }
}
