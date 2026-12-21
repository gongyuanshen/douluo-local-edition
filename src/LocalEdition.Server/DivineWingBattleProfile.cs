using DLHH.Protocol.DivineWing.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed record DivineWingBattleProfile(string RuleVersion, string SourceVersion, string SourceSha256,
    ulong InstanceId, ulong OwnerHeroInstanceId, uint DefinitionId, uint RefineLevel)
{
    public const string Version = "personal-divine-wing-direct-hit-v1";

    public static DivineWingBattleProfile? Capture(EnterWorldResponse world, ulong heroId)
    {
        var wing = world.DivineWings.SelectMany(block => block.BaselineChunk.DivineWings)
            .SingleOrDefault(item => item.OwnerHeroInstanceId == heroId);
        return wing is null ? null : new(Version, DivineWingSourceCatalog.Version, DivineWingSourceCatalog.ManifestSha256,
            wing.DivineWingInstanceId, heroId, wing.DivineWingDefinitionId, wing.RefineLevel);
    }

    public IReadOnlyList<uint> PassiveIds() => DivineWingSourceCatalog.Shared.BattlePassiveIds(new DivineWingInstance
        { DivineWingDefinitionId = DefinitionId, RefineLevel = RefineLevel });

    public void Validate(ulong heroId, uint position)
    {
        if (RuleVersion != Version || SourceVersion != DivineWingSourceCatalog.Version ||
            !DivineWingSourceCatalog.IsAcceptedManifestSha256(SourceSha256) ||
            InstanceId == 0 || OwnerHeroInstanceId == 0 || OwnerHeroInstanceId != heroId || position is < 1 or > 12 ||
            !DivineWingSourceCatalog.Shared.ContainsDefinition(DefinitionId) ||
            RefineLevel > DivineWingSourceCatalog.Shared.MaxRefineLevel(DivineWingSourceCatalog.Shared.Definition(DefinitionId).Quality))
            throw new InvalidDataException("Frozen divine-wing battle profile differs from its original source, legal refine cursor or owning player actor.");
    }

    public static void ValidateFrozen(DungeonBattleActorSnapshot actor) => actor.DivineWing?.Validate(
        HeroSummary.Parser.ParseFrom(actor.HeroSnapshot).HeroInstanceId, actor.Position);
}
