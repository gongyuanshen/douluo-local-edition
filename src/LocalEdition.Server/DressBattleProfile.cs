using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Dress.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record DressBattleProfile(string RuleVersion, string SourceSha256, string BattleSourceSha256,
    ulong OwnerHeroId, uint OwnerLevel, bool Pvp, byte[] Baseline)
{
    public const string Version = "personal-dress-battle-v1";
    private static readonly Dictionary<(uint Id, uint Level), BattleSkillDefinition> Skills = Compile();
    private static readonly Dictionary<uint, bool> DamageFamilies = Families();

    public static DressBattleProfile? Capture(EnterWorldResponse world, ulong heroId, bool pvp) =>
        world.Dress.Baseline.Dresses.Count == 0 ? null : new(Version, DressSourceCatalog.SourceSha256,
            DressSourceCatalog.BattleSourceSha256, heroId, world.Profile.Baseline.Role.Level, pvp, world.Dress.Baseline.ToByteArray());

    public PlayerDressState? Worn()
    {
        var state = DressBaseline.Parser.ParseFrom(Baseline);
        return state.Dresses.SingleOrDefault(row => row.DressId == state.ActiveDressId);
    }

    public BattlePartnerSkillSet ApplySkills(HeroSummary hero, BattlePartnerSkillSet original)
    {
        if (OwnerHeroId != 1 || Worn() is not { } worn) return original;
        var definition = DressSourceCatalog.Shared.Get(worn.DressId);
        BattleSkillDefinition Skill(int index) => Skills[(definition.SkillIds[index], index == 0 ? 0 : hero.DestinyLevel)];
        var combined = worn.StrengthenLevel >= 160 && definition.SkillIds.Count >= 3 ? Skill(2) : original.Combined;
        var super = worn.StrengthenLevel >= 240 && definition.SkillIds.Count >= 4 ? Skill(3) : null;
        return original with { Normal = Skill(0), Ultimate = Skill(1), Combined = super is null ? combined : null,
            SuperCombined = super, FusionPartnerIds = combined is not null || super is not null ? [definition.FusionPartnerDefinitionId] : original.FusionPartnerIds };
    }

    public bool PhysicalDamage(uint skillId) => DamageFamilies[skillId];

    public uint ModelId(HeroSummary hero)
    {
        var definition = DressSourceCatalog.Shared.Get(Worn()!.DressId);
        return DivinitySourceCatalog.IsMaleDefinition(hero.HeroDefinitionId) ? definition.MaleModelId : definition.FemaleModelId;
    }

    public void Validate(HeroSummary hero, uint position, BattlePartnerSkillSet skills, uint modelId, BattleRageProfile rage,
        BattleSuperCombinedActivation activation, bool groupDup = false)
    {
        if (RuleVersion != Version || !DressSourceCatalog.IsAcceptedSourceSha256(SourceSha256) ||
            !DressSourceCatalog.IsAcceptedBattleSourceSha256(BattleSourceSha256) || OwnerHeroId != hero.HeroInstanceId || position is < 1 or > 12)
            throw new InvalidDataException("Frozen dress profile differs from its source or owning ordinary actor.");
        var state = DressBaseline.Parser.ParseFrom(Baseline);
        DressService.ValidateShape(state, OwnerLevel);
        if (state.Dresses.Count == 0) throw new InvalidDataException("An empty dress domain cannot carry a frozen dress profile.");
        if (OwnerHeroId != 1 || state.ActiveDressId == 0) return;
        var expected = ApplySkills(hero, DungeonBattleSimulation.StarterSkills(hero));
        if ((groupDup && position is < 1 or > 6) || JsonSerializer.Serialize(skills) != JsonSerializer.Serialize(expected) ||
            modelId != ModelId(hero) || rage.NormalActionGain != 2 || rage.UltimateCost != 4 ||
            activation != (expected.SuperCombined is null ? BattleSuperCombinedActivation.NotApplicable : BattleSuperCombinedActivation.Enabled))
            throw new InvalidDataException("Frozen dress skills, fusion, model or source anger differs from its worn cursor.");
    }

    public static void ValidateFrozen(DungeonBattleActorSnapshot actor)
    {
        if (actor.Dress is not { } profile) return;
        profile.Validate(HeroSummary.Parser.ParseFrom(actor.HeroSnapshot), actor.Position, actor.Skills, actor.ModelId,
            actor.RageProfile ?? throw new InvalidDataException("Frozen dress actor has no anger contract."),
            actor.SuperCombinedActivation ?? throw new InvalidDataException("Frozen dress actor has no fusion activation contract."));
    }

    private static Dictionary<(uint, uint), BattleSkillDefinition> Compile()
    {
        var result = new Dictionary<(uint, uint), BattleSkillDefinition>();
        foreach (var row in DressSourceCatalog.Shared.BattleSource.GetProperty("skills").EnumerateArray())
        {
            var id = row.GetProperty("skillId").GetUInt32();
            var native = row.GetProperty("nativeVisual");
            var tier = native.GetProperty("skillType").GetUInt32();
            var grow = row.GetProperty("rawFields").GetProperty("grow").GetUInt32();
            foreach (var level in native.GetProperty("levelDescriptions").EnumerateArray())
            {
                var cursor = level.GetProperty("level").GetUInt32();
                // The native resolver uses level0 only for static skills; 44003 also carries an unrelated unreachable level0 row.
                if (grow == 0 ? cursor != 0 : cursor == 0) continue;
                var text = level.TryGetProperty("compiledDescription", out var compiled)
                    ? compiled.GetString()!
                    : level.GetProperty("description").GetString()!;
                result.Add((id, cursor), PartnerBattleCatalog.CompileSource(id, tier, text,
                    "huanghun-dress-native-destiny-level; banxia-skill-result-closure") with { RuleVersion = Version });
            }
        }
        return result;
    }

    private static Dictionary<uint, bool> Families()
    {
        var source = DressSourceCatalog.Shared.BattleSource;
        var effects = source.GetProperty("skillResults").EnumerateArray().ToDictionary(row => row.GetProperty("effectId").GetUInt32(), row => row.GetProperty("rawFields"));
        var result = new Dictionary<uint, bool>();
        foreach (var row in source.GetProperty("skills").EnumerateArray())
        {
            var references = row.GetProperty("sourceEffectIds").EnumerateArray().Select(value => effects[value.GetUInt32()]).ToArray();
            var kind = references.Where(effect => effect.GetProperty("effectype").GetUInt32() == 1)
                .Select(effect => int.Parse(effect.GetProperty("param1").GetString()!, CultureInfo.InvariantCulture)).Distinct().Single();
            result.Add(row.GetProperty("skillId").GetUInt32(), kind switch { 1 => true, 2 => false,
                _ => throw new InvalidDataException("Dress skill has an unknown source damage family.") });
            var first = references[0];
            var normal = row.GetProperty("nativeVisual").GetProperty("skillType").GetUInt32() == 1;
            if (first.GetProperty("defineid").GetUInt32() != (normal ? 100u : 101u) ||
                first.GetProperty("param1").GetString() != (normal ? "2" : "4"))
                throw new InvalidDataException("Dress source action anger changed from +2 normal/-4 ultimate.");
        }
        return result;
    }
}
