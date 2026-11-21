using DLHH.Protocol.Catalog.V1;

namespace LocalEdition.Server;

public sealed record SoulBoneBattlePassive(uint DefinitionId, uint SkillId, uint ChanceBasisPoints,
    uint DefenseIgnoreBasisPoints, uint LifeStealBasisPoints);

public static class SoulBoneBattlePassives
{
    public const string RuleVersion = "personal-soul-bone-direct-hit-v1";

    // Definition identity is required: the source reuses passive skill IDs with different parameters.
    public static SoulBoneBattlePassive Resolve(uint id) => id switch
    {
        >= 11043 and <= 11045 => new(id, 8403 + id - 11043, (id - 11042) * 1000, 3500, 0),
        >= 11053 and <= 11055 => new(id, 8503 + id - 11053, 1000, 0, new uint[] { 200, 500, 1000 }[id - 11053]),
        >= 11063 and <= 11065 => new(id, 8603 + id - 11063, (id - 11062) * 1000, 5000, 0),
        >= 11073 and <= 11075 => new(id, 8703 + id - 11073, 1500, 0, new uint[] { 300, 600, 1200 }[id - 11073]),
        >= 11101 and <= 11103 => new(id, 8603 + id - 11101, (id - 11100) * 1000, 7000, 0),
        >= 11111 and <= 11113 => new(id, 8703 + id - 11111, 2000, 0, (id - 11109) * 500),
        >= 11301 and <= 11305 => new(id, 8405, 3500 + (id - 11301) * 500, 3500, 0),
        >= 11401 and <= 11405 => new(id, 8505, 3500 + (id - 11401) * 500, 0, 1000),
        >= 11501 and <= 11505 => new(id, 8605, 3500 + (id - 11501) * 500, 5000, 0),
        >= 11601 and <= 11605 => new(id, 8705, 3500 + (id - 11601) * 500, 0, 1200),
        >= 11701 and <= 11705 => new(id, 8605, 3500 + (id - 11701) * 500, 7000, 0),
        >= 11801 and <= 11805 => new(id, 8705, 3500 + (id - 11801) * 500, 0, 2000),
        _ => throw new InvalidDataException($"Soul-bone passive definition {id} has no verified source rule.")
    };

    public static SoulBoneBattlePassive From(SoulBoneRefineSkillDefinition source)
    {
        var result = new SoulBoneBattlePassive(source.DefinitionId, source.PassiveSkillId,
            source.PassiveTriggerBasisPoints, source.DefenseIgnoreBasisPoints, source.LifeStealBasisPoints);
        Validate(result);
        return result;
    }

    public static void Validate(SoulBoneBattlePassive passive)
    {
        if (passive != Resolve(passive.DefinitionId))
            throw new InvalidDataException($"Soul-bone passive {passive.DefinitionId} differs from its complete source parameters.");
    }
}
