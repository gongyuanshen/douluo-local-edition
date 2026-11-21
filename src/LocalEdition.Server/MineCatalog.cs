using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed class MineCatalog
{
    public const string RuleVersion = "personal-mine-complete-C-v1";
    private const string ExpectedManifestSha = "B44A67A8AA7BB8A22B5A1B8607FE08ADA868A1EC2F057889049B8F1F22729C93";
    private const string AliasSourceSha = "0F76A2F16A43DF7C980888A28B26CA2DF213413CFBE879F3D3A839EC78EDE4F9";
    private const string AliasCompilerSha = "1AE917FB43BD8FE692FD2B9A4E9A43E959238AFE48D736771BA06EF4A9B3C023";
    public string SourceSha256 { get; }
    public IReadOnlyDictionary<(MineMapKind Kind, uint Id), MineContext> Contexts { get; }
    public IReadOnlyDictionary<uint, MineFormation> Formations { get; }
    public IReadOnlyDictionary<uint, MineMonster> Monsters { get; }
    public IReadOnlyDictionary<uint, BattleSkillDefinition> Skills { get; }
    public IReadOnlyDictionary<uint, MineSkillBinding> SkillBindings { get; }
    public IReadOnlyDictionary<uint, JsonElement> SkillEffects { get; }
    public IReadOnlyList<MinePriceTier> PriceTiers { get; }
    public IReadOnlyList<MineStoreOffer> StoreOffers { get; }
    public IReadOnlyList<MineRankReward> RankRewards { get; }
    public int FusionRequirementCount { get; }
    public int MissingFusionPartnerCount { get; }

    public MineCatalog(string vendorDirectory)
    {
        var folder = Path.Combine(vendorDirectory, "mine-local-rules");
        var manifestBytes = File.ReadAllBytes(Path.Combine(folder, "manifest.json"));
        SourceSha256 = Convert.ToHexString(SHA256.HashData(manifestBytes));
        if (SourceSha256 != ExpectedManifestSha)
            throw new InvalidDataException($"Mine approved manifest SHA mismatch: expected {ExpectedManifestSha}, actual {SourceSha256}.");
        using var manifest = JsonDocument.Parse(manifestBytes);
        foreach (var file in manifest.RootElement.GetProperty("files").EnumerateArray())
        {
            var name = file.GetProperty("path").GetString()!;
            if (Path.GetFileName(name) != name) throw new InvalidDataException("Mine manifest path must name a local file.");
            var bytes = File.ReadAllBytes(Path.Combine(folder, name));
            if (bytes.LongLength != file.GetProperty("bytes").GetInt64() || Convert.ToHexString(SHA256.HashData(bytes)) != file.GetProperty("sha256").GetString())
                throw new InvalidDataException($"Mine source SHA/length mismatch: {name}.");
        }
        JsonElement Read(string name)
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, name)));
            return document.RootElement.Clone();
        }
        var tables = Read("parsed-tables.json"); var rawSkills = IdRows(Read("skills.json"));
        var effects = IdRows(Read("skill-effects.json")); SkillEffects = Freeze(effects);
        var skills = new Dictionary<uint, BattleSkillDefinition>(); var bindings = new Dictionary<uint, MineSkillBinding>();
        foreach (var row in Read("skill-bindings.json").GetProperty("rows").EnumerateArray())
        {
            var id = row.GetProperty("id").GetUInt32(); var tier = row.GetProperty("tier").GetUInt32();
            var level = row.GetProperty("sourceLevel").GetUInt32(); var source = row.GetProperty("sourceDescription").GetString()!;
            var input = row.GetProperty("canonicalCompilerInput").GetString()!;
            var sourceSha = row.GetProperty("sourceDescriptionSha256").GetString()!; var compilerSha = row.GetProperty("canonicalInputSha256").GetString()!;
            if (Hash(source) != sourceSha || Hash(input) != compilerSha || rawSkills[id].GetProperty("grow").GetUInt32() != level || rawSkills[id].GetProperty("SkillType").GetUInt32() != tier)
                throw new InvalidDataException($"Mine skill {id} exact source/grow/tier mismatch.");
            if (id == 22006)
            {
                if (level != 1 || sourceSha != AliasSourceSha || compilerSha != AliasCompilerSha || source.Split("3名灵师").Length != 2 || input != source.Replace("3名灵师", "3名魂师", StringComparison.Ordinal))
                    throw new InvalidDataException("Mine22006 lexical authorization does not match exact grow1 source.");
            }
            else if (input != source) throw new InvalidDataException($"Mine skill {id} has an unauthorized lexical rewrite.");
            bindings.Add(id, new(id, tier, level, source, sourceSha, input, compilerSha));
            var compiled = PartnerBattleCatalog.CompileSource(id, tier, input, "approved-mine-exact-source-20261023") with { RuleVersion = RuleVersion };
            if (compiled.Name != row.GetProperty("sourceName").GetString()) throw new InvalidDataException($"Mine skill {id} source display name mismatch.");
            skills.Add(id, compiled);
            foreach (var effectId in rawSkills[id].GetProperty("SkillEffect").GetString()!.Split([';', '-']).Select(uint.Parse))
                if (!effects.ContainsKey(effectId)) throw new InvalidDataException($"Mine skill {id} references missing effect {effectId}.");
        }
        Skills = Freeze(skills); SkillBindings = Freeze(bindings);
        var actors = Read("actor-bindings.json").GetProperty("actors").EnumerateArray().ToDictionary(x => x.GetProperty("monsterId").GetUInt32());
        var monsters = new Dictionary<uint, MineMonster>();
        foreach (var (id, raw) in IdRows(Read("monsters.json")))
        {
            var actor = actors[id]; var ids = Ordered(raw.GetProperty("skilllist")).Select(x => x.GetUInt32()).ToArray();
            var bound = actor.GetProperty("orderedSkillIds").EnumerateArray().Select(x => x.GetUInt32()).ToArray();
            if (!ids.SequenceEqual(bound) || !ids.SequenceEqual(raw.GetProperty("skills").GetString()!.Split('-').Select(uint.Parse)) || ids.Any(x => !skills.ContainsKey(x)) || raw.GetProperty("modelID").GetUInt32() != actor.GetProperty("sourceModelId").GetUInt32())
                throw new InvalidDataException($"Mine monster {id} exact skill/model binding mismatch.");
            var present = raw.TryGetProperty("bothmark", out var mark);
            if (present != actor.GetProperty("sourceBothmarkPresent").GetBoolean() || present && mark.GetUInt32() != actor.GetProperty("sourceBothmark").GetUInt32())
                throw new InvalidDataException($"Mine monster {id} original mark changed.");
            var reason = actor.GetProperty("bindingReason").GetString()!; var identity = actor.GetProperty("fusionIdentityId").GetUInt32();
            if (ids.Length == 2 && present && mark.GetUInt32() != identity || !present && !reason.StartsWith("MISSING_MARK_", StringComparison.Ordinal) && ids.Length == 2)
                throw new InvalidDataException($"Mine monster {id} unauthorized matching-mark replacement.");
            var activation = actor.GetProperty("superCombinedActivation").GetString();
            if (ids.Length is < 2 or > 4 || (ids.Length == 4 ? activation != "Enabled_LOCAL_CANDIDATE" : activation != "NotApplicable"))
                throw new InvalidDataException($"Mine monster {id} fourth skill activation mismatch.");
            monsters.Add(id, new(id, Array.AsReadOnly(ids), identity, Array.AsReadOnly(actor.GetProperty("fusionPartnerIds").EnumerateArray().Select(x => x.GetUInt32()).ToArray()), ids.Length == 4, reason, raw));
        }
        Monsters = Freeze(monsters);
        var formations = new Dictionary<uint, MineFormation>(); var requirements = 0; var missing = 0;
        foreach (var (id, raw) in IdRows(Read("formations.json")))
        {
            if (raw.GetProperty("choosetype").GetInt32() != 0) throw new InvalidDataException($"Mine formation {id} unsupported chooser.");
            var positions = Enumerable.Range(0, 6).Select(i => raw.GetProperty("pos" + i).GetUInt32()).ToArray();
            if (positions.Any(x => !monsters.ContainsKey(x))) throw new InvalidDataException($"Mine formation {id} missing monster.");
            formations.Add(id, new(id, Array.AsReadOnly(positions), raw));
            for (var slot = 0; slot < 6; slot++)
                foreach (var partner in monsters[positions[slot]].FusionPartnerIds)
                {
                    requirements++;
                    var matches = positions.Where((_, other) => other != slot).Count(x => monsters[x].FusionIdentityId != 0 && monsters[x].FusionIdentityId == partner);
                    if (matches > 1) throw new InvalidDataException($"Mine formation {id} slot {slot} has ambiguous partner {partner}.");
                    if (matches == 0) missing++;
                }
        }
        Formations = Freeze(formations); FusionRequirementCount = requirements; MissingFusionPartnerCount = missing;
        var contexts = new Dictionary<(MineMapKind, uint), MineContext>();
        foreach (var (kind, name) in new[] { (MineMapKind.Normal, "mysteriousmine"), (MineMapKind.High, "mysteriousmine_liuli") })
        foreach (var (id, raw) in IdRows(tables.GetProperty(name)))
        {
            var band = (int)id / 10000; var floor = raw.GetProperty("floor").GetInt32();
            var branches = Ordered(raw.GetProperty("formation")).Select(x => new MineFormationBranch(x.GetProperty("formation").GetUInt32(), x.GetProperty("image").GetUInt32())).ToArray();
            var context = new MineContext(id, band, floor, kind, Range(raw.GetProperty("quantity")), Range(raw.GetProperty("silverquantity")), Range(raw.GetProperty("goldquantity")), Array.AsReadOnly(branches), RewardSets(raw.GetProperty("silverreward")), RewardSets(raw.GetProperty("goldreward")), kind == MineMapKind.High ? Array.AsReadOnly(Enumerable.Range(1, 3).Select(i => Rewards(raw.GetProperty("monsterreward" + i))).ToArray()) : Array.Empty<IReadOnlyList<MineReward>>(), Rewards(raw.GetProperty("nextentryreward")), raw);
            if (band is < 1 or > 3 || floor is < 1 or > 100 || id != band * 10000 + floor || branches.Length != 8 || branches.Any(x => !formations.ContainsKey(x.FormationId)) || context.MaximumOccupiedCells > 36)
                throw new InvalidDataException($"Mine context {kind}/{id} invalid source references/capacity.");
            contexts.Add((kind, id), context);
        }
        Contexts = Freeze(contexts);
        var tiers = new List<MinePriceTier>();
        foreach (var raw in Ordered(tables.GetProperty("mysteriousmineGoumai")))
        {
            var ranges = new Dictionary<MineMeterKind, MineRange>(); var prices = new Dictionary<MineMeterKind, long>();
            foreach (var (kind, range, price) in new[] { (MineMeterKind.NormalDig,"diggnumber","diggcost"), (MineMeterKind.NormalBattle,"atknumber","atkcost"), (MineMeterKind.HighDig,"Liulidiggnumber","Liulidiggcost"), (MineMeterKind.HighBattle,"Liuliatknumber","Liuliatkcost") })
            {
                ranges.Add(kind, Range(raw.GetProperty(range))); var reward = Rewards(raw.GetProperty(price)).Single();
                if (reward.DefineId != 0 || reward.RewardType != 51) throw new InvalidDataException("Mine purchase requires source diamonds51.");
                prices.Add(kind, reward.Count);
            }
            tiers.Add(new(raw.GetProperty("defineid").GetInt32(), Freeze(ranges), Freeze(prices), raw));
        }
        foreach (var kind in Enum.GetValues<MineMeterKind>())
        {
            var next = 1;
            foreach (var tier in tiers) { if (tier.Ranges[kind].Min != next || tier.Prices[kind] <= 0) throw new InvalidDataException("Mine price tiers are discontinuous."); next = checked(tier.Ranges[kind].Max + 1); }
            if (next != (kind == MineMeterKind.HighBattle ? 3001 : 1000000)) throw new InvalidDataException("Mine daily source limit changed.");
        }
        PriceTiers = tiers.AsReadOnly();
        var offers = new List<MineStoreOffer>();
        foreach (var (kind, name) in new[] { (MineMapKind.Normal,"mysteriousmineShop"), (MineMapKind.High,"mysteriousmineShop_liuli") })
        foreach (var raw in Ordered(tables.GetProperty(name)))
        {
            var costs = Enumerable.Range(1, 2).Select(i => new MineReward(raw.GetProperty("mid" + i).GetUInt32(),raw.GetProperty("mtype" + i).GetUInt32(),raw.GetProperty("mnum" + i).GetInt64())).ToArray();
            offers.Add(new(kind,raw.GetProperty("defineid").GetUInt32(),raw.GetProperty("itemid").GetUInt32(),raw.GetProperty("itemtype").GetUInt32(),raw.GetProperty("num").GetInt64(),raw.GetProperty("cond").GetInt32(),raw.GetProperty("needlevel").GetInt32(),raw.GetProperty("maxbuy").GetInt64(),raw.GetProperty("totalmaxbuy").GetInt64(),Array.AsReadOnly(costs),raw));
        }
        StoreOffers = offers.AsReadOnly();
        RankRewards = Array.AsReadOnly(Ordered(tables.GetProperty("mysteriousmineRank")).Select((raw, i) => new MineRankReward(i+1,raw.GetProperty("StartRank").GetInt32(),raw.GetProperty("EndRank").GetInt32(),Freeze(Enumerable.Range(1,3).ToDictionary(b=>b,b=>Rewards(raw.GetProperty("Reward"+b)))),raw)).ToArray());
        foreach (var context in contexts.Values)
        foreach (var reward in context.SilverRewards.Concat(context.GoldRewards).Concat(context.MonsterRewards).Append(context.ExitRewards).SelectMany(x=>x)) ValidateReward(reward,tables);
        foreach (var offer in offers) { ValidateReward(new(offer.ItemId,offer.ItemType,offer.Quantity),tables);foreach(var reward in offer.Costs)ValidateReward(reward,tables,allowZero:true); }
        foreach(var reward in RankRewards.SelectMany(x=>x.BandRewards.Values).SelectMany(x=>x))ValidateReward(reward,tables);
        if (contexts.Count != 600 || formations.Count != 4800 || monsters.Count != 5400 || skills.Count != 241 || effects.Count != 368 || requirements != 2838 || missing != 2838 || tiers.Count != 10 || offers.Count != 27 || RankRewards.Count != 8)
            throw new InvalidDataException("Mine source denominator differs from approved complete C.");
    }
    private static void ValidateReward(MineReward reward, JsonElement tables, bool allowZero=false)
    {
        if (reward.Count < (allowZero ? 0 : 1) || reward.RewardType == 4 && !tables.GetProperty("commoditys").TryGetProperty(reward.DefineId.ToString(System.Globalization.CultureInfo.InvariantCulture),out _) || reward.RewardType != 4 && (reward.DefineId != 0 || reward.RewardType is not (51 or 52 or 81 or 84)))
            throw new InvalidDataException($"Mine reward foreign key/type/count invalid: {reward}.");
    }
    private static IReadOnlyList<IReadOnlyList<MineReward>> RewardSets(JsonElement row) => Array.AsReadOnly(Ordered(row).Select(Rewards).ToArray());
    private static IReadOnlyList<MineReward> Rewards(JsonElement row) => Array.AsReadOnly(Ordered(row).Select(x=>new MineReward(x.GetProperty("DefineID").GetUInt32(),x.GetProperty("RewardType").GetUInt32(),x.GetProperty("Count").GetInt64())).ToArray());
    private static MineRange Range(JsonElement row) { var min=row.GetProperty("min").GetInt32();var max=row.GetProperty("max").GetInt32();if(min<0 || max<min)throw new InvalidDataException("Invalid mine source range.");return new(min,max); }
    private static IEnumerable<JsonElement> Ordered(JsonElement row) => row.EnumerateObject().OrderBy(x=>int.Parse(x.Name,System.Globalization.CultureInfo.InvariantCulture)).Select(x=>x.Value);
    private static Dictionary<uint,JsonElement> IdRows(JsonElement row) => row.EnumerateObject().ToDictionary(x=>uint.Parse(x.Name,System.Globalization.CultureInfo.InvariantCulture),x=>x.Value);
    private static IReadOnlyDictionary<K,V> Freeze<K,V>(Dictionary<K,V> items) where K:notnull => new ReadOnlyDictionary<K,V>(items);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
