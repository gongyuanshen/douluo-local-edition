using System.Globalization;
using System.Reflection;
using System.Text.Json;
using DLHH.Protocol.Dungeon.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

internal sealed record DailyDungeonGroup(uint Id, string Description, string Dialog, string Icon, uint ActorId, uint[] Weekdays);
internal sealed record DailyDungeonStage(uint Id, DailyDungeonGroup Group, uint Level, ulong Power, uint Stamina, ResourceRewardSummary Reward, BattleCombatant[] Enemies);

internal sealed class DailyDungeonCatalog
{
    internal const uint ChapterId = 13001;
    internal const string Version = "ND-daily-type3-v1";
    internal const string ActorVersion = "ND-type3-actors-v1";
    internal const string SourceSha256 = "7DF4EC84A52FD230A0E548A7D0BA03D45E1E89CA569CD60AFC3976EAFFD707B1";
    internal const string ActorSha256 = "EA8706572A5B04F4A11B0F8BD81C24AF469C81DE35D0D207235CADF2E4D22C1B";
    internal IReadOnlyDictionary<uint, DailyDungeonStage> Stages { get; }

    internal static bool IsStage(uint id) => id is >= 200101 and <= 200807 && id / 100 % 10 is >= 1 and <= 8 && id % 100 is >= 1 and <= 7;

    internal DailyDungeonCatalog(DungeonCatalog dungeons, AcquisitionRewards rewards)
    {
        using var directory = Read("actors-and-directory.json", SourceSha256);
        using var actors = Read("actor-bindings.json", ActorSha256);
        var source = directory.RootElement;
        var binding = actors.RootElement;
        if (!binding.GetProperty("passed").GetBoolean() || binding.GetProperty("rule").GetString() != ActorVersion ||
            binding.GetProperty("source").GetProperty("sha256").GetString() != SourceSha256 ||
            U(binding, "exactReusedSkills") != 43 || U(binding, "exactReusedEffects") != 97)
            throw new InvalidDataException("Daily Type3 actor binding differs from its approved source.");

        var groups = source.GetProperty("groups").EnumerateArray().ToDictionary(row => U(row, "groupId"), row =>
        {
            var settings = row.GetProperty("settings");
            return new DailyDungeonGroup(U(row, "groupId"), S(settings, "Description"), S(settings, "Dialog"), S(settings, "IconRes"),
                U(settings, "ShowPartnerId"), settings.GetProperty("OpenWeekDay").EnumerateObject().Select(day => day.Value.GetUInt32()).Order().ToArray());
        });
        var forms = source.GetProperty("formations").EnumerateArray().ToDictionary(row => U(row, "teamId"), row => Ids(row, "slots"));
        var monsters = source.GetProperty("monsters").EnumerateArray().ToDictionary(row => U(row, "monsterId"));
        var bindings = binding.GetProperty("binding").EnumerateArray().ToDictionary(row => U(row, "modelId"));
        var definitions = dungeons.Elite.Definitions.ToDictionary(row => row.Id);
        var inherited = source.GetProperty("skills").EnumerateArray().Select(row => U(row, "skillId")).ToHashSet();
        if (groups.Count != 8 || forms.Count != 42 || monsters.Count != 126 || bindings.Count != 18 || inherited.Count != 43 || !inherited.IsSubsetOf(definitions.Keys))
            throw new InvalidDataException("Daily Type3 source lost an exact group, team, monster, actor binding or reused skill.");
        var targetChapter = dungeons.Game.Chapters.Single(chapter => chapter.ChapterId == ChapterId);
        var game = dungeons.Game.Stages.Where(row => row.ChapterId == ChapterId).ToDictionary(row => row.StageId);
        var stages = new Dictionary<uint, DailyDungeonStage>();
        foreach (var row in source.GetProperty("stages").EnumerateArray())
        {
            var id = U(row, "id");
            var group = groups[U(row, "groupId")];
            var level = U(row, "level");
            var stamina = U(row, "stamina");
            var stage = game[id];
            if (!IsStage(id) || id / 100 % 10 != group.Id || stage.StageType != 3 || stage.MinimumPlayerLevel != targetChapter.MinimumPlayerLevel ||
                stage.StaminaCost != stamina || stage.DailyLimit != 1 || stage.FirstWinRewards.Count != 0 ||
                row.GetProperty("source").GetProperty("Box").GetBoolean())
                throw new InvalidDataException($"Daily Type3 stage {id} conflicts with the exact target directory.");
            var prize = row.GetProperty("reward").EnumerateArray().Single();
            var reward = new ResourceRewardSummary { RewardType = U(prize, "type"), DefinitionId = U(prize, "id"), Quantity = prize.GetProperty("quantity").GetUInt64() };
            rewards.Validate([reward]);
            var slots = forms[Ids(row, "teams").Single()];
            if (slots.Length != 6) throw new InvalidDataException($"Daily Type3 stage {id} lost its six source positions.");
            var enemies = slots.Select((monster, index) => Enemy(monsters[monster], bindings, definitions, checked((uint)index + 7))).ToArray();
            stages.Add(id, new(id, group, level, row.GetProperty("battlePowerPreview").GetUInt64(), stamina, reward, enemies));
        }
        if (targetChapter.ChapterType != 3 || targetChapter.MinimumPlayerLevel != 26 || stages.Count != 56 || !stages.Keys.ToHashSet().SetEquals(game.Keys) ||
            groups.Values.Any(group => group.Weekdays.Length != (group.Id == 8 ? 2 : 4) ||
                group.Weekdays.Distinct().Count() != group.Weekdays.Length || group.Weekdays.Any(day => day is < 1 or > 7)))
            throw new InvalidDataException("Daily Type3 directory or actual business calendar is incomplete.");
        foreach (var group in stages.Values.GroupBy(row => row.Group.Id))
            if (!group.Select(row => row.Level).SequenceEqual([26u, 50u, 75u, 100u, 125u, 150u, 175u]))
                throw new InvalidDataException($"Daily Type3 group {group.Key} has different source tier levels.");
        Stages = stages;
    }

    private static BattleCombatant Enemy(JsonElement source, IReadOnlyDictionary<uint, JsonElement> bindings,
        IReadOnlyDictionary<uint, BattleSkillDefinition> definitions, uint position)
    {
        var id = U(source, "monsterId");
        var raw = source.GetProperty("rawFields");
        var model = U(raw, "modelID");
        var binding = bindings[model];
        var ids = Ids(source, "skillIds");
        var faction = U(raw, "faction");
        var physical = U(binding, "occupation") is 1 or 3;
        if (U(raw, "occupation") != 0 || faction != 0 || U(binding, "faction") != faction || binding.GetProperty("physical").GetBoolean() != physical ||
            U(binding, "occupation") is < 1 or > 4 || !ids.SequenceEqual(Ids(binding, "skills")) || U(raw, "maxanger") != 1000 ||
            Number(raw, "hurtadd") != 0 || Number(raw, "damsub") != 0 || ids.Length is not (2 or 4) ||
            !ids.Select(skill => definitions[skill].Tier).SequenceEqual(ids.Length == 2 ? [1u, 2u] : [1u, 2u, 3u, 4u]))
            throw new InvalidDataException($"Daily Type3 monster {id} disagrees with its exact model binding, stats or skill tiers.");
        var combined = ids.Length == 4;
        var skills = new BattlePartnerSkillSet(id, faction, physical, Ids(binding, "fusionPartners"), definitions[ids[0]], definitions[ids[1]],
            combined ? definitions[ids[2]] : null) { SuperCombined = combined ? definitions[ids[3]] : null };
        var hero = new HeroSummary
        {
            HeroInstanceId = position, HeroDefinitionId = id, Level = 1, DestinyLevel = 1,
            Health = raw.GetProperty("maxhp").GetUInt64(), Attack = raw.GetProperty("atk").GetUInt64(),
            PhysicalDefense = raw.GetProperty("def").GetUInt64(), MagicDefense = raw.GetProperty("mdef").GetUInt64(),
            DodgePartsPerMillion = checked((uint)Ppm(Number(raw, "dodge"))),
            CriticalChancePartsPerMillion = checked((uint)Ppm(Number(raw, "crichance"))),
            AntiCriticalChancePartsPerMillion = checked((uint)Ppm(Number(raw, "anticrichance"))),
            DamageAddPartsPerMillion = checked((uint)Ppm(Number(raw, "damadd"))),
            DamageReducePartsPerMillion = checked((uint)Ppm(Number(raw, "hurtsub"))),
            AdvancedAttributesConfirmed = true
        };
        return new BattleCombatant(hero, position, faction, model, U(raw, "color"), physical, skills, checked((int)U(raw, "anger")), 0,
            new(1000, 4, 2), Ppm(Number(raw, "hit") - 1m), U(binding, "fusionIdentity"), U(raw, "isboss") == 1)
        {
            SuperCombinedActivation = combined ? BattleSuperCombinedActivation.Enabled : BattleSuperCombinedActivation.NotApplicable
        };
    }

    internal static DungeonRewardSummary Summary(ResourceRewardSummary reward) =>
        new() { RewardType = reward.RewardType, DefinitionId = reward.DefinitionId, Quantity = reward.Quantity };

    private static JsonDocument Read(string name, string sha)
    {
        using var source = Assembly.GetExecutingAssembly().GetManifestResourceStream("DailyDungeon." + name)
            ?? throw new InvalidDataException($"Missing embedded daily Type3 source {name}.");
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != sha) throw new InvalidDataException($"Unexpected daily Type3 source {name}.");
        return JsonDocument.Parse(bytes);
    }

    private static uint U(JsonElement row, string key) => row.GetProperty(key).GetUInt32();
    private static string S(JsonElement row, string key) => row.GetProperty(key).GetString()!;
    private static uint[] Ids(JsonElement row, string key) => row.GetProperty(key).EnumerateArray().Select(value => value.GetUInt32()).ToArray();
    private static decimal Number(JsonElement row, string key)
    {
        var value = row.GetProperty(key);
        return value.ValueKind == JsonValueKind.String ? decimal.Parse(value.GetString()!, CultureInfo.InvariantCulture) : value.GetDecimal();
    }
    private static long Ppm(decimal value)
    {
        var scaled = value * 1_000_000m;
        if (scaled != decimal.Truncate(scaled)) throw new InvalidDataException("Daily Type3 source stat cannot be expressed exactly in millionths.");
        return checked((long)scaled);
    }
}


