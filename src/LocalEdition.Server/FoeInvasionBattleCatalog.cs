using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Formation.V1;

namespace LocalEdition.Server;

public sealed class FoeInvasionBattleCatalog
{
    public const string Version = "foe-invasion-v1";
    public const uint BattleType = 12;
    public const string SourceSha256 = "37C4C5D5443E77BE1243E60F5E8455E138F85ABB109A1B7AA2258824F696BAC2";
    public const string BindingsSha256 = "C2A76049F1C75A7E9ECE3F504093CE015E49CC3B0125CF5DAD8DF82E1853C25B";
    private readonly Dictionary<uint, BattleCombatant[]> _teams = [];

    public FoeInvasionBattleCatalog(string root, DungeonCatalog dungeons)
    {
        using var source = Read(root, "foe-invasion-v1/foes.json", SourceSha256);
        using var binding = Read(root, "foe-invasion-combat-v1/bindings.json", BindingsSha256);
        var data = source.RootElement;
        if (data.GetProperty("version").GetString() != Version ||
            binding.RootElement.GetProperty("version").GetString() != "foe-invasion-combat-v1")
            throw new InvalidDataException("Unknown foe combat source version.");

        var catalogs = new Dictionary<string, Dictionary<uint,BattleSkillDefinition>>
        {
            ["normal"] = dungeons.Enemies.Definitions.ToDictionary(s => s.Id),
            ["elite"] = dungeons.Elite.Definitions.ToDictionary(s => s.Id),
            ["memory"] = dungeons.Memory.Definitions.ToDictionary(s => s.Id)
        };
        var skills = binding.RootElement.GetProperty("skills").EnumerateArray().ToDictionary(s => U(s,"skillId"), s =>
        {
            var definition = catalogs[s.GetProperty("catalog").GetString()!][U(s, "skillId")];
            if (definition.Tier != U(s,"tier") || s.TryGetProperty("sourceDescription", out var desc) && definition.SourceDescription != desc.GetString())
                throw new InvalidDataException($"Foe skill {definition.Id} differs from the pinned source binding.");
            return definition;
        });
        var formations = data.GetProperty("formations");
        var monsters = data.GetProperty("monsters");
        var fusion = binding.RootElement.GetProperty("fusion");
        BattleCombatant BuildFoeActor(JsonElement raw, int index, ulong? maxHpOverride = null, ulong? atkOverride = null, ulong? defOverride = null, ulong? mdefOverride = null)
        {
            var id = U(raw,"defineid");
            uint position = checked((uint)index + 7);
            var list = raw.GetProperty("skilllist");
            var normal = skills[U(list,"1")];
            var ultimate = skills[U(list,"2")];
            var physical = U(raw,"occupation") is 1 or 3;
            var faction = U(raw,"faction");
            var identity = U(raw,"bothmark");
            uint[] partners = [];
            BattleSkillDefinition? combined = null, super = null;
            if (list.TryGetProperty("3", out var third))
            {
                var composition = fusion.GetProperty(raw.GetProperty("skills").GetString()!);
                identity = U(composition,"identity");
                partners = composition.GetProperty("partners").EnumerateArray().Select(x => x.GetUInt32()).ToArray();
                combined = skills[third.GetUInt32()];
                super = skills[U(list,"4")];
            }
            var hero = new HeroSummary {
                HeroInstanceId = position, HeroDefinitionId = id, Level = 1, DestinyLevel = 1,
                // LocalBattle's MonsterDefine actor builder floors both maxhp and starting hp.
                Health = maxHpOverride ?? checked((ulong)decimal.Floor(Number(raw,"maxhp"))),
                Attack = atkOverride ?? raw.GetProperty("atk").GetUInt64(), PhysicalDefense = defOverride ?? raw.GetProperty("def").GetUInt64(),
                MagicDefense = mdefOverride ?? raw.GetProperty("mdef").GetUInt64(), AdvancedAttributesConfirmed = true,
                DodgePartsPerMillion = Ppm(raw,"dodge"), CriticalChancePartsPerMillion = Ppm(raw,"crichance"),
                AntiCriticalChancePartsPerMillion = Ppm(raw,"anticrichance"), DamageAddPartsPerMillion = Ppm(raw,"damadd"),
                DamageReducePartsPerMillion = Ppm(raw,"hurtsub")
            };
            var set = new BattlePartnerSkillSet(id, faction, physical, Array.AsReadOnly(partners), normal, ultimate, combined) { SuperCombined = super };
            return new BattleCombatant(hero, position, faction, U(raw,"modelID"), U(raw,"color"), physical, set,
                checked((int)U(raw,"anger")), 0, new(checked((int)U(raw,"maxanger")),4,2),
                checked((long)Ppm(raw,"hit") - 1_000_000), identity, U(raw,"isboss") == 1)
            { FoeSource = this, SuperCombinedActivation = super is null ? BattleSuperCombinedActivation.NotApplicable : BattleSuperCombinedActivation.Enabled };
        }
        foreach (var foe in data.GetProperty("foes").EnumerateArray())
        {
            var slots = formations.GetProperty(foe.GetProperty("team").GetRawText());
            _teams.Add(U(foe,"id"), slots.EnumerateArray().Select((slot, index) => BuildFoeActor(monsters.GetProperty(slot.GetRawText()), index)).ToArray());
        }
        foreach (var foe in EliteChapterExtension.Rows("foes"))
        {
            _teams.Add(U(foe,"id"), foe.GetProperty("slots").EnumerateArray().Select((slot, index) => BuildFoeActor(
                monsters.GetProperty(slot.GetProperty("templateMonsterId").GetRawText()), index,
                slot.GetProperty("maxhp").GetUInt64(), slot.GetProperty("atk").GetUInt64(),
                slot.GetProperty("def").GetUInt64(), slot.GetProperty("mdef").GetUInt64())).ToArray());
        }
        if (_teams.Count != 384)
            throw new InvalidDataException("Foe invasion combat closure must preserve all 384 encounters across chapters 12001–12128.");
    }

    public BattleCombatant[] Enemies(uint foeId) =>
        _teams[foeId].Select(actor => actor with { Hero = actor.Hero.Clone() }).ToArray();

    // Protobuf value equality includes the caller's hero snapshot: altered stats or swapped slots are not source actors.
    internal bool Matches(uint foeId, IEnumerable<BattleCombatant> enemies) =>
        _teams.TryGetValue(foeId, out var expected) && enemies.OrderBy(a => a.Position).SequenceEqual(expected);

    private static uint U(JsonElement row, string field) => row.GetProperty(field).GetUInt32();
    private static decimal Number(JsonElement row, string field)
    {
        var n = row.GetProperty(field);
        return n.ValueKind == JsonValueKind.String ? decimal.Parse(n.GetString()!, CultureInfo.InvariantCulture) : n.GetDecimal();
    }
    private static uint Ppm(JsonElement row, string field) => checked((uint)(Number(row,field) * 1_000_000m));
    private static JsonDocument Read(string root, string name, string hash)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root,name));
        if (Convert.ToHexString(SHA256.HashData(bytes)) != hash)
            throw new InvalidDataException($"Foe combat source {name} differs from its pinned hash.");
        return JsonDocument.Parse(bytes);
    }
}
