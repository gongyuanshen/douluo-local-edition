using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.HiddenWeapon.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record HiddenWeaponBattleProfile(string RuleVersion, string SourceSha256,
    string ExecutionPolicySha256, ulong InstanceId, uint BaseDefinitionId, uint Stage,
    int UltimateChancePercent, uint MaximumActions, byte[] WeaponSnapshot);

// Literal source targeting/effects plus the explicitly approved personal-edition executor.
public sealed class HiddenWeaponBattleCatalog
{
    public const string Version = "personal-hidden-weapon-battle-v1";
    public const string SourceSha256 = "18FD7F56A562409FAF9B3F3024175BC415FD7ACA0B69C1A8F5FC5584B84322D7";
    public const string PolicySha256 = "1A356189CFC35660654C61F3EE706F60AF6D21C15FD46A926A95ADA1CA8C2376";
    private static readonly Lazy<HiddenWeaponBattleCatalog> Frozen = new(() => new HiddenWeaponBattleCatalog());
    public static HiddenWeaponBattleCatalog Shared => Frozen.Value;
    private readonly Dictionary<uint, JsonElement> definitions;
    private readonly Dictionary<uint, JsonElement> results;
    private readonly Dictionary<uint, BattleSkillDefinition> skills;
    public IReadOnlyCollection<BattleSkillDefinition> Skills => skills.Values;

    public HiddenWeaponBattleCatalog()
    {
        var source = Read("HiddenWeapon.battle.json", SourceSha256);
        _ = Read("HiddenWeapon.execution.json", PolicySha256);
        if (source.GetProperty("schemaVersion").GetInt32() != 1 || source.GetProperty("executable").GetBoolean())
            throw new InvalidDataException("Hidden-weapon literal source package changed its execution boundary.");
        definitions = source.GetProperty("definitions").EnumerateArray().ToDictionary(Id, row => row.GetProperty("values"));
        results = source.GetProperty("results").EnumerateArray().ToDictionary(Id, row => row.GetProperty("values"));
        skills = source.GetProperty("skills").EnumerateArray().ToDictionary(Id, Bind);
        if (definitions.Count != 12 || results.Count != 62 || skills.Count != 66)
            throw new InvalidDataException("Hidden-weapon executable source closure changed.");
    }

    public BattleCombatant Create(HiddenWeaponInstance item, bool friend = true)
    {
        var catalog = new HiddenWeaponSourceCatalog(); catalog.Validate(item);
        var effectiveId = HiddenWeaponSourceCatalog.EffectiveId(item.HiddenWeaponDefinitionId, item.Stage);
        var definition = catalog.Definition(effectiveId); var raw = definitions[effectiveId];
        var chance = raw.GetProperty("castparam1").GetProperty((item.Stage + 1).ToString(CultureInfo.InvariantCulture)).GetInt32();
        var normal = skills[definition.SkillDefinitionIds[0]];
        var ultimate = skills[definition.SkillDefinitionIds[checked((int)item.Stage + 1)]];
        var attributes = item.Attributes;
        var hero = new HeroSummary { HeroInstanceId = item.HiddenWeaponInstanceId, HeroDefinitionId = effectiveId,
            Level = item.Level, Attack = attributes.Attack, Health = attributes.Health,
            PhysicalDefense = attributes.PhysicalDefense, MagicDefense = attributes.MagicDefense,
            DamageAddPartsPerMillion = checked(attributes.DamageAddBasisPoints * 100u), CombatPower = CombatPower(item) };
        return new(hero, friend ? 13u : 14u, 0, effectiveId, definition.Quality, false,
            new(effectiveId, 0, false, [], normal, ultimate, null), 0, 0, new(1000, 4, 0), 0, 0)
        {
            HiddenWeapon = new(Version, SourceSha256, PolicySha256, item.HiddenWeaponInstanceId,
                item.HiddenWeaponDefinitionId, item.Stage, chance, checked((uint)Number(raw, "casttimes")), item.ToByteArray())
        };
    }

    public static ulong CombatPower(HiddenWeaponInstance item) => checked((ulong)decimal.Floor(
        item.Attributes.Attack * 20m * (1m + item.Attributes.DamageAddBasisPoints / 10000m)));

    public static void ValidateFrozen(DungeonBattleActorSnapshot actor, decimal attackMultiplier = 1m)
    {
        if (actor.HiddenWeapon is null) return;
        var weapon = HiddenWeaponInstance.Parser.ParseFrom(actor.HiddenWeapon.WeaponSnapshot);
        var expected = Shared.Create(weapon, actor.Position == 13);
        var hero = expected.Hero.Clone(); hero.Attack = checked((ulong)decimal.Round(hero.Attack * attackMultiplier, 0, MidpointRounding.ToEven));
        if (actor.Position != expected.Position || !hero.ToByteArray().AsSpan().SequenceEqual(actor.HeroSnapshot) ||
            JsonSerializer.Serialize(actor.HiddenWeapon) != JsonSerializer.Serialize(expected.HiddenWeapon) ||
            JsonSerializer.Serialize(actor.Skills) != JsonSerializer.Serialize(expected.Skills) ||
            actor.ModelId != expected.ModelId || actor.DisplayQuality != expected.DisplayQuality || actor.PhysicalDamage || actor.Boss ||
            actor.InitialRage != 0 || actor.RoundRage != 0 || actor.RageProfile != expected.RageProfile ||
            actor.EquipmentPassiveSkillIds is not { Count: 0 } || actor.SoulBonePassives is not { Count: 0 })
            throw new InvalidDataException("Frozen seventh actor differs from its actual source weapon and approved execution policy.");
    }

    private BattleSkillDefinition Bind(JsonElement entry)
    {
        var id = Id(entry); var raw = entry.GetProperty("values");
        var original = new HiddenWeaponSourceCatalog().Source.Definitions.SelectMany(row => row.Skills).First(row => row.DefinitionId == id);
        var groups = entry.GetProperty("resultGroups").EnumerateArray().Select(group => group.EnumerateArray().Select(row => row.GetUInt32()).ToArray()).ToArray();
        var effects = new List<BattleSkillEffect>();
        for (var group = 0; group < groups.Length; group++)
            foreach (var resultId in groups[group]) effects.Add(Effect(resultId, results[resultId], group));
        return new(id, checked((uint)Number(raw, "SkillType")), original.Name, original.Description, Version,
            "source-numeric-targets-and-effects; approved-local-scheduling-and-formulas; raw-param3-excluded-only-for-heal-and-anger",
            Target(results[groups[0][0]]), effects, 0, 0, true, false, 0,
            ["after-own-six-once-per-round", "source-stage-castparam1-percent-selects-ultimate-else-normal", "99-actions-across-waves",
             "effect24-own-attack-ratio-plus-flat-times-own-damage-add; no-defense-reduction-critical-dodge; invincibility-blocks",
             "heal-and-anger-use-param1-param2; raw-param3-retained-and-explicitly-excluded"]);
    }

    private static BattleSkillEffect Effect(uint id, JsonElement row, int group)
    {
        var type = checked((int)Number(row, "effectype"));
        var kind = type switch { 2 => BattleSkillEffectKind.Heal, 3 or 4 => BattleSkillEffectKind.Anger,
            5 => BattleSkillEffectKind.Property, 8 => BattleSkillEffectKind.Burn, 24 => BattleSkillEffectKind.HiddenWeaponDamage,
            _ => throw new InvalidDataException($"Unknown hidden-weapon source effect {id}/{type}.") };
        var attribute = BattleSkillAttribute.None; var modifier = 0;
        if (type == 5)
        {
            attribute = Number(row, "param1") switch { 5 => BattleSkillAttribute.Attack, 6 => BattleSkillAttribute.PhysicalDefense,
                7 => BattleSkillAttribute.MagicDefense, 13 => BattleSkillAttribute.DamageAdd, 14 => BattleSkillAttribute.DamageReduce,
                _ => throw new InvalidDataException("Unknown hidden-weapon property effect.") };
            modifier = ExactInteger(Number(row, "param3") * 100m);
            if (Number(row, "param1") is 13 or 14) modifier = -modifier;
        }
        var duration = checked((int)Number(row, "lastround"));
        return new(kind, Target(row), group,
            type is 2 or 24 ? ExactInteger(Number(row, "param1") * 100m) : type == 8 ? ExactInteger(Number(row, "param2") * 100m) : 0,
            type is 2 or 24 ? checked((long)Number(row, "param2")) : 0, checked((int)Number(row, "trigger")), duration,
            duration == 0 ? BattleDurationSource.None : BattleDurationSource.SourceExplicit, attribute, modifier,
            type is 3 or 4 ? ExactInteger(Number(row, "param1")) * (type == 3 ? -1 : 1) : 0, 0,
            type is 2 or 8 or 24 ? BattleEffectBasis.SourceAttack : BattleEffectBasis.None, false, false,
            $"skillresult:{id}; raw={row.GetRawText()}; execution={Version}");
    }

    private static BattleTargetSpec Target(JsonElement row)
    {
        var ally = Number(row, "enemy") == 1; var count = checked((int)Number(row, "selectparam1"));
        return Number(row, "selecttype") switch
        {
            4 when !ally => new(BattleTargetKind.EnemiesFront, 3),
            7 when count == 6 => new(ally ? BattleTargetKind.AlliesAll : BattleTargetKind.EnemiesAll, 6),
            7 when count is > 0 and < 6 => new(ally ? BattleTargetKind.AlliesRandom : BattleTargetKind.EnemiesRandom, count),
            8 when count == 1 && ally && Number(row, "selectparam2") == 0 => new(BattleTargetKind.AlliesLowestCurrentHp, 1),
            8 when count == 1 && !ally && Number(row, "selectparam2") == 1 => new(BattleTargetKind.EnemiesHighestCurrentHp, 1),
            12 => new(BattleTargetKind.MainTargets, 0),
            _ => throw new InvalidDataException("Unknown hidden-weapon target selector: " + row.GetRawText())
        };
    }
    private static uint Id(JsonElement row) => row.GetProperty("id").GetUInt32();
    private static decimal Number(JsonElement row, string key)
    {
        var value = row.GetProperty(key);
        return value.ValueKind == JsonValueKind.String ? decimal.Parse(value.GetString()!, CultureInfo.InvariantCulture) : value.GetDecimal();
    }
    private static int ExactInteger(decimal value) => value == decimal.Truncate(value) ? checked((int)value) : throw new InvalidDataException("Source integer conversion lost precision.");
    private static JsonElement Read(string name, string expected)
    {
        using var stream = typeof(HiddenWeaponBattleCatalog).Assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException("Hidden-weapon battle source or approved policy is missing.");
        using var bytes = new MemoryStream(); stream.CopyTo(bytes); var value = bytes.ToArray();
        if (Convert.ToHexString(SHA256.HashData(value)) != expected) throw new InvalidDataException("Hidden-weapon battle source/policy checksum changed.");
        using var document = JsonDocument.Parse(value); return document.RootElement.Clone();
    }
}
