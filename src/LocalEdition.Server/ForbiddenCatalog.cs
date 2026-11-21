using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed class ForbiddenCatalog
{
    public const string Version = "personal-forbidden-banxia-v1";
    public const string ManifestSha256 = "5B474FABCE5462D259FD292007320A01A1B68BF31B5A7C51A619D7803A9CB81E";
    public const string NativePublicationManifestSha256 = "52D6413C2F6DA54B5FD2CFBC7BAEB64A945C986904FFBF761F9BA7E9360AB9ED";
    internal const string BoxRewardIdentity = "forbidden-box-crystal-identity-v1";
    private const uint BanxiaCrystal = 40680;
    private const uint NativeCrystal = 40697;
    private const string NativeBoxProjectionSha256 = "BFF2DEFBB59E8616476E9A1CF6F44CE9FE0AE0DA6EA55456C271BC18EDED5923";
    private readonly Dictionary<uint, BattleCombatant[]> _formations = [];
    private readonly Dictionary<string, IReadOnlyDictionary<uint, JsonElement>> _tables;
    private readonly Dictionary<uint, uint> _secretSourceKeys;
    private readonly Dictionary<uint, string> _selectorGroups = [];
    private readonly Dictionary<string, ForbiddenSecretPool> _secretGroups = new(StringComparer.Ordinal);
    public JsonElement Source { get; }
    public JsonElement Rules { get; }
    public byte[] NativeCatalog { get; }
    public IReadOnlyList<BattleSkillDefinition> Definitions { get; }
    public int FormationCount => _formations.Count;
    public int MonsterCount { get; }
    public int SkillCount => Definitions.Count;
    public int EffectCount { get; }
    public int StageCount => Table("sjzdmonster").Count;
    public int PatrolLandCount => Table("jdxl").Count;
    public int ExtremeCount => Table("sjzdjxtz").Count;
    public int BoxCount => Table("sjzdBoxAward").Count;
    public int SecretCount => Table("sjzdsecret").Count;
    public int ShopCount => Table("shenzhuangshop").Count;
    public int EventCount => Table("jdxlevent").Count;
    public int PatrolSkillCount => Table("jdxl").Values.Sum(row => row.GetProperty("skilllist").EnumerateObject().Count());
    // Exact local interpretation and uniform full-pool draw were explicitly
    // approved on2026-10-22. Small source IDs are never literal grants.
    public static IReadOnlySet<uint> SecretSelectorDefinitionIds { get; } = new HashSet<uint>
        { 9, 10, 11, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 31, 32, 33, 43, 50 };

    public ForbiddenCatalog(string catalogRoot)
    {
        var root = Path.Combine(catalogRoot, "forbidden-land");
        using var manifest = JsonDocument.Parse(Read(root, "manifest.json", ManifestSha256));
        if (manifest.RootElement.GetProperty("version").GetString() != Version)
            throw new InvalidDataException("Forbidden source manifest version is not the approved complete policy.");
        var outputs = manifest.RootElement.GetProperty("outputs");
        using var source = JsonDocument.Parse(Read(root, "ForbiddenSource.json", outputs.GetProperty("ForbiddenSource.json").GetString()!));
        using var rules = JsonDocument.Parse(Read(root, "ForbiddenRules.json", outputs.GetProperty("ForbiddenRules.json").GetString()!));
        Source = source.RootElement.Clone(); Rules = rules.RootElement.Clone();
        var originalNative = Read(root, "ForbiddenNativeCatalog.json", outputs.GetProperty("ForbiddenNativeCatalog.json").GetString()!);
        var publicationRoot = Path.Combine(catalogRoot, "forbidden-land-publication");
        using var publication = JsonDocument.Parse(Read(publicationRoot, "manifest.json", NativePublicationManifestSha256));
        var published = publication.RootElement;
        if (published.GetProperty("version").GetString() != "personal-forbidden-native-publication-v1" || published.GetProperty("sourceManifestSha256").GetString() != ManifestSha256 ||
            published.GetProperty("sourceNativeSha256").GetString() != Convert.ToHexString(SHA256.HashData(originalNative)) ||
            published.GetProperty("originalValue").GetString() != "external_entitlement_receipt_required_v1" ||
            published.GetProperty("publishedValue").GetString() != "local_diamonds_source_duration_no_recharge_v1" ||
            !published.GetProperty("changedPaths").EnumerateArray().Select(row => row.GetString()).SequenceEqual(new[] { "$.executionPolicies.privilegeActivation" }))
            throw new InvalidDataException("Forbidden native publication lost the exact input/one-field approved diamond activation projection.");
        NativeCatalog = Read(publicationRoot, "ForbiddenNativeCatalog.json", published.GetProperty("publishedNativeSha256").GetString()!);
        var expectedNative = System.Text.Encoding.UTF8.GetString(originalNative).Replace("\"external_entitlement_receipt_required_v1\"", "\"local_diamonds_source_duration_no_recharge_v1\"", StringComparison.Ordinal);
        if (!System.Text.Encoding.UTF8.GetBytes(expectedNative).AsSpan().SequenceEqual(NativeCatalog))
            throw new InvalidDataException("Forbidden native publication changed bytes beyond the one approved policy field.");
        NativeCatalog = System.Text.Encoding.UTF8.GetBytes(expectedNative.Replace(
            "\"enctype\":4,\"id\":40680,", "\"enctype\":4,\"id\":40697,", StringComparison.Ordinal));
        if (Convert.ToHexString(SHA256.HashData(NativeCatalog)) != NativeBoxProjectionSha256)
            throw new InvalidDataException("Forbidden native paid-box crystal projection differs from the 612 verified source positions.");
        using var friends = JsonDocument.Parse(Read(root, "ForbiddenFriendRules.json", outputs.GetProperty("ForbiddenFriendRules.json").GetString()!));
        if (friends.RootElement.GetProperty("version").GetString() != Version || U(friends.RootElement, "friendLimit") != 70 || U(friends.RootElement, "localZoneId") != 1)
            throw new InvalidDataException("Forbidden real-friend rules lost the exact source70 cap or actual local zone1.");
        if (Source.GetProperty("version").GetString() != Version || Rules.GetProperty("version").GetString() != Version ||
            Rules.GetProperty("selected6001Option").GetString() != "A-natural-completion-single-atomic-normal-plus-extra-claim")
            throw new InvalidDataException("Forbidden execution policy lacks the exact approved source and6001A choice.");
        _tables = Source.GetProperty("tables").EnumerateObject().ToDictionary(table => table.Name,
            table => (IReadOnlyDictionary<uint, JsonElement>)table.Value.EnumerateArray()
                .ToDictionary(row => row.GetProperty("fields").TryGetProperty("defineid", out var identity) ? identity.GetUInt32() : U(row, "sourceId"),
                    row => row.GetProperty("fields").Clone()), StringComparer.Ordinal);
        _secretSourceKeys = Source.GetProperty("tables").GetProperty("sjzdsecret").EnumerateArray()
            .ToDictionary(row => U(row.GetProperty("fields"), "defineid"), row => U(row, "sourceId"));
        using var pools = JsonDocument.Parse(Read(root, "ForbiddenSecretPools.json", outputs.GetProperty("ForbiddenSecretPools.json").GetString()!));
        var poolSource = pools.RootElement;
        if (poolSource.GetProperty("version").GetString() != Version ||
            poolSource.GetProperty("proposalSha256").GetString() != "4B946BC8EC56B10E35A289849125B2E7E39034B436ED94BF6D80F03E460DE899" ||
            poolSource.GetProperty("rootReviewSha256").GetString() != "7BBA338A4731520C9AB1A83BB74C765FFE393D6850482EFA1D4984428ED058B3")
            throw new InvalidDataException("Forbidden secret pools lost their exact approved proposal and complete source review.");
        foreach (var row in poolSource.GetProperty("groups").EnumerateArray())
        {
            var key = row.GetProperty("key").GetString()!;
            var members = row.GetProperty("members").EnumerateArray().Select(value => value.GetUInt32()).ToArray();
            var sha = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { key, members })));
            var expectedCount = key switch
            {
                "full-partner-color4" or "partner-fragment-color4" => 32,
                "full-partner-color5" or "partner-fragment-color5" => 36,
                "full-equipment-color3" or "equipment-fragment-color3" => 8,
                "full-equipment-color4" or "full-equipment-color5" or "equipment-fragment-color4" or "equipment-fragment-color5" => 12,
                _ => throw new InvalidDataException("Forbidden secret pool has an unapproved category.")
            };
            if (members.Length != expectedCount || members.Any(id => id == 0) || !members.SequenceEqual(members.Distinct().Order()) || sha != row.GetProperty("sha256").GetString())
                throw new InvalidDataException("Forbidden secret pool is incomplete, reordered, duplicated or has a different SHA.");
            _secretGroups.Add(key, new(key, sha, members));
        }
        foreach (var row in poolSource.GetProperty("selectors").EnumerateArray())
        {
            var fields = row.GetProperty("fields"); var id = U(fields, "defineid"); var key = row.GetProperty("groupKey").GetString()!;
            if (!SecretSelectorDefinitionIds.Contains(id) || U(row, "sourceLuaKey") != _secretSourceKeys[id] ||
                !Same(fields, Table("sjzdsecret")[id]) || !_secretGroups.ContainsKey(key))
                throw new InvalidDataException("Forbidden secret selector differs from its full exact source row or approved group.");
            _selectorGroups.Add(id, key);
        }
        if (_secretGroups.Count != 10 || !_selectorGroups.Keys.Order().SequenceEqual(SecretSelectorDefinitionIds.Order()))
            throw new InvalidDataException("Forbidden secret execution requires all19 selectors and all10 complete pools.");
        var normal = new DungeonEnemyCatalog(catalogRoot);
        using var normalSource = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(catalogRoot, "BanxiaDungeonEnemies.json")));
        var previous = normalSource.RootElement.GetProperty("skills").EnumerateArray().ToDictionary(row => U(row, "skillId"), row => row.GetProperty("rawFields"));
        var previousEffects = normalSource.RootElement.GetProperty("skillResults").EnumerateArray().ToDictionary(row => U(row, "effectId"), row => row.GetProperty("rawFields"));
        var previousBindings = normalSource.RootElement.GetProperty("compiledBindings").EnumerateArray().ToDictionary(row => U(row, "skillId"));
        var oldDefinitions = normal.Definitions.ToDictionary(row => row.Id);
        var sourceSkills = Source.GetProperty("skills").EnumerateArray().ToDictionary(row => U(row, "sourceId"));
        var effects = Source.GetProperty("skillResults").EnumerateArray().ToDictionary(row => U(row, "sourceId"), row => row.GetProperty("fields"));
        EffectCount = effects.Count;
        var definitions = new Dictionary<uint, BattleSkillDefinition>();
        foreach (var (id, row) in sourceSkills)
        {
            var raw = row.GetProperty("fields"); var tier = U(raw, "SkillType");
            var growth = row.GetProperty("growth");
            string? description = null;
            if (growth.ValueKind != JsonValueKind.Null)
            {
                var selected = growth.GetProperty("fields").GetProperty(U(raw, "grow").ToString(CultureInfo.InvariantCulture));
                if (U(selected, "skillID") != id || U(selected, "skillLevel") != U(raw, "grow"))
                    throw new InvalidDataException($"Forbidden skill{id} has no exact source grow-level binding.");
                description = selected.GetProperty("skillDesc").GetString()!;
            }
            if (previous.TryGetValue(id, out var old))
            {
                if (!Same(old, raw) || row.GetProperty("sourceEffectIds").EnumerateArray().Select(value => value.GetUInt32())
                        .Any(effect => !previousEffects.TryGetValue(effect, out var oldEffect) || !Same(oldEffect, effects[effect])))
                    throw new InvalidDataException($"Forbidden skill{id} or an ordered source effect differs from the existing compiler source.");
                if (description is not null && (!previousBindings.TryGetValue(id, out var binding) ||
                    U(binding, "sourceLevel") != U(raw, "grow") || binding.GetProperty("sourceDescription").GetString() != description))
                    throw new InvalidDataException($"Forbidden skill{id} differs from the exact existing selected source growth description.");
                definitions.Add(id, oldDefinitions[id] with { RuleVersion = Version });
            }
            else
            {
                if (description is null) throw new InvalidDataException($"Forbidden numeric skill{id} has no existing reviewed numeric compiler.");
                definitions.Add(id, PartnerBattleCatalog.CompileSource(id, tier, description, "forbidden-source-exact-grow") with { RuleVersion = Version });
            }
            if (definitions[id].Tier != tier || tier is < 1 or > 4)
                throw new InvalidDataException($"Forbidden skill{id} lost its original source tier.");
        }
        Definitions = definitions.Values.OrderBy(row => row.Id).ToArray();
        var monsters = Source.GetProperty("monsters").EnumerateArray().ToDictionary(row => U(row, "sourceId"), row => row.GetProperty("fields"));
        MonsterCount = monsters.Count;
        var usedMonsters = new HashSet<uint>();
        foreach (var formation in Source.GetProperty("formations").EnumerateArray())
        {
            var raw = formation.GetProperty("fields"); var id = U(raw, "defineid");
            if (U(raw, "choosetype") != 0) throw new InvalidDataException($"Forbidden formation{id} has an unapproved source selection mode.");
            var actors = new List<BattleCombatant>();
            for (var slot = 0; slot < 6; slot++)
            {
                var monsterId = U(raw, "pos" + slot);
                if (monsterId == 0) continue;
                usedMonsters.Add(monsterId);
                var monster = monsters[monsterId];
                var ids = Ordered(monster.GetProperty("skilllist")).Select(row => row.GetUInt32()).ToArray();
                if (ids.Length is < 2 or > 4 || !ids.SequenceEqual(monster.GetProperty("skills").GetString()!.Split('-').Select(uint.Parse)) ||
                    !ids.Select(key => definitions[key].Tier).SequenceEqual(Enumerable.Range(1, ids.Length).Select(value => (uint)value)))
                    throw new InvalidDataException($"Forbidden monster{monsterId} must retain its complete ordered source1..N skills.");
                var physical = U(monster, "occupation") switch { 1 or 3 => true, 2 or 4 => false,
                    _ => throw new InvalidDataException($"Forbidden monster{monsterId} has an unapproved occupation.") };
                if (Number(monster, "hurtadd") != 0 || Number(monster, "damsub") != 0 || U(monster, "maxanger") != 1000)
                    throw new InvalidDataException($"Forbidden monster{monsterId} has unreviewed attributes or rage maximum.");
                var hero = new HeroSummary { HeroInstanceId = checked((ulong)slot + 7), HeroDefinitionId = monsterId,
                    Level = 1, DestinyLevel = 1, Health = Whole(monster, "maxhp"), Attack = Whole(monster, "atk"),
                    PhysicalDefense = Whole(monster, "def"), MagicDefense = Whole(monster, "mdef"),
                    DodgePartsPerMillion = Ppm(monster, "dodge"), CriticalChancePartsPerMillion = Ppm(monster, "crichance"),
                    AntiCriticalChancePartsPerMillion = Ppm(monster, "anticrichance"), DamageAddPartsPerMillion = Ppm(monster, "damadd"),
                    DamageReducePartsPerMillion = Ppm(monster, "hurtsub"), AdvancedAttributesConfirmed = true };
                // Approved source-index scheduling is explicit: index2 rage;1/3/4 cycle.
                // It is not partner fusion and does not invent a new NPC identity mapping.
                var skills = new BattlePartnerSkillSet(monsterId, U(monster, "faction"), physical, [], definitions[ids[0]], definitions[ids[1]], null);
                actors.Add(new(hero, checked((uint)slot + 7), U(monster, "faction"), U(monster, "modelID"), U(monster, "color"), physical,
                    skills, checked((int)U(monster, "anger")), 0, new(1000, 4, 1), Scale(Number(monster, "hit") - 1m), U(monster, "bothmark"), U(monster, "isboss") == 1)
                { NormalActionCycle = ids.Where((_, index) => index != 1).Select(key => definitions[key]).ToArray() });
            }
            if (actors.Count != 6) throw new InvalidDataException($"Forbidden formation{id} lost a complete source actor slot.");
            _formations.Add(id, actors.ToArray());
        }
        foreach (var stage in Table("sjzdmonster").Values)
            foreach (var difficulty in Enumerable.Range(1, 3)) _ = _formations[U(stage, "formationid" + difficulty)];
        foreach (var row in Table("jdxl").Values) _ = _formations[U(row, "monsterid")];
        foreach (var row in Table("sjzdjxtz").Values) _ = _formations[U(row, "formation")];
        if (FormationCount != 632 || MonsterCount != 1934 || usedMonsters.Count != 1934 || SkillCount != 218 || EffectCount != 325 || StageCount != 202 ||
            PatrolLandCount != 6 || ExtremeCount != 20 || BoxCount != 64 || SecretCount != 62 || ShopCount != 80 || EventCount != 180 || PatrolSkillCount != 30 ||
            Table("sjzdprop").Count != 21 || Table("sjzdLayer").Count != 10 || Source.GetProperty("legacyMilestones").GetArrayLength() != 20 ||
            !Table("sjzdmonster").Keys.Order().SequenceEqual(Table("sjzdwintype").Keys.Order()))
            throw new InvalidDataException("Forbidden source closure requires all632/1934/218/325/202/6/20/64/62/80/180/30 and exact direct conditions.");
    }

    public IReadOnlyDictionary<uint, JsonElement> Table(string name) => _tables[name];
    public IEnumerable<ResourceRewardSummary> AllRewards()
    {
        foreach (var row in Table("sjzdLayer").Values)
            foreach (var key in new[] { "awardlist", "ordinaryawardlist" })
                foreach (var reward in Ordered(row.GetProperty(key))) yield return Reward(reward);
        foreach (var row in Table("sjzdBoxAward").Values)
        {
            foreach (var reward in Ordered(row.GetProperty("enclist"))) yield return Reward(reward);
            foreach (var tier in Ordered(row.GetProperty("awardlist")))
                foreach (var reward in Ordered(tier)) yield return Reward(reward);
        }
        yield return Reward(4, NativeCrystal, 1);
        foreach (var row in Table("sjzdenc").Values)
            foreach (var tier in Enumerable.Range(1, 3))
                foreach (var reward in Triplets(row.GetProperty("enc" + tier).GetString()!)) yield return reward;
        foreach (var row in Table("sjzdsecret").Values)
            foreach (var id in SecretPool(U(row, "defineid")).Members)
                yield return Reward(U(row, "enctype"), id, row.GetProperty("num").GetUInt64());
        foreach (var row in Table("shenzhuangshop").Values)
            yield return Reward(U(row, "itemtype"), U(row, "itemid"), row.GetProperty("num").GetUInt64());
        foreach (var row in Table("sjzdjxtz").Values)
        { yield return Reward(62, 0, row.GetProperty("winget1").GetUInt64()); var values = Ordered(row.GetProperty("winget2")).Select(value => value.GetUInt32()).ToArray(); yield return Reward(values[0], values[1], values[2]); }
        foreach (var row in Table("jdxl").Values)
            foreach (var key in new[] { "baseReward", "enc" })
                foreach (var reward in Ordered(row.GetProperty(key))) yield return Reward(reward, key == "baseReward" ? "rewardtype" : "enctype");
        foreach (var row in Table("jdxlevent").Values.Where(row => U(row, "eventtype") is 2 or 4)) yield return Reward(row);
    }
    public uint SecretSourceKey(uint definitionId) => _secretSourceKeys[definitionId];
    public ForbiddenSecretPool SecretPool(uint definitionId)
    {
        if (_selectorGroups.TryGetValue(definitionId, out var key)) return _secretGroups[key];
        var row = Table("sjzdsecret")[definitionId];
        return new("literal-" + definitionId.ToString(CultureInfo.InvariantCulture),
            Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(row.GetRawText()))), [U(row, "id")]);
    }
    public void ValidateSecretShelf(ForbiddenSecretShelf shelf)
    {
        var row = Table("sjzdsecret")[shelf.DefinitionId]; var pool = SecretPool(shelf.DefinitionId);
        var eligible = Table("sjzdsecret").Values.Where(value => U(value, "level") <= shelf.FrozenPlayerLevel)
            .OrderBy(value => U(value, "defineid")).Select(value => U(value, "defineid")).ToArray();
        var selector = SecretSelectorDefinitionIds.Contains(shelf.DefinitionId); var group = shelf.GroupDraw;
        if (shelf.ShelfId == 0 || shelf.RunId == 0 || shelf.FloorId == 0 || shelf.SourceLuaKey != SecretSourceKey(shelf.DefinitionId) ||
            shelf.SourceRewardType != U(row, "enctype") || shelf.SourceRewardId != U(row, "id") || shelf.SourceParameter != U(row, "param") ||
            shelf.PoolKey != pool.Key || shelf.PoolSha256 != pool.Sha256 || shelf.RowDraw is not { } draw || draw.Kind != "secret-row" ||
            draw.SourceId != shelf.FloorId || draw.UpperBound != eligible.Length || draw.Value < 0 || draw.Value >= eligible.Length || eligible[draw.Value] != shelf.DefinitionId ||
            selector != (group is not null) || group is not null && (group.Kind != "secret-group:" + pool.Key || group.SourceId != shelf.DefinitionId ||
                group.UpperBound != pool.Members.Count || group.Value < 0 || group.Value >= pool.Members.Count) ||
            shelf.Reward is null || !shelf.Reward.Equals(Reward(U(row, "enctype"), pool.Members[group?.Value ?? 0], row.GetProperty("num").GetUInt64())))
            throw new InvalidDataException("Forbidden secret shelf lost its exact full-pool/source/quantity and frozen two-draw closure.");
    }
    internal static ResourceRewardSummary Reward(JsonElement row, string type = "enctype") =>
        Reward(U(row, type), U(row, "id"), row.GetProperty("num").GetUInt64());
    internal static ResourceRewardSummary Reward(uint type, uint id, ulong quantity) => new()
    { RewardType = type == 51 ? 95 : type, DefinitionId = id, Quantity = quantity };

    internal static ResourceRewardSummary PaidBoxReward(JsonElement row, string? identity)
    {
        var reward = Reward(row);
        if (identity == BoxRewardIdentity && reward.RewardType == 4 && reward.DefinitionId == BanxiaCrystal)
            reward.DefinitionId = NativeCrystal;
        return reward;
    }
    internal static IEnumerable<ResourceRewardSummary> Triplets(string source)
    {
        var values = source.Split('-');
        if (values.Length == 0 || values.Length % 3 != 0) throw new InvalidDataException("Forbidden source reward string is not complete ordered triplets.");
        for (var index = 0; index < values.Length; index += 3)
            yield return Reward(uint.Parse(values[index], CultureInfo.InvariantCulture), uint.Parse(values[index + 1], CultureInfo.InvariantCulture), ulong.Parse(values[index + 2], CultureInfo.InvariantCulture));
    }
    public IReadOnlyList<BattleCombatant> Enemies(uint formationId) => _formations[formationId].Select(actor => actor with { Hero = actor.Hero.Clone() }).ToArray();
    internal static uint U(JsonElement row, string field) => row.GetProperty(field).GetUInt32();
    internal static decimal Number(JsonElement row, string field) => row.GetProperty(field).ValueKind switch
    { JsonValueKind.Number => row.GetProperty(field).GetDecimal(), JsonValueKind.String => decimal.Parse(row.GetProperty(field).GetString()!, CultureInfo.InvariantCulture),
        _ => throw new InvalidDataException($"Forbidden source{field} is not an exact numeric literal.") };
    internal static IEnumerable<JsonElement> Ordered(JsonElement row) => row.EnumerateObject().OrderBy(value => uint.Parse(value.Name, CultureInfo.InvariantCulture)).Select(value => value.Value);
    private static ulong Whole(JsonElement row, string key)
    { var value = Number(row, key); if (value != decimal.Truncate(value)) throw new InvalidDataException($"Forbidden{key} is fractional."); return checked((ulong)value); }
    private static uint Ppm(JsonElement row, string key) => checked((uint)Scale(Number(row, key)));
    private static long Scale(decimal value)
    { var scaled = value * 1_000_000m; if (scaled != decimal.Truncate(scaled)) throw new InvalidDataException("Forbidden source cannot be represented in exact millionths."); return checked((long)scaled); }
    private static bool Same(JsonElement a, JsonElement b) => JsonNode.DeepEquals(JsonNode.Parse(a.GetRawText()), JsonNode.Parse(b.GetRawText()));
    private static byte[] Read(string root, string name, string expected)
    { var bytes = File.ReadAllBytes(Path.Combine(root, name)); if (Convert.ToHexString(SHA256.HashData(bytes)) != expected) throw new InvalidDataException("Forbidden source SHA mismatch: " + name); return bytes; }
}

public sealed record ForbiddenSecretPool(string Key, string Sha256, IReadOnlyList<uint> Members);
