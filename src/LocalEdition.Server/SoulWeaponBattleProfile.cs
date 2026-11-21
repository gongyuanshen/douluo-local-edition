using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.SoulWeapon.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public enum SoulWeaponPassiveKind { OnAttackAnger = 4, OnHitHeal = 16, DoubleDamage = 17, DefenseIgnore = 21 }

// Magnitude is max-HP healing/defense-ignore BPS, or20000 for the source effect17 fixed double damage.
public sealed record SoulWeaponBattleSkill(uint SkillId, uint PassiveId, uint WrapperEffectId, uint ResultEffectId,
    SoulWeaponPassiveKind Kind, uint ChanceBasisPoints, uint MagnitudeBasisPoints, int AngerDelta);

public sealed record SoulWeaponBattleProfile(string RuleVersion, string SourceVersion, string SourceSha256,
    ulong InstanceId, ulong OwnerHeroInstanceId, uint DefinitionId, uint AdvanceLevel, SoulWeaponBattleSkill? Skill)
{
    public const string Version = "personal-soul-weapon-direct-hit-v1";

    public static SoulWeaponBattleProfile? Capture(EnterWorldResponse world, ulong heroId)
    {
        var item = world.SoulWeapons.SelectMany(block => block.BaselineChunk.SoulWeapons)
            .SingleOrDefault(item => item.OwnerHeroInstanceId == heroId);
        return item is null ? null : new(Version, SoulWeaponSourceCatalog.Version, SoulWeaponSourceCatalog.ManifestSha256,
            item.SoulWeaponInstanceId, heroId, item.SoulWeaponDefinitionId, item.AdvanceLevel, SoulWeaponSourceCatalog.Shared.ActiveSkill(item));
    }

    public void Validate(ulong heroId, uint position)
    {
        if (RuleVersion != Version || SourceVersion != SoulWeaponSourceCatalog.Version || SourceSha256 != SoulWeaponSourceCatalog.ManifestSha256 ||
            InstanceId == 0 || OwnerHeroInstanceId == 0 || OwnerHeroInstanceId != heroId || position is < 1 or > 12 ||
            !SoulWeaponSourceCatalog.Shared.ContainsDefinition(DefinitionId) || AdvanceLevel > 42 ||
            Skill != SoulWeaponSourceCatalog.Shared.ActiveSkill(new SoulWeaponInstance { SoulWeaponDefinitionId = DefinitionId, AdvanceLevel = AdvanceLevel }))
            throw new InvalidDataException("Frozen soul-weapon profile differs from its source, exact highest skill/BPS or owning ordinary actor.");
    }

    public static void ValidateFrozen(DungeonBattleActorSnapshot actor) => actor.SoulWeapon?.Validate(
        HeroSummary.Parser.ParseFrom(actor.HeroSnapshot).HeroInstanceId, actor.Position);
}
